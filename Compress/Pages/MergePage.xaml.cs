using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Compress.Controls;
using Compress.Core;

namespace Compress.Pages;

/// <summary>Joins several clips into one video, in the order of the list: losslessly when they match, otherwise re-encoded to one size.</summary>
public partial class MergePage : UserControl, IToolPage
{
    readonly ObservableCollection<QueueItem> _items = [];
    AppState _state = null!;
    CancellationTokenSource? _jobCts;
    string? _jobOutputPath, _resultPath;

    /// <summary>Asks the main window to open a file on the Compress page.</summary>
    public event Action<string>? SendToCompressRequested;

    public MergePage()
    {
        InitializeComponent();
        ClipList.ItemsSource = _items;
        _items.CollectionChanged += (_, _) => UpdateSummary();
    }

    public void Initialize(AppState state)
    {
        _state = state;
        state.EngineChanged += (_, _) => UpdateSummary();
    }

    // =====================================================================
    // IToolPage
    // =====================================================================

    public bool IsBusy => _jobCts is not null;
    public string? BusyOutputPath => _jobOutputPath;

    public Task LoadVideoAsync(string path) => AddFilesAsync([path]);

    public Task LoadVideosAsync(IReadOnlyList<string> paths) => AddFilesAsync(paths);

    /// <summary>The video picked on another page becomes the first clip of an empty list.</summary>
    public void OfferVideo(string path)
    {
        if (!IsBusy && _items.Count == 0) _ = AddFilesAsync([path]);
    }

    public void OnHidden() => Player.Pause();

    public void Shutdown()
    {
        _jobCts?.Cancel();
        Player.Close();
    }

    public bool HandleKey(KeyEventArgs e)
    {
        if (EditorView.Visibility != Visibility.Visible || IsBusy) return false;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (Keyboard.Modifiers == ModifierKeys.Alt && ClipList.SelectedItem is QueueItem selected && key is Key.Up or Key.Down)
        {
            Move(selected, key == Key.Up ? -1 : 1);
            return true;
        }
        if (Keyboard.Modifiers != ModifierKeys.None) return false;
        switch (e.Key)
        {
            case Key.Space:
                Player.TogglePlay();
                return true;
            case Key.Delete when ClipList.SelectedItem is QueueItem item:
                Remove(item);
                return true;
            default:
                return false;
        }
    }

    // =====================================================================
    // Clip list
    // =====================================================================

    void AddVideos_Click(object sender, RoutedEventArgs e)
    {
        var files = Ui.PickVideos(this);
        if (files.Length > 0) _ = AddFilesAsync(files);
    }

    async Task AddFilesAsync(IReadOnlyList<string> paths)
    {
        if (_state.Tools is null || IsBusy) return;
        // The same clip may appear twice on purpose (e.g. intro at the start and the end).
        var added = paths.Where(Ui.IsVideo).Select(p => new QueueItem(p)).ToList();
        if (added.Count == 0) return;
        foreach (var item in added) _items.Add(item);

        EmptyView.Visibility = Visibility.Collapsed;
        EditorView.Visibility = Visibility.Visible;
        ShowPanel(SettingsPanel);
        ClipList.SelectedItem ??= added[0];

        await Task.WhenAll(added.Select(async item =>
        {
            try
            {
                item.Info = await VideoEngine.ProbeAsync(_state.Tools, item.Path);
                item.Status = QueueStatus.Ready;
                item.StatusText = Format.Time(item.Info.Duration);
            }
            catch (Exception ex)
            {
                item.Status = QueueStatus.Failed;
                item.StatusText = L.T("Can't read file");
                item.Message = ex.Message;
            }
        }));
        UpdateSummary();
        UpdatePreview();
    }

    void RemoveItem_Click(object sender, RoutedEventArgs e)
    {
        if (!IsBusy && ((FrameworkElement)sender).DataContext is QueueItem item) Remove(item);
    }

    void MoveUp_Click(object sender, RoutedEventArgs e)
    {
        if (!IsBusy && ((FrameworkElement)sender).DataContext is QueueItem item) Move(item, -1);
    }

    void MoveDown_Click(object sender, RoutedEventArgs e)
    {
        if (!IsBusy && ((FrameworkElement)sender).DataContext is QueueItem item) Move(item, 1);
    }

    void Move(QueueItem item, int by)
    {
        int from = _items.IndexOf(item), to = from + by;
        if (from < 0 || to < 0 || to >= _items.Count) return;
        _items.Move(from, to);
        ClipList.Items.Refresh(); // renumbers the rows
        ClipList.SelectedItem = item;
    }

