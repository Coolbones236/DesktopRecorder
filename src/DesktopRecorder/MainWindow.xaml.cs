using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DesktopRecorder.Encoding;
using DesktopRecorder.Models;
using DesktopRecorder.Native;
using DesktopRecorder.Services;
using DesktopRecorder.ViewModels;
using DesktopRecorder.Views;
using Forms = System.Windows.Forms;

namespace DesktopRecorder;

public partial class MainWindow : Window
{
    private enum HotkeyCaptureTarget
    {
        None,
        StartStop,
        PauseResume
    }

    private readonly MainViewModel _vm = new();
    private readonly TrayIconService _trayService = new();
    private readonly GlobalHotkeyService _hotkeyService = new();
    private readonly DispatcherTimer _telemetryTimer;

    private ActiveRegionBorderWindow? _regionBorderOverlay;
    private HotkeyCaptureTarget _hotkeyCaptureTarget = HotkeyCaptureTarget.None;
    private bool _isInitializingUi = true;
    private bool _isExplicitExit;

    public MainWindow()
    {
        InitializeComponent();
        MaxHeight = Math.Max(540, SystemParameters.WorkArea.Height - 20);

        Icon = Imaging.CreateBitmapSourceFromHIcon(
            _trayService.WindowAppIcon.Handle,
            Int32Rect.Empty,
            System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());

        _telemetryTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(75)
        };
        _telemetryTimer.Tick += TelemetryTimer_Tick;

        _vm.StateChanged += state => Dispatcher.InvokeAsync(() => OnRecorderStateChanged(state));
        _vm.WarningRaised += msg => Dispatcher.InvokeAsync(() => ShowWarning(msg));
        _vm.RecordingCompleted += result => Dispatcher.InvokeAsync(() => PresentStopOutcome(result));

        _trayService.ShowWindowRequested += () => Dispatcher.InvokeAsync(RestoreFromTray);
        _trayService.StartStopRequested += () => Dispatcher.InvokeAsync(ToggleStartStopAsync);
        _trayService.PauseResumeRequested += () => Dispatcher.InvokeAsync(_vm.TogglePause);
        _trayService.OpenOutputFolderRequested += () => Dispatcher.InvokeAsync(OpenOutputDirectory);
        _trayService.ExitApplicationRequested += () => Dispatcher.InvokeAsync(RequestExplicitExitAsync);

        _hotkeyService.StartStopPressed += () => Dispatcher.InvokeAsync(ToggleStartStopAsync);
        _hotkeyService.PauseResumePressed += () => Dispatcher.InvokeAsync(_vm.TogglePause);

        if (Application.Current is not null)
        {
            Application.Current.SessionEnding += Application_SessionEnding;
        }

        BindDropdownSources();
        ApplySettingsToControls();
        _isInitializingUi = false;

