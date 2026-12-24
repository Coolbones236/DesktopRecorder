using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

#pragma warning disable CS0618 // WasapiLoopbackCapture and WasapiCapture remain the cross-Windows 10/11 standard APIs in NAudio

namespace DesktopRecorder.Audio;

/// <summary>
/// Downmixes 3+ channel audio (e.g., 5.1 or 7.1 virtual surround gaming headsets) cleanly into 2-channel stereo.
/// </summary>
internal sealed class MultiChannelToStereoSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _sourceChannels;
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
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);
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
            float left = _sourceBuffer[srcBase];
            float right = _sourceBuffer[srcBase + 1];

            if (_sourceChannels >= 3)
            {
                float center = _sourceBuffer[srcBase + 2] * 0.7071f;
                left += center;
                right += center;
            }

            if (_sourceChannels >= 6)
            {
                left += _sourceBuffer[srcBase + 4] * 0.5f;
                right += _sourceBuffer[srcBase + 5] * 0.5f;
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
/// normalizes both to 48 kHz Stereo IEEE Float32, automatically recovers across headset hot-plugs,
/// and emits drift-free wall-clock paced mixed + isolated audio blocks.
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

    private MMDevice? _micDevice;
    private string? _activeMicDeviceId;
    private WasapiCapture? _micCapture;
    private BufferedWaveProvider? _micBuffer;
    private ISampleProvider? _micSampleProvider;

    private CancellationTokenSource? _cts;
    private Thread? _mixThread;

    private volatile bool _pendingSystemReconnect;
    private volatile bool _pendingMicReconnect;
    private long _lastReconnectRequestTicks;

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

    private void InitializeSystemLoopback(bool isReconnect)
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
                return;
            }

            _activeSystemDeviceId = _systemDevice.ID;
            string friendlyName = _systemDevice.FriendlyName;

            _systemCapture = new WasapiLoopbackCapture(_systemDevice);
            var localBuffer = new BufferedWaveProvider(_systemCapture.WaveFormat)
            {
                DiscardOnBufferOverflow = true,
                ReadFully = true
            };
            _systemBuffer = localBuffer;
            _systemSampleProvider = BuildNormalized48kStereoChain(localBuffer);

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

            if (isReconnect)
            {
                DeviceHotSwapped?.Invoke($"Desktop audio automatically switched to '{friendlyName}'.");
            }
        }
        catch (Exception ex)
        {
            if (!isReconnect)
            {
                StartupWarnings.Add($"Desktop audio unavailable: {ex.Message}");
            }
            CleanupSystemCapture();
        }
    }

    private void InitializeMicrophone(bool isReconnect)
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
                return;
            }

            _activeMicDeviceId = _micDevice.ID;
            string friendlyName = _micDevice.FriendlyName;

            _micCapture = new WasapiCapture(_micDevice, useEventSync: true, audioBufferMillisecondsLength: 30);
            var localBuffer = new BufferedWaveProvider(_micCapture.WaveFormat)
            {
                DiscardOnBufferOverflow = true,
                ReadFully = true
            };
            _micBuffer = localBuffer;
            _micSampleProvider = BuildNormalized48kStereoChain(localBuffer);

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

            if (isReconnect)
            {
                DeviceHotSwapped?.Invoke($"Microphone automatically switched to '{friendlyName}'.");
            }
        }
        catch (Exception ex)
        {
            if (!isReconnect)
            {
                StartupWarnings.Add($"Microphone unavailable: {ex.Message}");
            }
            CleanupMicCapture();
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

    public void SetPaused(bool paused)
    {
        if (_isPaused == paused)
        {
            return;
        }

        _isPaused = paused;
        lock (_deviceLock)
        {
            _systemBuffer?.ClearBuffer();
            _micBuffer?.ClearBuffer();
        }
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

        // Wait 450 ms after the most recent device change notification for Windows audio routing to settle
        long reqTicks = Interlocked.Read(ref _lastReconnectRequestTicks);
        double ageSec = (Stopwatch.GetTimestamp() - reqTicks) / (double)Stopwatch.Frequency;
        if (ageSec < 0.45)
        {
            return;
        }

        lock (_deviceLock)
        {
            if (_disposed)
            {
                return;
            }

            if (_pendingSystemReconnect)
            {
                _pendingSystemReconnect = false;
                InitializeSystemLoopback(isReconnect: true);
            }

            if (_pendingMicReconnect)
            {
                _pendingMicReconnect = false;
                InitializeMicrophone(isReconnect: true);
            }
        }
    }

    private void RunWallClockMixLoop(CancellationToken token)
    {
        const int chunkFrames = 960; // 20 ms at 48,000 Hz
        const int maxFramesPerTick = chunkFrames * 4;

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
                    _systemSampleProvider?.Read(sysTemp.AsSpan(0, samplesToEmit));
                }
                catch
                {
                    _pendingSystemReconnect = true;
                    Interlocked.Exchange(ref _lastReconnectRequestTicks, Stopwatch.GetTimestamp());
                }

                try
                {
                    _micSampleProvider?.Read(micTemp.AsSpan(0, samplesToEmit));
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
            catch
            {
                // Keep mixer alive even if downstream listener throws transiently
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
            _mixThread?.Join(TimeSpan.FromSeconds(2));
            _cts.Dispose();
            _cts = null;
            _mixThread = null;
        }

        lock (_deviceLock)
        {
            UnregisterHotPlugWatcher();
            CleanupSystemCapture();
            CleanupMicCapture();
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
