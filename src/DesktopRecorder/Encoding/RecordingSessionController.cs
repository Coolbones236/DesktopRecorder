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
    long AvailableDiskBytes,
    float SystemAudioPeak,
    float MicrophonePeak,
    string ActiveEncoderSummary,
    PixelRect? ActiveCaptureRegion,
    IReadOnlyList<string> OutputFiles,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Coordinates ring-buffered parallel screen capture + encoding, desktop + microphone audio mixing
/// (with hot-plug recovery &amp; pre-record monitoring), multi-track MKV / MP3 generation, and low-disk-space protection.
/// </summary>
public sealed class RecordingSessionController : IDisposable
{
    private const long DiskWarningThresholdBytes = 1024L * 1024 * 1024; // 1 GB
    private const long DiskCriticalStopThresholdBytes = 200L * 1024 * 1024; // 200 MB

    private readonly object _stateLock = new();

    private GdiScreenCapturer? _screenCapturer;
    private VideoFrameRingBuffer? _frameRingBuffer;
    private AudioCaptureMixer? _audioMixer;
    private AudioCaptureMixer? _previewAudioMixer;
    private MkvMediaWriter? _mkvWriter;
    private Mp3AudioWriter? _mp3Writer;

    private CancellationTokenSource? _videoCts;
    private Thread? _captureProducerThread;
    private Thread? _encodeConsumerThread;
    private readonly Stopwatch _sessionClock = new();

    private readonly List<string> _currentOutputFiles = [];
    private readonly List<string> _currentWarnings = [];
    private string _activeEncoderSummary = string.Empty;
    private string? _outputDriveRoot;
    private PixelRect? _activeCustomRegion;
    private bool _separateAudioTracksActive;
    private bool _lowDiskWarningEmitted;
    private int _criticalDiskStopFired;
    private long _lastCheckedFreeDiskBytes = -1;
    private long _lastDiskCheckTick;

    private RecorderState _state = RecorderState.Idle;
    private bool _disposed;

    public RecorderState State => _state;
    public bool IsAudioPreviewActive => _previewAudioMixer is not null;
    public IReadOnlyList<string> LastCompletedFiles { get; private set; } = [];

    public event Action<RecorderState>? StateChanged;
    public event Action<string>? ErrorOccurred;
    public event Action<string>? LowDiskAutoStopRequested;

    public void StartAudioPreview(RecordingSettings settings)
    {
        lock (_stateLock)
        {
            if (_disposed || _state != RecorderState.Idle)
            {
                return;
            }

            StopAudioPreviewInternal();

            if (!settings.RecordSystemAudio && !settings.RecordMicrophone)
            {
                return;
            }

            _previewAudioMixer = new AudioCaptureMixer(
                settings.RecordSystemAudio,
                settings.SystemAudioDeviceId,
                settings.SystemAudioVolume,
                settings.RecordMicrophone,
                settings.MicrophoneDeviceId,
                settings.MicrophoneVolume);

            _previewAudioMixer.Start();
        }
    }

    public void StopAudioPreview()
    {
        lock (_stateLock)
        {
            StopAudioPreviewInternal();
        }
    }

    private void StopAudioPreviewInternal()
    {
        if (_previewAudioMixer is not null)
        {
            try { _previewAudioMixer.Stop(); } catch { }
            try { _previewAudioMixer.Dispose(); } catch { }
            _previewAudioMixer = null;
        }
    }

    public (float SystemPeak, float MicPeak) GetPreviewAudioLevels()
    {
        var preview = _previewAudioMixer;
        if (preview is null)
        {
            return (0f, 0f);
        }
        return (preview.SystemPeakLevel, preview.MicrophonePeakLevel);
    }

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

            StopAudioPreviewInternal();

            _currentOutputFiles.Clear();
            _currentWarnings.Clear();
            _sessionClock.Reset();
            _lowDiskWarningEmitted = false;
            _criticalDiskStopFired = 0;
            _activeCustomRegion = null;

            Directory.CreateDirectory(settings.OutputDirectory);
            _outputDriveRoot = Path.GetPathRoot(Path.GetFullPath(settings.OutputDirectory));

            long initialFree = QueryFreeDiskBytes(_outputDriveRoot);
            _lastCheckedFreeDiskBytes = initialFree;
            _lastDiskCheckTick = Stopwatch.GetTimestamp();

            if (initialFree > 0 && initialFree < DiskCriticalStopThresholdBytes)
            {
                throw new IOException("Less than 200 MB of free disk space remains on the target drive. Please free space or pick another output folder.");
            }

            string timestamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");

            bool recordVideo = settings.OutputMode is RecordingOutputMode.VideoAndAudioMkv or RecordingOutputMode.BothMkvAndMp3;
            bool recordMp3 = settings.OutputMode is RecordingOutputMode.AudioOnlyMp3 or RecordingOutputMode.BothMkvAndMp3;
            _separateAudioTracksActive = recordVideo && settings.SeparateAudioTracksInMkv;

