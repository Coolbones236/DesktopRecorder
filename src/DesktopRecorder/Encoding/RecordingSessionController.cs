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

public sealed record RecordingStopResult(
    bool IsSuccess,
    bool HadFatalError,
    string? ErrorMessage,
    IReadOnlyList<string> SavedFiles);

public sealed record RecordingStatusSnapshot(
    RecorderState State,
    TimeSpan Elapsed,
    long EncodedFrames,
    long DroppedFrames,
    long TotalFileBytes,
    long AvailableDiskBytes,
    float SystemAudioPeak,
    float MicrophonePeak,
    string ActiveEncoderSummary,
    PixelRect? ActiveCaptureRegion,
    IReadOnlyList<string> OutputFiles,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Coordinates ring-buffered parallel screen capture + encoding, desktop + microphone audio mixing,
/// multi-track MKV / MP3 generation, low-disk-space protection, and fail-safe emergency stop/finalization.
/// Deduplicates concurrent StopAsync() / Dispose() / OS shutdown calls so an in-progress save is never corrupted.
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
    private Task<RecordingStopResult>? _activeStopTask;
    private readonly Stopwatch _sessionClock = new();

    private readonly List<string> _currentOutputFiles = [];
    private readonly List<string> _currentWarnings = [];
    private string _activeEncoderSummary = string.Empty;
    private string? _outputDriveRoot;
    private PixelRect? _activeCustomRegion;
    private int _activeFrameRate = 30;
    private bool _separateAudioTracksActive;
    private bool _windowFallbackWarningEmitted;
    private bool _lowDiskWarningEmitted;
    private int _criticalDiskStopFired;
    private int _sessionCleanupExecuted;
    private string? _latchedFatalError;
    private long _lastCheckedFreeDiskBytes = -1;
    private long _lastDiskCheckTick;

    private RecorderState _state = RecorderState.Idle;
    private bool _disposed;

    public RecorderState State => _state;
    public bool IsAudioPreviewActive => _previewAudioMixer is not null;
    public RecordingStopResult LastStopResult { get; private set; } = new(true, false, null, []);

    public event Action<RecorderState>? StateChanged;
    public event Action<string>? LowDiskAutoStopRequested;

    /// <summary>
    /// Raised when an unrecoverable capture, encoder, or audio write error forces the active recording to stop
    /// and salvage whatever data was written so far.
    /// </summary>
    public event Action<RecordingStopResult>? RecordingStoppedOnFailure;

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
            _windowFallbackWarningEmitted = false;
            _lowDiskWarningEmitted = false;
            _criticalDiskStopFired = 0;
            _sessionCleanupExecuted = 0;
            _latchedFatalError = null;
            _activeStopTask = null;
            _activeCustomRegion = null;
            _activeFrameRate = Math.Clamp(settings.FrameRate, 10, 60);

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
                        settings.HighlightMouseClicks,
                        settings.IsolateWindowCapture);

                    if (_screenCapturer.FellBackToScreenWindowCapture && windowHandle != nint.Zero)
                    {
                        _windowFallbackWarningEmitted = true;
                        AddWarningThreadSafe("Window capture is using screen-area mode; popups or overlapping windows on top may appear in the video.");
                    }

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
                        _activeFrameRate,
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
                    int kbps = settings.Quality switch
                    {
                        VideoQualityPreset.High => 320,
                        VideoQualityPreset.Balanced => 192,
                        _ => 128
                    };
                    _activeEncoderSummary = $"MP3 Audio ({kbps} kbps • 48 kHz Stereo)";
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
                _audioMixer.DeviceHotSwapped += AddWarningThreadSafe;
                _audioMixer.AudioWriteFailed += ex => TriggerEmergencyStopOnFailure($"Audio encoding/disk write failed: {ex.Message}");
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
                    _captureProducerThread = new Thread(() => RunVideoCaptureProducerLoop(_activeFrameRate, _videoCts.Token))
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
                _ = CleanupActiveResourcesAndFinalize(finalVideoPts: null);
                SetState(RecorderState.Idle);
                throw;
            }
        }
    }

    /// <summary>
    /// Latches the first fatal mid-recording error and initiates an asynchronous emergency stop &amp; salvage finalization,
    /// firing <see cref="RecordingStoppedOnFailure"/> when complete so the UI and System Tray notify the user immediately.
    /// </summary>
    private void TriggerEmergencyStopOnFailure(string fatalMessage)
    {
        if (Interlocked.CompareExchange(ref _latchedFatalError, fatalMessage, null) is not null)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            RecordingStopResult result = await StopAsync();
            RecordingStoppedOnFailure?.Invoke(result);
        });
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
        catch { }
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
    /// High-priority capture thread: computes each frame's exact wall-clock PTS index and queues it into
    /// the 3-slot ring buffer so dropped frames during system stalls never shorten video relative to audio.
    /// </summary>
    private void RunVideoCaptureProducerLoop(int fps, CancellationToken token)
    {
        long lastQueuedPts = -1;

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
                long wallClockPts = (long)Math.Floor(elapsedSec * fps);

                if (wallClockPts <= lastQueuedPts)
                {
                    double nextFrameSec = (lastQueuedPts + 1) / (double)fps;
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

                bool capturedNew = capturer.CaptureFrame();
                if (!_windowFallbackWarningEmitted && capturer.FellBackToScreenWindowCapture)
                {
                    _windowFallbackWarningEmitted = true;
                    AddWarningThreadSafe("Target window declined isolated PrintWindow rendering; switched to screen-area capture (overlapping windows may appear).");
                }

                bool hasPixels = capturedNew || lastQueuedPts < 0;
                ring.EnqueueFrame(capturer.BufferPtr, wallClockPts, hasPixels);
                lastQueuedPts = wallClockPts;
            }
        }
        catch (Exception ex)
        {
            TriggerEmergencyStopOnFailure($"Screen capture crashed: {ex.Message}");
        }
        finally
        {
            _frameRingBuffer?.CompleteAdding();
        }
    }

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
                        out long ptsIndex,
                        out bool isRepeatOnly))
                {
                    try
                    {
                        if (!isRepeatOnly)
                        {
                            writer.WriteVideoFrameBgra(bgraPtr, ring.Stride, ptsIndex);
                        }
                        else
                        {
                            writer.RepeatLastVideoFrame(ptsIndex);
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
            TriggerEmergencyStopOnFailure($"Video encoder crashed: {ex.Message}");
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

    /// <summary>
    /// Stops the active session and finalizes all output files.
    /// If a stop operation is already in progress, returns and awaits the exact same in-flight stop task
    /// so exiting or clicking Stop twice never races against file finalization.
    /// </summary>
    public Task<RecordingStopResult> StopAsync()
    {
        lock (_stateLock)
        {
            if (_activeStopTask is not null)
            {
                return _activeStopTask;
            }

            if (_state == RecorderState.Idle)
            {
                return Task.FromResult(LastStopResult);
            }

            _sessionClock.Stop();
            long finalTargetPts = Math.Max(0, (long)Math.Floor(_sessionClock.Elapsed.TotalSeconds * _activeFrameRate) - 1);
            SetState(RecorderState.Stopping);

            _activeStopTask = Task.Run(() => ExecuteStopAndFinalize(finalTargetPts));
            return _activeStopTask;
        }
    }

    /// <summary>
    /// Blocks safely up to <paramref name="timeout"/> during Windows logoff/shutdown or explicit disposal
    /// so any active or currently-saving recording finishes writing its container trailer cleanly.
    /// </summary>
    public RecordingStopResult StopBlockingForShutdown(TimeSpan timeout)
    {
        Task<RecordingStopResult>? taskToWait = null;

        lock (_stateLock)
        {
            if (_state is RecorderState.Recording or RecorderState.Paused || _activeStopTask is not null)
            {
                taskToWait = StopAsync();
            }
        }

        if (taskToWait is not null)
        {
            try
            {
                taskToWait.Wait(timeout);
                if (taskToWait.IsCompletedSuccessfully)
                {
                    return taskToWait.Result;
                }
            }
            catch
            {
                // Timeout or aggregate exception during OS shutdown
            }
        }

        return LastStopResult;
    }

    private RecordingStopResult ExecuteStopAndFinalize(long finalTargetPts)
    {
        List<string> finalizeErrors = CleanupActiveResourcesAndFinalize(finalTargetPts);

        lock (_stateLock)
        {
            _activeCustomRegion = null;

            var salvagedFiles = _currentOutputFiles
                .Where(f =>
                {
                    try { return File.Exists(f) && new FileInfo(f).Length > 0; }
                    catch { return false; }
                })
                .ToList();

            var allErrors = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(_latchedFatalError))
            {
                allErrors.Add(_latchedFatalError);
            }
            allErrors.AddRange(finalizeErrors);

            bool hadError = allErrors.Count > 0;
            string? combinedError = hadError ? string.Join(" ", allErrors) : null;
            bool isSuccess = !hadError && salvagedFiles.Count > 0;

            LastStopResult = new RecordingStopResult(
                IsSuccess: isSuccess,
                HadFatalError: hadError,
                ErrorMessage: combinedError,
                SavedFiles: salvagedFiles);

            _activeStopTask = null;
            SetState(RecorderState.Idle);
            return LastStopResult;
        }
    }

    private List<string> CleanupActiveResourcesAndFinalize(long? finalVideoPts)
    {
        var errors = new List<string>();

        // Ensure cleanup/finalization runs at most once per recording session
        if (Interlocked.Exchange(ref _sessionCleanupExecuted, 1) != 0)
        {
            return errors;
        }

        // 1. Stop capture & encoder threads first so all queued frames drain cleanly into MkvMediaWriter
        try
        {
            if (_videoCts is not null)
            {
                _videoCts.Cancel();
                if (_captureProducerThread is not null && Thread.CurrentThread != _captureProducerThread)
                {
                    _captureProducerThread.Join(TimeSpan.FromSeconds(2));
                }
                _frameRingBuffer?.CompleteAdding();
                if (_encodeConsumerThread is not null && Thread.CurrentThread != _encodeConsumerThread)
                {
                    _encodeConsumerThread.Join(TimeSpan.FromSeconds(4));
                }
                _videoCts.Dispose();
                _videoCts = null;
                _captureProducerThread = null;
                _encodeConsumerThread = null;
            }
        }
        catch (Exception ex)
        {
            errors.Add($"Error stopping video threads: {ex.Message}");
        }

        // 2. Stop audio mixer before finalizing containers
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
        catch (Exception ex)
        {
            errors.Add($"Error stopping audio capture: {ex.Message}");
        }

        // 3. Finalize MKV container and surface any flush/trailer/IO error
        if (_mkvWriter is not null)
        {
            try
            {
                _mkvWriter.FinalizeFile(finalVideoPts);
            }
            catch (Exception ex)
            {
                errors.Add($"Failed finalizing MKV recording: {ex.Message}");
            }
            finally
            {
                try { _mkvWriter.Dispose(); } catch { }
                _mkvWriter = null;
            }
        }

        // 4. Finalize MP3 file and surface any flush/trailer/IO error
        if (_mp3Writer is not null)
        {
            try
            {
                _mp3Writer.FinalizeFile();
            }
            catch (Exception ex)
            {
                errors.Add($"Failed finalizing MP3 recording: {ex.Message}");
            }
            finally
            {
                try { _mp3Writer.Dispose(); } catch { }
                _mp3Writer = null;
            }
        }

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

        return errors;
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
            _frameRingBuffer?.DroppedFrames ?? 0,
            totalBytes,
            _lastCheckedFreeDiskBytes,
            _audioMixer?.SystemPeakLevel ?? _previewAudioMixer?.SystemPeakLevel ?? 0f,
            _audioMixer?.MicrophonePeakLevel ?? _previewAudioMixer?.MicrophonePeakLevel ?? 0f,
            _activeEncoderSummary,
            customReg,
            files,
            warnings);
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
        StopBlockingForShutdown(TimeSpan.FromSeconds(5));
        _ = CleanupActiveResourcesAndFinalize(finalVideoPts: null);
    }
}
