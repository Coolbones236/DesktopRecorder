using DesktopRecorder.Audio;
using DesktopRecorder.Models;
using Sdcb.FFmpeg.Codecs;
using Sdcb.FFmpeg.Formats;
using Sdcb.FFmpeg.Raw;
using Sdcb.FFmpeg.Swscales;
using Sdcb.FFmpeg.Utils;

namespace DesktopRecorder.Encoding;

/// <summary>
/// Streams BGRA32 desktop frames and mixed 48 kHz stereo audio into a crash-resilient Matroska (.mkv) container.
/// Defaults to CPU multi-core libx264 for 100% reliability on Ryzen AI 9 integrated graphics, with automatic
/// fallback if an optional hardware encoder fails to initialize on the target GPU driver.
/// </summary>
public sealed unsafe class MkvMediaWriter : IDisposable
{
    private readonly object _muxLock = new();
    private readonly object _videoLock = new();
    private readonly object _audioLock = new();

    private readonly FormatContext _formatContext;
    private readonly IOContext _ioContext;
    private readonly CodecContext _videoCodecContext;
    private readonly MediaStream _videoStream;
    private readonly PixelConverter _pixelConverter;
    private readonly Frame _yuvFrame;
    private readonly Packet _videoPacket;

    private readonly CodecContext _audioCodecContext;
    private readonly MediaStream _audioStream;
    private readonly Frame _audioFrame;
    private readonly Packet _audioPacket;
    private readonly AVSampleFormat _audioSampleFormat;
    private readonly int _audioFrameSize;
    private readonly StereoFloatFifo _audioFifo = new();
    private readonly float[] _popLeft;
    private readonly float[] _popRight;

    private long _nextVideoPts;
    private long _nextAudioPts;
    private bool _hasConvertedFrame;
    private bool _headerWritten;
    private bool _finalized;
    private bool _disposed;

    public string OutputPath { get; }
    public int Width { get; }
    public int Height { get; }
    public int FrameRate { get; }
    public string ActiveVideoEncoderName { get; }
    public string? FallbackNotice { get; }
    public long EncodedVideoFrames => Interlocked.Read(ref _nextVideoPts);

    public MkvMediaWriter(
        string outputPath,
        int width,
        int height,
        int frameRate,
        VideoEncoderChoice encoderChoice,
        VideoQualityPreset quality)
    {
        OutputPath = outputPath;
        Width = (width & ~1);
        Height = (height & ~1);
        FrameRate = Math.Clamp(frameRate, 10, 60);

        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _formatContext = FormatContext.AllocOutput(formatName: "matroska", fileName: outputPath);
        bool globalHeader = _formatContext.OutputFormat is { } ofmt && (ofmt.Flags & AVFMT.Globalheader) != 0;

        // 1. Initialize Video Encoder (with automatic fallback to libx264 if hardware encoder fails)
        (_videoCodecContext, Codec chosenVideoCodec, ActiveVideoEncoderName, FallbackNotice) =
            OpenVideoEncoderWithFallback(Width, Height, FrameRate, encoderChoice, quality, globalHeader);

        _videoStream = _formatContext.NewStream(chosenVideoCodec);
        _videoStream.Codecpar!.CopyFrom(_videoCodecContext);
        _videoStream.TimeBase = _videoCodecContext.TimeBase;
        _videoStream.AvgFrameRate = _videoCodecContext.Framerate;
        _videoStream.RFrameRate = _videoCodecContext.Framerate;

        _pixelConverter = new PixelConverter(
            Width,
            Height,
            AVPixelFormat.Bgra,
            Width,
            Height,
            _videoCodecContext.PixelFormat,
            SWS.FastBilinear);

        _yuvFrame = new Frame
        {
            Width = Width,
            Height = Height,
            Format = (int)_videoCodecContext.PixelFormat
        };
        _yuvFrame.EnsureBuffer();
        _videoPacket = new Packet();

        // 2. Initialize Audio Encoder (AAC 48 kHz Stereo inside MKV)
        Codec audioCodec = Codec.FindEncoderByName("aac")
            ?? Codec.FindEncoderByName("libmp3lame")
            ?? throw new InvalidOperationException("No compatible MKV audio encoder found.");

        _audioStream = _formatContext.NewStream(audioCodec);
        _audioSampleFormat = AudioFramePacker.ChooseBestSampleFormat(audioCodec);
        int audioBitrate = quality switch
        {
            VideoQualityPreset.High => 256_000,
            VideoQualityPreset.Balanced => 192_000,
            _ => 128_000
        };

        _audioCodecContext = new CodecContext(audioCodec)
        {
            SampleRate = AudioCaptureMixer.OutputSampleRate,
            ChLayout = AudioFramePacker.CreateStereoLayout(),
            SampleFormat = _audioSampleFormat,
            BitRate = audioBitrate,
            TimeBase = new AVRational(1, AudioCaptureMixer.OutputSampleRate)
        };

        if (globalHeader)
        {
            _audioCodecContext.Flags |= AV_CODEC_FLAG.GlobalHeader;
        }

        _audioCodecContext.Open(audioCodec);
        _audioStream.Codecpar!.CopyFrom(_audioCodecContext);
        _audioStream.TimeBase = _audioCodecContext.TimeBase;

        _audioFrameSize = _audioCodecContext.FrameSize > 0 ? _audioCodecContext.FrameSize : 1024;
        _popLeft = new float[_audioFrameSize];
        _popRight = new float[_audioFrameSize];

        _audioFrame = new Frame
        {
            Format = (int)_audioSampleFormat,
            SampleRate = AudioCaptureMixer.OutputSampleRate,
            ChLayout = _audioCodecContext.ChLayout,
            NbSamples = _audioFrameSize
        };
        _audioFrame.EnsureBuffer();
        _audioPacket = new Packet();

        // 3. Open output file and write Matroska header
        _ioContext = IOContext.Open(outputPath, AVIO_FLAG.Write);
        _formatContext.Pb = _ioContext;
        _formatContext.WriteHeader();
        _headerWritten = true;
    }