    void Remove(QueueItem item)
    {
        if (Player.CurrentPath == item.Path) Player.Close();
        _items.Remove(item);
        ClipList.Items.Refresh();
        if (_items.Count == 0)
        {
            EditorView.Visibility = Visibility.Collapsed;
            EmptyView.Visibility = Visibility.Visible;
        }
        else ClipList.SelectedItem ??= _items[0];
    }

    void ClipList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdatePreview();

    // =====================================================================
    // Options and summary
    // =====================================================================

    List<VideoInfo> Clips => _items.Where(i => i.Status == QueueStatus.Ready && i.Info is not null).Select(i => i.Info!).ToList();

    bool CanLossless => VideoEngine.CanMergeLosslessly(Clips);

    QualityMode Quality => QualityOriginal.IsChecked == true ? QualityMode.Source : QualityMedium.IsChecked == true ? QualityMode.Medium : QualityMode.High;

    MergeOptions Options(List<VideoInfo> clips) => new()
    {
        Lossless = LosslessRadio.IsChecked == true && CanLossless,
        Width = Size1080.IsChecked == true ? 1920 : SizeVertical.IsChecked == true ? 1080 : clips.FirstOrDefault()?.DisplayWidth ?? 0,
        Height = Size1080.IsChecked == true ? 1080 : SizeVertical.IsChecked == true ? 1920 : clips.FirstOrDefault()?.DisplayHeight ?? 0,
        Fps = Fps30.IsChecked == true ? 30 : Fps60.IsChecked == true ? 60 : clips.FirstOrDefault()?.Fps ?? 30,
        Quality = Quality,
        RemoveAudio = RemoveAudioSwitch.IsChecked == true,
        UseHardware = _state.Settings.UseHardware && _state.Encoders.VendorFor(CodecChoice.H264) != HwVendor.None,
    };

