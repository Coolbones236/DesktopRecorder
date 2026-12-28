using DesktopRecorder.Audio;
using DesktopRecorder.Models;
using Sdcb.FFmpeg.Codecs;
using Sdcb.FFmpeg.Formats;
using Sdcb.FFmpeg.Raw;
using Sdcb.FFmpeg.Utils;

namespace DesktopRecorder.Encoding;

/// <summary>
/// Streams mixed 48 kHz stereo float32 audio directly to an MP3 file using bundled libmp3lame.
/// Surfaces write and finalization errors rather than swallowing them.
/// </summary>
public sealed class Mp3AudioWriter : IDisposable
{
    private readonly object _syncLock = new();
    private readonly FormatContext _formatContext;
    private readonly IOContext _ioContext;
    private readonly CodecContext _codecContext;
    private readonly MediaStream _audioStream;
    private readonly Frame _audioFrame;
    private readonly Packet _packet;
    private readonly AVSampleFormat _sampleFormat;
    private readonly int _frameSize;
    private readonly StereoFloatFifo _fifo = new();
    private readonly float[] _popLeft;
    private readonly float[] _popRight;

    private long _nextPts;
    private bool _headerWritten;
    private bool _finalized;
    private bool _disposed;

    public string OutputPath { get; }

    public Mp3AudioWriter(string outputPath, VideoQualityPreset quality)
    {
        OutputPath = outputPath;
        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        int bitrate = quality switch
        {
            VideoQualityPreset.High => 320_000,
            VideoQualityPreset.Balanced => 192_000,
            _ => 128_000
        };

        Codec mp3Codec = Codec.FindEncoderByName("libmp3lame")
            ?? throw new InvalidOperationException("Bundled libmp3lame encoder was not found.");

        _formatContext = FormatContext.AllocOutput(formatName: "mp3", fileName: outputPath);
        _audioStream = _formatContext.NewStream(mp3Codec);

        _sampleFormat = AudioFramePacker.ChooseBestSampleFormat(mp3Codec);
        _codecContext = new CodecContext(mp3Codec)
        {
            SampleRate = AudioCaptureMixer.OutputSampleRate,
            ChLayout = AudioFramePacker.CreateStereoLayout(),
            SampleFormat = _sampleFormat,
            BitRate = bitrate,
            TimeBase = new AVRational(1, AudioCaptureMixer.OutputSampleRate)
        };

        if (_formatContext.OutputFormat is { } ofmt && (ofmt.Flags & AVFMT.Globalheader) != 0)
        {
            _codecContext.Flags |= AV_CODEC_FLAG.GlobalHeader;
        }

        _codecContext.Open(mp3Codec);
        _audioStream.Codecpar!.CopyFrom(_codecContext);
        _audioStream.TimeBase = _codecContext.TimeBase;

        _frameSize = _codecContext.FrameSize > 0 ? _codecContext.FrameSize : 1152;
        _popLeft = new float[_frameSize];
        _popRight = new float[_frameSize];

        _audioFrame = new Frame
        {
            Format = (int)_sampleFormat,
            SampleRate = AudioCaptureMixer.OutputSampleRate,
            ChLayout = _codecContext.ChLayout,
            NbSamples = _frameSize
        };
        _audioFrame.EnsureBuffer();
        _packet = new Packet();

        _ioContext = IOContext.Open(outputPath, AVIO_FLAG.Write);
        _formatContext.Pb = _ioContext;
        _formatContext.WriteHeader();
        _headerWritten = true;
    }

    public void WriteAudioSamples(ReadOnlySpan<float> interleavedStereo, int frameCount)
    {
        lock (_syncLock)
        {
            if (_finalized || _disposed)
            {
                return;
            }

            _fifo.PushInterleaved(interleavedStereo, frameCount);
            while (_fifo.TryPopFrames(_frameSize, _popLeft, _popRight))
            {
                EncodeChunk(_popLeft, _popRight, _frameSize);
            }
        }
    }

    private void EncodeChunk(ReadOnlySpan<float> left, ReadOnlySpan<float> right, int count)
    {
        AudioFramePacker.PackStereoSamples(left, right, count, _audioFrame, _sampleFormat);
        _audioFrame.Pts = _nextPts;
        _nextPts += count;

        _codecContext.SendFrame(_audioFrame);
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

            _packet.StreamIndex = _audioStream.Index;
            _packet.RescaleTimestamp(_codecContext.TimeBase, _audioStream.TimeBase);
            _formatContext.InterleavedWritePacket(_packet);
            _packet.Unref();
        }
    }

    /// <summary>
    /// Flushes buffered audio frames, writes the MP3/Xing trailer, and closes the output IO stream.
    /// Rethrows any encoder or disk I/O error so callers never mistake a failed save for a valid file.
    /// </summary>
    public void FinalizeFile()
    {
        lock (_syncLock)
        {
            if (_finalized)
            {
                return;
            }
            _finalized = true;

            Exception? ioCloseError = null;
            try
            {
                if (_headerWritten)
                {
                    int tail = _fifo.DrainRemaining(_popLeft, _popRight);
                    if (tail > 0)
                    {
                        EncodeChunk(_popLeft, _popRight, tail);
                    }

                    _codecContext.SendFrame(null);
                    DrainPackets();
                    _formatContext.WriteTrailer();
                }
            }
            finally
            {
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
                throw new IOException($"Failed closing MP3 output file '{OutputPath}': {ioCloseError.Message}", ioCloseError);
            }
        }
    }

    public void Dispose()
    {
        lock (_syncLock)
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
            try { _packet.Free(); } catch { }
            try { _audioFrame.Free(); } catch { }
            try { _codecContext.Free(); } catch { }
            try { _formatContext.Free(); } catch { }
        }
    }
}