    private static (CodecContext Context, Codec Codec, string ActiveName, string? FallbackNotice) OpenVideoEncoderWithFallback(
        int width,
        int height,
        int fps,
        VideoEncoderChoice choice,
        VideoQualityPreset quality,
        bool globalHeader)
    {
        string primaryCodecName = choice switch
        {
            VideoEncoderChoice.CpuHevc => "libx265",
            VideoEncoderChoice.MediaFoundationH264 => "h264_mf",
            VideoEncoderChoice.AmdAmfH264 => "h264_amf",
            _ => "libx264"
        };

        if (primaryCodecName != "libx264")
        {
            try
            {
                (CodecContext ctx, Codec c) = TryOpenVideoCodec(primaryCodecName, width, height, fps, quality, globalHeader);
                return (ctx, c, primaryCodecName, null);
            }
            catch (Exception ex)
            {
                (CodecContext fallbackCtx, Codec fallbackCodec) = TryOpenVideoCodec("libx264", width, height, fps, quality, globalHeader);
                string notice = $"Encoder '{primaryCodecName}' could not initialize ({ex.Message}); automatically switched to Ryzen-safe CPU x264.";
                return (fallbackCtx, fallbackCodec, "libx264 (Fallback)", notice);
            }
        }

        (CodecContext x264Ctx, Codec x264Codec) = TryOpenVideoCodec("libx264", width, height, fps, quality, globalHeader);
        return (x264Ctx, x264Codec, "libx264", null);
    }

    private static (CodecContext Context, Codec Codec) TryOpenVideoCodec(
        string codecName,
        int width,
        int height,
        int fps,
        VideoQualityPreset quality,
        bool globalHeader)
    {
        Codec codec = Codec.FindEncoderByName(codecName)
            ?? throw new InvalidOperationException($"Encoder '{codecName}' is not available.");

        var ctx = new CodecContext(codec)
        {
            Width = width,
            Height = height,
            TimeBase = new AVRational(1, fps),
            Framerate = new AVRational(fps, 1),
            PixelFormat = ChooseYuvPixelFormat(codec),
            GopSize = fps * 2,
            MaxBFrames = 0
        };

        if (globalHeader)
        {
            ctx.Flags |= AV_CODEC_FLAG.GlobalHeader;
        }

        using var opts = new MediaDictionary();

        if (codecName == "libx264")
        {
            ctx.ThreadCount = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
            opts["preset"] = quality == VideoQualityPreset.Lightweight ? "ultrafast" : "veryfast";
            opts["tune"] = "zerolatency";
            opts["crf"] = quality switch
            {
                VideoQualityPreset.High => "18",
                VideoQualityPreset.Balanced => "22",
                _ => "27"
            };
        }
        else if (codecName == "libx265")
        {
            ctx.ThreadCount = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
            opts["preset"] = "ultrafast";
            opts["tune"] = "zerolatency";
            opts["crf"] = quality switch
            {
                VideoQualityPreset.High => "20",
                VideoQualityPreset.Balanced => "24",
                _ => "29"
            };
        }
        else
        {
            // Hardware encoders (h264_mf, h264_amf) use target bitrate
            ctx.BitRate = quality switch
            {
                VideoQualityPreset.High => 12_000_000,
                VideoQualityPreset.Balanced => 7_000_000,
                _ => 3_500_000
            };
        }

        try
        {
            ctx.Open(codec, opts);
            return (ctx, codec);
        }
        catch
        {
            ctx.Free();
            throw;
        }
    }

    private static AVPixelFormat ChooseYuvPixelFormat(Codec codec)
    {
        var formats = codec.PixelFormats.ToArray();
        if (formats.Length == 0 || formats.Contains(AVPixelFormat.Yuv420p))
        {
            return AVPixelFormat.Yuv420p;
        }
        if (formats.Contains(AVPixelFormat.Nv12))
        {
            return AVPixelFormat.Nv12;
        }
        return formats[0];
    }

