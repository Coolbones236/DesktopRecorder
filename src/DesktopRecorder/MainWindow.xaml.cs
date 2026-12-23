using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DesktopRecorder.Audio;
using DesktopRecorder.Capture;
using DesktopRecorder.Encoding;
using DesktopRecorder.Models;
using DesktopRecorder.Services;
using DesktopRecorder.Views;
using Forms = System.Windows.Forms;

namespace DesktopRecorder;

public partial class MainWindow : Window
{
    private sealed record ComboOption<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly RecordingSettings _settings;
    private readonly RecordingSessionController _controller = new();
    private readonly TrayIconService _trayService = new();
    private readonly GlobalHotkeyService _hotkeyService = new();
    private readonly DispatcherTimer _telemetryTimer;

    private bool _isInitializingUi = true;
    private bool _isExplicitExit;
    private string? _lastSavedPrimaryFile;

    public MainWindow()
    {
        InitializeComponent();

        _settings = RecordingSettings.Load();

        // Apply crisp in-memory vector window icon
        Icon = Imaging.CreateBitmapSourceFromHIcon(
            _trayService.WindowAppIcon.Handle,
            Int32Rect.Empty,
            System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());

        _telemetryTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(80)
        };
        _telemetryTimer.Tick += TelemetryTimer_Tick;

        _controller.StateChanged += OnRecorderStateChanged;
        _controller.ErrorOccurred += msg => Dispatcher.InvokeAsync(() => ShowWarning(msg));

        _trayService.ShowWindowRequested += () => Dispatcher.InvokeAsync(RestoreFromTray);
        _trayService.StartStopRequested += () => Dispatcher.InvokeAsync(ToggleStartStopAsync);
        _trayService.PauseResumeRequested += () => Dispatcher.InvokeAsync(() => _controller.TogglePause());
        _trayService.OpenOutputFolderRequested += () => Dispatcher.InvokeAsync(OpenOutputDirectory);
        _trayService.ExitApplicationRequested += () => Dispatcher.InvokeAsync(RequestExplicitExitAsync);

        _hotkeyService.StartStopPressed += () => Dispatcher.InvokeAsync(ToggleStartStopAsync);
        _hotkeyService.PauseResumePressed += () => Dispatcher.InvokeAsync(() => _controller.TogglePause());

        PopulateStaticDropdowns();
        RefreshCaptureTargets();
        RefreshAudioDevices();
        ApplySettingsToControls();

