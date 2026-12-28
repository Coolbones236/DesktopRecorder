using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

#pragma warning disable CS0618 // WasapiLoopbackCapture and WasapiCapture remain the cross-Windows 10/11 standard APIs in NAudio

namespace DesktopRecorder.Audio;

/// <summary>
/// Downmixes 3+ channel audio (Quad 4.0, 5.0, 5.1, 6.1, 7.1, and custom WAVEFORMATEXTENSIBLE speaker masks)
/// into 2-channel stereo using ITU-R BS.775 coefficients.
/// </summary>
public sealed class MultiChannelToStereoSampleProvider : ISampleProvider
{
    private const int SPEAKER_FRONT_LEFT = 0x1;
    private const int SPEAKER_FRONT_RIGHT = 0x2;
    private const int SPEAKER_FRONT_CENTER = 0x4;
    private const int SPEAKER_LOW_FREQUENCY = 0x8;
    private const int SPEAKER_BACK_LEFT = 0x10;
    private const int SPEAKER_BACK_RIGHT = 0x20;
    private const int SPEAKER_FRONT_LEFT_OF_CENTER = 0x40;
    private const int SPEAKER_FRONT_RIGHT_OF_CENTER = 0x80;
    private const int SPEAKER_BACK_CENTER = 0x100;
    private const int SPEAKER_SIDE_LEFT = 0x200;
    private const int SPEAKER_SIDE_RIGHT = 0x400;

    private readonly ISampleProvider _source;
    private readonly int _sourceChannels;
    private readonly (float Left, float Right)[] _weights;
    private float[] _sourceBuffer = [];

    public WaveFormat WaveFormat { get; }

    public MultiChannelToStereoSampleProvider(ISampleProvider source)
    {
        _source = source;
        _sourceChannels = source.WaveFormat.Channels;
        if (_sourceChannels < 3)
        {
            throw new ArgumentException("Source must have at least 3 channels.", nameof(source));
        }

        _weights = BuildChannelWeights(source.WaveFormat);
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);
    }

    private static (float Left, float Right)[] BuildChannelWeights(WaveFormat format)
    {
        int channels = format.Channels;

        // If WAVEFORMATEXTENSIBLE specifies an explicit speaker bitmask matching the channel count, map each bit directly
        if (format is WaveFormatExtensible ext && (int)ext.ChannelMask != 0)
        {
            var maskWeights = TryBuildFromSpeakerMask((int)ext.ChannelMask, channels);
            if (maskWeights is not null)
            {
                return maskWeights;
            }
        }

        // Standard ITU-R / SMPTE channel layouts by channel count
        const float c = 0.70710678f; // -3 dB power-preserving pan
        return channels switch
        {
            // 3.0: FL, FR, FC
            3 => [(1f, 0f), (0f, 1f), (c, c)],

            // 4.0 Quadraphonic: FL, FR, BL, BR (Ch2 is Rear-Left, NOT Center!)
            4 => [(1f, 0f), (0f, 1f), (c, 0f), (0f, c)],

            // 5.0: FL, FR, FC, BL, BR
            5 => [(1f, 0f), (0f, 1f), (c, c), (c, 0f), (0f, c)],

            // 5.1: FL, FR, FC, LFE, BL, BR
            6 => [(1f, 0f), (0f, 1f), (c, c), (0f, 0f), (c, 0f), (0f, c)],

            // 6.1: FL, FR, FC, LFE, BC, SL, SR
            7 => [(1f, 0f), (0f, 1f), (c, c), (0f, 0f), (0.5f, 0.5f), (c, 0f), (0f, c)],

            // 7.1: FL, FR, FC, LFE, BL, BR, SL, SR (includes both rear AND side channels)
            8 => [(1f, 0f), (0f, 1f), (c, c), (0f, 0f), (c, 0f), (0f, c), (c, 0f), (0f, c)],

            _ => BuildFallbackWeights(channels)
        };
    }

    private static (float Left, float Right)[]? TryBuildFromSpeakerMask(int mask, int channels)
    {
        var list = new List<(float Left, float Right)>(channels);
        const float c = 0.70710678f;

        for (int bit = 0; bit < 31 && list.Count < channels; bit++)
        {
            int flag = 1 << bit;
            if ((mask & flag) == 0)
            {
                continue;
            }

            (float l, float r) = flag switch
            {
                SPEAKER_FRONT_LEFT => (1f, 0f),
                SPEAKER_FRONT_RIGHT => (0f, 1f),
                SPEAKER_FRONT_CENTER => (c, c),
                SPEAKER_LOW_FREQUENCY => (0f, 0f),
                SPEAKER_BACK_LEFT => (c, 0f),
                SPEAKER_BACK_RIGHT => (0f, c),
                SPEAKER_FRONT_LEFT_OF_CENTER => (0.85f, 0.15f),
                SPEAKER_FRONT_RIGHT_OF_CENTER => (0.15f, 0.85f),
                SPEAKER_BACK_CENTER => (0.5f, 0.5f),
                SPEAKER_SIDE_LEFT => (c, 0f),
                SPEAKER_SIDE_RIGHT => (0f, c),
                _ => ((list.Count & 1) == 0 ? (0.5f, 0f) : (0f, 0.5f))
            };
            list.Add((l, r));
        }

        return list.Count == channels ? list.ToArray() : null;
    }

    private static (float Left, float Right)[] BuildFallbackWeights(int channels)
    {
        var weights = new (float Left, float Right)[channels];
        weights[0] = (1f, 0f);
        weights[1] = (0f, 1f);
        for (int i = 2; i < channels; i++)
        {
            weights[i] = (i & 1) == 0 ? (0.5f, 0f) : (0f, 0.5f);
        }
        return weights;
    }

    public int Read(Span<float> buffer)
    {
        int stereoFramesRequested = buffer.Length / 2;
        int sourceSamplesNeeded = stereoFramesRequested * _sourceChannels;

        if (_sourceBuffer.Length < sourceSamplesNeeded)
        {
            _sourceBuffer = new float[sourceSamplesNeeded];
        }

        int sourceRead = _source.Read(_sourceBuffer.AsSpan(0, sourceSamplesNeeded));
        int framesRead = sourceRead / _sourceChannels;

        for (int f = 0; f < framesRead; f++)
        {
            int srcBase = f * _sourceChannels;
            float left = 0f;
            float right = 0f;

            for (int ch = 0; ch < _sourceChannels; ch++)
            {
                float sample = _sourceBuffer[srcBase + ch];
                var (lw, rw) = _weights[ch];
                left += sample * lw;
                right += sample * rw;
            }

            buffer[f * 2] = left;
            buffer[f * 2 + 1] = right;
        }

        return framesRead * 2;
    }
}

