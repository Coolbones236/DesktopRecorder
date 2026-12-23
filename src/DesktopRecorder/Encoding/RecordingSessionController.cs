using System.Diagnostics;
using DesktopRecorder.Audio;
using DesktopRecorder.Capture;
using DesktopRecorder.Models;

namespace DesktopRecorder.Encoding;

public enum RecorderState
{
    Idle,
    Recording,
    Paused,
    Stopping
}

public sealed record RecordingStatusSnapshot(
    RecorderState State,
    TimeSpan Elapsed,
    long EncodedFrames,
    long TotalFileBytes,
    float SystemAudioPeak,
    float MicrophonePeak,
    string ActiveEncoderSummary,
    IReadOnlyList<string> OutputFiles,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Coordinates synchronized screen capture, desktop + microphone audio mixing,
/// and real-time MKV and/or MP3 output generation with pause/resume support.
/// </summary>
public sealed class RecordingSessionController : IDisposable
{
    private readonly object _stateLock = new();

    private GdiScreenCapturer? _screenCapturer;
    private AudioCaptureMixer? _audioMixer;
    private MkvMediaWriter? _mkvWriter;
    private Mp3AudioWriter? _mp3Writer;

    private CancellationTokenSource? _videoCts;
    private Thread? _videoThread;
    private readonly Stopwatch _sessionClock = new();

    private readonly List<string> _currentOutputFiles = [];
    private readonly List<string> _currentWarnings = [];
    private string _activeEncoderSummary = string.Empty;
    private RecorderState _state = RecorderState.Idle;
    private bool _disposed;

    public RecorderState State => _state;
    public IReadOnlyList<string> LastCompletedFiles { get; private set; } = [];

    public event Action<RecorderState>? StateChanged;
    public event Action<string>? ErrorOccurred;

    public void Start(
        RecordingSettings settings,
        MonitorTarget? selectedMonitor,
        WindowTarget? selectedWindow)
    {
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_state != RecorderState.Idle)
            {
                throw new InvalidOperationException("A recording session is already active.");
            }

            _currentOutputFiles.Clear();
            _currentWarnings.Clear();
            _sessionClock.Reset();

            Directory.CreateDirectory(settings.OutputDirectory);
            string timestamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");

            bool recordVideo = settings.OutputMode is RecordingOutputMode.VideoAndAudioMkv or RecordingOutputMode.BothMkvAndMp3;
            bool recordMp3 = settings.OutputMode is RecordingOutputMode.AudioOnlyMp3 or RecordingOutputMode.BothMkvAndMp3;

            try
            {
                if (recordVideo)
                {
                    (PixelRect region, nint windowHandle) = ResolveCaptureGeometry(settings, selectedMonitor, selectedWindow);
                    _screenCapturer = new GdiScreenCapturer(region, settings.CaptureCursor, windowHandle);

                    string mkvPath = Path.Combine(settings.OutputDirectory, $"Recording_{timestamp}.mkv");
                    _mkvWriter = new MkvMediaWriter(
                        mkvPath,
                        _screenCapturer.Width,
                        _screenCapturer.Height,
                        settings.FrameRate,
                        settings.VideoEncoder,
                        settings.Quality);

                    _currentOutputFiles.Add(mkvPath);
                    _activeEncoderSummary = $"{_mkvWriter.Width}×{_mkvWriter.Height} @ {_mkvWriter.FrameRate}fps ({_mkvWriter.ActiveVideoEncoderName})";

                    if (!string.IsNullOrWhiteSpace(_mkvWriter.FallbackNotice))
                    {
                        _currentWarnings.Add(_mkvWriter.FallbackNotice);
                    }
                }
                else
                {
                    _activeEncoderSummary = "MP3 Audio (48 kHz Stereo)";
                }

                if (recordMp3)
                {
                    string prefix = recordVideo ? "Recording" : "Audio";
                    string mp3Path = Path.Combine(settings.OutputDirectory, $"{prefix}_{timestamp}.mp3");
                    _mp3Writer = new Mp3AudioWriter(mp3Path, settings.Quality);
                    _currentOutputFiles.Add(mp3Path);
                }

                _audioMixer = new AudioCaptureMixer(
                    settings.RecordSystemAudio,
                    settings.SystemAudioDeviceId,
                    settings.SystemAudioVolume,
                    settings.RecordMicrophone,
                    settings.MicrophoneDeviceId,
                    settings.MicrophoneVolume);

                _audioMixer.AudioSamplesAvailable += OnAudioSamplesAvailable;
                _audioMixer.Start();

                if (_audioMixer.StartupWarnings.Count > 0)
                {
                    _currentWarnings.AddRange(_audioMixer.StartupWarnings);
                }

                _sessionClock.Start();
                SetState(RecorderState.Recording);

                if (recordVideo)
                {
                    _videoCts = new CancellationTokenSource();
                    _videoThread = new Thread(() => RunVideoCaptureLoop(settings.FrameRate, _videoCts.Token))
                    {
                        IsBackground = true,
                        Priority = ThreadPriority.AboveNormal,
                        Name = "VideoCaptureEncodeThread"
                    };
                    _videoThread.Start();
                }
            }
            catch
            {
                CleanupActiveResources();
                SetState(RecorderState.Idle);
                throw;
            }
        }
    }

    private static (PixelRect Region, nint WindowHandle) ResolveCaptureGeometry(
        RecordingSettings settings,
        MonitorTarget? selectedMonitor,
        WindowTarget? selectedWindow)
    {
        switch (settings.CaptureSource)
        {
            case CaptureSourceType.AllMonitors:
                return (CaptureTargetEnumerator.GetVirtualScreenBounds(), nint.Zero);

            case CaptureSourceType.Window:
                if (selectedWindow is null)
                {
                    throw new InvalidOperationException("Please select a target window to record.");
                }
                PixelRect winBounds = CaptureTargetEnumerator.GetWindowBounds(selectedWindow.Handle);
                if (!winBounds.IsValid)
                {
                    winBounds = selectedWindow.Bounds;
                }
                if (!winBounds.IsValid)
                {
                    throw new InvalidOperationException("The selected window is minimized or no longer available.");
                }
                return (winBounds, selectedWindow.Handle);

            case CaptureSourceType.CustomRegion:
                if (!settings.CustomRegion.IsValid)
                {
                    throw new InvalidOperationException("Please select a valid custom screen region (at least 32×32 pixels).");
                }
                return (settings.CustomRegion, nint.Zero);

            case CaptureSourceType.Monitor:
            default:
                if (selectedMonitor is not null && selectedMonitor.Bounds.IsValid)
                {
                    return (selectedMonitor.Bounds, nint.Zero);
                }
                var monitors = CaptureTargetEnumerator.GetMonitors();
                if (monitors.Count > 0)
                {
                    return (monitors[0].Bounds, nint.Zero);
                }
                return (CaptureTargetEnumerator.GetVirtualScreenBounds(), nint.Zero);
        }
    }

    private void OnAudioSamplesAvailable(float[] interleavedStereo, int frameCount)
    {
        int sampleLen = frameCount * AudioCaptureMixer.OutputChannels;
        ReadOnlySpan<float> span = interleavedStereo.AsSpan(0, sampleLen);

        _mkvWriter?.WriteAudioSamples(span, frameCount);
        _mp3Writer?.WriteAudioSamples(span, frameCount);
    }

    private void RunVideoCaptureLoop(int fps, CancellationToken token)
    {
        long emittedFrames = 0;

        try
        {
            while (!token.IsCancellationRequested)
            {
                if (_state == RecorderState.Paused)
                {
                    Thread.Sleep(15);
                    continue;
                }

                double elapsedSec = _sessionClock.Elapsed.TotalSeconds;
                long targetFrames = (long)Math.Floor(elapsedSec * fps) + 1;
                long dueFrames = targetFrames - emittedFrames;

                if (dueFrames <= 0)
                {
                    double nextFrameSec = emittedFrames / (double)fps;
                    int sleepMs = (int)Math.Floor((nextFrameSec - elapsedSec) * 1000.0);
                    if (sleepMs > 2)
                    {
                        Thread.Sleep(Math.Min(sleepMs - 1, 15));
                    }
                    else
                    {
                        Thread.SpinWait(200);
                    }
                    continue;
                }

                if (_screenCapturer is null || _mkvWriter is null)
                {
                    break;
                }

                int framesToWrite = (int)Math.Clamp(dueFrames, 1, 5);
                bool capturedNew = _screenCapturer.CaptureFrame();

                if (capturedNew || emittedFrames == 0)
                {
                    _mkvWriter.WriteVideoFrameBgra(_screenCapturer.BufferPtr, _screenCapturer.Stride, framesToWrite);
                }
                else
                {
                    for (int i = 0; i < framesToWrite; i++)
                    {
                        _mkvWriter.RepeatLastVideoFrame();
                    }
                }

                emittedFrames += framesToWrite;
                // Keep pace cleanly if the PC was suspended or heavily stalled for several seconds
                if (dueFrames > 5)
                {
                    emittedFrames = targetFrames;
                }
            }
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"Video capture error: {ex.Message}");
        }
    }

    public void UpdateLiveVolumes(float systemVolume, float microphoneVolume)
    {
        if (_audioMixer is not null)
        {
            _audioMixer.SystemAudioVolume = systemVolume;
            _audioMixer.MicrophoneVolume = microphoneVolume;
        }
    }

    public void Pause()
    {
        lock (_stateLock)
        {
            if (_state != RecorderState.Recording)
            {
                return;
            }

            _sessionClock.Stop();
            _audioMixer?.SetPaused(true);
            SetState(RecorderState.Paused);
        }
    }

    public void Resume()
    {
        lock (_stateLock)
        {
            if (_state != RecorderState.Paused)
            {
                return;
            }

            _audioMixer?.SetPaused(false);
            _sessionClock.Start();
            SetState(RecorderState.Recording);
        }
    }

    public void TogglePause()
    {
        if (_state == RecorderState.Recording)
        {
            Pause();
        }
        else if (_state == RecorderState.Paused)
        {
            Resume();
        }
    }

    public async Task<IReadOnlyList<string>> StopAsync()
    {
        lock (_stateLock)
        {
            if (_state is RecorderState.Idle or RecorderState.Stopping)
            {
                return LastCompletedFiles;
            }

            _sessionClock.Stop();
            SetState(RecorderState.Stopping);
        }

        await Task.Run(() =>
        {
            CleanupActiveResources();
        });

        lock (_stateLock)
        {
            LastCompletedFiles = _currentOutputFiles.ToList();
            SetState(RecorderState.Idle);
            return LastCompletedFiles;
        }
    }

    public RecordingStatusSnapshot GetSnapshot()
    {
        long totalBytes = 0;
        string[] files;
        string[] warnings;

        lock (_stateLock)
        {
            files = _currentOutputFiles.ToArray();
            warnings = _currentWarnings.ToArray();
        }

        foreach (string path in files)
        {
            try
            {
                if (File.Exists(path))
                {
                    totalBytes += new FileInfo(path).Length;
                }
            }
            catch
            {
                // Ignore transient file info access
            }
        }

        return new RecordingStatusSnapshot(
            _state,
            _sessionClock.Elapsed,
            _mkvWriter?.EncodedVideoFrames ?? 0,
            totalBytes,
            _audioMixer?.SystemPeakLevel ?? 0f,
            _audioMixer?.MicrophonePeakLevel ?? 0f,
            _activeEncoderSummary,
            files,
            warnings);
    }

    private void CleanupActiveResources()
    {
        try
        {
            if (_videoCts is not null)
            {
                _videoCts.Cancel();
                _videoThread?.Join(TimeSpan.FromSeconds(3));
                _videoCts.Dispose();
                _videoCts = null;
                _videoThread = null;
            }
        }
        catch { }

        try
        {
            if (_audioMixer is not null)
            {
                _audioMixer.AudioSamplesAvailable -= OnAudioSamplesAvailable;
                _audioMixer.Stop();
                _audioMixer.Dispose();
                _audioMixer = null;
            }
        }
        catch { }

        try
        {
            _mkvWriter?.FinalizeFile();
            _mkvWriter?.Dispose();
            _mkvWriter = null;
        }
        catch { }

        try
        {
            _mp3Writer?.FinalizeFile();
            _mp3Writer?.Dispose();
            _mp3Writer = null;
        }
        catch { }

        try
        {
            _screenCapturer?.Dispose();
            _screenCapturer = null;
        }
        catch { }
    }

    private void SetState(RecorderState newState)
    {
        _state = newState;
        StateChanged?.Invoke(newState);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        CleanupActiveResources();
    }
}
