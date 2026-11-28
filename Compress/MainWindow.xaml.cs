using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Compress.Controls;
using Compress.Core;
using Microsoft.Win32;

namespace Compress;

/// <summary>App shell: sidebar navigation, header, settings, engine setup and drag &amp; drop routing.</summary>
public partial class MainWindow : Window
{
    readonly AppState _state = new();
    string? _ffmpegVersion;

    public MainWindow()
    {
        // The language has to be known before the pages build their texts.
        L.Load(_state.Settings.Language);
        InitializeComponent();
        L.Apply(this);
        BuildLanguagePicker();

        CompressView.Initialize(_state);
        CutterView.Initialize(_state);
        ResizeView.Initialize(_state);
        ShortsView.Initialize(_state);
        ConverterView.Initialize(_state);
        MergeView.Initialize(_state);
        MergeView.SendToCompressRequested += OpenInCompress;
        CutterView.SendToCompressRequested += OpenInCompress;
        ShortsView.SendToCompressRequested += OpenInCompress;

        SuffixBox.Text = _state.Settings.Suffix;
        MixAudioSwitch.IsChecked = VideoEngine.MixAudioTracks = _state.Settings.MixAudioTracks;
        CleanMicSwitch.IsChecked = VideoEngine.CleanMic = _state.Settings.CleanMic;
        DuckGameSwitch.IsChecked = VideoEngine.DuckGame = _state.Settings.DuckGame;
        EvenLoudnessSwitch.IsChecked = VideoEngine.EvenLoudness = _state.Settings.EvenLoudness;
        UsageSwitch.IsChecked = _state.Settings.UsageStats;
        Usage.Start(_state.Settings);
        AutoUpdateSwitch.IsChecked = _state.Settings.AutoUpdate;
        ContentRendered += async (_, _) =>
        {
            await Task.Delay(2000);
            Updater.MarkHealthy();
        };
        UpdateStatusText.Text = L.F("Version {0}", Feedback.AppVersion);
        PreviewAudio.Cleanup(); // leftovers from a session that did not close normally
        PreviewProxy.Cleanup();
        UpdateOutputUi();
        (_state.Settings.LastPage switch { "Cutter" => NavCutter, "Resize" => NavResize, "Shorts" => NavShorts, "Converter" => NavConverter, "Merge" => NavMerge, _ => NavCompress }).IsChecked = true;

        Loaded += async (_, _) => await InitializeEngineAsync();
        Loaded += (_, _) => StartUpdateChecks();
        Closing += Window_Closing;
        Ui.MakeDropdown(SettingsPopup, SettingsButton, () =>
        {
            SettingsScroll.MaxHeight = Math.Max(240, ActualHeight - 150);
            return true;
        });
        FeedbackOverlay.SystemInfoProvider = () => Feedback.SystemInfo(_state, _ffmpegVersion, PageTitle.Text);
    }

    // =====================================================================
    // Language
    // =====================================================================

    void BuildLanguagePicker()
    {
        foreach (var language in L.Languages)
        {
            var chip = new RadioButton
            {
                Style = (Style)FindResource("OptionTile"),
                GroupName = "AppLanguage",
                Content = new TextBlock { Text = language.Name, Style = (Style)FindResource("TileMain"), FontSize = 12.5 },
                IsChecked = language.Code == L.Code,
                Margin = new Thickness(0, 0, 8, 8),
            };
            chip.Checked += (_, _) =>
            {
                _state.Settings.Language = language.Code;
                _state.Settings.Save();
                bool changed = language.Code != L.Code;
                LanguageRestartButton.Visibility = changed ? Visibility.Visible : Visibility.Collapsed;
                LanguageSpacer.Visibility = changed ? Visibility.Collapsed : Visibility.Visible;
                // Shown in the language that was picked, since that is what the user reads next.
                LanguageRestartButton.Content = L.TranslateTo(language.Code, "Restart to change the language");
            };
            LanguagePanel.Children.Add(chip);
        }
    }