/// <summary>
/// Delegate receiving mixed stereo samples plus isolated desktop and microphone stereo tracks (all 48 kHz interleaved float32).
/// </summary>
public delegate void AudioMixChunkHandler(
    float[] mixedInterleaved,
    float[] systemInterleaved,
    float[] micInterleaved,
    int frameCount);

/// <summary>
/// Captures Windows Desktop Audio (WASAPI Loopback) and/or Microphone (WASAPI Capture),
/// normalizes both to 48 kHz Stereo IEEE Float32, compensates for hardware audio clock drift over long recordings,
/// recovers across headset hot-plugs without lock-order inversions, and surfaces downstream write errors immediately.
/// </summary>
public sealed class AudioCaptureMixer : IDisposable
{
    public const int OutputSampleRate = 48000;
    public const int OutputChannels = 2;

    private readonly object _deviceLock = new();
    private readonly bool _enableSystemAudio;
    private readonly string? _systemDeviceId;
    private readonly bool _enableMicrophone;
    private readonly string? _microphoneDeviceId;

    private MMDeviceEnumerator? _watcherEnumerator;
    private MMDeviceNotificationClient? _endpointWatcher;

    private MMDevice? _systemDevice;
    private string? _activeSystemDeviceId;
    private WasapiLoopbackCapture? _systemCapture;
    private BufferedWaveProvider? _systemBuffer;
    private ISampleProvider? _systemSampleProvider;
    private readonly DriftCompensatedStereoQueue _systemDriftQueue = new();

    private MMDevice? _micDevice;
    private string? _activeMicDeviceId;
    private WasapiCapture? _micCapture;
    private BufferedWaveProvider? _micBuffer;
    private ISampleProvider? _micSampleProvider;
    private readonly DriftCompensatedStereoQueue _micDriftQueue = new();

    private CancellationTokenSource? _cts;
    private Thread? _mixThread;

    private volatile bool _pendingSystemReconnect;
    private volatile bool _pendingMicReconnect;
    private long _lastReconnectRequestTicks;
    private int _clearBuffersRequested;

