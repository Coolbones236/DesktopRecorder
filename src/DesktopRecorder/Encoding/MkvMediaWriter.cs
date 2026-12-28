using DesktopRecorder.Audio;
using DesktopRecorder.Models;
using Sdcb.FFmpeg.Codecs;
using Sdcb.FFmpeg.Formats;
using Sdcb.FFmpeg.Raw;
using Sdcb.FFmpeg.Swscales;
using Sdcb.FFmpeg.Utils;

namespace DesktopRecorder.Encoding;

/// <summary>
/// Encapsulates a single AAC/MP3 audio stream inside a Matroska (.mkv) container,
/// allowing multi-track MKV recording (Track 1: Mixed, Track 2: Desktop Only, Track 3: Microphone Only).
/// </summary>
internal sealed class MkvAudioTrackEncoder : IDisposable
{
    private readonly FormatContext _formatContext;
    private readonly object _muxLock;
    private readonly Func<bool> _isFinalized;

    private readonly CodecContext _codecContext;
    private readonly MediaStream _stream;
    private readonly Frame _frame;
    private readonly Packet _packet;
    private readonly AVSampleFormat _sampleFormat;
    private readonly int _frameSize;
    private readonly StereoFloatFifo _fifo = new();
    private readonly float[] _popLeft;
    private readonly float[] _popRight;
    private long _nextPts;

    public MkvAudioTrackEncoder(
        FormatContext formatContext,
        Codec audioCodec,
        string trackTitle,
        bool isDefaultTrack,
        int bitrate,
        bool globalHeader,
        object muxLock,
        Func<bool> isFinalized)
    {
        _formatContext = formatContext;
        _muxLock = muxLock;
        _isFinalized = isFinalized;

        _stream = formatContext.NewStream(audioCodec);
        _sampleFormat = AudioFramePacker.ChooseBestSampleFormat(audioCodec);

        _codecContext = new CodecContext(audioCodec)
        {
            SampleRate = AudioCaptureMixer.OutputSampleRate,
            ChLayout = AudioFramePacker.CreateStereoLayout(),
            SampleFormat = _sampleFormat,
            BitRate = bitrate,
            TimeBase = new AVRational(1, AudioCaptureMixer.OutputSampleRate)
        };

        if (globalHeader)
        {
            _codecContext.Flags |= AV_CODEC_FLAG.GlobalHeader;
        }

        _codecContext.Open(audioCodec);
        _stream.Codecpar!.CopyFrom(_codecContext);
        _stream.TimeBase = _codecContext.TimeBase;
        _stream.Disposition = isDefaultTrack ? ffmpeg.AV_DISPOSITION_DEFAULT : 0;
        _stream.Metadata["title"] = trackTitle;

        _frameSize = _codecContext.FrameSize > 0 ? _codecContext.FrameSize : 1024;
        _popLeft = new float[_frameSize];
        _popRight = new float[_frameSize];

        _frame = new Frame
        {
            Format = (int)_sampleFormat,
            SampleRate = AudioCaptureMixer.OutputSampleRate,
            ChLayout = _codecContext.ChLayout,
            NbSamples = _frameSize
        };
        _frame.EnsureBuffer();
        _packet = new Packet();
    }

    public void PushSamples(ReadOnlySpan<float> interleavedStereo, int frameCount)
    {
        _fifo.PushInterleaved(interleavedStereo, frameCount);
        while (_fifo.TryPopFrames(_frameSize, _popLeft, _popRight))
        {
            EncodeChunk(_popLeft, _popRight, _frameSize);
        }
    }

    public void Flush()
    {
        int tail = _fifo.DrainRemaining(_popLeft, _popRight);
        if (tail > 0)
        {
            EncodeChunk(_popLeft, _popRight, tail);
        }

        _codecContext.SendFrame(null);
        DrainPackets();
    }

    private void EncodeChunk(ReadOnlySpan<float> left, ReadOnlySpan<float> right, int count)
    {
        AudioFramePacker.PackStereoSamples(left, right, count, _frame, _sampleFormat);
        _frame.Pts = _nextPts;
        _nextPts += count;

        _codecContext.SendFrame(_frame);
        DrainPackets();
    }