    void Options_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _state is null) return;
        UpdateSummary();
    }

    void UpdateSummary()
    {
        if (_state is null || !IsInitialized) return;
        var clips = Clips;
        ClipCount.Text = _items.Count.ToString(CultureInfo.InvariantCulture);

        // Lossless only works for clips from the same recorder settings; otherwise re-encoding is the only way.
        bool lossless = clips.Count < 2 || CanLossless;
        LosslessRadio.IsEnabled = lossless;
        LosslessRadio.Opacity = lossless ? 1 : 0.45;
        LosslessText.Text = lossless
            ? L.T("Glues the clips together in seconds without quality loss. Works when all clips come from the same recorder settings.")
            : L.T("Not possible here: the clips differ in size, frame rate or format. Re-encode joins them anyway.");
        if (!lossless && LosslessRadio.IsChecked == true) EncodeRadio.IsChecked = true;
        bool encode = EncodeRadio.IsChecked == true;
        EncodeOptions.Visibility = encode ? Visibility.Visible : Visibility.Collapsed;

        int reading = _items.Count(i => i.Status == QueueStatus.Reading);
        SummaryLength.Text = clips.Count > 0 ? Format.Time(TimeSpan.FromSeconds(clips.Sum(c => c.Duration.TotalSeconds))) : "—";
        SummarySize.Text = "—";
        string? note = reading > 0 ? L.Plural(reading, "Reading {0} more video…", "Reading {0} more videos…")
            : clips.Count < 2 ? L.T("Add at least two videos to merge.")
            : null;
        if (note is null)
        {
            try
            {
                var plan = VideoEngine.CreateMergePlan(clips, Options(clips), _state.Encoders, "out.mp4", Path.GetTempPath());
                SummarySize.Text = "≈ " + Format.Size(plan.EstimatedBytes);
            }
            catch (InvalidOperationException ex)
            {
                note = ex.Message;
            }
        }
        SettingsNote.Text = note ?? "";
        SettingsNote.Visibility = note is null ? Visibility.Collapsed : Visibility.Visible;
        MergeButtonText.Text = clips.Count >= 2 ? L.Plural(clips.Count, "Merge 1 video", "Merge {0} videos") : L.T("Merge videos");
        MergeButton.IsEnabled = note is null && !IsBusy;
    }

    // =====================================================================
    // Preview
    // =====================================================================

    void PreviewHost_SizeChanged(object sender, SizeChangedEventArgs e) => LayoutPreview();

    void UpdatePreview()
    {
        if (ClipList.SelectedItem is not QueueItem { Info: { } info } item) return;
        if (Player.CurrentPath != item.Path) Player.Open(item.Path, TimeSpan.Zero, info.Duration);
        LayoutPreview();
    }

    void LayoutPreview()
    {
        if (ClipList.SelectedItem is not QueueItem { Info: { } info }) return;
        var fit = Ui.Fit(PreviewHost.ActualWidth, PreviewHost.ActualHeight, Ui.Aspect(info));
        if (fit.IsEmpty) return;
        Player.Width = fit.Width;
        Player.Height = fit.Height;
    }

    // =====================================================================
    // Merge
    // =====================================================================

    async void MergeButton_Click(object sender, RoutedEventArgs e)
    {
        var clips = Clips;
        if (_state.Tools is null || IsBusy || clips.Count < 2) return;

        EncodePlan plan;
        try
        {
            var options = Options(clips);
            string extension = options.Lossless ? VideoEngine.CopyCutExtension(clips[0].Path) : ".mp4";
            // Always a new file next to the first clip: replacing one of several originals would be surprising.
            var output = UniquePath(Path.Combine(Path.GetDirectoryName(clips[0].Path)!,
                Path.GetFileNameWithoutExtension(clips[0].Path) + "_merged" + extension));
            plan = VideoEngine.CreateMergePlan(clips, options, _state.Encoders, output,
                Path.Combine(Path.GetTempPath(), "compress-" + Guid.NewGuid().ToString("N")));
        }
        catch (InvalidOperationException ex)
        {
            ShowError(ex.Message);
            return;
        }

        Player.Pause();
        AddMoreButton.IsEnabled = false;
        _jobCts = new CancellationTokenSource();
        _jobOutputPath = plan.OutputPath;
        ShowPanel(ProgressPanel);
        ProgressPanel.Start();
        ProgressPanel.BeginStage($"{plan.EncoderLabel} · {Format.Clock(plan.Duration)}", plan.Passes.Count);
        try
        {
            var progress = new Progress<EncodeProgress>(p =>
            {
                if (_jobCts is not null) ProgressPanel.Report(p);
            });
            await VideoEngine.RunAsync(_state.Tools, plan, progress, _jobCts.Token);
            ProgressPanel.Stop();
            Usage.Export("merge");
            _resultPath = plan.OutputPath;
            DoneText.Text = L.F("{0} clips joined into {1} ({2}, {3}).", clips.Count, Path.GetFileName(plan.OutputPath),
                Format.Time(plan.Duration), Format.Size(new FileInfo(plan.OutputPath).Length));
            ShowPanel(DonePanel);
            Ui.NotifyFinished(this);
        }
        catch (OperationCanceledException)
        {
            ShowPanel(SettingsPanel);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message + (plan.IsHardware ? "\n\n" + L.T("Tip: turn off GPU acceleration on the Compress page and try again.") : ""));
        }
        finally
        {
            ProgressPanel.Stop();
            _jobCts.Dispose();
            _jobCts = null;
            _jobOutputPath = null;
            AddMoreButton.IsEnabled = true;
            UpdateSummary();
        }
    }

    /// <summary>"name_merged.mp4", or "name_merged (2).mp4" when that already exists.</summary>
    static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path)!, name = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
        for (int i = 2; ; i++)
        {
            var candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    void ShowError(string message)
    {
        ErrorText.Text = message;
        ShowPanel(ErrorPanel);
    }

    void Progress_CancelRequested(object? sender, EventArgs e) => _jobCts?.Cancel();

    void ShowInFolder_Click(object sender, RoutedEventArgs e) => Ui.ShowInExplorer(_resultPath);

    void SendToCompress_Click(object sender, RoutedEventArgs e)
    {
        if (_resultPath is not null && File.Exists(_resultPath)) SendToCompressRequested?.Invoke(_resultPath);
    }

    void BackToSettings_Click(object sender, RoutedEventArgs e)
    {
        ShowPanel(SettingsPanel);
        UpdateSummary();
    }

    void ShowPanel(FrameworkElement panel) => Ui.ShowOnly(panel, SettingsPanel, ProgressPanel, DonePanel, ErrorPanel);
}

/// <summary>Row index (0-based) to the position shown in the list (1-based).</summary>
public sealed class PositionConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is int i ? (i + 1).ToString(CultureInfo.InvariantCulture) : "";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
