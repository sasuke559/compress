using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Compress.Controls;
using Compress.Core;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace Compress.Pages;

/// <summary>Cut a video to a shorter length: timeline with thumbnails, draggable start/end handles, lossless or precise export.</summary>
public partial class CutterPage : UserControl, IToolPage
{
    static readonly TimeSpan MinLength = TimeSpan.FromSeconds(0.1);
    const double HandleWidth = 16;

    AppState _state = null!;
    bool _loadingVideo, _scrubbing;
    VideoInfo? _video;
    string? _resultPath, _jobOutputPath, _posterFile;
    CancellationTokenSource? _jobCts;
    TimeSpan _start, _end;
    int _filmstripGeneration;

    // Cutting moments out: split points divide the video into parts; removed ranges are left out of the export.
    readonly List<TimeSpan> _splits = [];
    /// <summary>Per part (between split points): cut out or not. Always one more entry than <see cref="_splits"/>.</summary>
    readonly List<bool> _partRemoved = [false];
    /// <summary>Index of the selected part, or null.</summary>
    int? _selectedPart;
    /// <summary>Trim handles snap to the playhead and split points within this many pixels (Alt turns it off).</summary>
    const double SnapPixels = 10;
    static readonly TimeSpan MinPart = TimeSpan.FromSeconds(0.05);

    // Zoom: the timeline shows [_viewStart, _viewStart + _viewLength] seconds of the video.
    double _viewStart, _viewLength;
    bool _draggingHandle, _navDragging;
    double _navGrab;

    // Filmstrip thumbnails: level k splits the video into _thumbBase * 2^k slots; deeper levels load while zooming in.
    readonly Dictionary<(int Level, int Index), Image> _thumbs = new();
    readonly HashSet<(int Level, int Index)> _thumbsPending = new();
    readonly DispatcherTimer _thumbDebounce = new() { Interval = TimeSpan.FromMilliseconds(120) };
    readonly SemaphoreSlim _thumbGate = new(4);
    int _thumbBase = 12;

    // Lossless cuts start at the keyframe before the chosen start; looked up shortly after the selection settles.
    readonly DispatcherTimer _keyframeDebounce = new() { Interval = TimeSpan.FromMilliseconds(300) };
    CancellationTokenSource? _keyframeCts;
    TimeSpan? _keyframeStart;
    TimeSpan _keyframeFor = TimeSpan.MinValue;

    /// <summary>Asks the main window to open a file on the Compress page.</summary>
    public event Action<string>? SendToCompressRequested;

    public CutterPage()
    {
        InitializeComponent();
        _keyframeDebounce.Tick += async (_, _) =>
        {
            _keyframeDebounce.Stop();
            await UpdateKeyframeAsync();
        };
        _thumbDebounce.Tick += (_, _) =>
        {
            _thumbDebounce.Stop();
            LoadVisibleThumbs();
        };
        Ui.MakeDropdown(ZoomPopup, ZoomMenuButton, FillZoomMenu);
    }

    public void Initialize(AppState state)
    {
        _state = state;
        state.EngineChanged += (_, _) => UpdateEstimate();
        SaveMode.Initialize(state);
    }

    // =====================================================================
    // IToolPage
    // =====================================================================

    public bool IsBusy => _jobCts is not null;
    public string? BusyOutputPath => _jobOutputPath;

    public void OnHidden() => Player.Pause();

    public void Shutdown()
    {
        _jobCts?.Cancel();
        Player.Close();
        Ui.TryDelete(_posterFile);
    }