    private void DrainPackets()
    {
        while (true)
        {
            CodecResult res = _codecContext.ReceivePacket(_packet);
            if (res == CodecResult.Again || res == CodecResult.EOF)
            {
                break;
            }

            _packet.StreamIndex = _stream.Index;
            _packet.RescaleTimestamp(_codecContext.TimeBase, _stream.TimeBase);

            lock (_muxLock)
            {
                if (!_isFinalized())
                {
                    _formatContext.InterleavedWritePacket(_packet);
                }
            }

            _packet.Unref();
        }
    }

    public void Dispose()
    {
        try { _packet.Free(); } catch { }
        try { _frame.Free(); } catch { }
        try { _codecContext.Free(); } catch { }
    }
}

/// <summary>
/// Streams BGRA32 desktop frames and 1 or 3 stereo audio tracks into a Matroska (.mkv) container.
/// Uses wall-clock PTS indices so dropped frames never cause A/V desync, applies ITU-R BT.709 HD color conversion and metadata,
/// and surfaces all write/finalization failures explicitly.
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

    private readonly MkvAudioTrackEncoder _mixedAudioTrack;
    private readonly MkvAudioTrackEncoder? _desktopOnlyAudioTrack;
    private readonly MkvAudioTrackEncoder? _micOnlyAudioTrack;

    private long _lastVideoPts = -1;
    private long _encodedVideoFrames;
    private bool _hasConvertedFrame;
    private bool _headerWritten;
    private bool _finalized;
    private bool _disposed;

    public string OutputPath { get; }
    public int SourceWidth { get; }
    public int SourceHeight { get; }
    public int Width { get; }
    public int Height { get; }
    public int FrameRate { get; }
    public int AudioTrackCount { get; }
    public string ActiveVideoEncoderName { get; }
    public string? FallbackNotice { get; }
    public long EncodedVideoFrames => Interlocked.Read(ref _encodedVideoFrames);
    public long LastVideoPts => Interlocked.Read(ref _lastVideoPts);

    public MkvMediaWriter(
        string outputPath,
        int sourceWidth,
        int sourceHeight,
        int frameRate,
        VideoEncoderChoice encoderChoice,
        VideoQualityPreset quality,
        OutputResolutionLimit resolutionLimit = OutputResolutionLimit.Native,
        bool separateAudioTracks = false)
    {
        OutputPath = outputPath;
        SourceWidth = Math.Max(32, sourceWidth & ~1);
        SourceHeight = Math.Max(32, sourceHeight & ~1);
        (Width, Height) = PixelRect.ComputeScaledDimensions(SourceWidth, SourceHeight, resolutionLimit);
        FrameRate = Math.Clamp(frameRate, 10, 60);

        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _formatContext = FormatContext.AllocOutput(formatName: "matroska", fileName: outputPath);
        bool globalHeader = _formatContext.OutputFormat is { } ofmt && (ofmt.Flags & AVFMT.Globalheader) != 0;

        // 1. Initialize Video Encoder with ITU-R BT.709 color signaling
        (_videoCodecContext, Codec chosenVideoCodec, ActiveVideoEncoderName, FallbackNotice) =
            OpenVideoEncoderWithFallback(Width, Height, FrameRate, encoderChoice, quality, globalHeader);

        _videoStream = _formatContext.NewStream(chosenVideoCodec);
        _videoStream.Codecpar!.CopyFrom(_videoCodecContext);
        _videoStream.Codecpar.ColorRange = AVColorRange.Mpeg;
        _videoStream.Codecpar.ColorSpace = AVColorSpace.Bt709;
        _videoStream.Codecpar.ColorPrimaries = AVColorPrimaries.Bt709;
        _videoStream.Codecpar.ColorTrc = AVColorTransferCharacteristic.Bt709;
        _videoStream.TimeBase = _videoCodecContext.TimeBase;
        _videoStream.AvgFrameRate = _videoCodecContext.Framerate;
        _videoStream.RFrameRate = _videoCodecContext.Framerate;

        SWS scaleAlgo = (SourceWidth == Width && SourceHeight == Height)
            ? SWS.FastBilinear
            : SWS.Bilinear;

        _pixelConverter = new PixelConverter(
            SourceWidth,
            SourceHeight,
            AVPixelFormat.Bgra,
            Width,
            Height,
            _videoCodecContext.PixelFormat,
            scaleAlgo);

        ConfigureBt709ColorConversion(_pixelConverter);

        _yuvFrame = new Frame
        {
            Width = Width,
            Height = Height,
            Format = (int)_videoCodecContext.PixelFormat,
            ColorRange = AVColorRange.Mpeg,
            Colorspace = AVColorSpace.Bt709,
            ColorPrimaries = AVColorPrimaries.Bt709,
            ColorTrc = AVColorTransferCharacteristic.Bt709
        };
        _yuvFrame.EnsureBuffer();
        InitializeYuvFrameToBlack(_yuvFrame, _videoCodecContext.PixelFormat, Width, Height);
        _videoPacket = new Packet();

        // 2. Initialize Audio Track(s) (AAC 48 kHz Stereo inside MKV)
        Codec audioCodec = Codec.FindEncoderByName("aac")
            ?? Codec.FindEncoderByName("libmp3lame")
            ?? throw new InvalidOperationException("No compatible MKV audio encoder found.");

        int audioBitrate = quality switch
        {
            VideoQualityPreset.High => 256_000,
            VideoQualityPreset.Balanced => 192_000,
            _ => 128_000
        };

        _mixedAudioTrack = new MkvAudioTrackEncoder(
            _formatContext,
            audioCodec,
            "Mixed Audio (Desktop + Mic)",
            isDefaultTrack: true,
            audioBitrate,
            globalHeader,
            _muxLock,
            () => _finalized);

        if (separateAudioTracks)
        {
            _desktopOnlyAudioTrack = new MkvAudioTrackEncoder(
                _formatContext,
                audioCodec,
                "Desktop Audio Only",
                isDefaultTrack: false,
                audioBitrate,
                globalHeader,
                _muxLock,
                () => _finalized);

            _micOnlyAudioTrack = new MkvAudioTrackEncoder(
                _formatContext,
                audioCodec,
                "Microphone Only",
                isDefaultTrack: false,
                audioBitrate,
                globalHeader,
                _muxLock,
                () => _finalized);

            AudioTrackCount = 3;
        }
        else
        {
            AudioTrackCount = 1;
        }

        // 3. Open output file and write Matroska header
        _ioContext = IOContext.Open(outputPath, AVIO_FLAG.Write);
        _formatContext.Pb = _ioContext;
        _formatContext.WriteHeader();
        _headerWritten = true;
    }

    /// <summary>
    /// Configures libswscale to convert full-range PC sRGB/BGRA (0..255) into standard limited-range ITU-R BT.709 YUV (16..235).
    /// </summary>
    public static void ConfigureBt709ColorConversion(PixelConverter converter)
    {
        int* bt709 = ffmpeg.sws_getCoefficients((int)SWS_CS.Itu709);
        if (bt709 != null)
        {
            ffmpeg.sws_setColorspaceDetails(
                (SwsContext*)converter,
                bt709,
                srcRange: 1, // Full-range RGB input (0..255)
                bt709,
                dstRange: 0, // MPEG/TV-range YUV output (16..235)
                brightness: 0,
                contrast: 1 << 16,
                saturation: 1 << 16);
        }
    }

    private static void InitializeYuvFrameToBlack(Frame frame, AVPixelFormat pixFmt, int width, int height)
    {
        frame.MakeWritable();

        if (pixFmt == AVPixelFormat.Yuv420p)
        {
            FillPlane((byte*)frame.Data[0], frame.Linesize[0], height, 16);
            FillPlane((byte*)frame.Data[1], frame.Linesize[1], height / 2, 128);
            FillPlane((byte*)frame.Data[2], frame.Linesize[2], height / 2, 128);
        }
        else if (pixFmt == AVPixelFormat.Nv12)
        {
            FillPlane((byte*)frame.Data[0], frame.Linesize[0], height, 16);
            FillPlane((byte*)frame.Data[1], frame.Linesize[1], height / 2, 128);
        }
    }

    private static void FillPlane(byte* ptr, int stride, int rows, byte value)
    {
        if (ptr == null || stride <= 0 || rows <= 0)
        {
            return;
        }
        new Span<byte>(ptr, stride * rows).Fill(value);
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
            ColorRange = AVColorRange.Mpeg,
            Colorspace = AVColorSpace.Bt709,
            ColorPrimaries = AVColorPrimaries.Bt709,
            ColorTrc = AVColorTransferCharacteristic.Bt709,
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
    /// Converts a BGRA32 buffer into BT.709 YUV and encodes it at the exact wall-clock <paramref name="ptsIndex"/>
    /// (in 1/FrameRate units), preserving A/V sync across arbitrary capture or encoder frame drops.
    /// </summary>
    public void WriteVideoFrameBgra(nint bgraPtr, int bgraStride, long ptsIndex)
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

            _pixelConverter.Convert(
                srcData,
                srcLinesize,
                SourceHeight,
                _yuvFrame.Data,
                _yuvFrame.Linesize,
                0);

            _hasConvertedFrame = true;
            SendCurrentYuvFrameAtPts(ptsIndex);
        }
    }

    /// <summary>
    /// Emits the most recently converted YUV frame at wall-clock <paramref name="ptsIndex"/>.
    /// </summary>
    public void RepeatLastVideoFrame(long ptsIndex)
    {
        lock (_videoLock)
        {
            if (_finalized || _disposed || !_hasConvertedFrame)
            {
                return;
            }

            SendCurrentYuvFrameAtPts(ptsIndex);
        }
    }

    private void SendCurrentYuvFrameAtPts(long requestedPtsIndex)
    {
        long prev = Interlocked.Read(ref _lastVideoPts);
        long monotonicPts = Math.Max(prev + 1, requestedPtsIndex);
        Interlocked.Exchange(ref _lastVideoPts, monotonicPts);

        _yuvFrame.Pts = monotonicPts;
        _videoCodecContext.SendFrame(_yuvFrame);
        Interlocked.Increment(ref _encodedVideoFrames);
        DrainVideoPackets();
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

    public void WriteAudioSamples(
        ReadOnlySpan<float> mixedInterleaved,
        int frameCount,
        ReadOnlySpan<float> desktopOnlyInterleaved = default,
        ReadOnlySpan<float> micOnlyInterleaved = default)
    {
        lock (_audioLock)
        {
            if (_finalized || _disposed)
            {
                return;
            }

            _mixedAudioTrack.PushSamples(mixedInterleaved, frameCount);

            if (_desktopOnlyAudioTrack is not null && !desktopOnlyInterleaved.IsEmpty)
            {
                _desktopOnlyAudioTrack.PushSamples(desktopOnlyInterleaved, frameCount);
            }

            if (_micOnlyAudioTrack is not null && !micOnlyInterleaved.IsEmpty)
            {
                _micOnlyAudioTrack.PushSamples(micOnlyInterleaved, frameCount);
            }
        }
    }

    /// <summary>
    /// Flushes encoders, optionally anchors the trailing frame to <paramref name="finalPtsIndex"/> if capture stalled just before stop,
    /// writes the Matroska trailer, and closes the output file. Surfaces any flush/write error explicitly.
    /// </summary>
    public void FinalizeFile(long? finalPtsIndex = null)
    {
        lock (_videoLock)
        {
            lock (_audioLock)
            {
                if (_finalized)
                {
                    return;
                }

                Exception? ioCloseError = null;
                try
                {
                    if (_headerWritten)
                    {
                        if (finalPtsIndex is { } endPts
                            && _hasConvertedFrame
                            && endPts > Interlocked.Read(ref _lastVideoPts))
                        {
                            SendCurrentYuvFrameAtPts(endPts);
                        }

                        _mixedAudioTrack.Flush();
                        _desktopOnlyAudioTrack?.Flush();
                        _micOnlyAudioTrack?.Flush();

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
                    catch (Exception ex)
                    {
                        ioCloseError = ex;
                    }
                }

                if (ioCloseError is not null)
                {
                    throw new IOException($"Failed closing MKV output file '{OutputPath}': {ioCloseError.Message}", ioCloseError);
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
            if (!_finalized)
            {
                FinalizeFile();
            }
        }
        catch
        {
            // Last-resort cleanup when disposed without explicit FinalizeFile()
        }

        _disposed = true;
        try { _videoPacket.Free(); } catch { }
        try { _yuvFrame.Free(); } catch { }
        try { _pixelConverter.Free(); } catch { }
        try { _videoCodecContext.Free(); } catch { }

        _mixedAudioTrack.Dispose();
        _desktopOnlyAudioTrack?.Dispose();
        _micOnlyAudioTrack?.Dispose();

        try { _formatContext.Free(); } catch { }
    }
}
