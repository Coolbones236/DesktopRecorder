using System.Buffers;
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

            // Center channel (index 2 in standard WAVEFORMATEXTENSIBLE 5.1/7.1)
            if (_sourceChannels >= 3)
            {
                float center = _sourceBuffer[srcBase + 2] * 0.7071f;
                left += center;
                right += center;
            }

            // Rear/side surround channels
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
/// Captures Windows Desktop Audio (WASAPI Loopback) and/or Microphone (WASAPI Capture),
/// normalizes both to 48 kHz Stereo IEEE Float32, and emits drift-free wall-clock paced mixed audio blocks.
/// Automatically handles Windows WASAPI loopback silence stalls and pause/resume transitions.
/// </summary>
public sealed class AudioCaptureMixer : IDisposable
{
    public const int OutputSampleRate = 48000;
    public const int OutputChannels = 2;

    private readonly bool _enableSystemAudio;
    private readonly string? _systemDeviceId;
    private readonly bool _enableMicrophone;
    private readonly string? _microphoneDeviceId;

    private MMDevice? _systemDevice;
    private WasapiLoopbackCapture? _systemCapture;
    private BufferedWaveProvider? _systemBuffer;
    private ISampleProvider? _systemSampleProvider;

    private MMDevice? _micDevice;
    private WasapiCapture? _micCapture;
    private BufferedWaveProvider? _micBuffer;
    private ISampleProvider? _micSampleProvider;

    private CancellationTokenSource? _cts;
    private Thread? _mixThread;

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

    /// <summary>
    /// Callback invoked on the dedicated mixer thread with interleaved 48 kHz stereo float32 samples [-1..1] and sample frame count.
    /// </summary>
    public event Action<float[], int>? AudioSamplesAvailable;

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

        if (_enableSystemAudio)
        {
            InitializeSystemLoopback();
        }

        if (_enableMicrophone)
        {
            InitializeMicrophone();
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

    private void InitializeSystemLoopback()
    {
        try
        {
            _systemDevice = AudioDeviceEnumerator.ResolveDevice(DataFlow.Render, _systemDeviceId);
            if (_systemDevice is null)
            {
                StartupWarnings.Add("No active speaker/headphone output device found; desktop audio will be silent.");
                return;
            }

            _systemCapture = new WasapiLoopbackCapture(_systemDevice);
            _systemBuffer = new BufferedWaveProvider(_systemCapture.WaveFormat)
            {
                DiscardOnBufferOverflow = true,
                ReadFully = true
            };
            _systemSampleProvider = BuildNormalized48kStereoChain(_systemBuffer);

            _systemCapture.DataAvailable += (_, e) =>
            {
                if (!_isPaused && e.BytesRecorded > 0)
                {
                    _systemBuffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
                }
            };

            _systemCapture.StartRecording();
        }
        catch (Exception ex)
        {
            StartupWarnings.Add($"Desktop audio unavailable: {ex.Message}");
            CleanupSystemCapture();
        }
    }

    private void InitializeMicrophone()
    {
        try
        {
            _micDevice = AudioDeviceEnumerator.ResolveDevice(DataFlow.Capture, _microphoneDeviceId);
            if (_micDevice is null)
            {
                StartupWarnings.Add("No active microphone found; recording without mic input.");
                return;
            }

            _micCapture = new WasapiCapture(_micDevice, useEventSync: true, audioBufferMillisecondsLength: 30);
            _micBuffer = new BufferedWaveProvider(_micCapture.WaveFormat)
            {
                DiscardOnBufferOverflow = true,
                ReadFully = true
            };
            _micSampleProvider = BuildNormalized48kStereoChain(_micBuffer);

            _micCapture.DataAvailable += (_, e) =>
            {
                if (!_isPaused && e.BytesRecorded > 0)
                {
                    _micBuffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
                }
            };

            _micCapture.StartRecording();
        }
        catch (Exception ex)
        {
            StartupWarnings.Add($"Microphone unavailable: {ex.Message}");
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
        if (paused)
        {
            _systemBuffer?.ClearBuffer();
            _micBuffer?.ClearBuffer();
            _systemPeakLevel = 0f;
            _micPeakLevel = 0f;
        }
        else
        {
            _systemBuffer?.ClearBuffer();
            _micBuffer?.ClearBuffer();
        }
    }

    private void RunWallClockMixLoop(CancellationToken token)
    {
        const int chunkFrames = 960; // 20 ms at 48,000 Hz
        const int maxFramesPerTick = chunkFrames * 4;

        float[] sysTemp = new float[maxFramesPerTick * OutputChannels];
        float[] micTemp = new float[maxFramesPerTick * OutputChannels];
        float[] mixOut = new float[maxFramesPerTick * OutputChannels];

        var activeClock = Stopwatch.StartNew();
        long totalFramesEmitted = 0;
        bool wasPaused = false;

        while (!token.IsCancellationRequested)
        {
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

            if (_systemSampleProvider is not null)
            {
                _systemSampleProvider.Read(sysTemp.AsSpan(0, samplesToEmit));
            }

            if (_micSampleProvider is not null)
            {
                _micSampleProvider.Read(micTemp.AsSpan(0, samplesToEmit));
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

                float sum = s + m;
                // Smooth soft-knee saturation above 0.90 to avoid harsh digital clipping
                if (sum > 0.90f)
                {
                    sum = 0.90f + 0.10f * MathF.Tanh((sum - 0.90f) * 10f);
                }
                else if (sum < -0.90f)
                {
                    sum = -0.90f + 0.10f * MathF.Tanh((sum + 0.90f) * 10f);
                }

                mixOut[i] = Math.Clamp(sum, -1.0f, 1.0f);
            }

            _systemPeakLevel = Math.Min(1.0f, sysPeak);
            _micPeakLevel = Math.Min(1.0f, micPeak);

            totalFramesEmitted += framesToEmit;

            try
            {
                AudioSamplesAvailable?.Invoke(mixOut, framesToEmit);
            }
            catch
            {
                // Keep mixer alive even if downstream listener throws transiently
            }
        }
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

        CleanupSystemCapture();
        CleanupMicCapture();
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