    void LanguageRestart_Click(object sender, RoutedEventArgs e)
    {
        if (Pages.Any(p => p.IsBusy)) return; // Closing asks first; never restart in the middle of a job
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true });
            Close();
        }
        catch { /* the new language applies on the next start anyway */ }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        NativeMethods.ApplyDarkChrome(this);
    }

    IToolPage[] Pages => [CompressView, CutterView, ResizeView, ShortsView, ConverterView, MergeView];

    UserControl ActiveView =>
        NavCutter.IsChecked == true ? CutterView
        : NavResize.IsChecked == true ? ResizeView
        : NavShorts.IsChecked == true ? ShortsView
        : NavConverter.IsChecked == true ? ConverterView
        : NavMerge.IsChecked == true ? MergeView
        : CompressView;

    void OpenInCompress(string path)
    {
        NavCompress.IsChecked = true;
        _ = CompressView.LoadVideoAsync(path);
    }

    IToolPage ActivePage => (IToolPage)ActiveView;

    // =====================================================================
    // Navigation
    // =====================================================================

    void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || CompressView is null || CutterView is null || ResizeView is null || ShortsView is null || ConverterView is null || MergeView is null) return;
        var show = ActiveView;
        UserControl[] all = [CompressView, CutterView, ResizeView, ShortsView, ConverterView, MergeView];
        foreach (var page in all)
            if (page != show && page.Visibility == Visibility.Visible) ((IToolPage)page).OnHidden();
        Ui.ShowOnly(show, all);
        // The video picked on one page follows to the next one.
        if (_state.CurrentVideo is { } current && File.Exists(current)) ((IToolPage)show).OfferVideo(current);

        string name = show == CutterView ? "Cutter" : show == ResizeView ? "Resize" : show == ShortsView ? "Shorts" : show == ConverterView ? "Converter" : show == MergeView ? "Merge" : "Compress"; // noloc: stored in the settings
        PageTitle.Text = L.T(name);
        Title = name == "Compress" ? "Compress" : $"Compress · {L.T(name)}";
        _state.Settings.LastPage = name;
        _state.Settings.Save();
    }

    // =====================================================================
    // Engine
    // =====================================================================

    async Task InitializeEngineAsync()
    {
        _state.Tools = FfmpegTools.Locate(_state.Settings.FfmpegDir);
        UpdateEngineUi();
        if (_state.Tools is null) return;
        var tools = _state.Tools;
        VideoPlayer.TrackAudioProvider = path => PreviewAudio.GetAsync(tools, path);
        VideoPlayer.PreviewSourceProvider = path => PreviewProxy.GetAsync(tools, path);

        // "Open with" / files passed on the command line.
        var args = Environment.GetCommandLineArgs().Skip(1).ToList();
        if (args.FirstOrDefault(Directory.Exists) is { } folder)
        {
            NavCompress.IsChecked = true; // folders are compressed as a whole
            _ = CompressView.LoadFolderAsync(folder);
        }
        else if (args.Where(File.Exists).ToList() is { Count: > 0 } files) _ = ActivePage.LoadVideosAsync(files);

        _state.DetectingEncoders = true;
        UpdateEngineUi();
        try
        {
            _state.Encoders = await EncoderSupport.DetectAsync(_state.Tools);
        }
        catch
        {
            _state.Encoders = EncoderSupport.None;
        }
        _state.DetectingEncoders = false;
        UpdateEngineUi();

        try
        {
            var version = _ffmpegVersion = await _state.Tools.GetVersionAsync();
            FfmpegInfoText.Text = L.F("FFmpeg {0}\n{1}", version, _state.Tools.Directory);
        }
        catch { /* purely informational */ }
    }

    void UpdateEngineUi()
    {
        bool ready = _state.Tools is not null;
        SetupView.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        PagesHost.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        EngineBadge.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;

        if (!ready)
        {
            FfmpegInfoText.Text = L.T("FFmpeg not found");
            HardwareInfoText.Text = "";
        }
        else if (_state.DetectingEncoders)
        {
            FfmpegInfoText.Text = L.F("FFmpeg\n{0}", _state.Tools!.Directory);
            EngineBadgeText.Text = L.T("Detecting GPU…");
            EngineDot.Fill = (Brush)FindResource("Text3");
            HardwareInfoText.Text = L.T("Checking hardware encoders…");
        }
        else
        {
            var enc = _state.Encoders;
            bool gpu = _state.Settings.UseHardware && enc.H264 != HwVendor.None;
            EngineBadgeText.Text = gpu ? L.F("GPU · {0}", Format.Vendor(enc.H264)) : L.T("CPU encoding");
            EngineDot.Fill = (Brush)FindResource(gpu ? "Accent" : "Text3");
            HardwareInfoText.Text = enc.Any
                ? L.F("Hardware encoding: H.264 → {0}, H.265 → {1}", Format.Vendor(enc.H264), Format.Vendor(enc.Hevc))
                : L.T("Hardware encoding: not available, using CPU (x264 / x265).");
        }
        _state.NotifyEngineChanged();
    }

    async void DownloadFfmpeg_Click(object sender, RoutedEventArgs e)
    {
        DownloadFfmpegButton.IsEnabled = false;
        FfmpegProgress.Visibility = Visibility.Visible;
        FfmpegProgress.Value = 0;
        SetupError.Visibility = Visibility.Collapsed;
        var defaultText = FfmpegCardText.Text;
        FfmpegCardText.Text = L.T("Downloading FFmpeg…");
        var progress = new Progress<double>(p =>
        {
            FfmpegProgress.Value = p;
            FfmpegCardText.Text = p < 0.95 ? L.F("Downloading FFmpeg… {0:0}%", p / 0.95 * 100) : L.T("Installing…");
        });

        try
        {
            var tools = await Task.Run(() => FfmpegTools.DownloadAsync(progress, CancellationToken.None));
            _state.Settings.FfmpegDir = tools.Directory;
            _state.Settings.Save();
            await InitializeEngineAsync();
        }
        catch (Exception ex)
        {
            FfmpegCardText.Text = defaultText;
            ShowSetupError(ex.Message);
        }
        finally
        {
            DownloadFfmpegButton.IsEnabled = true;
            FfmpegProgress.Visibility = Visibility.Collapsed;
        }
    }

    async void LocateFfmpeg_Click(object sender, RoutedEventArgs e)
    {
        SettingsPopup.IsOpen = false;
        var dialog = new OpenFileDialog
        {
            Title = L.T("Locate ffmpeg.exe"),
            Filter = "ffmpeg.exe|ffmpeg.exe|Programs (*.exe)|*.exe",
        };
        if (dialog.ShowDialog(this) != true) return;

        var dir = Path.GetDirectoryName(dialog.FileName)!;
        if (!File.Exists(Path.Combine(dir, "ffprobe.exe")))
        {
            ShowSetupError(L.T("ffprobe.exe must be in the same folder as ffmpeg.exe."));
            return;
        }
        _state.Settings.FfmpegDir = dir;
        _state.Settings.Save();
        SetupError.Visibility = Visibility.Collapsed;
        await InitializeEngineAsync();
    }

    void ShowSetupError(string message)
    {
        SetupError.Text = message;
        SetupError.Visibility = Visibility.Visible;
    }

    // =====================================================================
    // Settings flyout
    // =====================================================================


    void UpdateOutputUi()
    {
        bool custom = !string.IsNullOrWhiteSpace(_state.Settings.OutputFolder);
        OutputCustomRadio.IsChecked = custom;
        OutputSameRadio.IsChecked = !custom;
        OutputFolderText.Text = custom ? _state.Settings.OutputFolder : L.T("Next to each original video");
    }

    void OutputMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        if (OutputSameRadio.IsChecked == true)
        {
            _state.Settings.OutputFolder = null;
            _state.Settings.Save();
            UpdateOutputUi();
        }
        else if (string.IsNullOrWhiteSpace(_state.Settings.OutputFolder))
        {
            ChooseOutputFolder_Click(sender, e);
        }
    }

    void ChooseOutputFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = L.T("Save videos to") };
        if (dialog.ShowDialog(this) == true)
        {
            _state.Settings.OutputFolder = dialog.FolderName;
            _state.Settings.Save();
        }
        UpdateOutputUi();
    }

    void UsageSwitch_Click(object sender, RoutedEventArgs e)
    {
        _state.Settings.UsageStats = UsageSwitch.IsChecked == true;
        _state.Settings.Save();
    }

    void MixAudioSwitch_Click(object sender, RoutedEventArgs e)
    {
        VideoEngine.MixAudioTracks = _state.Settings.MixAudioTracks = MixAudioSwitch.IsChecked == true;
        _state.Settings.Save();
        _state.NotifyEngineChanged(); // pages refresh their estimates
    }

    void VoiceSwitch_Click(object sender, RoutedEventArgs e)
    {
        VideoEngine.CleanMic = _state.Settings.CleanMic = CleanMicSwitch.IsChecked == true;
        VideoEngine.DuckGame = _state.Settings.DuckGame = DuckGameSwitch.IsChecked == true;
        VideoEngine.EvenLoudness = _state.Settings.EvenLoudness = EvenLoudnessSwitch.IsChecked == true;
        _state.Settings.Save();
        _state.NotifyEngineChanged(); // estimates and plans pick it up
    }

    void SuffixBox_LostFocus(object sender, RoutedEventArgs e)
    {
        var suffix = string.Concat(SuffixBox.Text.Where(c => !Path.GetInvalidFileNameChars().Contains(c)));
        _state.Settings.Suffix = string.IsNullOrWhiteSpace(suffix) ? "_compressed" : suffix;
        SuffixBox.Text = _state.Settings.Suffix;
        _state.Settings.Save();
    }

    // =====================================================================
    // Feedback
    // =====================================================================

    void FeedbackButton_Click(object sender, RoutedEventArgs e)
    {
        SettingsPopup.IsOpen = false;
        FeedbackOverlay.Open();
    }

    /// <summary>Opens the feedback panel as a bug report about an unexpected error (offered by the crash handler).</summary>
    public void ReportError(Exception ex) =>
        FeedbackOverlay.Open(FeedbackKind.Bug, L.F("Error: {0}", ex.Message.Split('\n')[0].Trim()),
            L.T("What were you doing when the error appeared?") + "\n\n");

    // =====================================================================
    // Updates
    // =====================================================================

    enum UpdateStage { None, Available, Downloading, Ready, Failed }

    UpdateStage _updateStage;
    UpdateInfo? _update;
    bool _restartAfterClose;

    void StartUpdateChecks()
    {
        _ = CheckForUpdateAsync(manual: false);
        // Long sessions also learn about new releases.
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromHours(6) };
        timer.Tick += (_, _) => _ = CheckForUpdateAsync(manual: false);
        timer.Start();
    }

    async Task CheckForUpdateAsync(bool manual)
    {
        if (_updateStage is UpdateStage.Downloading or UpdateStage.Ready) return;
        if (manual) UpdateStatusText.Text = L.T("Checking…");
        try
        {
            _update = await Updater.CheckAsync();
        }
        catch
        {
            if (manual) UpdateStatusText.Text = L.F("Version {0} · could not reach GitHub", Feedback.AppVersion);
            return; // offline: try again later
        }

        if (_update is null)
        {
            UpdateStatusText.Text = L.F("Version {0} · up to date", Feedback.AppVersion);
            return;
        }

        UpdateStatusText.Text = L.F("Version {0} · {1} available", Feedback.AppVersion, _update.Version.ToString(3));
        if (Updater.CanSelfUpdate && (_state.Settings.AutoUpdate || manual)) await DownloadUpdateAsync();
        else SetUpdateStage(UpdateStage.Available);
    }

    async Task DownloadUpdateAsync()
    {
        if (_update is null) return;
        SetUpdateStage(UpdateStage.Downloading);
        var progress = new Progress<double>(p => UpdateButtonText.Text = L.F("Downloading update {0:P0}", p));
        try
        {
            await Updater.DownloadAndInstallAsync(_update, progress);
            SetUpdateStage(UpdateStage.Ready);
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = L.F("Update failed: {0}", ex.Message);
            SetUpdateStage(UpdateStage.Failed);
        }
    }

    void SetUpdateStage(UpdateStage stage)
    {
        _updateStage = stage;
        var version = _update?.Version.ToString(3);
        UpdateButton.Visibility = stage == UpdateStage.None ? Visibility.Collapsed : Visibility.Visible;
        UpdateButton.IsHitTestVisible = stage != UpdateStage.Downloading;
        UpdateButton.Opacity = stage == UpdateStage.Downloading ? 0.75 : 1;
        UpdateIcon.Text = stage == UpdateStage.Ready ? "\uE72C" : "\uE896"; // refresh / download
        switch (stage)
        {
            case UpdateStage.Available:
                UpdateButtonText.Text = L.F("Update to {0}", version);
                UpdateButton.ToolTip = Updater.CanSelfUpdate ? L.T("Download and install the new version") : L.T("Open the download page");
                break;
            case UpdateStage.Downloading:
                UpdateButtonText.Text = L.T("Downloading update");
                UpdateButton.ToolTip = null;
                break;
            case UpdateStage.Ready:
                UpdateButtonText.Text = L.T("Restart to update");
                UpdateButton.ToolTip = L.F("Compress {0} is installed. Restart now, or it starts the next time you open Compress.", version);
                UpdateStatusText.Text = L.F("Version {0} installed · restart to use it", version);
                break;
            case UpdateStage.Failed:
                UpdateButtonText.Text = L.F("Get {0}", version);
                UpdateButton.ToolTip = L.T("Automatic update failed. Open the download page.");
                break;
        }
    }

    async void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        switch (_updateStage)
        {
            case UpdateStage.Available when Updater.CanSelfUpdate:
                await DownloadUpdateAsync();
                break;
            case UpdateStage.Available or UpdateStage.Failed when _update is not null:
                Updater.OpenReleasePage(_update.PageUrl);
                break;
            case UpdateStage.Ready:
                _restartAfterClose = true;
                Close(); // asks first if a video is still being processed
                _restartAfterClose = false; // still open: the user chose to keep working
                break;
        }
    }

    void AutoUpdateSwitch_Click(object sender, RoutedEventArgs e)
    {
        _state.Settings.AutoUpdate = AutoUpdateSwitch.IsChecked == true;
        _state.Settings.Save();
    }

    async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        await CheckForUpdateAsync(manual: true);
        CheckUpdateButton.IsEnabled = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        if (_restartAfterClose) Updater.StartNewVersion();
    }

    // =====================================================================
    // Closing
    // =====================================================================

    void Window_Closing(object? sender, CancelEventArgs e)
    {
        var busy = Pages.Where(p => p.IsBusy).ToList();
        if (busy.Count > 0)
        {
            var answer = MessageBox.Show(this, L.T("A video is still being processed. Stop and quit?"), L.T("Compress"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            var partial = busy.Select(p => p.BusyOutputPath).ToList();
            VideoEngine.KillAll();
            foreach (var file in partial) DeleteWithRetry(file);
        }
        foreach (var page in Pages) page.Shutdown();
        PreviewAudio.Cleanup();
        PreviewProxy.Cleanup();
    }

    static void DeleteWithRetry(string? path)
    {
        if (path is null) return;
        for (int i = 0; i < 20 && File.Exists(path); i++)
        {
            try { File.Delete(path); }
            catch (IOException) { Thread.Sleep(50); } // ffmpeg may still hold the handle for a moment
            catch (UnauthorizedAccessException) { return; }
        }
    }

    // =====================================================================
    // Drag & drop, keyboard
    // =====================================================================

    static string[] DroppedFiles(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) as string[] ?? [];

    void Window_DragEnter(object sender, DragEventArgs e)
    {
        bool ok = _state.Tools is not null && !ActivePage.IsBusy && DroppedFiles(e).Length > 0;
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        DropText.Text = ActiveView == CutterView ? L.T("Drop to cut this video")
            : ActiveView == ResizeView ? L.T("Drop to add videos to the queue")
            : ActiveView == ShortsView ? L.T("Drop to make a short")
            : ActiveView == ConverterView ? L.T("Drop to add videos to convert")
            : ActiveView == MergeView ? L.T("Drop to add clips to merge")
            : DroppedFiles(e).Any(Directory.Exists) ? L.T("Drop to compress every video in this folder")
            : DroppedFiles(e).Count(Ui.IsVideo) > 1 ? L.T("Drop to compress these videos")
            : L.T("Drop to compress this video");
        DropOverlay.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = DropOverlay.Visibility == Visibility.Visible ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void Window_DragLeave(object sender, DragEventArgs e)
    {
        // DragLeave also fires when moving between child elements; only hide when the cursor left the window.
        var p = e.GetPosition(this);
        if (p.X <= 0 || p.Y <= 0 || p.X >= ActualWidth || p.Y >= ActualHeight)
            DropOverlay.Visibility = Visibility.Collapsed;
    }

    void Window_Drop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        var page = ActivePage;
        if (page.IsBusy) return;
        var files = DroppedFiles(e);
        var folders = files.Where(Directory.Exists).ToList();
        if (folders.Count > 0 && page is Pages.CompressPage compress)
        {
            _ = compress.LoadFolderAsync(folders[0]);
            return;
        }
        // Queue pages take the videos inside a dropped folder too.
        var videos = files.Where(Ui.IsVideo)
            .Concat(ActiveView == ResizeView || ActiveView == ConverterView || ActiveView == MergeView
                ? folders.SelectMany(f => Ui.FindVideos(f, recursive: false)) : [])
            .ToList();
        if (videos.Count > 0) _ = page.LoadVideosAsync(videos);
        else if (files.Length > 0)
            MessageBox.Show(this, L.F("\"{0}\" is not a supported video file.", Path.GetFileName(files[0])), L.T("Compress"),
                MessageBoxButton.OK, MessageBoxImage.Information);
    }

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox || FeedbackOverlay.IsOpen) return;

        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.D1: NavCompress.IsChecked = true; e.Handled = true; return;
                case Key.D2: NavCutter.IsChecked = true; e.Handled = true; return;
                case Key.D3: NavResize.IsChecked = true; e.Handled = true; return;
                case Key.D4: NavShorts.IsChecked = true; e.Handled = true; return;
                case Key.D5: NavConverter.IsChecked = true; e.Handled = true; return;
                case Key.D6: NavMerge.IsChecked = true; e.Handled = true; return;
                case Key.O when _state.Tools is not null && !ActivePage.IsBusy:
                    var files = Ui.PickVideos(this, multiple: ActiveView == ResizeView || ActiveView == ConverterView || ActiveView == MergeView);
                    if (files.Length > 0) _ = ActivePage.LoadVideosAsync(files);
                    e.Handled = true;
                    return;
            }
        }
        if (_state.Tools is not null && ActivePage.HandleKey(e)) e.Handled = true;
    }
}