        _isInitializingUi = false;
        UpdateCaptureSourceVisibility();
        UpdateButtonLabels();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        nint hwnd = new WindowInteropHelper(this).Handle;
        _hotkeyService.Attach(hwnd);
        ApplyGlobalHotkeys();
    }

    private void PopulateStaticDropdowns()
    {
        FpsComboBox.ItemsSource = new[]
        {
            new ComboOption<int>(24, "24 FPS"),
            new ComboOption<int>(30, "30 FPS"),
            new ComboOption<int>(60, "60 FPS")
        };

        QualityComboBox.ItemsSource = new[]
        {
            new ComboOption<VideoQualityPreset>(VideoQualityPreset.High, "High Quality"),
            new ComboOption<VideoQualityPreset>(VideoQualityPreset.Balanced, "Balanced"),
            new ComboOption<VideoQualityPreset>(VideoQualityPreset.Lightweight, "Lightweight")
        };

        EncoderComboBox.ItemsSource = new[]
        {
            new ComboOption<VideoEncoderChoice>(VideoEncoderChoice.CpuX264, "CPU H.264 (x264 — Ryzen AI 9 Safe)"),
            new ComboOption<VideoEncoderChoice>(VideoEncoderChoice.CpuHevc, "CPU H.265 (HEVC — Compact)"),
            new ComboOption<VideoEncoderChoice>(VideoEncoderChoice.MediaFoundationH264, "Windows MediaFoundation H.264"),
            new ComboOption<VideoEncoderChoice>(VideoEncoderChoice.AmdAmfH264, "AMD AMF H.264 (Auto-Fallback)")
        };

        StartStopHotkeyComboBox.ItemsSource = GlobalHotkeyService.AvailableStartStopHotkeys;
        PauseHotkeyComboBox.ItemsSource = GlobalHotkeyService.AvailablePauseResumeHotkeys;
    }

    private void RefreshCaptureTargets()
    {
        var monitors = CaptureTargetEnumerator.GetMonitors();
        MonitorComboBox.ItemsSource = monitors;

        MonitorTarget? match = monitors.FirstOrDefault(m =>
            string.Equals(m.DeviceName, _settings.SelectedMonitorDeviceName, StringComparison.OrdinalIgnoreCase))
            ?? monitors.FirstOrDefault();
        MonitorComboBox.SelectedItem = match;

        PixelRect virtualBounds = CaptureTargetEnumerator.GetVirtualScreenBounds();
        AllScreensInfoText.Text = $"Combined Virtual Desktop: {virtualBounds.Width}×{virtualBounds.Height} ({monitors.Count} display{(monitors.Count == 1 ? "" : "s")})";

        nint previousWindowHandle = (WindowComboBox.SelectedItem as WindowTarget)?.Handle ?? nint.Zero;
        var windows = CaptureTargetEnumerator.GetCapturableWindows(excludeCurrentProcess: true);
        WindowComboBox.ItemsSource = windows;
        WindowComboBox.SelectedItem = windows.FirstOrDefault(w => w.Handle == previousWindowHandle)
            ?? windows.FirstOrDefault();

        UpdateRegionSummary();
    }

    private void RefreshAudioDevices()
    {
        var outputs = AudioDeviceEnumerator.GetSystemOutputDevices();
        SystemAudioDeviceComboBox.ItemsSource = outputs;
        SystemAudioDeviceComboBox.SelectedItem = outputs.FirstOrDefault(d =>
            string.Equals(d.Id, _settings.SystemAudioDeviceId, StringComparison.OrdinalIgnoreCase))
            ?? outputs[0];

        var mics = AudioDeviceEnumerator.GetMicrophoneInputDevices();
        MicrophoneDeviceComboBox.ItemsSource = mics;
        MicrophoneDeviceComboBox.SelectedItem = mics.FirstOrDefault(d =>
            string.Equals(d.Id, _settings.MicrophoneDeviceId, StringComparison.OrdinalIgnoreCase))
            ?? mics[0];
    }

    private void ApplySettingsToControls()
    {
        ModeMkvRadio.IsChecked = _settings.OutputMode == RecordingOutputMode.VideoAndAudioMkv;
        ModeMp3Radio.IsChecked = _settings.OutputMode == RecordingOutputMode.AudioOnlyMp3;
        ModeBothRadio.IsChecked = _settings.OutputMode == RecordingOutputMode.BothMkvAndMp3;

        SourceMonitorRadio.IsChecked = _settings.CaptureSource == CaptureSourceType.Monitor;
        SourceAllMonitorsRadio.IsChecked = _settings.CaptureSource == CaptureSourceType.AllMonitors;
        SourceWindowRadio.IsChecked = _settings.CaptureSource == CaptureSourceType.Window;
        SourceRegionRadio.IsChecked = _settings.CaptureSource == CaptureSourceType.CustomRegion;

        SelectComboOption(FpsComboBox, _settings.FrameRate);
        SelectComboOption(QualityComboBox, _settings.Quality);
        SelectComboOption(EncoderComboBox, _settings.VideoEncoder);

        CaptureCursorCheckBox.IsChecked = _settings.CaptureCursor;

        SystemAudioCheckBox.IsChecked = _settings.RecordSystemAudio;
        SystemVolumeSlider.Value = Math.Round(_settings.SystemAudioVolume * 100);
        SystemVolumeText.Text = $"{(int)Math.Round(_settings.SystemAudioVolume * 100)}%";

        MicrophoneCheckBox.IsChecked = _settings.RecordMicrophone;
        MicVolumeSlider.Value = Math.Round(_settings.MicrophoneVolume * 100);
        MicVolumeText.Text = $"{(int)Math.Round(_settings.MicrophoneVolume * 100)}%";

        OutputDirTextBox.Text = _settings.OutputDirectory;
        MinimizeOnCloseCheckBox.IsChecked = _settings.MinimizeToTrayOnClose;
        MinimizeOnRecordCheckBox.IsChecked = _settings.MinimizeToTrayOnRecord;

        StartStopHotkeyComboBox.SelectedItem = GlobalHotkeyService.AvailableStartStopHotkeys.Contains(_settings.StartStopHotkey)
            ? _settings.StartStopHotkey
            : "F9";
        PauseHotkeyComboBox.SelectedItem = GlobalHotkeyService.AvailablePauseResumeHotkeys.Contains(_settings.PauseResumeHotkey)
            ? _settings.PauseResumeHotkey
            : "F10";
    }

    private static void SelectComboOption<T>(ComboBox combo, T target)
    {
        foreach (object item in combo.Items)
        {
            if (item is ComboOption<T> opt && EqualityComparer<T>.Default.Equals(opt.Value, target))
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

        if (ModeMp3Radio.IsChecked == true)
            _settings.OutputMode = RecordingOutputMode.AudioOnlyMp3;
        else if (ModeBothRadio.IsChecked == true)
            _settings.OutputMode = RecordingOutputMode.BothMkvAndMp3;
        else
            _settings.OutputMode = RecordingOutputMode.VideoAndAudioMkv;

        if (SourceAllMonitorsRadio.IsChecked == true)
            _settings.CaptureSource = CaptureSourceType.AllMonitors;
        else if (SourceWindowRadio.IsChecked == true)
            _settings.CaptureSource = CaptureSourceType.Window;
        else if (SourceRegionRadio.IsChecked == true)
            _settings.CaptureSource = CaptureSourceType.CustomRegion;
        else
            _settings.CaptureSource = CaptureSourceType.Monitor;

        if (MonitorComboBox.SelectedItem is MonitorTarget mon)
            _settings.SelectedMonitorDeviceName = mon.DeviceName;

        if (FpsComboBox.SelectedItem is ComboOption<int> fps)
            _settings.FrameRate = fps.Value;
        if (QualityComboBox.SelectedItem is ComboOption<VideoQualityPreset> qual)
            _settings.Quality = qual.Value;
        if (EncoderComboBox.SelectedItem is ComboOption<VideoEncoderChoice> enc)
            _settings.VideoEncoder = enc.Value;

        _settings.CaptureCursor = CaptureCursorCheckBox.IsChecked == true;
        _settings.RecordSystemAudio = SystemAudioCheckBox.IsChecked == true;
        _settings.RecordMicrophone = MicrophoneCheckBox.IsChecked == true;

        if (SystemAudioDeviceComboBox.SelectedItem is AudioDeviceItem sysDev)
            _settings.SystemAudioDeviceId = sysDev.Id;
        if (MicrophoneDeviceComboBox.SelectedItem is AudioDeviceItem micDev)
            _settings.MicrophoneDeviceId = micDev.Id;

        _settings.SystemAudioVolume = (float)(SystemVolumeSlider.Value / 100.0);
        _settings.MicrophoneVolume = (float)(MicVolumeSlider.Value / 100.0);

        _settings.MinimizeToTrayOnClose = MinimizeOnCloseCheckBox.IsChecked == true;
        _settings.MinimizeToTrayOnRecord = MinimizeOnRecordCheckBox.IsChecked == true;

        if (StartStopHotkeyComboBox.SelectedItem is string hk1)
            _settings.StartStopHotkey = hk1;
        if (PauseHotkeyComboBox.SelectedItem is string hk2)
            _settings.PauseResumeHotkey = hk2;

        _settings.Save();
    }

    private void UpdateCaptureSourceVisibility()
    {
        if (_isInitializingUi)
        {
            return;
        }

        bool videoEnabled = _settings.OutputMode != RecordingOutputMode.AudioOnlyMp3;
        VideoConfigCard.Visibility = videoEnabled ? Visibility.Visible : Visibility.Collapsed;

        MonitorRow.Visibility = _settings.CaptureSource == CaptureSourceType.Monitor ? Visibility.Visible : Visibility.Collapsed;
        AllScreensRow.Visibility = _settings.CaptureSource == CaptureSourceType.AllMonitors ? Visibility.Visible : Visibility.Collapsed;
        WindowRow.Visibility = _settings.CaptureSource == CaptureSourceType.Window ? Visibility.Visible : Visibility.Collapsed;
        RegionRow.Visibility = _settings.CaptureSource == CaptureSourceType.CustomRegion ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateRegionSummary()
    {
        PixelRect norm = _settings.CustomRegion.NormalizeForYuv420();
        RegionSummaryText.Text = $"{norm.Width} × {norm.Height} px  @  ({norm.X}, {norm.Y})";
    }

    private void ApplyGlobalHotkeys()
    {
        var (ok1, ok2) = _hotkeyService.RegisterBindings(_settings.StartStopHotkey, _settings.PauseResumeHotkey);
        UpdateButtonLabels();

        if (!ok1 || !ok2)
        {
            ShowWarning("One or more global hotkeys are already in use by another app. Try picking an alternate shortcut below.");
        }
    }

    private void UpdateButtonLabels()
    {
        RecorderState state = _controller.State;
        string hkStart = _settings.StartStopHotkey;
        string hkPause = _settings.PauseResumeHotkey;

        switch (state)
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

                StatusBadgeBorder.Background = new SolidColorBrush(Color.FromRgb(30, 41, 59));
                StatusBadgeText.Text = "SAVING...";
                StatusBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(125, 211, 252));
                SetConfigurationControlsEnabled(false);
                break;

            case RecorderState.Idle:
            default:
                StartStopButton.Content = $"●  Start Recording ({hkStart})";
                StartStopButton.Background = new SolidColorBrush(Color.FromRgb(220, 38, 38));
                StartStopButton.IsEnabled = true;

                PauseResumeButton.Content = $"❚❚  Pause ({hkPause})";
                PauseResumeButton.IsEnabled = false;

                StatusBadgeBorder.Background = new SolidColorBrush(Color.FromRgb(30, 41, 59));
                StatusBadgeText.Text = "READY";
                StatusBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
                ActiveSpecText.Text = _settings.OutputMode switch
                {
                    RecordingOutputMode.AudioOnlyMp3 => "Ready • Audio Only (.mp3)",
                    RecordingOutputMode.BothMkvAndMp3 => "Ready • Video (.mkv) + Audio (.mp3)",
                    _ => "Ready • Video + Audio (.mkv)"
                };
                SystemVuMeter.Value = 0;
                MicVuMeter.Value = 0;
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
        RefreshAudioButton.IsEnabled = enabled;
        BrowseFolderButton.IsEnabled = enabled;
        StartStopHotkeyComboBox.IsEnabled = enabled;
        PauseHotkeyComboBox.IsEnabled = enabled;
    }

    private void OnRecorderStateChanged(RecorderState newState)
    {
        Dispatcher.InvokeAsync(() =>
        {
            UpdateButtonLabels();
            RecordingStatusSnapshot snap = _controller.GetSnapshot();
            _trayService.UpdateState(newState, snap.Elapsed);

            if (newState is RecorderState.Recording or RecorderState.Paused)
            {
                if (!_telemetryTimer.IsEnabled)
                {
                    _telemetryTimer.Start();
                }
            }
            else
            {
                _telemetryTimer.Stop();
            }
        });
    }

    private void TelemetryTimer_Tick(object? sender, EventArgs e)
    {
        RecordingStatusSnapshot snap = _controller.GetSnapshot();
        TimerText.Text = snap.Elapsed.ToString(@"hh\:mm\:ss");
        FileSizeText.Text = FormatBytes(snap.TotalFileBytes);
        ActiveSpecText.Text = snap.ActiveEncoderSummary;

        FramesCountText.Text = _settings.OutputMode == RecordingOutputMode.AudioOnlyMp3
            ? "48 kHz LAME MP3"
            : $"{snap.EncodedFrames:N0} frames encoded";

        SystemVuMeter.Value = Math.Clamp(snap.SystemAudioPeak * 100.0, 0, 100);
        MicVuMeter.Value = Math.Clamp(snap.MicrophonePeak * 100.0, 0, 100);

        if (snap.Warnings.Count > 0)
        {
            ShowWarning(string.Join(" • ", snap.Warnings));
        }

        _trayService.UpdateState(snap.State, snap.Elapsed);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024 * 1024)
        {
            return $"{bytes / 1024.0:F1} KB";
        }
        if (bytes < 1024L * 1024 * 1024)
        {
            return $"{bytes / (1024.0 * 1024.0):F1} MB";
        }
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    private async void StartStopButton_Click(object sender, RoutedEventArgs e)
    {
        await ToggleStartStopAsync();
    }

    private async Task ToggleStartStopAsync()
    {
        if (_controller.State == RecorderState.Stopping)
        {
            return;
        }

        if (_controller.State is RecorderState.Recording or RecorderState.Paused)
        {
            IReadOnlyList<string> savedFiles = await _controller.StopAsync();
            if (savedFiles.Count > 0)
            {
                _lastSavedPrimaryFile = savedFiles[0];
                string names = string.Join("  +  ", savedFiles.Select(Path.GetFileName));
                SavedFileText.Text = names;
                SavedFileBanner.Visibility = Visibility.Visible;

                if (!IsVisible)
                {
                    _trayService.ShowNotification("Recording Saved", names);
                }
            }
            return;
        }

        // Starting a new recording
        SyncControlsToSettings();
        WarningBanner.Visibility = Visibility.Collapsed;
        SavedFileBanner.Visibility = Visibility.Collapsed;

        if (_settings.OutputMode == RecordingOutputMode.AudioOnlyMp3
            && !_settings.RecordSystemAudio
            && !_settings.RecordMicrophone)
        {
            ShowWarning("Enable Desktop Audio or Microphone before starting an Audio-Only (.mp3) recording.");
            return;
        }

        var selectedMonitor = MonitorComboBox.SelectedItem as MonitorTarget;
        var selectedWindow = WindowComboBox.SelectedItem as WindowTarget;

        try
        {
            _controller.Start(_settings, selectedMonitor, selectedWindow);
            TelemetryTimer_Tick(null, EventArgs.Empty);

            if (_settings.MinimizeToTrayOnRecord && IsVisible)
            {
                Hide();
                _trayService.ShowMinimizedHintOnce(_settings.StartStopHotkey);
            }
        }
        catch (Exception ex)
        {
            ShowWarning(ex.Message);
            MessageBox.Show(this, ex.Message, "Could Not Start Recording", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void PauseResumeButton_Click(object sender, RoutedEventArgs e)
    {
        _controller.TogglePause();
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
            // Brief settle delay so main window leaves DWM frame before overlay opens
            Thread.Sleep(120);
        }

        try
        {
            var picker = new RegionPickerWindow();
            if (picker.ShowDialog() == true && picker.SelectedRegion is { } region)
            {
                _settings.CustomRegion = region;
                _settings.Save();
                UpdateRegionSummary();
            }
        }
        finally
        {
            if (wasVisible)
            {
                RestoreFromTray();
            }
        }
    }

    private void OutputModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isInitializingUi) return;
        SyncControlsToSettings();
        UpdateCaptureSourceVisibility();
        UpdateButtonLabels();
    }

    private void CaptureSourceRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isInitializingUi) return;
        if (SourceWindowRadio.IsChecked == true)
        {
            RefreshCaptureTargets();
        }
        SyncControlsToSettings();
        UpdateCaptureSourceVisibility();
    }

    private void MonitorComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SyncControlsToSettings();
    }

    private void VideoSetting_Changed(object sender, SelectionChangedEventArgs e)
    {
        SyncControlsToSettings();
    }

    private void VideoCheck_Changed(object sender, RoutedEventArgs e)
    {
        SyncControlsToSettings();
    }

    private void AudioCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializingUi) return;
        SyncControlsToSettings();
        SystemAudioDeviceComboBox.IsEnabled = SystemAudioCheckBox.IsChecked == true;
        MicrophoneDeviceComboBox.IsEnabled = MicrophoneCheckBox.IsChecked == true;
    }

    private void AudioDevice_Changed(object sender, SelectionChangedEventArgs e)
    {
        SyncControlsToSettings();
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SystemVolumeText is not null)
        {
            SystemVolumeText.Text = $"{(int)Math.Round(SystemVolumeSlider.Value)}%";
        }
        if (MicVolumeText is not null)
        {
            MicVolumeText.Text = $"{(int)Math.Round(MicVolumeSlider.Value)}%";
        }

        if (_isInitializingUi) return;

        SyncControlsToSettings();
        _controller.UpdateLiveVolumes(_settings.SystemAudioVolume, _settings.MicrophoneVolume);
    }

    private void RefreshTargetsButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshCaptureTargets();
    }

    private void RefreshAudioButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshAudioDevices();
    }

    private void BrowseFolderButton_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new Forms.FolderBrowserDialog
        {
            Description = "Choose folder to save MKV and MP3 recordings",
            SelectedPath = Directory.Exists(_settings.OutputDirectory)
                ? _settings.OutputDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            ShowNewFolderButton = true
        };

        if (dialog.ShowDialog() == Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            _settings.OutputDirectory = dialog.SelectedPath;
            OutputDirTextBox.Text = dialog.SelectedPath;
            _settings.Save();
        }
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        OpenOutputDirectory();
    }

    private void OpenOutputDirectory()
    {
        try
        {
            Directory.CreateDirectory(_settings.OutputDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = _settings.OutputDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ShowWarning($"Could not open folder: {ex.Message}");
        }
    }

    private void PlayLastFileButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_lastSavedPrimaryFile) && File.Exists(_lastSavedPrimaryFile))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = _lastSavedPrimaryFile,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                ShowWarning($"Could not launch media player: {ex.Message}");
            }
        }
    }

    private void ShowLastFileButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_lastSavedPrimaryFile) && File.Exists(_lastSavedPrimaryFile))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{_lastSavedPrimaryFile}\"",
                    UseShellExecute = true
                });
            }
            catch
            {
                OpenOutputDirectory();
            }
        }
    }

    private void Hotkey_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializingUi) return;
        WarningBanner.Visibility = Visibility.Collapsed;
        SyncControlsToSettings();
        ApplyGlobalHotkeys();
    }

    private void BehaviorCheck_Changed(object sender, RoutedEventArgs e)
    {
        SyncControlsToSettings();
    }

    private void HideToTrayButton_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        _trayService.ShowMinimizedHintOnce(_settings.StartStopHotkey);
    }

    private void RestoreFromTray()
    {
        if (!IsVisible)
        {
            Show();
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
    }

    private async void RequestExplicitExitAsync()
    {
        _isExplicitExit = true;
        if (_controller.State is RecorderState.Recording or RecorderState.Paused)
        {
            await _controller.StopAsync();
        }
        Close();
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isExplicitExit && _settings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            _trayService.ShowMinimizedHintOnce(_settings.StartStopHotkey);
            return;
        }

        if (_controller.State is RecorderState.Recording or RecorderState.Paused)
        {
            e.Cancel = true;
            _isExplicitExit = true;
            await _controller.StopAsync();
            Close();
            return;
        }

        _telemetryTimer.Stop();
        _hotkeyService.Dispose();
        _trayService.Dispose();
        _controller.Dispose();
    }
}