    /// <summary>
    /// Converts a BGRA32 buffer into YUV and encodes one (or more catch-up) constant-frame-rate video frames.
    /// </summary>
    public void WriteVideoFrameBgra(nint bgraPtr, int bgraStride, int repeatCount = 1)
    {
        lock (_videoLock)
        {
            if (_finalized || _disposed || bgraPtr == nint.Zero)
            {
                return;
            }

            _yuvFrame.MakeWritable();

            byte_ptrArray8 srcData = default;
            srcData[0] = bgraPtr;
            int_array8 srcLinesize = default;
            srcLinesize[0] = bgraStride;

            _pixelConverter.Convert(srcData, srcLinesize, 0, _yuvFrame.Data, _yuvFrame.Linesize, Height);
            _hasConvertedFrame = true;

            int count = Math.Clamp(repeatCount, 1, 6);
            for (int i = 0; i < count; i++)
            {
                _yuvFrame.Pts = Interlocked.Increment(ref _nextVideoPts) - 1;
                _videoCodecContext.SendFrame(_yuvFrame);
                DrainVideoPackets();
            }
        }
    }

    /// <summary>
    /// Repeats the most recently converted YUV frame (used if target window is minimized).
    /// </summary>
    public void RepeatLastVideoFrame()
    {
        lock (_videoLock)
        {
            if (_finalized || _disposed || !_hasConvertedFrame)
            {
                return;
            }

            _yuvFrame.Pts = Interlocked.Increment(ref _nextVideoPts) - 1;
            _videoCodecContext.SendFrame(_yuvFrame);
            DrainVideoPackets();
        }
    }

    private void DrainVideoPackets()
    {
        while (true)
        {
            CodecResult res = _videoCodecContext.ReceivePacket(_videoPacket);
            if (res == CodecResult.Again || res == CodecResult.EOF)
            {
                break;
            }

            _videoPacket.StreamIndex = _videoStream.Index;
            _videoPacket.RescaleTimestamp(_videoCodecContext.TimeBase, _videoStream.TimeBase);

            lock (_muxLock)
            {
                if (!_finalized)
                {
                    _formatContext.InterleavedWritePacket(_videoPacket);
                }
            }

            _videoPacket.Unref();
        }
    }

    public void WriteAudioSamples(ReadOnlySpan<float> interleavedStereo, int frameCount)
    {
        lock (_audioLock)
        {
            if (_finalized || _disposed)
            {
                return;
            }

            _audioFifo.PushInterleaved(interleavedStereo, frameCount);
            while (_audioFifo.TryPopFrames(_audioFrameSize, _popLeft, _popRight))
            {
                EncodeAudioChunk(_popLeft, _popRight, _audioFrameSize);
            }
        }
    }

    private void EncodeAudioChunk(ReadOnlySpan<float> left, ReadOnlySpan<float> right, int count)
    {
        AudioFramePacker.PackStereoSamples(left, right, count, _audioFrame, _audioSampleFormat);
        _audioFrame.Pts = _nextAudioPts;
        _nextAudioPts += count;

        _audioCodecContext.SendFrame(_audioFrame);
        DrainAudioPackets();
    }

    private void DrainAudioPackets()
    {
        while (true)
        {
            CodecResult res = _audioCodecContext.ReceivePacket(_audioPacket);
            if (res == CodecResult.Again || res == CodecResult.EOF)
            {
                break;
            }

            _audioPacket.StreamIndex = _audioStream.Index;
            _audioPacket.RescaleTimestamp(_audioCodecContext.TimeBase, _audioStream.TimeBase);

            lock (_muxLock)
            {
                if (!_finalized)
                {
                    _formatContext.InterleavedWritePacket(_audioPacket);
                }
            }

            _audioPacket.Unref();
        }
    }

    public void FinalizeFile()
    {
        lock (_videoLock)
        {
            lock (_audioLock)
            {
                if (_finalized)
                {
                    return;
                }

                try
                {
                    if (_headerWritten)
                    {
                        // Flush remaining audio samples
                        int tail = _audioFifo.DrainRemaining(_popLeft, _popRight);
                        if (tail > 0)
                        {
                            EncodeAudioChunk(_popLeft, _popRight, tail);
                        }

                        _audioCodecContext.SendFrame(null);
                        DrainAudioPackets();

                        // Flush remaining video frames
                        _videoCodecContext.SendFrame(null);
                        DrainVideoPackets();

                        lock (_muxLock)
                        {
                            _finalized = true;
                            _formatContext.WriteTrailer();
                        }
                    }
                }
                finally
                {
                    _finalized = true;
                    try
                    {
                        _formatContext.Pb = null;
                        _ioContext.Dispose();
                    }
                    catch { }
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            FinalizeFile();
        }
        catch
        {
            // Continue freeing native allocations
        }

        _disposed = true;
        try { _videoPacket.Free(); } catch { }
        try { _yuvFrame.Free(); } catch { }
        try { _pixelConverter.Free(); } catch { }
        try { _videoCodecContext.Free(); } catch { }

        try { _audioPacket.Free(); } catch { }
        try { _audioFrame.Free(); } catch { }
        try { _audioCodecContext.Free(); } catch { }

        try { _formatContext.Free(); } catch { }
    }
}