            try
            {
                if (recordVideo)
                {
                    (PixelRect region, nint windowHandle) = ResolveCaptureGeometry(settings, selectedMonitor, selectedWindow);
                    _screenCapturer = new GdiScreenCapturer(
                        region,
                        settings.CaptureCursor,
                        windowHandle,
                        settings.HighlightMouseClicks);

                    if (settings.CaptureSource == CaptureSourceType.CustomRegion)
                    {
                        _activeCustomRegion = new PixelRect(region.X, region.Y, _screenCapturer.Width, _screenCapturer.Height);
                    }

                    _frameRingBuffer = new VideoFrameRingBuffer(_screenCapturer.Stride, _screenCapturer.Height);

                    string mkvPath = Path.Combine(settings.OutputDirectory, $"Recording_{timestamp}.mkv");
                    _mkvWriter = new MkvMediaWriter(
                        mkvPath,
                        _screenCapturer.Width,
                        _screenCapturer.Height,
                        settings.FrameRate,
                        settings.VideoEncoder,
                        settings.Quality,
                        settings.ResolutionLimit,
                        _separateAudioTracksActive);

                    _currentOutputFiles.Add(mkvPath);
                    string scaleNote = (_mkvWriter.SourceWidth != _mkvWriter.Width || _mkvWriter.SourceHeight != _mkvWriter.Height)
                        ? $"{_mkvWriter.SourceWidth}×{_mkvWriter.SourceHeight} → {_mkvWriter.Width}×{_mkvWriter.Height}"
                        : $"{_mkvWriter.Width}×{_mkvWriter.Height}";
                    string trackNote = _mkvWriter.AudioTrackCount > 1 ? " • 3 Audio Tracks" : "";
                    _activeEncoderSummary = $"{scaleNote} @ {_mkvWriter.FrameRate}fps ({_mkvWriter.ActiveVideoEncoderName}{trackNote})";

                    if (!string.IsNullOrWhiteSpace(_mkvWriter.FallbackNotice))
                    {
                        AddWarningThreadSafe(_mkvWriter.FallbackNotice);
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
                _audioMixer.DeviceHotSwapped += msg => AddWarningThreadSafe(msg);
                _audioMixer.Start();

                foreach (string w in _audioMixer.StartupWarnings)
                {
                    AddWarningThreadSafe(w);
                }

                _sessionClock.Start();
                SetState(RecorderState.Recording);

                if (recordVideo)
                {
                    _videoCts = new CancellationTokenSource();
                    _encodeConsumerThread = new Thread(() => RunVideoEncodeConsumerLoop(_videoCts.Token))
                    {
                        IsBackground = true,
                        Priority = ThreadPriority.Normal,
                        Name = "VideoEncodeConsumerThread"
                    };
                    _captureProducerThread = new Thread(() => RunVideoCaptureProducerLoop(settings.FrameRate, _videoCts.Token))
                    {
                        IsBackground = true,
                        Priority = ThreadPriority.AboveNormal,
                        Name = "VideoCaptureProducerThread"
                    };

                    _encodeConsumerThread.Start();
                    _captureProducerThread.Start();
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

    private void AddWarningThreadSafe(string warning)
    {
        lock (_stateLock)
        {
            if (!_currentWarnings.Contains(warning))
            {
                if (_currentWarnings.Count >= 4)
                {
                    _currentWarnings.RemoveAt(0);
                }
                _currentWarnings.Add(warning);
            }
        }
    }

    private static long QueryFreeDiskBytes(string? driveRoot)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(driveRoot))
            {
                var drive = new DriveInfo(driveRoot);
                if (drive.IsReady)
                {
                    return drive.AvailableFreeSpace;
                }
            }
        }
        catch
        {
            // Network share or virtual drive without DriveInfo telemetry
        }
        return -1;
    }

    private void CheckDiskSpacePeriodically()
    {
        long now = Stopwatch.GetTimestamp();
        if ((now - _lastDiskCheckTick) / (double)Stopwatch.Frequency < 3.0)
        {
            return;
        }

        _lastDiskCheckTick = now;
        long freeBytes = QueryFreeDiskBytes(_outputDriveRoot);
        _lastCheckedFreeDiskBytes = freeBytes;

        if (freeBytes <= 0)
        {
            return;
        }

        if (freeBytes < DiskCriticalStopThresholdBytes)
        {
            if (Interlocked.Exchange(ref _criticalDiskStopFired, 1) == 0)
            {
                string msg = "Disk space fell below 200 MB — automatically stopping and saving recording safely.";
                AddWarningThreadSafe(msg);
                LowDiskAutoStopRequested?.Invoke(msg);
            }
        }
        else if (freeBytes < DiskWarningThresholdBytes && !_lowDiskWarningEmitted)
        {
            _lowDiskWarningEmitted = true;
            AddWarningThreadSafe($"Low disk space warning: {freeBytes / (1024 * 1024)} MB remaining on target drive.");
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

    private void OnAudioSamplesAvailable(
        float[] mixedInterleaved,
        float[] systemInterleaved,
        float[] micInterleaved,
        int frameCount)
    {
        CheckDiskSpacePeriodically();

        int sampleLen = frameCount * AudioCaptureMixer.OutputChannels;
        ReadOnlySpan<float> mixSpan = mixedInterleaved.AsSpan(0, sampleLen);

        if (_mkvWriter is not null)
        {
            if (_separateAudioTracksActive)
            {
                _mkvWriter.WriteAudioSamples(
                    mixSpan,
                    frameCount,
                    systemInterleaved.AsSpan(0, sampleLen),
                    micInterleaved.AsSpan(0, sampleLen));
            }
            else
            {
                _mkvWriter.WriteAudioSamples(mixSpan, frameCount);
            }
        }

        _mp3Writer?.WriteAudioSamples(mixSpan, frameCount);
    }

    /// <summary>
    /// High-priority capture thread: grabs desktop/window/region BGRA frames on an exact CFR wall-clock schedule
    /// into the 3-slot ring buffer without ever waiting on H.264/HEVC encoding or disk flushes.
    /// </summary>
    private void RunVideoCaptureProducerLoop(int fps, CancellationToken token)
    {
        long capturedFrames = 0;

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
                long dueFrames = targetFrames - capturedFrames;

                if (dueFrames <= 0)
                {
                    double nextFrameSec = capturedFrames / (double)fps;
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

                var capturer = _screenCapturer;
                var ring = _frameRingBuffer;
                if (capturer is null || ring is null)
                {
                    break;
                }

                int framesToWrite = (int)Math.Clamp(dueFrames, 1, 5);
                bool capturedNew = capturer.CaptureFrame();
                bool hasPixels = capturedNew || capturedFrames == 0;

                ring.EnqueueFrame(capturer.BufferPtr, framesToWrite, hasPixels);

                capturedFrames += framesToWrite;
                if (dueFrames > 5)
                {
                    capturedFrames = targetFrames;
                }
            }
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"Screen capture error: {ex.Message}");
        }
        finally
        {
            _frameRingBuffer?.CompleteAdding();
        }
    }

    /// <summary>
    /// Dedicated encoder consumer thread: pulls BGRA frames from the 3-slot ring buffer, converts/downscales to YUV, and encodes to MKV.
    /// </summary>
    private void RunVideoEncodeConsumerLoop(CancellationToken token)
    {
        try
        {
            var ring = _frameRingBuffer;
            var writer = _mkvWriter;
            if (ring is null || writer is null)
            {
                return;
            }

            while (true)
            {
                if (ring.TryWaitAndAcquireReadSlot(
                        timeoutMs: 50,
                        out int slotIdx,
                        out nint bgraPtr,
                        out int repeatCount,
                        out bool isRepeatOnly))
                {
                    try
                    {
                        if (!isRepeatOnly)
                        {
                            writer.WriteVideoFrameBgra(bgraPtr, ring.Stride, repeatCount);
                        }
                        else
                        {
                            for (int i = 0; i < repeatCount; i++)
                            {
                                writer.RepeatLastVideoFrame();
                            }
                        }
                    }
                    finally
                    {
                        ring.ReleaseReadSlot(slotIdx);
                    }
                }
                else if (token.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"Video encoder error: {ex.Message}");
        }
    }

    public void UpdateLiveVolumes(float systemVolume, float microphoneVolume)
    {
        if (_audioMixer is not null)
        {
            _audioMixer.SystemAudioVolume = systemVolume;
            _audioMixer.MicrophoneVolume = microphoneVolume;
        }
        if (_previewAudioMixer is not null)
        {
            _previewAudioMixer.SystemAudioVolume = systemVolume;
            _previewAudioMixer.MicrophoneVolume = microphoneVolume;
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
            _activeCustomRegion = null;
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
        PixelRect? customReg;

        lock (_stateLock)
        {
            files = _currentOutputFiles.ToArray();
            warnings = _currentWarnings.ToArray();
            customReg = _activeCustomRegion;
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
            catch { }
        }

        return new RecordingStatusSnapshot(
            _state,
            _sessionClock.Elapsed,
            _mkvWriter?.EncodedVideoFrames ?? 0,
            totalBytes,
            _lastCheckedFreeDiskBytes,
            _audioMixer?.SystemPeakLevel ?? _previewAudioMixer?.SystemPeakLevel ?? 0f,
            _audioMixer?.MicrophonePeakLevel ?? _previewAudioMixer?.MicrophonePeakLevel ?? 0f,
            _activeEncoderSummary,
            customReg,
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
                _captureProducerThread?.Join(TimeSpan.FromSeconds(2));
                _frameRingBuffer?.CompleteAdding();
                _encodeConsumerThread?.Join(TimeSpan.FromSeconds(3));
                _videoCts.Dispose();
                _videoCts = null;
                _captureProducerThread = null;
                _encodeConsumerThread = null;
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
            _frameRingBuffer?.Dispose();
            _frameRingBuffer = null;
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
        StopAudioPreviewInternal();
        CleanupActiveResources();
    }
}
