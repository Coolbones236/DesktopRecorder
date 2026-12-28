using System.ComponentModel;
using System.Runtime.CompilerServices;
using DesktopRecorder.Audio;
using DesktopRecorder.Capture;
using DesktopRecorder.Encoding;
using DesktopRecorder.Models;
using DesktopRecorder.Services;

namespace DesktopRecorder.ViewModels;

public sealed record OptionItem<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// Presentation and session-orchestration ViewModel separating recording state, device discovery,
/// countdown management, error/salvage reporting, and debounced persistence from the WPF View.
/// </summary>
public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly RecordingSettings _settings;
    private readonly RecordingSessionController _controller = new();
    private readonly SettingsSaveDebouncer _saveDebouncer;

    private CancellationTokenSource? _countdownCts;
    private IReadOnlyList<MonitorTarget> _monitors = [];
    private IReadOnlyList<WindowTarget> _windows = [];
    private IReadOnlyList<AudioDeviceItem> _systemAudioDevices = [];
    private IReadOnlyList<AudioDeviceItem> _microphoneDevices = [];

    private MonitorTarget? _selectedMonitor;
    private WindowTarget? _selectedWindow;
    private AudioDeviceItem? _selectedSystemAudioDevice;
    private AudioDeviceItem? _selectedMicrophoneDevice;

    private string _allScreensSummary = string.Empty;
    private string? _lastSavedPrimaryFile;
    private bool _disposed;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<RecorderState>? StateChanged;
    public event Action<string>? WarningRaised;
    public event Action<RecordingStopResult>? RecordingCompleted;

    public RecordingSettings Settings => _settings;
    public RecorderState State => _controller.State;
    public bool IsAudioPreviewActive => _controller.IsAudioPreviewActive;
    public bool IsCountingDown => _countdownCts is not null;
    public string? LastSavedPrimaryFile => _lastSavedPrimaryFile;

    public IReadOnlyList<OptionItem<int>> FpsOptions { get; } =
    [
        new(24, "24 FPS"),
        new(30, "30 FPS"),
        new(60, "60 FPS")
    ];

    public IReadOnlyList<OptionItem<OutputResolutionLimit>> ResolutionOptions { get; } =
    [
        new(OutputResolutionLimit.Native, "Native (100%)"),
        new(OutputResolutionLimit.Max1080p, "1080p Max"),
        new(OutputResolutionLimit.Max720p, "720p Max")
    ];

    public IReadOnlyList<OptionItem<VideoQualityPreset>> QualityOptions { get; } =
    [
        new(VideoQualityPreset.High, "High (320 kbps MP3 / CRF 18)"),
        new(VideoQualityPreset.Balanced, "Balanced (192 kbps MP3 / CRF 22)"),
        new(VideoQualityPreset.Lightweight, "Lightweight (128 kbps MP3 / CRF 27)")
    ];

    public IReadOnlyList<OptionItem<VideoEncoderChoice>> EncoderOptions { get; } =
    [
        new(VideoEncoderChoice.CpuX264, "CPU H.264 (Ryzen AI 9 Safe)"),
        new(VideoEncoderChoice.CpuHevc, "CPU H.265 (HEVC)"),
        new(VideoEncoderChoice.MediaFoundationH264, "MediaFoundation H.264"),
        new(VideoEncoderChoice.AmdAmfH264, "AMD AMF H.264 (Fallback)")
    ];

    public IReadOnlyList<MonitorTarget> Monitors
    {
        get => _monitors;
        private set => SetField(ref _monitors, value);
    }

    public IReadOnlyList<WindowTarget> Windows
    {
        get => _windows;
        private set => SetField(ref _windows, value);
    }

    public IReadOnlyList<AudioDeviceItem> SystemAudioDevices
    {
        get => _systemAudioDevices;
        private set => SetField(ref _systemAudioDevices, value);
    }

    public IReadOnlyList<AudioDeviceItem> MicrophoneDevices
    {
        get => _microphoneDevices;
        private set => SetField(ref _microphoneDevices, value);
    }

    public MonitorTarget? SelectedMonitor
    {
        get => _selectedMonitor;
        set
        {
            if (SetField(ref _selectedMonitor, value) && value is not null)
            {
                _settings.SelectedMonitorDeviceName = value.DeviceName;
                ScheduleSettingsSave();
            }
        }
    }

    public WindowTarget? SelectedWindow
    {
        get => _selectedWindow;
        set => SetField(ref _selectedWindow, value);
    }

    public AudioDeviceItem? SelectedSystemAudioDevice
    {
        get => _selectedSystemAudioDevice;
        set
        {
            if (SetField(ref _selectedSystemAudioDevice, value))
            {
                _settings.SystemAudioDeviceId = value?.Id;
                ScheduleSettingsSave();
                RestartAudioPreviewIfActive();
            }
        }
    }

    public AudioDeviceItem? SelectedMicrophoneDevice
    {
        get => _selectedMicrophoneDevice;
        set
        {
            if (SetField(ref _selectedMicrophoneDevice, value))
            {
                _settings.MicrophoneDeviceId = value?.Id;
                ScheduleSettingsSave();
                RestartAudioPreviewIfActive();
            }
        }
    }

    public string AllScreensSummary
    {
        get => _allScreensSummary;
        private set => SetField(ref _allScreensSummary, value);
    }

    public MainViewModel()
    {
        _settings = RecordingSettings.Load();
        _saveDebouncer = new SettingsSaveDebouncer(() => _settings.Save(), debounceMs: 400);

        _controller.StateChanged += s => StateChanged?.Invoke(s);
        _controller.LowDiskAutoStopRequested += msg =>
        {
            WarningRaised?.Invoke(msg);
            _ = StopRecordingAsync();
        };
        _controller.RecordingStoppedOnFailure += result =>
        {
            if (result.SavedFiles.Count > 0)
            {
                _lastSavedPrimaryFile = result.SavedFiles[0];
            }
            RecordingCompleted?.Invoke(result);
        };

        RefreshCaptureTargets();
        RefreshAudioDevices();
    }

    public void ScheduleSettingsSave() => _saveDebouncer.ScheduleSave();

    public void FlushSettingsNow() => _saveDebouncer.FlushNow();

    public void RefreshCaptureTargets()
    {
        var monitors = CaptureTargetEnumerator.GetMonitors();
        Monitors = monitors;

        SelectedMonitor = monitors.FirstOrDefault(m =>
            string.Equals(m.DeviceName, _settings.SelectedMonitorDeviceName, StringComparison.OrdinalIgnoreCase))
            ?? monitors.FirstOrDefault();

        PixelRect virtualBounds = CaptureTargetEnumerator.GetVirtualScreenBounds();
        AllScreensSummary = $"Combined Virtual Desktop: {virtualBounds.Width}×{virtualBounds.Height} ({monitors.Count} display{(monitors.Count == 1 ? "" : "s")})";

        nint previousWindowHandle = _selectedWindow?.Handle ?? nint.Zero;
        var windows = CaptureTargetEnumerator.GetCapturableWindows(excludeCurrentProcess: true);
        Windows = windows;
        SelectedWindow = windows.FirstOrDefault(w => w.Handle == previousWindowHandle)
            ?? windows.FirstOrDefault();
    }

    public void RefreshAudioDevices()
    {
        var outputs = AudioDeviceEnumerator.GetSystemOutputDevices();
        SystemAudioDevices = outputs;
        _selectedSystemAudioDevice = outputs.FirstOrDefault(d =>
            string.Equals(d.Id, _settings.SystemAudioDeviceId, StringComparison.OrdinalIgnoreCase))
            ?? outputs[0];
        OnPropertyChanged(nameof(SelectedSystemAudioDevice));

        var mics = AudioDeviceEnumerator.GetMicrophoneInputDevices();
        MicrophoneDevices = mics;
        _selectedMicrophoneDevice = mics.FirstOrDefault(d =>
            string.Equals(d.Id, _settings.MicrophoneDeviceId, StringComparison.OrdinalIgnoreCase))
            ?? mics[0];
        OnPropertyChanged(nameof(SelectedMicrophoneDevice));
    }

    public void UpdateVolumesLive(float systemVol, float micVol)
    {
        _settings.SystemAudioVolume = Math.Clamp(systemVol, 0f, 2f);
        _settings.MicrophoneVolume = Math.Clamp(micVol, 0f, 2f);
        _controller.UpdateLiveVolumes(_settings.SystemAudioVolume, _settings.MicrophoneVolume);
        // Debounced disk write so dragging sliders never hammers the SSD
        _saveDebouncer.ScheduleSave();
    }

    public void ToggleAudioPreview()
    {
        if (_controller.State != RecorderState.Idle)
        {
            return;
        }

        if (_controller.IsAudioPreviewActive)
        {
            _controller.StopAudioPreview();
        }
        else
        {
            if (!_settings.RecordSystemAudio && !_settings.RecordMicrophone)
            {
                WarningRaised?.Invoke("Enable Desktop Audio or Microphone first to test live audio levels.");
                return;
            }
            _controller.StartAudioPreview(_settings);
        }
    }

    public void StopAudioPreviewIfActive()
    {
        if (_controller.IsAudioPreviewActive)
        {
            _controller.StopAudioPreview();
        }
    }

    public void RestartAudioPreviewIfActive()
    {
        if (_controller.IsAudioPreviewActive)
        {
            _controller.StartAudioPreview(_settings);
        }
    }

    public (float SystemPeak, float MicPeak) GetPreviewLevels() => _controller.GetPreviewAudioLevels();

    public RecordingStatusSnapshot GetSnapshot() => _controller.GetSnapshot();

    public void CancelCountdownIfActive() => _countdownCts?.Cancel();

    public async Task<bool> RunCountdownAsync(Action<int> onSecondTick)
    {
        _countdownCts = new CancellationTokenSource();
        CancellationToken token = _countdownCts.Token;

        try
        {
            for (int sec = 3; sec >= 1; sec--)
            {
                onSecondTick(sec);
                await Task.Delay(1000, token);
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            _countdownCts.Dispose();
            _countdownCts = null;
        }
    }

    public void StartRecordingNow()
    {
        _saveDebouncer.FlushNow();
        StopAudioPreviewIfActive();

        if (_settings.OutputMode == RecordingOutputMode.AudioOnlyMp3
            && !_settings.RecordSystemAudio
            && !_settings.RecordMicrophone)
        {
            throw new InvalidOperationException("Enable Desktop Audio or Microphone before starting an Audio-Only (.mp3) recording.");
        }

        _controller.Start(_settings, _selectedMonitor, _selectedWindow);
    }

    public async Task<RecordingStopResult> StopRecordingAsync()
    {
        RecordingStopResult result = await _controller.StopAsync();
        if (result.SavedFiles.Count > 0)
        {
            _lastSavedPrimaryFile = result.SavedFiles[0];
        }
        RecordingCompleted?.Invoke(result);
        return result;
    }

    public void TogglePause() => _controller.TogglePause();

    /// <summary>
    /// Synchronously flushes settings and finalizes any in-progress recording or save before Windows logs off or shuts down.
    /// </summary>
    public void HandleSystemShutdown()
    {
        _countdownCts?.Cancel();
        _saveDebouncer.FlushNow();
        _controller.StopAudioPreview();
        _controller.StopBlockingForShutdown(TimeSpan.FromSeconds(5));
    }

    public static string FormatBytes(long bytes)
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

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        _countdownCts?.Cancel();
        _saveDebouncer.Dispose();
        _controller.Dispose();
    }
}