        UpdateCaptureSourceVisibility();
        UpdateHeaderAndButtons();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        nint hwnd = new WindowInteropHelper(this).Handle;
        _hotkeyService.Attach(hwnd);
        ApplyWindowCaptureAffinity();
        ApplyGlobalHotkeys();
    }

    private void Application_SessionEnding(object? sender, SessionEndingCancelEventArgs e)
    {
        // Finalize MKV/MP3 trailers cleanly before Windows logs off or shuts down
        _isExplicitExit = true;
        CloseRegionBorderOverlay();
        _vm.HandleSystemShutdown();
    }

    private void ApplyWindowCaptureAffinity()
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != nint.Zero)
        {
            uint affinity = _vm.Settings.ExcludeRecorderFromCapture
                ? Win32Interop.WDA_EXCLUDEFROMCAPTURE
                : Win32Interop.WDA_NONE;
            Win32Interop.SetWindowDisplayAffinity(hwnd, affinity);
        }
    }

    private void BindDropdownSources()
    {
        FpsComboBox.ItemsSource = _vm.FpsOptions;
        ResolutionComboBox.ItemsSource = _vm.ResolutionOptions;
        QualityComboBox.ItemsSource = _vm.QualityOptions;
        EncoderComboBox.ItemsSource = _vm.EncoderOptions;
        RebindDynamicTargetDropdowns();
        RebindAudioDeviceDropdowns();
    }

    private void RebindDynamicTargetDropdowns()
    {
        MonitorComboBox.ItemsSource = _vm.Monitors;
        MonitorComboBox.SelectedItem = _vm.SelectedMonitor;
        AllScreensInfoText.Text = _vm.AllScreensSummary;
        WindowComboBox.ItemsSource = _vm.Windows;
        WindowComboBox.SelectedItem = _vm.SelectedWindow;
        UpdateRegionSummary();
    }

    private void RebindAudioDeviceDropdowns()
    {
        SystemAudioDeviceComboBox.ItemsSource = _vm.SystemAudioDevices;
        SystemAudioDeviceComboBox.SelectedItem = _vm.SelectedSystemAudioDevice;
        MicrophoneDeviceComboBox.ItemsSource = _vm.MicrophoneDevices;
        MicrophoneDeviceComboBox.SelectedItem = _vm.SelectedMicrophoneDevice;
    }

    private void ApplySettingsToControls()
    {
        RecordingSettings s = _vm.Settings;

        ModeMkvRadio.IsChecked = s.OutputMode == RecordingOutputMode.VideoAndAudioMkv;
        ModeMp3Radio.IsChecked = s.OutputMode == RecordingOutputMode.AudioOnlyMp3;
        ModeBothRadio.IsChecked = s.OutputMode == RecordingOutputMode.BothMkvAndMp3;

        SourceMonitorRadio.IsChecked = s.CaptureSource == CaptureSourceType.Monitor;
        SourceAllMonitorsRadio.IsChecked = s.CaptureSource == CaptureSourceType.AllMonitors;
        SourceWindowRadio.IsChecked = s.CaptureSource == CaptureSourceType.Window;
        SourceRegionRadio.IsChecked = s.CaptureSource == CaptureSourceType.CustomRegion;

        SelectOption(FpsComboBox, s.FrameRate);
        SelectOption(ResolutionComboBox, s.ResolutionLimit);
        SelectOption(QualityComboBox, s.Quality);
        SelectOption(EncoderComboBox, s.VideoEncoder);

        CaptureCursorCheckBox.IsChecked = s.CaptureCursor;
        HighlightClicksCheckBox.IsChecked = s.HighlightMouseClicks;
        ShowRegionBorderCheckBox.IsChecked = s.ShowRegionBorderOverlay;
        IsolateWindowCheckBox.IsChecked = s.IsolateWindowCapture;

        SystemAudioCheckBox.IsChecked = s.RecordSystemAudio;
        SystemVolumeSlider.Value = Math.Round(s.SystemAudioVolume * 100);
        SystemVolumeText.Text = $"{(int)Math.Round(s.SystemAudioVolume * 100)}%";

        MicrophoneCheckBox.IsChecked = s.RecordMicrophone;
        MicVolumeSlider.Value = Math.Round(s.MicrophoneVolume * 100);
        MicVolumeText.Text = $"{(int)Math.Round(s.MicrophoneVolume * 100)}%";
        SeparateAudioTracksCheckBox.IsChecked = s.SeparateAudioTracksInMkv;

        OutputDirTextBox.Text = s.OutputDirectory;
        ExcludeRecorderCheckBox.IsChecked = s.ExcludeRecorderFromCapture;
        CountdownCheckBox.IsChecked = s.CountdownBeforeRecord;
        MinimizeOnCloseCheckBox.IsChecked = s.MinimizeToTrayOnClose;
        MinimizeOnRecordCheckBox.IsChecked = s.MinimizeToTrayOnRecord;

        StartStopHotkeyButton.Content = s.StartStopHotkey;
        PauseHotkeyButton.Content = s.PauseResumeHotkey;
    }

    private static void SelectOption<T>(ComboBox combo, T target)
    {
        foreach (object item in combo.Items)
        {
            if (item is OptionItem<T> opt && EqualityComparer<T>.Default.Equals(opt.Value, target))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > 0)
        {
            combo.SelectedIndex = 0;
        }
    }

    private void SyncControlsToSettings()
    {
        if (_isInitializingUi)
        {
            return;
        }

        RecordingSettings s = _vm.Settings;
        s.OutputMode = ModeMp3Radio.IsChecked == true
            ? RecordingOutputMode.AudioOnlyMp3
            : ModeBothRadio.IsChecked == true
                ? RecordingOutputMode.BothMkvAndMp3
                : RecordingOutputMode.VideoAndAudioMkv;

        s.CaptureSource = SourceAllMonitorsRadio.IsChecked == true
            ? CaptureSourceType.AllMonitors
            : SourceWindowRadio.IsChecked == true
                ? CaptureSourceType.Window
                : SourceRegionRadio.IsChecked == true
                    ? CaptureSourceType.CustomRegion
                    : CaptureSourceType.Monitor;

        if (FpsComboBox.SelectedItem is OptionItem<int> fps) s.FrameRate = fps.Value;
        if (ResolutionComboBox.SelectedItem is OptionItem<OutputResolutionLimit> res) s.ResolutionLimit = res.Value;
        if (QualityComboBox.SelectedItem is OptionItem<VideoQualityPreset> qual) s.Quality = qual.Value;
        if (EncoderComboBox.SelectedItem is OptionItem<VideoEncoderChoice> enc) s.VideoEncoder = enc.Value;

        s.CaptureCursor = CaptureCursorCheckBox.IsChecked == true;
        s.HighlightMouseClicks = HighlightClicksCheckBox.IsChecked == true;
        s.ShowRegionBorderOverlay = ShowRegionBorderCheckBox.IsChecked == true;
        s.IsolateWindowCapture = IsolateWindowCheckBox.IsChecked == true;

        s.RecordSystemAudio = SystemAudioCheckBox.IsChecked == true;
        s.RecordMicrophone = MicrophoneCheckBox.IsChecked == true;
        s.SeparateAudioTracksInMkv = SeparateAudioTracksCheckBox.IsChecked == true;

        s.ExcludeRecorderFromCapture = ExcludeRecorderCheckBox.IsChecked == true;
        s.CountdownBeforeRecord = CountdownCheckBox.IsChecked == true;
        s.MinimizeToTrayOnClose = MinimizeOnCloseCheckBox.IsChecked == true;
        s.MinimizeToTrayOnRecord = MinimizeOnRecordCheckBox.IsChecked == true;

        _vm.ScheduleSettingsSave();
    }

    private void UpdateCaptureSourceVisibility()
    {
        if (_isInitializingUi)
        {
            return;
        }

        RecordingSettings s = _vm.Settings;
        bool videoEnabled = s.OutputMode != RecordingOutputMode.AudioOnlyMp3;
        VideoConfigCard.Visibility = videoEnabled ? Visibility.Visible : Visibility.Collapsed;
        SeparateAudioTracksCheckBox.Visibility = videoEnabled ? Visibility.Visible : Visibility.Collapsed;

        MonitorRow.Visibility = s.CaptureSource == CaptureSourceType.Monitor ? Visibility.Visible : Visibility.Collapsed;
        AllScreensRow.Visibility = s.CaptureSource == CaptureSourceType.AllMonitors ? Visibility.Visible : Visibility.Collapsed;
        WindowRow.Visibility = s.CaptureSource == CaptureSourceType.Window ? Visibility.Visible : Visibility.Collapsed;
        RegionRow.Visibility = s.CaptureSource == CaptureSourceType.CustomRegion ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateRegionSummary()
    {
        PixelRect norm = _vm.Settings.CustomRegion.NormalizeForYuv420();
        RegionSummaryText.Text = $"{norm.Width} × {norm.Height} px  @  ({norm.X}, {norm.Y})";
    }

    private void ApplyGlobalHotkeys()
    {
        StartStopHotkeyButton.Content = _vm.Settings.StartStopHotkey;
        PauseHotkeyButton.Content = _vm.Settings.PauseResumeHotkey;

        var (ok1, ok2) = _hotkeyService.RegisterBindings(_vm.Settings.StartStopHotkey, _vm.Settings.PauseResumeHotkey);
        UpdateHeaderAndButtons();

        if (!ok1 || !ok2)
        {
            ShowWarning("One or more global shortcuts are already claimed by another app. Click the shortcut button below to bind a different key.");
        }
    }

    private void UpdateHeaderAndButtons()
    {
        string hkStart = _vm.Settings.StartStopHotkey;
        string hkPause = _vm.Settings.PauseResumeHotkey;

        if (_vm.IsCountingDown)
        {
            StartStopButton.Content = $"✕  Cancel Countdown ({hkStart})";
            StartStopButton.Background = new SolidColorBrush(Color.FromRgb(180, 83, 9));
            StartStopButton.IsEnabled = true;
            PauseResumeButton.IsEnabled = false;
            SetConfigurationControlsEnabled(false);
            return;
        }

        switch (_vm.State)
        {
            case RecorderState.Recording:
                StartStopButton.Content = $"■  Stop & Save ({hkStart})";
                StartStopButton.Background = new SolidColorBrush(Color.FromRgb(220, 38, 38));
                StartStopButton.IsEnabled = true;
                PauseResumeButton.Content = $"❚❚  Pause ({hkPause})";
                PauseResumeButton.IsEnabled = true;

                StatusBadgeBorder.Background = new SolidColorBrush(Color.FromRgb(127, 29, 29));
                StatusBadgeText.Text = "● RECORDING";
                StatusBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(254, 202, 202));
                SetConfigurationControlsEnabled(false);
                break;

            case RecorderState.Paused:
                StartStopButton.Content = $"■  Stop & Save ({hkStart})";
                StartStopButton.IsEnabled = true;
                PauseResumeButton.Content = $"▶  Resume ({hkPause})";
                PauseResumeButton.IsEnabled = true;

                StatusBadgeBorder.Background = new SolidColorBrush(Color.FromRgb(120, 53, 15));
                StatusBadgeText.Text = "❚❚ PAUSED";
                StatusBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(253, 230, 138));
                SetConfigurationControlsEnabled(false);
                break;

            case RecorderState.Stopping:
                StartStopButton.Content = "Finalizing file...";
                StartStopButton.IsEnabled = false;
                PauseResumeButton.IsEnabled = false;

                StatusBadgeBorder.Background = new SolidColorBrush(Color.FromRgb(47, 24, 71));
                StatusBadgeText.Text = "SAVING...";
                StatusBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(196, 181, 253));
                SetConfigurationControlsEnabled(false);
                break;

            default:
                StartStopButton.Content = $"●  Start Recording ({hkStart})";
                StartStopButton.Background = new SolidColorBrush(Color.FromRgb(116, 79, 198)); // Obinyx Amethyst Spark (#744FC6)
                StartStopButton.IsEnabled = true;
                PauseResumeButton.Content = $"❚❚  Pause ({hkPause})";
                PauseResumeButton.IsEnabled = false;

                StatusBadgeBorder.Background = new SolidColorBrush(Color.FromRgb(20, 17, 21));
                StatusBadgeText.Text = _vm.IsAudioPreviewActive ? "AUDIO TEST" : "READY";
                StatusBadgeText.Foreground = _vm.IsAudioPreviewActive
                    ? new SolidColorBrush(Color.FromRgb(74, 222, 128))
                    : new SolidColorBrush(Color.FromRgb(125, 152, 161));

                ActiveSpecText.Text = _vm.Settings.OutputMode switch
                {
                    RecordingOutputMode.AudioOnlyMp3 => "Ready • Audio Only (.mp3)",
                    RecordingOutputMode.BothMkvAndMp3 => "Ready • Video (.mkv) + Audio (.mp3)",
                    _ => "Ready • Video + Audio (.mkv)"
                };

                TestAudioButton.Content = _vm.IsAudioPreviewActive ? "Stop Audio Test" : "Test Audio Levels";
                if (!_vm.IsAudioPreviewActive)
                {
                    SystemVuMeter.Value = 0;
                    MicVuMeter.Value = 0;
                }
                SetConfigurationControlsEnabled(true);
                break;
        }
    }

    private void SetConfigurationControlsEnabled(bool enabled)
    {
        OutputModeCard.IsEnabled = enabled;
        VideoConfigCard.IsEnabled = enabled;
        SystemAudioCheckBox.IsEnabled = enabled;
        SystemAudioDeviceComboBox.IsEnabled = enabled && (SystemAudioCheckBox.IsChecked == true);
        MicrophoneCheckBox.IsEnabled = enabled;
        MicrophoneDeviceComboBox.IsEnabled = enabled && (MicrophoneCheckBox.IsChecked == true);
        SeparateAudioTracksCheckBox.IsEnabled = enabled;
        TestAudioButton.IsEnabled = enabled;
        RefreshAudioButton.IsEnabled = enabled;
        BrowseFolderButton.IsEnabled = enabled;
        StartStopHotkeyButton.IsEnabled = enabled;
        PauseHotkeyButton.IsEnabled = enabled;
        CountdownCheckBox.IsEnabled = enabled;
    }

    private void OnRecorderStateChanged(RecorderState newState)
    {
        UpdateHeaderAndButtons();
        RecordingStatusSnapshot snap = _vm.GetSnapshot();
        _trayService.UpdateState(newState, snap.Elapsed);
        UpdateRegionBorderOverlay(newState, snap.ActiveCaptureRegion);

        if (newState is RecorderState.Recording or RecorderState.Paused || _vm.IsAudioPreviewActive)
        {
            if (!_telemetryTimer.IsEnabled) _telemetryTimer.Start();
        }
        else
        {
            _telemetryTimer.Stop();
        }
    }

    private void PresentStopOutcome(RecordingStopResult result)
    {
        CloseRegionBorderOverlay();
        UpdateHeaderAndButtons();

        if (result.HadFatalError || !result.IsSuccess)
        {
            SavedFileBanner.Visibility = Visibility.Collapsed;
            string errMsg = result.ErrorMessage ?? "Recording failed unexpectedly before data could be finalized.";
            if (result.SavedFiles.Count > 0)
            {
                errMsg += $" Partial file salvaged: {string.Join(", ", result.SavedFiles.Select(Path.GetFileName))}";
                ShowSalvagedFileButton.Visibility = Visibility.Visible;
            }
            else
            {
                ShowSalvagedFileButton.Visibility = Visibility.Collapsed;
            }

            ErrorBannerText.Text = errMsg;
            ErrorBanner.Visibility = Visibility.Visible;
            _trayService.ShowErrorNotification("Recording Stopped Due to Error", errMsg);
            return;
        }

        ErrorBanner.Visibility = Visibility.Collapsed;
        if (result.SavedFiles.Count > 0)
        {
            string names = string.Join("  +  ", result.SavedFiles.Select(Path.GetFileName));
            SavedFileText.Text = names;
            SavedFileBanner.Visibility = Visibility.Visible;

            if (!IsVisible)
            {
                _trayService.ShowNotification("Recording Saved", names);
            }
        }
    }

    private void UpdateRegionBorderOverlay(RecorderState state, PixelRect? activeCustomRegion)
    {
        bool shouldShow = (state is RecorderState.Recording or RecorderState.Paused)
            && _vm.Settings.ShowRegionBorderOverlay
            && activeCustomRegion is { IsValid: true };

        if (!shouldShow)
        {
            CloseRegionBorderOverlay();
            return;
        }

        if (_regionBorderOverlay is null)
        {
            _regionBorderOverlay = new ActiveRegionBorderWindow(activeCustomRegion!.Value);
            _regionBorderOverlay.Show();
        }
        else
        {
            _regionBorderOverlay.PositionAroundRegion(activeCustomRegion!.Value);
        }

        _regionBorderOverlay.SetPausedVisual(state == RecorderState.Paused);
    }

    private void CloseRegionBorderOverlay()
    {
        if (_regionBorderOverlay is not null)
        {
            try { _regionBorderOverlay.Close(); } catch { }
            _regionBorderOverlay = null;
        }
    }

    private void TelemetryTimer_Tick(object? sender, EventArgs e)
    {
        if (_vm.State == RecorderState.Idle)
        {
            if (_vm.IsAudioPreviewActive)
            {
                var (sysPeak, micPeak) = _vm.GetPreviewLevels();
                SystemVuMeter.Value = Math.Clamp(sysPeak * 100.0, 0, 100);
                MicVuMeter.Value = Math.Clamp(micPeak * 100.0, 0, 100);
            }
            else
            {
                _telemetryTimer.Stop();
            }
            return;
        }

        RecordingStatusSnapshot snap = _vm.GetSnapshot();
        TimerText.Text = snap.Elapsed.ToString(@"hh\:mm\:ss");
        FileSizeText.Text = MainViewModel.FormatBytes(snap.TotalFileBytes);
        ActiveSpecText.Text = snap.ActiveEncoderSummary;

        FramesCountText.Text = _vm.Settings.OutputMode == RecordingOutputMode.AudioOnlyMp3
            ? "48 kHz LAME MP3"
            : snap.DroppedFrames > 0
                ? $"{snap.EncodedFrames:N0} frames ({snap.DroppedFrames} skipped)"
                : $"{snap.EncodedFrames:N0} frames encoded";

        SystemVuMeter.Value = Math.Clamp(snap.SystemAudioPeak * 100.0, 0, 100);
        MicVuMeter.Value = Math.Clamp(snap.MicrophonePeak * 100.0, 0, 100);

        if (snap.Warnings.Count > 0)
        {
            ShowWarning(string.Join(" • ", snap.Warnings));
        }

        _trayService.UpdateState(snap.State, snap.Elapsed);
    }

    private async void StartStopButton_Click(object sender, RoutedEventArgs e) => await ToggleStartStopAsync();

    private async Task ToggleStartStopAsync()
    {
        if (_hotkeyCaptureTarget != HotkeyCaptureTarget.None)
        {
            CancelHotkeyCapture();
            return;
        }

        if (_vm.IsCountingDown)
        {
            _vm.CancelCountdownIfActive();
            return;
        }

        if (_vm.State == RecorderState.Stopping)
        {
            return;
        }

        if (_vm.State is RecorderState.Recording or RecorderState.Paused)
        {
            await _vm.StopRecordingAsync();
            return;
        }

        SyncControlsToSettings();
        ErrorBanner.Visibility = Visibility.Collapsed;
        WarningBanner.Visibility = Visibility.Collapsed;
        SavedFileBanner.Visibility = Visibility.Collapsed;

        if (_vm.Settings.CountdownBeforeRecord)
        {
            StatusBadgeBorder.Background = new SolidColorBrush(Color.FromRgb(120, 53, 15));
            StatusBadgeText.Text = "COUNTDOWN";
            StatusBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(253, 230, 138));
            UpdateHeaderAndButtons();

            bool completed = await _vm.RunCountdownAsync(sec =>
            {
                TimerText.Text = $"00:00:0{sec}";
                ActiveSpecText.Text = $"Recording starts in {sec}...";
            });

            UpdateHeaderAndButtons();
            if (!completed)
            {
                TimerText.Text = "00:00:00";
                return;
            }
        }

        try
        {
            _vm.StartRecordingNow();
            TelemetryTimer_Tick(null, EventArgs.Empty);

            if (_vm.Settings.MinimizeToTrayOnRecord && IsVisible)
            {
                HideToSystemTray();
            }
        }
        catch (Exception ex)
        {
            ShowWarning(ex.Message);
            MessageBox.Show(this, ex.Message, "Could Not Start Recording", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void PauseResumeButton_Click(object sender, RoutedEventArgs e) => _vm.TogglePause();

    private void TestAudioButton_Click(object sender, RoutedEventArgs e)
    {
        SyncControlsToSettings();
        _vm.ToggleAudioPreview();
        if (_vm.IsAudioPreviewActive && !_telemetryTimer.IsEnabled)
        {
            _telemetryTimer.Start();
        }
        UpdateHeaderAndButtons();
    }

    private void StartStopHotkeyButton_Click(object sender, RoutedEventArgs e) => BeginHotkeyCapture(HotkeyCaptureTarget.StartStop);
    private void PauseHotkeyButton_Click(object sender, RoutedEventArgs e) => BeginHotkeyCapture(HotkeyCaptureTarget.PauseResume);

    private void BeginHotkeyCapture(HotkeyCaptureTarget target)
    {
        _hotkeyCaptureTarget = target;
        _hotkeyService.UnregisterAll();
        StartStopHotkeyButton.Content = target == HotkeyCaptureTarget.StartStop ? "Press shortcut..." : _vm.Settings.StartStopHotkey;
        PauseHotkeyButton.Content = target == HotkeyCaptureTarget.PauseResume ? "Press shortcut..." : _vm.Settings.PauseResumeHotkey;
    }

    private void CancelHotkeyCapture()
    {
        _hotkeyCaptureTarget = HotkeyCaptureTarget.None;
        ApplyGlobalHotkeys();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_hotkeyCaptureTarget == HotkeyCaptureTarget.None) return;

        e.Handled = true;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            CancelHotkeyCapture();
            return;
        }

        string? formatted = GlobalHotkeyService.FormatCapturedHotkey(key, Keyboard.Modifiers);
        if (formatted is null) return;

        WarningBanner.Visibility = Visibility.Collapsed;
        RecordingSettings s = _vm.Settings;

        if (_hotkeyCaptureTarget == HotkeyCaptureTarget.StartStop)
        {
            if (string.Equals(formatted, s.PauseResumeHotkey, StringComparison.OrdinalIgnoreCase))
            {
                ShowWarning($"'{formatted}' is already assigned to Pause/Resume.");
                CancelHotkeyCapture();
                return;
            }
            s.StartStopHotkey = formatted;
        }
        else
        {
            if (string.Equals(formatted, s.StartStopHotkey, StringComparison.OrdinalIgnoreCase))
            {
                ShowWarning($"'{formatted}' is already assigned to Start/Stop.");
                CancelHotkeyCapture();
                return;
            }
            s.PauseResumeHotkey = formatted;
        }

        _hotkeyCaptureTarget = HotkeyCaptureTarget.None;
        _vm.ScheduleSettingsSave();
        ApplyGlobalHotkeys();
    }

    private void ShowWarning(string message)
    {
        WarningBannerText.Text = message;
        WarningBanner.Visibility = Visibility.Visible;
    }

    private void PickRegionButton_Click(object sender, RoutedEventArgs e)
    {
        bool wasVisible = IsVisible;
        if (wasVisible)
        {
            Hide();
            Thread.Sleep(120);
        }

        try
        {
            var picker = new RegionPickerWindow();
            if (picker.ShowDialog() == true && picker.SelectedRegion is { } region)
            {
                _vm.Settings.CustomRegion = region;
                _vm.ScheduleSettingsSave();
                UpdateRegionSummary();
            }
        }
        finally
        {
            if (wasVisible) RestoreFromTray();
        }
    }

    private void OutputModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isInitializingUi) return;
        SyncControlsToSettings();
        UpdateCaptureSourceVisibility();
        UpdateHeaderAndButtons();
    }

    private void CaptureSourceRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isInitializingUi) return;
        if (SourceWindowRadio.IsChecked == true)
        {
            _vm.RefreshCaptureTargets();
            RebindDynamicTargetDropdowns();
        }
        SyncControlsToSettings();
        UpdateCaptureSourceVisibility();
    }

    private void MonitorComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializingUi) return;
        _vm.SelectedMonitor = MonitorComboBox.SelectedItem as MonitorTarget;
    }

    private void WindowComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializingUi) return;
        _vm.SelectedWindow = WindowComboBox.SelectedItem as WindowTarget;
    }

    private void QualitySetting_Changed(object sender, SelectionChangedEventArgs e) => SyncControlsToSettings();
    private void VideoSetting_Changed(object sender, SelectionChangedEventArgs e) => SyncControlsToSettings();

    private void VideoCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializingUi) return;
        SyncControlsToSettings();
        RecordingStatusSnapshot snap = _vm.GetSnapshot();
        UpdateRegionBorderOverlay(snap.State, snap.ActiveCaptureRegion);
    }

    private void ExcludeRecorderCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializingUi) return;
        SyncControlsToSettings();
        ApplyWindowCaptureAffinity();
    }

    private void AudioCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializingUi) return;
        SyncControlsToSettings();
        SystemAudioDeviceComboBox.IsEnabled = SystemAudioCheckBox.IsChecked == true;
        MicrophoneDeviceComboBox.IsEnabled = MicrophoneCheckBox.IsChecked == true;
        _vm.RestartAudioPreviewIfActive();
    }

    private void AudioDevice_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializingUi) return;
        _vm.SelectedSystemAudioDevice = SystemAudioDeviceComboBox.SelectedItem as AudioDeviceItem;
        _vm.SelectedMicrophoneDevice = MicrophoneDeviceComboBox.SelectedItem as AudioDeviceItem;
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SystemVolumeText is not null) SystemVolumeText.Text = $"{(int)Math.Round(SystemVolumeSlider.Value)}%";
        if (MicVolumeText is not null) MicVolumeText.Text = $"{(int)Math.Round(MicVolumeSlider.Value)}%";
        if (_isInitializingUi) return;

        _vm.UpdateVolumesLive((float)(SystemVolumeSlider.Value / 100.0), (float)(MicVolumeSlider.Value / 100.0));
    }

    private void RefreshTargetsButton_Click(object sender, RoutedEventArgs e)
    {
        _vm.RefreshCaptureTargets();
        RebindDynamicTargetDropdowns();
    }

    private void RefreshAudioButton_Click(object sender, RoutedEventArgs e)
    {
        _vm.RefreshAudioDevices();
        RebindAudioDeviceDropdowns();
    }

    private void BrowseFolderButton_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new Forms.FolderBrowserDialog
        {
            Description = "Choose folder to save MKV and MP3 recordings",
            SelectedPath = Directory.Exists(_vm.Settings.OutputDirectory)
                ? _vm.Settings.OutputDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            ShowNewFolderButton = true
        };

        if (dialog.ShowDialog() == Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            _vm.Settings.OutputDirectory = dialog.SelectedPath;
            OutputDirTextBox.Text = dialog.SelectedPath;
            _vm.FlushSettingsNow();
        }
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e) => OpenOutputDirectory();

    private void OpenOutputDirectory()
    {
        try
        {
            Directory.CreateDirectory(_vm.Settings.OutputDirectory);
            Process.Start(new ProcessStartInfo { FileName = _vm.Settings.OutputDirectory, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowWarning($"Could not open folder: {ex.Message}");
        }
    }

    private void PlayLastFileButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_vm.LastSavedPrimaryFile) && File.Exists(_vm.LastSavedPrimaryFile))
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = _vm.LastSavedPrimaryFile, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                ShowWarning($"Could not launch media player: {ex.Message}");
            }
        }
    }

    private void ShowLastFileButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_vm.LastSavedPrimaryFile) && File.Exists(_vm.LastSavedPrimaryFile))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{_vm.LastSavedPrimaryFile}\"",
                    UseShellExecute = true
                });
            }
            catch
            {
                OpenOutputDirectory();
            }
        }
    }

    private void BehaviorCheck_Changed(object sender, RoutedEventArgs e) => SyncControlsToSettings();
    private void HideToTrayButton_Click(object sender, RoutedEventArgs e) => HideToSystemTray();

    private void HideToSystemTray()
    {
        _vm.StopAudioPreviewIfActive();
        UpdateHeaderAndButtons();
        Hide();
        _trayService.ShowMinimizedHintOnce(_vm.Settings.StartStopHotkey);
    }

    private void RestoreFromTray()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private async void RequestExplicitExitAsync()
    {
        _isExplicitExit = true;
        _vm.CancelCountdownIfActive();
        CloseRegionBorderOverlay();
        _vm.StopAudioPreviewIfActive();

        // Wait cleanly if a recording is active OR already in Stopping ("Saving...") state!
        if (_vm.State != RecorderState.Idle)
        {
            await _vm.StopRecordingAsync();
        }
        Close();
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isExplicitExit && _vm.Settings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            HideToSystemTray();
            return;
        }

        if (_vm.State != RecorderState.Idle)
        {
            e.Cancel = true;
            _isExplicitExit = true;
            CloseRegionBorderOverlay();
            await _vm.StopRecordingAsync();
            Close();
            return;
        }

        if (Application.Current is not null)
        {
            Application.Current.SessionEnding -= Application_SessionEnding;
        }

        CloseRegionBorderOverlay();
        _telemetryTimer.Stop();
        _hotkeyService.Dispose();
        _trayService.Dispose();
        _vm.Dispose();
    }
}