    private volatile bool _isPaused;
    private volatile float _systemVolume = 1.0f;
    private volatile float _micVolume = 1.0f;
    private volatile float _systemPeakLevel;
    private volatile float _micPeakLevel;
    private bool _disposed;

    public List<string> StartupWarnings { get; } = [];

    public float SystemAudioVolume
    {
        get => _systemVolume;
        set => _systemVolume = Math.Clamp(value, 0f, 2f);
    }

    public float MicrophoneVolume
    {
        get => _micVolume;
        set => _micVolume = Math.Clamp(value, 0f, 2f);
    }

    public float SystemPeakLevel => _systemPeakLevel;
    public float MicrophonePeakLevel => _micPeakLevel;

    public event AudioMixChunkHandler? AudioSamplesAvailable;
    public event Action<string>? DeviceHotSwapped;
    public event Action<Exception>? AudioWriteFailed;

    public AudioCaptureMixer(
        bool enableSystemAudio,
        string? systemDeviceId,
        float systemVolume,
        bool enableMicrophone,
        string? microphoneDeviceId,
        float microphoneVolume)
    {
        _enableSystemAudio = enableSystemAudio;
        _systemDeviceId = systemDeviceId;
        _systemVolume = Math.Clamp(systemVolume, 0f, 2f);

        _enableMicrophone = enableMicrophone;
        _microphoneDeviceId = microphoneDeviceId;
        _micVolume = Math.Clamp(microphoneVolume, 0f, 2f);
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_deviceLock)
        {
            if (_enableSystemAudio)
            {
                InitializeSystemLoopback(isReconnect: false);
            }

            if (_enableMicrophone)
            {
                InitializeMicrophone(isReconnect: false);
            }

            RegisterHotPlugWatcher();
        }

