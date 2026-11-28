using System.Text;

namespace Compress.Core;

public sealed class MergeOptions
{
    /// <summary>Join without re-encoding (only when <see cref="VideoEngine.CanMergeLosslessly"/>).</summary>
    public bool Lossless { get; init; }
    /// <summary>Output size; clips with another shape get black bars. Ignored when lossless.</summary>
    public int Width { get; init; }
    public int Height { get; init; }
    public double Fps { get; init; }
    public QualityMode Quality { get; init; } = QualityMode.High;
    public bool RemoveAudio { get; init; }
    public bool UseHardware { get; init; }
}

public static partial class VideoEngine
{
    /// <summary>True when the clips can be glued together as they are: same codec, size, frame rate and audio layout.</summary>
    public static bool CanMergeLosslessly(IReadOnlyList<VideoInfo> clips)
    {
        if (clips.Count < 2) return false;
        var a = clips[0];
        return clips.All(c =>
            c.VideoCodec == a.VideoCodec && c.Width == a.Width && c.Height == a.Height && c.Rotation == a.Rotation
            && Math.Abs(c.Fps - a.Fps) < 0.01 && c.IsHdr == a.IsHdr
            && c.HasAudio == a.HasAudio && c.AudioTracks == a.AudioTracks
            && (!c.HasAudio || (c.AudioCodec == a.AudioCodec && c.AudioChannels == a.AudioChannels)));
    }

    /// <summary>Joins several videos into one, in the given order.</summary>
    public static EncodePlan CreateMergePlan(IReadOnlyList<VideoInfo> clips, MergeOptions o, EncoderSupport support, string outputPath, string workDir)
    {
        if (clips.Count < 2) throw new InvalidOperationException(L.T("Add at least two videos to merge."));
        var total = TimeSpan.FromSeconds(clips.Sum(c => c.Duration.TotalSeconds));
        return o.Lossless && CanMergeLosslessly(clips)
            ? LosslessMerge(clips, o, total, outputPath, workDir)
            : EncodedMerge(clips, o, support, total, outputPath, workDir);
    }

    static EncodePlan LosslessMerge(IReadOnlyList<VideoInfo> clips, MergeOptions o, TimeSpan total, string outputPath, string workDir)
    {
        var list = new StringBuilder();
        foreach (var c in clips)
            list.Append("file '").Append(c.Path.Replace('\\', '/').Replace("'", @"'\''")).Append("'\n");

        var first = clips[0];
        var args = new List<string> { "-hide_banner", "-y", "-f", "concat", "-safe", "0", "-i", "parts.txt", "-map", "0:v:0" };
        var (audioGraph, audioMap) = o.RemoveAudio || !first.HasAudio ? (null, []) : AudioSource(first);
        bool mixAudio = audioGraph is not null;
        if (audioMap.Length == 0) args.Add("-an");
        else if (mixAudio) args.AddRange(["-filter_complex", audioGraph!, .. audioMap]);
        else args.AddRange(["-map", "0:a?"]);
        args.AddRange(["-c", "copy"]);
        if (mixAudio)
        {
            args.AddRange(["-c:a", "aac", "-b:a", "192k"]);
            if (first.AudioChannels > 2) args.AddRange(["-ac", "2"]);
        }
        args.AddRange(["-avoid_negative_ts", "make_zero"]);
        if (Path.GetExtension(outputPath).ToLowerInvariant() is ".mp4" or ".mov" or ".m4v") args.AddRange(["-movflags", "+faststart"]);
        args.Add(outputPath);

        return new EncodePlan
        {
            Passes = [args],
            WorkFiles = new Dictionary<string, string> { ["parts.txt"] = list.ToString() },
            WorkDir = workDir,
            OutputPath = outputPath,
            EncoderLabel = mixAudio ? L.T("Stream copy · audio tracks adjusted") : L.T("Stream copy · lossless"),
            Duration = total,
            Width = first.DisplayWidth,
            Height = first.DisplayHeight,
            Fps = first.Fps,
            EstimatedBytes = clips.Sum(c => c.SizeBytes),
        };
    }