    public bool HandleKey(KeyEventArgs e)
    {
        if (EditorView.Visibility != Visibility.Visible || _video is null) return false;
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.Z or Key.Y)
        {
            if (e.Key == Key.Z) Undo();
            else Redo();
            return true;
        }
        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.Z)
        {
            Redo();
            return true;
        }
        if (Keyboard.Modifiers != ModifierKeys.None) return false;
        switch (e.Key)
        {
            case Key.Space: Player.TogglePlay(); return true;
            case Key.I: Edit(() => SetStart(Player.Position, seek: false)); return true;
            case Key.O: Edit(() => SetEnd(Player.Position, seek: false)); return true;
            case Key.S: SplitAtPlayhead(); return true;
            case Key.Delete or Key.Back when _selectedPart is not null: ToggleSelectedPart(); return true;
            case Key.Escape when _selectedPart is not null: SelectPart(null); return true;
            case Key.Left or Key.Right when Keyboard.FocusedElement is not RadioButton:
                Player.SeekBy(e.Key == Key.Left ? -1 : 1);
                return true;
            case Key.OemComma: Player.StepFrames(-1, _video.Fps); return true;
            case Key.OemPeriod: Player.StepFrames(1, _video.Fps); return true;
            case Key.OemPlus or Key.Add: ZoomBy(2, PlayheadOrCenterX()); return true;
            case Key.OemMinus or Key.Subtract: ZoomBy(0.5, PlayheadOrCenterX()); return true;
            case Key.D0 or Key.NumPad0: SetView(0, _video.Duration.TotalSeconds); return true;
            default: return false;
        }
    }

    // =====================================================================
    // Loading
    // =====================================================================

    void SelectVideo_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || _loadingVideo) return;
        if (Ui.PickVideo(this) is { } file) _ = LoadVideoAsync(file);
    }

    /// <summary>Opens the video picked on another page, unless this page is working or already shows it.</summary>
    public void OfferVideo(string path)
    {
        if (IsBusy || _loadingVideo || (_video is not null && string.Equals(_video.Path, path, StringComparison.OrdinalIgnoreCase))) return;
        _ = LoadVideoAsync(path);
    }

    public async Task LoadVideoAsync(string path)
    {
        if (IsBusy || _loadingVideo || _state.Tools is null) return;

        _loadingVideo = true;
        EmptyError.Visibility = Visibility.Collapsed;
        Mouse.OverrideCursor = Cursors.AppStarting;
        try
        {
            var info = await VideoEngine.ProbeAsync(_state.Tools, path);
            _video = info;
            _state.SetCurrentVideo(path);
            _resultPath = null;
            _start = TimeSpan.Zero;
            _end = info.Duration;
            _splits.Clear();
            _partRemoved.Clear();
            _partRemoved.Add(false);
            _selectedPart = null;
            ClearHistory();
            _keyframeStart = null;
            _keyframeFor = TimeSpan.MinValue;
            _viewStart = 0;
            _viewLength = info.Duration.TotalSeconds;

            FileTitle.Text = $"{Path.GetFileName(path)}  ·  {Format.Size(info.SizeBytes)}";
            FileMeta.Text = L.F("{0} × {1}  ·  {2} fps  ·  {3}  ·  {4}", info.DisplayWidth, info.DisplayHeight, Format.Fps(info.Fps), Format.Codec(info.VideoCodec), Format.Clock(info.Duration));
            RemoveAudioSwitch.IsEnabled = info.HasAudio;
            BuildTrackRows(info);

            ShowPanel(SettingsPanel);
            EmptyView.Visibility = Visibility.Collapsed;
            EditorView.Visibility = Visibility.Visible;

            Player.Open(path, TimeSpan.Zero, info.Duration);
            SelectionChanged();
            _ = Dispatcher.BeginInvoke(() =>
            {
                LayoutVideo();
                ResetFilmstrip();
                UpdateZoomUi();
            }, DispatcherPriority.Loaded);
            _ = LoadPosterAsync(info);
        }
        catch (Exception ex)
        {
            if (EditorView.Visibility == Visibility.Visible) ShowError(L.T("Could not open video"), ex.Message);
            else
            {
                EmptyError.Text = ex.Message;
                EmptyError.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            _loadingVideo = false;
            Mouse.OverrideCursor = null;
        }
    }

    async Task LoadPosterAsync(VideoInfo info)
    {
        Player.Poster = null;
        Ui.TryDelete(_posterFile);
        _posterFile = null;
        var file = await VideoEngine.ExtractPosterAsync(_state.Tools!, info);
        if (file is null) return;
        if (_video != info)
        {
            Ui.TryDelete(file);
            return;
        }
        _posterFile = file;
        Player.Poster = Ui.LoadBitmap(file);
    }

    /// <summary>Drops all thumbnails and starts filling the timeline for the current video.</summary>
    void ResetFilmstrip()
    {
        if (_video is null) return;
        _filmstripGeneration++;
        _thumbs.Clear();
        _thumbsPending.Clear();
        FilmCanvas.Children.Clear();
        FilmLoading.Visibility = Visibility.Visible;

        double thumbWidth = 64 * Ui.Aspect(_video);
        _thumbBase = Math.Clamp((int)Math.Round(Math.Max(FilmHost.ActualWidth, 400) / thumbWidth), 4, 24);
        LoadVisibleThumbs();
    }

    /// <summary>Thumbnail level for the current zoom: one level deeper each time the zoom doubles.</summary>
    int ThumbLevel => Math.Clamp((int)Math.Floor(Math.Log2(Zoom + 1e-9)), 0, 14);

    double SlotSeconds(int level) => _video!.Duration.TotalSeconds / ((long)_thumbBase << level);

    bool ThumbWanted((int Level, int Index) key)
    {
        if (_video is null || key.Level != ThumbLevel) return false;
        double slot = SlotSeconds(key.Level);
        return (key.Index + 2) * slot >= _viewStart && (key.Index - 1) * slot <= _viewStart + ViewLength;
    }

    /// <summary>Loads the thumbnails the timeline currently shows (plus one on each side), four at a time.</summary>
    void LoadVisibleThumbs()
    {
        if (_video is null || _state.Tools is null || TimelineWidth <= 0) return;
        int level = ThumbLevel;
        double slot = SlotSeconds(level);
        int first = Math.Max(0, (int)Math.Floor(_viewStart / slot) - 1);
        int last = (int)Math.Min(((long)_thumbBase << level) - 1, Math.Ceiling((_viewStart + ViewLength) / slot));

        // Keep memory in check after a lot of zooming around: forget other deep levels.
        if (_thumbs.Count > 400)
            foreach (var key in _thumbs.Keys.Where(k => k.Level != level && k.Level != 0).ToList())
            {
                FilmCanvas.Children.Remove(_thumbs[key]);
                _thumbs.Remove(key);
            }

        for (int i = first; i <= last; i++)
        {
            var key = (level, i);
            if (_thumbs.ContainsKey(key) || !_thumbsPending.Add(key)) continue;
            _ = LoadThumbAsync(_video, key, _filmstripGeneration);
        }
    }

    async Task LoadThumbAsync(VideoInfo info, (int Level, int Index) key, int generation)
    {
        await _thumbGate.WaitAsync();
        try
        {
            if (generation != _filmstripGeneration || !ThumbWanted(key)) return;
            double at = (key.Index + 0.5) * SlotSeconds(key.Level);
            var file = await VideoEngine.ExtractFrameAsync(_state.Tools!, info.Path, at, "scale=-2:96");
            if (file is null) return;
            var bmp = Ui.LoadBitmap(file);
            Ui.TryDelete(file);
            if (generation != _filmstripGeneration) return;

            var img = new Image { Source = bmp, Stretch = Stretch.UniformToFill };
            Panel.SetZIndex(img, key.Level);
            _thumbs[key] = img;
            FilmCanvas.Children.Add(img);
            PositionThumb(img, key);
            FilmLoading.Visibility = Visibility.Collapsed;
        }
        finally
        {
            _thumbGate.Release();
            if (generation == _filmstripGeneration) _thumbsPending.Remove(key);
        }
    }

    /// <summary>Places a thumbnail over its slot. Coarser levels stay visible underneath until the finer ones load.</summary>
    void PositionThumb(Image img, (int Level, int Index) key)
    {
        double slot = SlotSeconds(key.Level), w = TimelineWidth, h = FilmHost.ActualHeight;
        double x1 = ToX(TimeSpan.FromSeconds(key.Index * slot)), x2 = ToX(TimeSpan.FromSeconds((key.Index + 1) * slot));
        int level = ThumbLevel;
        bool visible = key.Level <= level && key.Level >= level - 3 && x2 >= 0 && x1 <= w;
        img.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) return;
        // Clamp to the visible area so very coarse thumbnails don't become huge.
        double left = Math.Max(x1, -1), right = Math.Min(x2, w + 1);
        Canvas.SetLeft(img, left);
        img.Width = Math.Max(1, right - left + 0.5);
        img.Height = h;
        img.Clip = new RectangleGeometry(new Rect(0, 0, img.Width, h));
    }

    // =====================================================================
    // Layout
    // =====================================================================

    void PlayerHost_SizeChanged(object sender, SizeChangedEventArgs e) => LayoutVideo();

    void LayoutVideo()
    {
        var size = Ui.Fit(PlayerHost.ActualWidth, PlayerHost.ActualHeight, _video is null ? 16.0 / 9 : Ui.Aspect(_video));
        if (size.IsEmpty) return;
        Player.Width = size.Width;
        Player.Height = size.Height;
    }

    void FilmHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        FilmClip.Clip = new RectangleGeometry(new Rect(e.NewSize), 10, 10);
        // Handles may stick out by their width; everything further outside the zoomed view is hidden.
        Overlay.Clip = new RectangleGeometry(new Rect(-HandleWidth, -20, e.NewSize.Width + 2 * HandleWidth, 120));
        UpdateTimelineVisuals();
    }

    double TimelineWidth => FilmHost.ActualWidth;

    double Duration => _video?.Duration.TotalSeconds ?? 0;

    double ViewLength => _viewLength > 0 ? _viewLength : Duration;

    double Zoom => ViewLength > 0 ? Duration / ViewLength : 1;

    bool IsZoomed => Zoom > 1.001;

    /// <summary>Shortest visible stretch: about 20 frames, at least half a second.</summary>
    double MinViewLength => Math.Min(Duration, Math.Max(0.5, 20 / (_video?.Fps > 0 ? _video.Fps : 30)));

    double ToX(TimeSpan t) =>
        _video is null || ViewLength <= 0 ? 0 : (t.TotalSeconds - _viewStart) / ViewLength * TimelineWidth;

    /// <summary>Time under an x position. Past the edges of a zoomed view it keeps going (so dragging there scrolls).</summary>
    TimeSpan ToTime(double x) =>
        _video is null || TimelineWidth <= 0
            ? TimeSpan.Zero
            : TimeSpan.FromSeconds(Math.Clamp(_viewStart + x / TimelineWidth * ViewLength, 0, Duration));

    void UpdateTimelineVisuals()
    {
        if (_video is null) return;
        double w = TimelineWidth, x1 = ToX(_start), x2 = ToX(_end);
        double c1 = Math.Clamp(x1, 0, w), c2 = Math.Clamp(x2, 0, w);

        Canvas.SetLeft(DimLeft, 0);
        DimLeft.Width = c1;
        Canvas.SetLeft(DimRight, c2);
        DimRight.Width = Math.Max(0, w - c2);
        Canvas.SetLeft(Selection, Math.Clamp(x1, -4, w + 4));
        Selection.Width = Math.Max(0, Math.Clamp(x2, -4, w + 4) - Math.Clamp(x1, -4, w + 4));
        Canvas.SetLeft(StartHandle, Math.Clamp(x1, -4 * HandleWidth, w + 4 * HandleWidth) - HandleWidth);
        Canvas.SetLeft(EndHandle, Math.Clamp(x2, -4 * HandleWidth, w + 4 * HandleWidth));
        if (KeyframeMarker.Visibility == Visibility.Visible && _keyframeStart is { } kf)
            Canvas.SetLeft(KeyframeMarker, ToX(kf) - 1);
        foreach (var (key, img) in _thumbs) PositionThumb(img, key);
        DrawParts();
        UpdatePlayhead();
        UpdateZoomNav();
    }

    // ---------------------------------------------------------------- zoom

    /// <summary>Shows [start, start + length] seconds on the timeline (clamped to the video).</summary>
    void SetView(double start, double length)
    {
        if (_video is null) return;
        length = Math.Clamp(length, MinViewLength, Duration);
        _viewStart = Math.Clamp(start, 0, Duration - length);
        _viewLength = length;
        UpdateTimelineVisuals();
        UpdateZoomUi();
        _thumbDebounce.Stop();
        _thumbDebounce.Start();
    }

    /// <summary>Zooms by a factor while keeping the time under <paramref name="anchorX"/> in place.</summary>
    void ZoomBy(double factor, double anchorX)
    {
        if (_video is null || TimelineWidth <= 0) return;
        double rel = Math.Clamp(anchorX / TimelineWidth, 0, 1);
        double anchor = _viewStart + rel * ViewLength;
        double length = Math.Clamp(ViewLength / factor, MinViewLength, Duration);
        SetView(anchor - rel * length, length);
    }

    /// <summary>Zoom buttons and keys zoom around the playhead when it is on screen, otherwise around the middle.</summary>
    double PlayheadOrCenterX()
    {
        double x = ToX(Player.Position);
        return x >= 0 && x <= TimelineWidth ? x : TimelineWidth / 2;
    }

    /// <summary>Scrolls a zoomed timeline just far enough to show <paramref name="t"/>.</summary>
    void ScrollIntoView(TimeSpan t)
    {
        if (!IsZoomed) return;
        double s = t.TotalSeconds;
        if (s < _viewStart) SetView(s, ViewLength);
        else if (s > _viewStart + ViewLength) SetView(s - ViewLength, ViewLength);
    }

    void Timeline_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_video is null) return;
        e.Handled = true;
        double notches = e.Delta / 120.0;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) || sender == ZoomNav)
            SetView(_viewStart - notches * ViewLength * 0.15, ViewLength);
        else
            ZoomBy(Math.Pow(1.3, notches), e.GetPosition(FilmHost).X);
    }

    void ZoomIn_Click(object sender, RoutedEventArgs e) => ZoomBy(2, PlayheadOrCenterX());

    void ZoomOut_Click(object sender, RoutedEventArgs e) => ZoomBy(0.5, PlayheadOrCenterX());

    void ZoomFit_Click(object sender, RoutedEventArgs e) => SetView(0, Duration);

    static readonly int[] ZoomLevels = [1, 2, 4, 8, 16, 32, 64, 128, 256];

    /// <summary>Fills the zoom level menu (1×, 2×, 4×, … up to what the video allows).</summary>
    bool FillZoomMenu()
    {
        if (_video is null) return false;
        double max = MinViewLength > 0 ? Duration / MinViewLength : 1;
        ZoomOptions.Children.Clear();
        foreach (int level in ZoomLevels.Where(l => l == 1 || l <= max * 1.01))
        {
            var option = new Button
            {
                Style = (Style)FindResource("MenuOption"),
                Tag = Math.Abs(Zoom - level) < 0.05 * level ? "current" : null,
                Content = new DockPanel
                {
                    Children =
                    {
                        new TextBlock { Text = $"{level}×", MinWidth = 44 },
                        new TextBlock
                        {
                            Text = level == 1 ? L.T("whole video") : Format.Clock(TimeSpan.FromSeconds(Duration / level)),
                            Foreground = (Brush)FindResource("Text3"), FontWeight = FontWeights.Normal, Margin = new Thickness(10, 0, 0, 0),
                            HorizontalAlignment = HorizontalAlignment.Right,
                        },
                    },
                },
            };
            option.Click += (_, _) =>
            {
                ZoomPopup.IsOpen = false;
                if (level == 1) SetView(0, Duration);
                else ZoomBy(level / Zoom, PlayheadOrCenterX());
            };
            ZoomOptions.Children.Add(option);
        }
        return true;
    }

    void UpdateZoomUi()
    {
        double zoom = Zoom;
        ZoomText.Text = (zoom < 10 ? zoom.ToString("0.#", CultureInfo.InvariantCulture) : zoom.ToString("0", CultureInfo.InvariantCulture)) + "×";
        ZoomFitButton.IsEnabled = IsZoomed;
        ZoomFitButton.Opacity = IsZoomed ? 1 : 0.4;
        ZoomNav.Visibility = IsZoomed ? Visibility.Visible : Visibility.Hidden;
        UpdateZoomNav();
    }

    void ZoomNav_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateZoomNav();

    /// <summary>The overview bar: the whole video, with the visible part as a thumb and the selection in green.</summary>
    void UpdateZoomNav()
    {
        double w = ZoomNav.ActualWidth;
        if (_video is null || w <= 0 || Duration <= 0) return;
        double thumbW = Math.Max(8, ViewLength / Duration * w);
        Canvas.SetLeft(ZoomNavThumb, Math.Min(_viewStart / Duration * w, w - thumbW));
        ZoomNavThumb.Width = thumbW;
        Canvas.SetLeft(ZoomNavSelection, _start.TotalSeconds / Duration * w);
        ZoomNavSelection.Width = Math.Max(2, (_end - _start).TotalSeconds / Duration * w);
    }

    void ZoomNav_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_video is null || !IsZoomed) return;
        double w = ZoomNav.ActualWidth, x = e.GetPosition(ZoomNav).X;
        double thumbLeft = _viewStart / Duration * w, thumbW = ViewLength / Duration * w;
        // Grab the thumb where it was clicked; a click beside it centers the view there.
        _navGrab = x >= thumbLeft && x <= thumbLeft + Math.Max(8, thumbW) ? x - thumbLeft : thumbW / 2;
        _navDragging = true;
        ZoomNav.CaptureMouse();
        ZoomNav_MouseMove(sender, e);
        e.Handled = true;
    }

    void ZoomNav_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_navDragging || ZoomNav.ActualWidth <= 0) return;
        SetView((e.GetPosition(ZoomNav).X - _navGrab) / ZoomNav.ActualWidth * Duration, ViewLength);
    }

    void ZoomNav_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _navDragging = false;
        ZoomNav.ReleaseMouseCapture();
    }

    bool KeyframeKnown => _keyframeStart is not null && _keyframeFor == _start;

    /// <summary>Start of the exported clip: the keyframe for a lossless cut, otherwise the chosen start.</summary>
    TimeSpan EffectiveStart => FastRadio.IsChecked == true && KeyframeKnown ? _keyframeStart!.Value : _start;

    async Task UpdateKeyframeAsync()
    {
        if (_video is null || FastRadio.IsChecked != true || _start <= TimeSpan.Zero)
        {
            ShowKeyframeNote();
            return;
        }
        if (_keyframeFor == _start) return;

        _keyframeCts?.Cancel();
        var cts = _keyframeCts = new CancellationTokenSource();
        var start = _start;
        TimeSpan? keyframe;
        try
        {
            keyframe = await VideoEngine.FindKeyframeAtOrBeforeAsync(_state.Tools!, _video.Path, start, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (cts.IsCancellationRequested || start != _start) return;
        _keyframeStart = keyframe;
        _keyframeFor = start;
        ShowKeyframeNote();
        UpdateEstimate();
    }

    void ShowKeyframeNote()
    {
        if (FastRadio.IsChecked == true && KeptParts().Count > 1)
        {
            KeyframeNote.Text = L.T("Fast mode starts every kept part at the keyframe before it, so a moment of a removed part can stay. Choose Precise for exact cuts.");
            KeyframeNote.Foreground = (Brush)FindResource("Text2");
            KeyframeNote.Visibility = Visibility.Visible;
            KeyframeMarker.Visibility = Visibility.Collapsed;
            return;
        }
        bool relevant = FastRadio.IsChecked == true && _start > TimeSpan.Zero && KeyframeKnown;
        var early = relevant ? _start - _keyframeStart!.Value : TimeSpan.Zero;
        if (!relevant)
        {
            KeyframeNote.Visibility = Visibility.Collapsed;
            KeyframeMarker.Visibility = Visibility.Collapsed;
            return;
        }

        KeyframeNote.Visibility = Visibility.Visible;
        if (early.TotalSeconds < 0.05)
        {
            KeyframeNote.Text = L.T("Your start is on a keyframe, so the lossless cut is exact.");
            KeyframeNote.Foreground = (Brush)FindResource("Accent");
            KeyframeMarker.Visibility = Visibility.Collapsed;
        }
        else
        {
            KeyframeNote.Text = L.F("Starts at {0}, {1} s before your start (nearest keyframe, orange line). Choose Precise for an exact start.",
                Format.Clock(_keyframeStart!.Value), early.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture));
            KeyframeNote.Foreground = (Brush)FindResource(early.TotalSeconds > 0.5 ? "Warning" : "Text2");
            KeyframeMarker.Visibility = Visibility.Visible;
            Canvas.SetLeft(KeyframeMarker, ToX(_keyframeStart.Value) - 1);
        }
    }

    void UpdatePlayhead()
    {
        if (_video is null) return;
        double x = ToX(Player.Position);
        Playhead.Visibility = x >= -1 && x <= TimelineWidth + 1 ? Visibility.Visible : Visibility.Hidden;
        Canvas.SetLeft(Playhead, x - Playhead.ActualWidth / 2);
    }

    void Player_PositionChanged(object? sender, EventArgs e)
    {
        // A zoomed timeline pages along with playback and keyboard seeking (not while dragging, which scrolls on its own).
        if (IsZoomed && !_scrubbing && !_draggingHandle && !_navDragging)
        {
            double s = Player.Position.TotalSeconds;
            if (s > _viewStart + ViewLength) SetView(s - ViewLength * 0.1, ViewLength);
            else if (s < _viewStart) SetView(s - ViewLength * 0.9, ViewLength);
        }
        // Playback jumps over the parts that were cut out, like the exported video.
        if (Player.IsPlaying && RemovedRangeAt(Player.Position) is { } gap)
        {
            if (gap.End >= _end) Player.Pause();
            else Player.Position = gap.End;
        }
        UpdatePlayhead();
    }

    // =====================================================================
    // Selection
    // =====================================================================

    void SetStart(TimeSpan t, bool seek)
    {
        if (_video is null || IsBusy) return;
        _start = t < TimeSpan.Zero ? TimeSpan.Zero : t > _end - MinLength ? _end - MinLength : t;
        if (_start < TimeSpan.Zero) _start = TimeSpan.Zero;
        if (seek) Player.Position = _start;
        SelectionChanged();
    }

    void SetEnd(TimeSpan t, bool seek)
    {
        if (_video is null || IsBusy) return;
        _end = t > _video.Duration ? _video.Duration : t < _start + MinLength ? _start + MinLength : t;
        if (seek) Player.Position = _end;
        SelectionChanged();
    }

    bool IsFullLength => _video is null || (_start <= TimeSpan.Zero && _end >= _video.Duration && _splits.Count == 0);

    void SelectionChanged()
    {
        if (_video is null) return;
        StartBox.Text = Format.Clock(_start);
        EndBox.Text = Format.Clock(_end);
        var length = KeptLength;
        LengthText.Text = $"{length.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture)} s";
        SummaryLength.Text = Format.Clock(length);
        ResetButton.Visibility = IsFullLength ? Visibility.Collapsed : Visibility.Visible;
        UpdatePartsUi();
        Player.SetRange(_start, _end >= _video.Duration ? null : _end, highlight: !IsFullLength);
        UpdateTimelineVisuals();
        ShowKeyframeNote();
        _keyframeDebounce.Stop();
        _keyframeDebounce.Start();
        UpdateEstimate();
    }

    void SetStart_Click(object sender, RoutedEventArgs e) => Edit(() => SetStart(Player.Position, seek: false));

    void SetEnd_Click(object sender, RoutedEventArgs e) => Edit(() => SetEnd(Player.Position, seek: false));

    /// <summary>Runs a change of the selection as one undo step (nothing is recorded when it changed nothing).</summary>
    void Edit(Action change)
    {
        var before = Snapshot();
        change();
        PushUndo(before);
    }

    void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (_video is null) return;
        Checkpoint();
        _start = TimeSpan.Zero;
        _end = _video.Duration;
        _splits.Clear();
        _partRemoved.Clear();
        _partRemoved.Add(false);
        _selectedPart = null;
        SelectionChanged();
    }

    void PlaySelection_Click(object sender, RoutedEventArgs e)
    {
        Player.Position = _start;
        Player.Play();
    }

    void Nudge_Click(object sender, RoutedEventArgs e)
    {
        if (_video is null) return;
        var parts = ((string)((Button)sender).Tag).Split(':');
        var frame = TimeSpan.FromSeconds(int.Parse(parts[1], CultureInfo.InvariantCulture) / (_video.Fps > 0 ? _video.Fps : 30));
        if (parts[0] == "start") Edit(() => SetStart(_start + frame, seek: true));
        else Edit(() => SetEnd(_end + frame, seek: true));
    }

    void TimeBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        CommitTimeBox((TextBox)sender);
        Keyboard.ClearFocus();
        e.Handled = true;
    }

    void TimeBox_LostFocus(object sender, RoutedEventArgs e) => CommitTimeBox((TextBox)sender);

    void CommitTimeBox(TextBox box)
    {
        if (_video is null) return;
        if (!Format.TryParseTime(box.Text, out var t))
        {
            SelectionChanged(); // restore the previous value
            return;
        }
        if (box == StartBox) Edit(() => SetStart(t, seek: true));
        else Edit(() => SetEnd(t, seek: true));
    }

    // ---------------------------------------------------------------- timeline mouse

    /// <summary>A split line can be grabbed within this many pixels.</summary>
    const double SplitGrabPixels = 6;

    /// <summary>Index of the split line near <paramref name="x"/>, or -1.</summary>
    int SplitNear(double x)
    {
        int best = -1;
        double bestDistance = SplitGrabPixels;
        for (int i = 0; i < _splits.Count; i++)
        {
            double d = Math.Abs(ToX(_splits[i]) - x);
            if (d <= bestDistance)
            {
                bestDistance = d;
                best = i;
            }
        }
        return best;
    }

    void Timeline_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_video is null || IsBusy) return;
        double x = e.GetPosition(FilmHost).X;
        int split = SplitNear(x);
        if (split >= 0 && e.ClickCount == 2)
        {
            RemoveSplit(split); // double-click a split line: join the two parts again
            return;
        }
        if (split >= 0)
        {
            // Grab the split line and move it.
            _draggingSplit = split;
            _dragBefore = Snapshot();
            Timeline.CaptureMouse();
            Player.Pause();
            return;
        }

        _scrubbing = true;
        Timeline.CaptureMouse();
        Player.Pause();
        var t = ToTime(x);
        Player.Position = t;
        // With split points, a click also selects the part under the mouse (Del removes or restores it).
        SelectPart(_splits.Count > 0 ? PartIndexAt(t) : null);
    }

    void Timeline_MouseMove(object sender, MouseEventArgs e)
    {
        if (_video is null) return;
        double x = e.GetPosition(FilmHost).X;
        if (_draggingSplit >= 0)
        {
            MoveSplit(_draggingSplit, x);
            return;
        }
        if (!_scrubbing)
        {
            Timeline.Cursor = SplitNear(x) >= 0 ? Cursors.SizeWE : Cursors.Hand;
            return;
        }
        var t = ToTime(x);
        Player.Position = t;
        ScrollIntoView(t);
    }

    void Timeline_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_draggingSplit >= 0)
        {
            _draggingSplit = -1;
            PushUndo(_dragBefore);
        }
        _scrubbing = false;
        Timeline.ReleaseMouseCapture();
    }

    void Handle_DragStarted(object sender, DragStartedEventArgs e)
    {
        _draggingHandle = true;
        _dragBefore = Snapshot();
        Player.Pause();
    }

    void Handle_DragDelta(object sender, DragDeltaEventArgs e)
    {
        // The playhead stays where it is, so a handle can be dragged onto a moment found before; it snaps there.
        double x = Mouse.GetPosition(FilmHost).X;
        var t = ToTime(x);
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) t = Snap(t, x);
        if (sender == StartHandle) SetStart(t, seek: false);
        else SetEnd(t, seek: false);
        ScrollIntoView(sender == StartHandle ? _start : _end);
    }

    /// <summary>The playhead or a split point when one is within <see cref="SnapPixels"/> of <paramref name="x"/>, else <paramref name="t"/>.</summary>
    TimeSpan Snap(TimeSpan t, double x, int ignoreSplit = -1)
    {
        TimeSpan? best = null;
        double bestDistance = SnapPixels;
        var targets = _splits.Where((_, i) => i != ignoreSplit).Append(Player.Position);
        if (ignoreSplit >= 0) targets = targets.Append(_start).Append(_end);
        foreach (var target in targets)
        {
            double d = Math.Abs(ToX(target) - x);
            if (d <= bestDistance)
            {
                bestDistance = d;
                best = target;
            }
        }
        return best ?? t;
    }

    void Handle_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _draggingHandle = false;
        PushUndo(_dragBefore);
        UpdateEstimate();
    }

    // =====================================================================
    // Parts: split the clip and cut moments out of it
    // =====================================================================

    /// <summary>The parts between split points, over the whole video (one entry in <see cref="_partRemoved"/> each).</summary>
    List<(TimeSpan Start, TimeSpan End)> Parts()
    {
        var parts = new List<(TimeSpan, TimeSpan)>();
        if (_video is null) return parts;
        var from = TimeSpan.Zero;
        foreach (var split in _splits)
        {
            parts.Add((from, split));
            from = split;
        }
        parts.Add((from, _video.Duration));
        return parts;
    }

    int PartIndexAt(TimeSpan t)
    {
        int i = 0;
        while (i < _splits.Count && t >= _splits[i]) i++;
        return i;
    }

    bool IsRemoved(int part) => part >= 0 && part < _partRemoved.Count && _partRemoved[part];

    /// <summary>The cut-out stretch (neighbouring removed parts joined) that contains <paramref name="t"/>.</summary>
    (TimeSpan Start, TimeSpan End)? RemovedRangeAt(TimeSpan t)
    {
        var parts = Parts();
        int i = PartIndexAt(t);
        if (!IsRemoved(i)) return null;
        int first = i, last = i;
        while (first > 0 && IsRemoved(first - 1)) first--;
        while (last < parts.Count - 1 && IsRemoved(last + 1)) last++;
        return (parts[first].Start, parts[last].End);
    }

    /// <summary>What gets exported: the selection between the handles without the removed parts.</summary>
    List<(TimeSpan Start, TimeSpan End)> KeptParts()
    {
        var kept = new List<(TimeSpan Start, TimeSpan End)>();
        var parts = Parts();
        for (int i = 0; i < parts.Count; i++)
        {
            if (IsRemoved(i)) continue;
            var a = parts[i].Start < _start ? _start : parts[i].Start;
            var b = parts[i].End > _end ? _end : parts[i].End;
            if (b - a < MinPart) continue;
            // Neighbouring kept parts are one piece.
            if (kept.Count > 0 && kept[^1].End == a) kept[^1] = (kept[^1].Start, b);
            else kept.Add((a, b));
        }
        return kept;
    }

    TimeSpan KeptLength => KeptParts().Aggregate(TimeSpan.Zero, (sum, p) => sum + (p.End - p.Start));

    void Split_Click(object sender, RoutedEventArgs e) => SplitAtPlayhead();

    void DeletePart_Click(object sender, RoutedEventArgs e) => ToggleSelectedPart();

    void SplitAtPlayhead()
    {
        if (_video is null || IsBusy) return;
        var t = Player.Position;
        // No splits at the very ends or right next to an existing one.
        if (t < MinPart || t > _video.Duration - MinPart || _splits.Any(s => (s - t).Duration() < MinPart)) return;
        Checkpoint();
        int part = PartIndexAt(t);
        _splits.Insert(part, t);
        _partRemoved.Insert(part + 1, _partRemoved[part]); // both halves keep the state of the part
        SelectPart(null);
        SelectionChanged();
    }

    /// <summary>Moves split line <paramref name="index"/> to the mouse, between its neighbours.</summary>
    void MoveSplit(int index, double x)
    {
        var t = ToTime(x);
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) t = Snap(t, x, ignoreSplit: index);
        var min = (index > 0 ? _splits[index - 1] : TimeSpan.Zero) + MinPart;
        var max = (index < _splits.Count - 1 ? _splits[index + 1] : _video!.Duration) - MinPart;
        _splits[index] = t < min ? min : t > max ? max : t;
        ScrollIntoView(_splits[index]);
        SelectionChanged();
    }

    /// <summary>Joins the two parts at split <paramref name="index"/>; the joined part stays only cut out when both were.</summary>
    void RemoveSplit(int index)
    {
        Checkpoint();
        _partRemoved[index] = _partRemoved[index] && _partRemoved[index + 1];
        _partRemoved.RemoveAt(index + 1);
        _splits.RemoveAt(index);
        SelectPart(null);
        SelectionChanged();
    }

    void SelectPart(int? part)
    {
        _selectedPart = part;
        UpdatePartsUi();
        DrawParts();
    }

    /// <summary>Cuts the selected part out, or brings it back when it already is.</summary>
    void ToggleSelectedPart()
    {
        if (_video is null || IsBusy || _selectedPart is not { } part || part >= _partRemoved.Count) return;
        bool remove = !_partRemoved[part];
        if (remove)
        {
            _partRemoved[part] = true;
            bool nothingLeft = KeptParts().Count == 0;
            _partRemoved[part] = false;
            if (nothingLeft)
            {
                PartsHint.Text = L.T("At least one part has to stay.");
                PartsHint.Visibility = Visibility.Visible;
                return;
            }
        }
        Checkpoint();
        _partRemoved[part] = remove;
        // Playing on from a removed spot is pointless; move to the next kept moment.
        if (RemovedRangeAt(Player.Position) is { } gap && gap.End < _video.Duration) Player.Position = gap.End;
        SelectionChanged();
    }

    // ---------------------------------------------------------------- undo / redo

    /// <summary>Everything the user edits on the timeline.</summary>
    sealed record TimelineState(TimeSpan Start, TimeSpan End, TimeSpan[] Splits, bool[] Removed);

    readonly Stack<TimelineState> _undo = new(), _redo = new();
    TimelineState? _dragBefore;
    int _draggingSplit = -1;

    TimelineState Snapshot() => new(_start, _end, [.. _splits], [.. _partRemoved]);

    /// <summary>Records the timeline before a change, so Ctrl+Z can bring it back.</summary>
    void Checkpoint()
    {
        if (_video is null) return;
        _undo.Push(Snapshot());
        _redo.Clear();
        UpdateUndoButtons();
    }

    /// <summary>After a drag: records the state from before it, if the drag changed anything.</summary>
    void PushUndo(TimelineState? before)
    {
        if (before is null || _video is null) return;
        var now = Snapshot();
        bool changed = before.Start != now.Start || before.End != now.End
            || !before.Splits.SequenceEqual(now.Splits) || !before.Removed.SequenceEqual(now.Removed);
        if (!changed) return;
        _undo.Push(before);
        _redo.Clear();
        UpdateUndoButtons();
    }

    void Restore(TimelineState state)
    {
        _start = state.Start;
        _end = state.End;
        _splits.Clear();
        _splits.AddRange(state.Splits);
        _partRemoved.Clear();
        _partRemoved.AddRange(state.Removed);
        if (_selectedPart >= _partRemoved.Count) _selectedPart = null;
        SelectionChanged();
    }

    void Undo()
    {
        if (_undo.Count == 0 || _video is null || IsBusy) return;
        _redo.Push(Snapshot());
        Restore(_undo.Pop());
        UpdateUndoButtons();
    }

    void Redo()
    {
        if (_redo.Count == 0 || _video is null || IsBusy) return;
        _undo.Push(Snapshot());
        Restore(_redo.Pop());
        UpdateUndoButtons();
    }

    void ClearHistory()
    {
        _undo.Clear();
        _redo.Clear();
        UpdateUndoButtons();
    }

    void UpdateUndoButtons()
    {
        UndoButton.IsEnabled = _undo.Count > 0;
        RedoButton.IsEnabled = _redo.Count > 0;
        UndoButton.Opacity = UndoButton.IsEnabled ? 1 : 0.4;
        RedoButton.Opacity = RedoButton.IsEnabled ? 1 : 0.4;
    }

    void Undo_Click(object sender, RoutedEventArgs e) => Undo();

    void Redo_Click(object sender, RoutedEventArgs e) => Redo();

    void UpdatePartsUi()
    {
        bool selected = _selectedPart is { } part && part < _partRemoved.Count;
        bool removed = selected && IsRemoved(_selectedPart!.Value);
        DeletePartButton.IsEnabled = selected;
        DeletePartButton.Opacity = selected ? 1 : 0.4;
        DeletePartIcon.Text = removed ? "\uE7A7" : "\uE74D";
        DeletePartText.Text = removed ? L.T("Restore part") : L.T("Delete part");
        DeletePartButton.ToolTip = removed ? L.T("Bring the selected part back (Del)") : L.T("Cut the selected part out of the video (Del)");

        int cutOut = _partRemoved.Count(r => r);
        PartsHint.Text = _splits.Count == 0 ? ""
            : cutOut == 0 ? L.T("Click a part and press Del to cut it out. Drag a line to move it.")
            : L.Plural(cutOut, "{0} part cut out. Playback skips it.", "{0} parts cut out. Playback skips them.");
        // Hidden, not collapsed: the timeline should not jump when the hint appears.
        PartsHint.Visibility = PartsHint.Text.Length > 0 ? Visibility.Visible : Visibility.Hidden;
    }

    static readonly Brush RemovedFill = CreateRemovedFill();

    /// <summary>Dark red with diagonal stripes, for parts that are cut out.</summary>
    static Brush CreateRemovedFill()
    {
        var stripes = new DrawingBrush
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 10, 10),
            ViewportUnits = BrushMappingMode.Absolute,
            Drawing = new DrawingGroup
            {
                Children =
                {
                    new GeometryDrawing(new SolidColorBrush(Color.FromArgb(0xD8, 0x2A, 0x08, 0x08)), null, new RectangleGeometry(new Rect(0, 0, 10, 10))),
                    new GeometryDrawing(null, new Pen(new SolidColorBrush(Color.FromArgb(0x90, 0xEF, 0x44, 0x44)), 1.5), new LineGeometry(new Point(0, 10), new Point(10, 0))),
                },
            },
        };
        stripes.Freeze();
        return stripes;
    }

    /// <summary>Draws removed parts, split lines and the selected part over the filmstrip.</summary>
    void DrawParts()
    {
        PartsLayer.Children.Clear();
        if (_video is null || _splits.Count == 0) return;
        double w = TimelineWidth;
        var parts = Parts();
        for (int index = 0; index < parts.Count; index++)
        {
            var part = parts[index];
            double x1 = Math.Clamp(ToX(part.Start), -2, w + 2), x2 = Math.Clamp(ToX(part.End), -2, w + 2);
            if (x2 - x1 < 0.5) continue;
            bool removed = IsRemoved(index);
            bool selected = _selectedPart == index;
            if (removed)
            {
                var rect = new Rectangle { Width = x2 - x1, Height = 64, Fill = RemovedFill };
                Canvas.SetLeft(rect, x1);
                Canvas.SetTop(rect, 6);
                PartsLayer.Children.Add(rect);
                if (x2 - x1 > 22)
                {
                    var icon = new TextBlock
                    {
                        Text = "\uE74D", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 14,
                        Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71)), Width = x2 - x1, TextAlignment = TextAlignment.Center,
                    };
                    Canvas.SetLeft(icon, x1);
                    Canvas.SetTop(icon, 30);
                    PartsLayer.Children.Add(icon);
                }
            }
            if (selected)
            {
                var frame = new Border
                {
                    Width = Math.Max(4, x2 - x1), Height = 68, BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(4),
                    BorderBrush = removed ? new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71)) : Brushes.White,
                    Background = removed ? null : new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)),
                };
                Canvas.SetLeft(frame, x1);
                Canvas.SetTop(frame, 4);
                PartsLayer.Children.Add(frame);
            }
        }
        foreach (var split in _splits)
        {
            double x = ToX(split);
            if (x < -1 || x > w + 1) continue;
            var line = new Rectangle { Width = 2, Height = 70, Fill = new SolidColorBrush(Color.FromArgb(0xE6, 0xE5, 0xE5, 0xE5)) };
            Canvas.SetLeft(line, x - 1);
            Canvas.SetTop(line, 3);
            PartsLayer.Children.Add(line);
        }
    }

    // =====================================================================
    // Audio tracks
    // =====================================================================

    readonly List<double> _trackVolumes = [];
    readonly List<bool> _trackMuted = [];
    readonly List<(Button Mute, Slider Volume, TextBlock Percent)> _trackControls = [];

    /// <summary>Volume per track for the export, or null when the video has fewer than two tracks.</summary>
    IReadOnlyList<double>? TrackVolumes => _video is { AudioTracks: >= 2 } && _trackVolumes.Count >= 2
        ? _trackVolumes.Select((v, i) => _trackMuted[i] ? 0 : v).ToList()
        : null;

    /// <summary>A readable name per track: the title stored in the file, NVIDIA's fixed order, or just a number.</summary>
    static string TrackName(VideoInfo info, int index)
    {
        var title = index < info.AudioTrackTitles.Count ? info.AudioTrackTitles[index].Trim() : "";
        if (title.Length > 0 && !title.Equals("SoundHandle", StringComparison.OrdinalIgnoreCase)) return title;
        // The NVIDIA app's "separate tracks" option writes game/PC sound first, then the microphone.
        if (info.AudioTracks == 2 && Path.GetFileName(info.Path).Contains(".DVR", StringComparison.OrdinalIgnoreCase))
            return index == 0 ? L.T("Game & PC") : L.T("Microphone");
        return L.F("Track {0}", index + 1);
    }

    void BuildTrackRows(VideoInfo info)
    {
        TrackRows.Children.Clear();
        _trackControls.Clear();
        _trackVolumes.Clear();
        _trackMuted.Clear();
        if (info.AudioTracks < 2)
        {
            UpdateTracksUi();
            return;
        }

        // Volumes are remembered for the next clip (same recording setup); mute is per clip.
        var saved = _state.Settings.TrackVolumes;
        for (int i = 0; i < info.AudioTracks; i++)
        {
            int track = i;
            _trackVolumes.Add(i < saved.Count ? Math.Clamp(saved[i], 0, 2) : 1);
            _trackMuted.Add(false);

            var mute = new Button { Style = (Style)FindResource("RowIconButton"), Width = 32, Height = 32, VerticalAlignment = VerticalAlignment.Center };
            var name = new TextBlock { Text = TrackName(info, i), FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
            var volume = new Slider
            {
                Style = (Style)FindResource("MediaSlider"), Minimum = 0, Maximum = 2, Value = _trackVolumes[i],
                SmallChange = 0.05, LargeChange = 0.1, Margin = new Thickness(0, 4, 0, 0),
                ToolTip = L.T("Volume of this track (double-click: 100%)"),
            };
            var percent = new TextBlock
            {
                FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("Text2"),
                MinWidth = 42, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            };

            mute.Click += (_, _) =>
            {
                _trackMuted[track] = !_trackMuted[track];
                TrackChanged(track);
            };
            volume.ValueChanged += (_, e) =>
            {
                // Snap to 100% near the middle so "unchanged" is easy to hit.
                double v = Math.Abs(e.NewValue - 1) < 0.04 ? 1 : Math.Round(e.NewValue, 2);
                _trackVolumes[track] = v;
                if (v > 0) _trackMuted[track] = false;
                TrackChanged(track);
            };
            volume.MouseDoubleClick += (_, _) => volume.Value = 1;

            var text = new StackPanel { Margin = new Thickness(8, 0, 10, 0) };
            text.Children.Add(name);
            text.Children.Add(volume);
            var row = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(text, 1);
            Grid.SetColumn(percent, 2);
            row.Children.Add(mute);
            row.Children.Add(text);
            row.Children.Add(percent);
            TrackRows.Children.Add(row);
            _trackControls.Add((mute, volume, percent));
            UpdateTrackRow(i);
        }
        UpdateTracksUi();
    }

    void TrackChanged(int track)
    {
        UpdateTrackRow(track);
        UpdateTracksUi();
        _state.Settings.TrackVolumes = [.. _trackVolumes];
        _state.Settings.Save();
        UpdateEstimate();
    }

    void UpdateTrackRow(int track)
    {
        var (mute, _, percent) = _trackControls[track];
        bool muted = _trackMuted[track] || _trackVolumes[track] <= 0;
        mute.Content = muted ? "\uE74F" : "\uE767";
        mute.Foreground = (Brush)FindResource(muted ? "Danger" : "Text2");
        mute.ToolTip = muted ? L.T("Unmute") : L.T("Mute");
        percent.Text = muted ? L.T("Off") : $"{_trackVolumes[track] * 100:0}%";
        percent.Opacity = muted ? 0.6 : 1;
        Player.SetTrackVolume(track, muted ? 0 : _trackVolumes[track]);
    }

    void UpdateTracksUi()
    {
        bool removeAudio = RemoveAudioSwitch.IsChecked == true;
        TracksPanel.Visibility = _trackControls.Count >= 2 && !removeAudio ? Visibility.Visible : Visibility.Collapsed;
        TracksNote.Visibility = TrackVolumes is { } v && v.All(x => x <= 0) ? Visibility.Visible : Visibility.Collapsed;
    }

    // =====================================================================
    // Export
    // =====================================================================

    void Options_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateTracksUi();
        ShowKeyframeNote();
        _keyframeDebounce.Stop();
        _keyframeDebounce.Start();
        UpdateEstimate();
    }

    /// <param name="keyframeParts">Fast mode with several parts: the kept parts with each start moved to its keyframe.</param>
    EncodePlan CreatePlan(VideoInfo video, string workDir, IReadOnlyList<(TimeSpan Start, TimeSpan End)>? keyframeParts = null)
    {
        var parts = KeptParts();
        if (parts.Count == 0) throw new InvalidOperationException(L.T("Every part of the clip is cut out. Restore a part to export something."));
        var output = FastRadio.IsChecked == true
            ? _state.Settings.BuildOutputPath(video.Path, "_cut", VideoEngine.CopyCutExtension(video.Path))
            : _state.Settings.BuildOutputPath(video.Path, "_cut", ".mp4");
        if (parts.Count == 1) return PlanRange(video, parts[0].Start, parts[0].End, output, workDir);
        if (FastRadio.IsChecked == true)
            return VideoEngine.CreateCopyJoinPlan(video, keyframeParts ?? parts, RemoveAudioSwitch.IsChecked == true && RemoveAudioSwitch.IsEnabled,
                output, workDir, TrackVolumes);
        // Precise: encode each part, then join them losslessly.
        return VideoEngine.CreateJoinPlan(parts, (a, b, file) => PlanRange(video, a, b, file, workDir), Path.GetExtension(output), output, workDir);
    }

    EncodePlan PlanRange(VideoInfo video, TimeSpan start, TimeSpan end, string output, string workDir)
    {
        bool removeAudio = RemoveAudioSwitch.IsChecked == true && RemoveAudioSwitch.IsEnabled;
        TimeSpan? endOrNull = end >= video.Duration ? null : end;
        if (FastRadio.IsChecked == true)
            return VideoEngine.CreateCopyCutPlan(video, start, endOrNull, removeAudio, output, workDir, TrackVolumes);

        var codec = video.VideoCodec == "hevc" ? CodecChoice.H265 : CodecChoice.H264;
        var options = new CompressOptions
        {
            Mode = QualityMode.Source,
            Codec = codec,
            RemoveAudio = removeAudio,
            UseHardware = _state.Settings.UseHardware && _state.Encoders.VendorFor(codec) != HwVendor.None,
            TrimStart = start,
            TrimEnd = endOrNull,
            TrackVolumes = TrackVolumes,
        };
        return VideoEngine.CreatePlan(video, options, _state.Encoders, output, workDir);
    }

    void UpdateEstimate()
    {
        if (_video is null) return;
        try
        {
            var plan = CreatePlan(_video, Path.GetTempPath());
            long estimate = plan.EstimatedBytes;
            if (FastRadio.IsChecked == true && _video.Duration > TimeSpan.Zero)
                estimate = (long)(_video.SizeBytes * ((KeptLength + (_start - EffectiveStart)).TotalSeconds / _video.Duration.TotalSeconds));
            SummarySize.Text = "≈ " + Format.Size(estimate);
            CutButton.IsEnabled = true;
        }
        catch (InvalidOperationException)
        {
            SummarySize.Text = "—";
            CutButton.IsEnabled = false;
        }
    }

    async void CutButton_Click(object sender, RoutedEventArgs e)
    {
        if (_video is null || _state.Tools is null || IsBusy) return;

        var video = _video;
        EncodePlan plan;
        try
        {
            // A lossless join must start every part on a keyframe, or picture and sound drift apart at the joins.
            List<(TimeSpan Start, TimeSpan End)>? keyframeParts = null;
            if (FastRadio.IsChecked == true && KeptParts() is { Count: > 1 } kept)
            {
                keyframeParts = [];
                foreach (var (start, end) in kept)
                {
                    var keyframe = await VideoEngine.FindKeyframeAtOrBeforeAsync(_state.Tools, video.Path, start) ?? start;
                    keyframeParts.Add((keyframe, end));
                }
            }
            plan = CreatePlan(video, Path.Combine(Path.GetTempPath(), "compress-" + Guid.NewGuid().ToString("N")), keyframeParts);
        }
        catch (InvalidOperationException ex)
        {
            ShowError(L.T("Can't cut with these settings"), ex.Message);
            return;
        }

        Player.Pause();
        Timeline.IsEnabled = false;
        bool replace = _state.Settings.ReplaceOriginal;
        string? reopen = null;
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
            Usage.Export("cutter");

            string resultPath = plan.OutputPath;
            string? note = null;
            if (replace)
            {
                // The player holds the original open; release it, swap the files, then edit the new clip.
                Player.Close();
                (resultPath, note) = await OutputFiles.ReplaceOriginalAsync(video.Path, plan.OutputPath);
                PreviewAudio.Forget(video.Path);
                PreviewProxy.Forget(video.Path);
                reopen = note is null ? resultPath : video.Path;
            }
            await ShowResultAsync(plan, resultPath, note, ProgressPanel.Elapsed);
        }
        catch (OperationCanceledException)
        {
            ShowPanel(SettingsPanel);
        }
        catch (Exception ex)
        {
            string message = ex.Message;
            if (plan.IsHardware) message += "\n\n" + L.T("Tip: turn off GPU acceleration on the Compress page and try again.");
            else if (FastRadio.IsChecked == true) message += "\n\n" + L.T("Tip: try Precise mode, which works with every format.");
            ShowError(L.T("Cut failed"), message);
        }
        finally
        {
            ProgressPanel.Stop();
            _jobCts.Dispose();
            _jobCts = null;
            _jobOutputPath = null;
            Timeline.IsEnabled = true;
        }

        if (reopen is not null)
        {
            var result = _resultPath;
            await LoadVideoAsync(reopen);
            _resultPath = result;
            ShowPanel(DonePanel);
        }
    }

    async Task ShowResultAsync(EncodePlan plan, string resultPath, string? note, TimeSpan elapsed)
    {
        _resultPath = resultPath;
        var size = new FileInfo(resultPath).Length;
        var length = plan.Duration;
        try
        {
            length = (await VideoEngine.ProbeAsync(_state.Tools!, resultPath)).Duration;
        }
        catch { /* fall back to the planned length */ }

        DoneFileText.Text = note is not null ? L.F("Saved as {0}. {1}", Path.GetFileName(resultPath), note)
            : resultPath != plan.OutputPath ? L.F("Replaced {0}. The original is in the Recycle Bin.", Path.GetFileName(resultPath))
            : L.F("Saved as {0}", Path.GetFileName(resultPath));
        DoneLength.Text = $"{length.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture)} s";
        DoneSize.Text = Format.Size(size);
        DoneDetails.Text = L.F("{0} · {1}×{2} · took {3}", plan.EncoderLabel, plan.Width, plan.Height, Format.Time(elapsed));
        CopyFileIcon.Text = "\uE8C8";
        CopyFileText.Text = L.T("Copy file (paste into Discord)");
        ShowPanel(DonePanel);
        Ui.NotifyFinished(this);
    }

    void ShowInFolder_Click(object sender, RoutedEventArgs e) => Ui.ShowInExplorer(_resultPath);

    void CopyFile_Click(object sender, RoutedEventArgs e)
    {
        bool ok = Ui.CopyFileToClipboard(_resultPath);
        CopyFileIcon.Text = ok ? "\uE73E" : "\uE783";
        CopyFileText.Text = ok ? L.T("Copied. Paste it with Ctrl+V") : L.T("Could not copy the file");
    }

    void SendToCompress_Click(object sender, RoutedEventArgs e)
    {
        if (_resultPath is not null && File.Exists(_resultPath)) SendToCompressRequested?.Invoke(_resultPath);
    }

    void Progress_CancelRequested(object? sender, EventArgs e) => _jobCts?.Cancel();

    void BackToSettings_Click(object sender, RoutedEventArgs e)
    {
        ShowPanel(SettingsPanel);
        UpdateEstimate();
    }

    void ShowPanel(FrameworkElement panel) => Ui.ShowOnly(panel, SettingsPanel, ProgressPanel, DonePanel, ErrorPanel);

    void ShowError(string title, string message)
    {
        ErrorTitle.Text = title;
        ErrorText.Text = message;
        ShowPanel(ErrorPanel);
    }
}