        _cts = new CancellationTokenSource();
        _mixThread = new Thread(() => RunWallClockMixLoop(_cts.Token))
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "AudioCaptureMixerThread"
        };
        _mixThread.Start();
    }

    private void RegisterHotPlugWatcher()
    {
        try
        {
            _watcherEnumerator = new MMDeviceEnumerator();
            _endpointWatcher = _watcherEnumerator.CreateNotificationClient(false);

            _endpointWatcher.DefaultDeviceChanged += (_, e) =>
            {
                if (e.Role is not (Role.Multimedia or Role.Console))
                {
                    return;
                }

                if (e.Flow == DataFlow.Render && _enableSystemAudio && string.IsNullOrWhiteSpace(_systemDeviceId))
                {
                    Interlocked.Exchange(ref _lastReconnectRequestTicks, Stopwatch.GetTimestamp());
                    _pendingSystemReconnect = true;
                }
                else if (e.Flow == DataFlow.Capture && _enableMicrophone && string.IsNullOrWhiteSpace(_microphoneDeviceId))
                {
                    Interlocked.Exchange(ref _lastReconnectRequestTicks, Stopwatch.GetTimestamp());
                    _pendingMicReconnect = true;
                }
            };

            void HandleEndpointChanged(string? changedId)
            {
                if (string.IsNullOrWhiteSpace(changedId))
                {
                    return;
                }

                if (_enableSystemAudio && string.Equals(changedId, _activeSystemDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Exchange(ref _lastReconnectRequestTicks, Stopwatch.GetTimestamp());
                    _pendingSystemReconnect = true;
                }
                if (_enableMicrophone && string.Equals(changedId, _activeMicDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Exchange(ref _lastReconnectRequestTicks, Stopwatch.GetTimestamp());
                    _pendingMicReconnect = true;
                }
            }

            _endpointWatcher.DeviceStateChanged += (_, e) => HandleEndpointChanged(e.DeviceId);
            _endpointWatcher.DeviceRemoved += (_, e) => HandleEndpointChanged(e.DeviceId);
        }
        catch
        {
            // Non-fatal if Windows Audio Endpoint Notification service is restricted
        }
    }

    private void UnregisterHotPlugWatcher()
    {
        try { _endpointWatcher?.Dispose(); } catch { }
        try { _watcherEnumerator?.Dispose(); } catch { }
        _endpointWatcher = null;
        _watcherEnumerator = null;
    }

    /// <summary>
    /// Must be called inside <see cref="_deviceLock"/>. Returns an optional notification message to raise AFTER releasing the lock.
    /// </summary>
    private string? InitializeSystemLoopback(bool isReconnect)
    {
        CleanupSystemCapture();

        try
        {
            _systemDevice = AudioDeviceEnumerator.ResolveDevice(DataFlow.Render, _systemDeviceId);
            if (_systemDevice is null)
            {
                if (!isReconnect)
                {
                    StartupWarnings.Add("No active speaker/headphone output device found; desktop audio will be silent.");
                }
                return null;
            }

            _activeSystemDeviceId = _systemDevice.ID;
            string friendlyName = _systemDevice.FriendlyName;

            _systemCapture = new WasapiLoopbackCapture(_systemDevice);
            var localBuffer = new BufferedWaveProvider(_systemCapture.WaveFormat)
            {
                DiscardOnBufferOverflow = true,
                ReadFully = false // Read only actual captured bytes so DriftCompensatedStereoQueue tracks true hardware clock rate
            };
            _systemBuffer = localBuffer;
            _systemSampleProvider = BuildNormalized48kStereoChain(localBuffer);
            _systemDriftQueue.Clear();

            _systemCapture.DataAvailable += (_, e) =>
            {
                if (!_isPaused && e.BytesRecorded > 0)
                {
                    localBuffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
                }
            };

            _systemCapture.RecordingStopped += (_, e) =>
            {
                if (e.Exception is not null && !_disposed)
                {
                    Interlocked.Exchange(ref _lastReconnectRequestTicks, Stopwatch.GetTimestamp());
                    _pendingSystemReconnect = true;
                }
            };

            _systemCapture.StartRecording();
            return isReconnect ? $"Desktop audio automatically switched to '{friendlyName}'." : null;
        }
        catch (Exception ex)
        {
            if (!isReconnect)
            {
                StartupWarnings.Add($"Desktop audio unavailable: {ex.Message}");
            }
            CleanupSystemCapture();
            return null;
        }
    }

    /// <summary>
    /// Must be called inside <see cref="_deviceLock"/>. Returns an optional notification message to raise AFTER releasing the lock.
    /// </summary>
    private string? InitializeMicrophone(bool isReconnect)
    {
        CleanupMicCapture();

        try
        {
            _micDevice = AudioDeviceEnumerator.ResolveDevice(DataFlow.Capture, _microphoneDeviceId);
            if (_micDevice is null)
            {
                if (!isReconnect)
                {
                    StartupWarnings.Add("No active microphone found; recording without mic input.");
                }
                return null;
            }

            _activeMicDeviceId = _micDevice.ID;
            string friendlyName = _micDevice.FriendlyName;

            _micCapture = new WasapiCapture(_micDevice, useEventSync: true, audioBufferMillisecondsLength: 30);
            var localBuffer = new BufferedWaveProvider(_micCapture.WaveFormat)
            {
                DiscardOnBufferOverflow = true,
                ReadFully = false
            };
            _micBuffer = localBuffer;
            _micSampleProvider = BuildNormalized48kStereoChain(localBuffer);
            _micDriftQueue.Clear();

            _micCapture.DataAvailable += (_, e) =>
            {
                if (!_isPaused && e.BytesRecorded > 0)
                {
                    localBuffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
                }
            };

            _micCapture.RecordingStopped += (_, e) =>
            {
                if (e.Exception is not null && !_disposed)
                {
                    Interlocked.Exchange(ref _lastReconnectRequestTicks, Stopwatch.GetTimestamp());
                    _pendingMicReconnect = true;
                }
            };

            _micCapture.StartRecording();
            return isReconnect ? $"Microphone automatically switched to '{friendlyName}'." : null;
        }
        catch (Exception ex)
        {
            if (!isReconnect)
            {
                StartupWarnings.Add($"Microphone unavailable: {ex.Message}");
            }
            CleanupMicCapture();
            return null;
        }
    }

    public static ISampleProvider BuildNormalized48kStereoChain(IWaveProvider rawProvider)
    {
        ISampleProvider provider = rawProvider.ToSampleProvider();

        int channels = provider.WaveFormat.Channels;
        if (channels == 1)
        {
            provider = new MonoToStereoSampleProvider(provider);
        }
        else if (channels > 2)
        {
            provider = new MultiChannelToStereoSampleProvider(provider);
        }

        if (provider.WaveFormat.SampleRate != OutputSampleRate)
        {
            provider = new WdlResamplingSampleProvider(provider, OutputSampleRate);
        }

        return provider;
    }

    /// <summary>
    /// Lock-free pause toggle: avoids acquiring <see cref="_deviceLock"/> while caller holds controller state lock,
    /// preventing AB-BA deadlocks with background audio endpoint hot-swap notifications.
    /// </summary>
    public void SetPaused(bool paused)
    {
        if (_isPaused == paused)
        {
            return;
        }

        _isPaused = paused;
        Interlocked.Exchange(ref _clearBuffersRequested, 1);

        if (paused)
        {
            _systemPeakLevel = 0f;
            _micPeakLevel = 0f;
        }
    }

    private void ProcessPendingHotPlugReconnects()
    {
        if (!_pendingSystemReconnect && !_pendingMicReconnect)
        {
            return;
        }

        long reqTicks = Interlocked.Read(ref _lastReconnectRequestTicks);
        double ageSec = (Stopwatch.GetTimestamp() - reqTicks) / (double)Stopwatch.Frequency;
        if (ageSec < 0.45)
        {
            return;
        }

        string? sysNotice = null;
        string? micNotice = null;

        lock (_deviceLock)
        {
            if (_disposed)
            {
                return;
            }

            if (_pendingSystemReconnect)
            {
                _pendingSystemReconnect = false;
                sysNotice = InitializeSystemLoopback(isReconnect: true);
            }

            if (_pendingMicReconnect)
            {
                _pendingMicReconnect = false;
                micNotice = InitializeMicrophone(isReconnect: true);
            }
        }

        // Always raise events OUTSIDE _deviceLock so subscribers acquiring controller locks can never deadlock!
        if (sysNotice is not null)
        {
            DeviceHotSwapped?.Invoke(sysNotice);
        }
        if (micNotice is not null)
        {
            DeviceHotSwapped?.Invoke(micNotice);
        }
    }

    private static bool DrainAvailableIntoDriftQueue(
        BufferedWaveProvider? rawBuffer,
        ISampleProvider? normalizedStereoProvider,
        DriftCompensatedStereoQueue driftQueue,
        float[] drainScratch)
    {
        if (rawBuffer is null || normalizedStereoProvider is null || rawBuffer.BufferedBytes <= 0)
        {
            return false;
        }

        bool pushedAny = false;
        while (rawBuffer.BufferedBytes > 0)
        {
            int samplesRead = normalizedStereoProvider.Read(drainScratch);
            if (samplesRead < OutputChannels)
            {
                break;
            }

            int framesRead = samplesRead / OutputChannels;
            driftQueue.EnqueueInterleaved(drainScratch.AsSpan(0, framesRead * OutputChannels), framesRead);
            pushedAny = true;
        }

        return pushedAny;
    }

    private void RunWallClockMixLoop(CancellationToken token)
    {
        const int chunkFrames = 960; // 20 ms at 48,000 Hz
        const int maxFramesPerTick = chunkFrames * 4;

        float[] drainScratch = new float[4096 * OutputChannels];
        float[] sysTemp = new float[maxFramesPerTick * OutputChannels];
        float[] micTemp = new float[maxFramesPerTick * OutputChannels];
        float[] sysGained = new float[maxFramesPerTick * OutputChannels];
        float[] micGained = new float[maxFramesPerTick * OutputChannels];
        float[] mixOut = new float[maxFramesPerTick * OutputChannels];

        var activeClock = Stopwatch.StartNew();
        long totalFramesEmitted = 0;
        bool wasPaused = false;

        while (!token.IsCancellationRequested)
        {
            if (Interlocked.Exchange(ref _clearBuffersRequested, 0) != 0)
            {
                lock (_deviceLock)
                {
                    _systemBuffer?.ClearBuffer();
                    _micBuffer?.ClearBuffer();
                    _systemDriftQueue.Clear();
                    _micDriftQueue.Clear();
                }
            }

            ProcessPendingHotPlugReconnects();

            if (_isPaused)
            {
                if (!wasPaused)
                {
                    activeClock.Stop();
                    wasPaused = true;
                }
                Thread.Sleep(15);
                continue;
            }

            if (wasPaused)
            {
                activeClock.Start();
                wasPaused = false;
            }

            long targetFrames = (long)(activeClock.Elapsed.TotalSeconds * OutputSampleRate);
            long neededFramesLong = targetFrames - totalFramesEmitted;

            if (neededFramesLong < chunkFrames)
            {
                Thread.Sleep(5);
                continue;
            }

            int framesToEmit = (int)Math.Min(neededFramesLong, maxFramesPerTick);
            int samplesToEmit = framesToEmit * OutputChannels;

            Array.Clear(sysTemp, 0, samplesToEmit);
            Array.Clear(micTemp, 0, samplesToEmit);

            lock (_deviceLock)
            {
                try
                {
                    bool sysGotNew = DrainAvailableIntoDriftQueue(_systemBuffer, _systemSampleProvider, _systemDriftQueue, drainScratch);
                    _systemDriftQueue.PullDriftCompensated(sysTemp.AsSpan(0, samplesToEmit), framesToEmit, sysGotNew);
                }
                catch
                {
                    _pendingSystemReconnect = true;
                    Interlocked.Exchange(ref _lastReconnectRequestTicks, Stopwatch.GetTimestamp());
                }

                try
                {
                    bool micGotNew = DrainAvailableIntoDriftQueue(_micBuffer, _micSampleProvider, _micDriftQueue, drainScratch);
                    _micDriftQueue.PullDriftCompensated(micTemp.AsSpan(0, samplesToEmit), framesToEmit, micGotNew);
                }
                catch
                {
                    _pendingMicReconnect = true;
                    Interlocked.Exchange(ref _lastReconnectRequestTicks, Stopwatch.GetTimestamp());
                }
            }

            float sysGain = _systemVolume;
            float micGain = _micVolume;
            float sysPeak = 0f;
            float micPeak = 0f;

            for (int i = 0; i < samplesToEmit; i++)
            {
                float s = sysTemp[i] * sysGain;
                float m = micTemp[i] * micGain;

                float absS = MathF.Abs(s);
                float absM = MathF.Abs(m);
                if (absS > sysPeak) sysPeak = absS;
                if (absM > micPeak) micPeak = absM;

                sysGained[i] = SoftLimit(s);
                micGained[i] = SoftLimit(m);
                mixOut[i] = SoftLimit(s + m);
            }

            _systemPeakLevel = Math.Min(1.0f, sysPeak);
            _micPeakLevel = Math.Min(1.0f, micPeak);

            totalFramesEmitted += framesToEmit;

            try
            {
                AudioSamplesAvailable?.Invoke(mixOut, sysGained, micGained, framesToEmit);
            }
            catch (Exception ex)
            {
                // Do not swallow downstream encoder/disk write errors — notify session controller immediately!
                AudioWriteFailed?.Invoke(ex);
                break;
            }
        }
    }

    private static float SoftLimit(float sample)
    {
        if (sample > 0.90f)
        {
            sample = 0.90f + 0.10f * MathF.Tanh((sample - 0.90f) * 10f);
        }
        else if (sample < -0.90f)
        {
            sample = -0.90f + 0.10f * MathF.Tanh((sample + 0.90f) * 10f);
        }
        return Math.Clamp(sample, -1.0f, 1.0f);
    }

    public void Stop()
    {
        if (_cts is not null)
        {
            _cts.Cancel();
            if (_mixThread is not null && Thread.CurrentThread != _mixThread)
            {
                _mixThread.Join(TimeSpan.FromSeconds(2));
            }
            _cts.Dispose();
            _cts = null;
            _mixThread = null;
        }

        lock (_deviceLock)
        {
            UnregisterHotPlugWatcher();
            CleanupSystemCapture();
            CleanupMicCapture();
            _systemDriftQueue.Clear();
            _micDriftQueue.Clear();
        }

        _systemPeakLevel = 0f;
        _micPeakLevel = 0f;
    }

    private void CleanupSystemCapture()
    {
        try { _systemCapture?.StopRecording(); } catch { }
        try { _systemCapture?.Dispose(); } catch { }
        try { _systemDevice?.Dispose(); } catch { }
        _systemCapture = null;
        _systemDevice = null;
        _activeSystemDeviceId = null;
        _systemBuffer = null;
        _systemSampleProvider = null;
    }

    private void CleanupMicCapture()
    {
        try { _micCapture?.StopRecording(); } catch { }
        try { _micCapture?.Dispose(); } catch { }
        try { _micDevice?.Dispose(); } catch { }
        _micCapture = null;
        _micDevice = null;
        _activeMicDeviceId = null;
        _micBuffer = null;
        _micSampleProvider = null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Stop();
    }
}