    static EncodePlan EncodedMerge(IReadOnlyList<VideoInfo> clips, MergeOptions o, EncoderSupport support, TimeSpan total, string outputPath, string workDir)
    {
        int w = Even(o.Width > 0 ? o.Width : clips[0].DisplayWidth), h = Even(o.Height > 0 ? o.Height : clips[0].DisplayHeight);
        double fps = o.Fps > 0 ? o.Fps : clips[0].Fps > 0 ? clips[0].Fps : 30;
        string fpsText = fps.ToString("0.###", Inv);
        var vendor = o.UseHardware ? support.VendorFor(CodecChoice.H264) : HwVendor.None;
        string encoder = EncoderName(vendor, CodecChoice.H264);
        bool keepAudio = !o.RemoveAudio && clips.Any(c => c.HasAudio);

        var args = new List<string> { "-hide_banner", "-y" };
        foreach (var c in clips) args.AddRange(["-i", c.Path]);

        var graph = new List<string>();
        var concatInputs = new StringBuilder();
        for (int i = 0; i < clips.Count; i++)
        {
            var c = clips[i];
            var video = new List<string>();
            if (c.IsHdr && support.CanTonemap) video.Add(TonemapChain);
            // Every clip gets the same size (black bars where the shape differs), frame rate and pixel format.
            video.Add($"scale={w}:{h}:force_original_aspect_ratio=decrease:flags=lanczos"); // noloc
            video.Add($"pad={w}:{h}:(ow-iw)/2:(oh-ih)/2:black,setsar=1,fps={fpsText},format=yuv420p"); // noloc
            graph.Add($"[{i}:v:0]{string.Join(",", video)}[v{i}]"); // noloc
            concatInputs.Append($"[v{i}]");

            if (!keepAudio) continue;
            if (c.HasAudio)
            {
                // One stereo track per clip (tracks mixed, voice clean-up applied), all at the same rate.
                var (clipGraph, _) = VoiceAudioSource(c, null, i, $"c{i}", forceMix: true);
                if (clipGraph is null) graph.Add($"anullsrc=r=48000:cl=stereo,atrim=duration={c.Duration.TotalSeconds.ToString("0.###", Inv)}[c{i}]"); // noloc
                else graph.Add(clipGraph);
            }
            else graph.Add($"anullsrc=r=48000:cl=stereo,atrim=duration={c.Duration.TotalSeconds.ToString("0.###", Inv)}[c{i}]"); // noloc
            graph.Add($"[c{i}]aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo[ca{i}]"); // noloc
            concatInputs.Append($"[ca{i}]");
        }
        graph.Add($"{concatInputs}concat=n={clips.Count}:v=1:a={(keepAudio ? 1 : 0)}[vout]{(keepAudio ? "[aout]" : "")}"); // noloc

        long heuristicKbps = HeuristicKbps(w, h, fps, false, vendor, o.Quality);
        long sourceKbps = clips.Max(c => c.VideoBitRate) / 1000;
        long capKbps = sourceKbps > 0 ? (long)(sourceKbps * CapRatio(o.Quality)) : 0;

        args.AddRange(["-filter_complex", string.Join(";", graph), "-map", "[vout]"]);
        if (vendor == HwVendor.Intel) args.AddRange(["-pix_fmt", "nv12"]);
        args.AddRange(Quality(vendor, encoder, false, o.Quality, capKbps, heuristicKbps));
        if (keepAudio) args.AddRange(["-map", "[aout]", "-c:a", "aac", "-b:a", "192k"]);
        else args.Add("-an");
        args.AddRange(["-sn", "-dn", "-movflags", "+faststart", outputPath]);

        long kbps = (capKbps > 0 ? Math.Min(heuristicKbps, capKbps) : heuristicKbps) + (keepAudio ? 192 : 0);
        return new EncodePlan
        {
            Passes = [args],
            WorkDir = workDir,
            OutputPath = outputPath,
            EncoderLabel = $"H.264 · {Format.Vendor(vendor)}",
            Duration = total,
            Width = w,
            Height = h,
            Fps = fps,
            EstimatedBytes = (long)(kbps * 1000.0 * total.TotalSeconds / 8),
            IsHardware = vendor != HwVendor.None,
        };
    }
}
