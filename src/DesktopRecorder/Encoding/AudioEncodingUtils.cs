using Sdcb.FFmpeg.Codecs;
using Sdcb.FFmpeg.Raw;
using Sdcb.FFmpeg.Utils;

namespace DesktopRecorder.Encoding;

internal static unsafe class AudioFramePacker
{
    public static AVChannelLayout CreateStereoLayout()
    {
        AVChannelLayout layout = default;
        ffmpeg.av_channel_layout_default(&layout, 2);
        return layout;
    }

    public static AVSampleFormat ChooseBestSampleFormat(Codec codec)
    {
        AVSampleFormat[] preferred =
        [
            AVSampleFormat.Fltp,
            AVSampleFormat.Flt,
            AVSampleFormat.S16p,
            AVSampleFormat.S16
        ];

        var supported = codec.SampleFormats.ToArray();
        if (supported.Length == 0)
        {
            return AVSampleFormat.Fltp;
        }

        foreach (AVSampleFormat candidate in preferred)
        {
            if (supported.Contains(candidate))
            {
                return candidate;
            }
        }

        return supported[0];
    }

    /// <summary>
    /// Writes <paramref name="frameCount"/> stereo frames from interleaved float32 arrays (or separate L/R spans)
    /// into an allocated FFmpeg <see cref="Frame"/> supporting Flp, Flt, S16p, and S16 formats.
    /// </summary>
    public static void PackStereoSamples(
        ReadOnlySpan<float> left,
        ReadOnlySpan<float> right,
        int frameCount,
        Frame targetFrame,
        AVSampleFormat sampleFormat)
    {
        targetFrame.NbSamples = frameCount;
        targetFrame.MakeWritable();

        switch (sampleFormat)
        {
            case AVSampleFormat.Fltp:
            {
                float* dstL = (float*)targetFrame.Data[0];
                float* dstR = (float*)targetFrame.Data[1];
                left[..frameCount].CopyTo(new Span<float>(dstL, frameCount));
                right[..frameCount].CopyTo(new Span<float>(dstR, frameCount));
                break;
            }
            case AVSampleFormat.Flt:
            {
                float* dst = (float*)targetFrame.Data[0];
                for (int i = 0; i < frameCount; i++)
                {
                    dst[i * 2] = left[i];
                    dst[i * 2 + 1] = right[i];
                }
                break;
            }
            case AVSampleFormat.S16p:
            {
                short* dstL = (short*)targetFrame.Data[0];
                short* dstR = (short*)targetFrame.Data[1];
                for (int i = 0; i < frameCount; i++)
                {
                    dstL[i] = FloatToInt16(left[i]);
                    dstR[i] = FloatToInt16(right[i]);
                }
                break;
            }
            case AVSampleFormat.S16:
            {
                short* dst = (short*)targetFrame.Data[0];
                for (int i = 0; i < frameCount; i++)
                {
                    dst[i * 2] = FloatToInt16(left[i]);
                    dst[i * 2 + 1] = FloatToInt16(right[i]);
                }
                break;
            }
            default:
                throw new NotSupportedException($"Unsupported audio sample format: {sampleFormat}");
        }
    }

    private static short FloatToInt16(float sample)
    {
        float clamped = Math.Clamp(sample, -1.0f, 1.0f);
        return (short)Math.Clamp((int)MathF.Round(clamped * 32767f), short.MinValue, short.MaxValue);
    }
}

/// <summary>
/// Thread-safe planar stereo float FIFO accumulator for feeding fixed-size frames (e.g. 1024 for AAC, 1152 for MP3) into FFmpeg codecs.
/// </summary>
internal sealed class StereoFloatFifo
{
    private float[] _left;
    private float[] _right;
    private int _count;

    public int AvailableFrames => _count;

    public StereoFloatFifo(int initialCapacity = 8192)
    {
        _left = new float[initialCapacity];
        _right = new float[initialCapacity];
    }

    public void PushInterleaved(ReadOnlySpan<float> interleavedStereo, int frameCount)
    {
        if (frameCount <= 0)
        {
            return;
        }

        EnsureCapacity(_count + frameCount);
        for (int i = 0; i < frameCount; i++)
        {
            _left[_count + i] = interleavedStereo[i * 2];
            _right[_count + i] = interleavedStereo[i * 2 + 1];
        }
        _count += frameCount;
    }

    public bool TryPopFrames(int frameCount, Span<float> outLeft, Span<float> outRight)
    {
        if (_count < frameCount)
        {
            return false;
        }

        _left.AsSpan(0, frameCount).CopyTo(outLeft);
        _right.AsSpan(0, frameCount).CopyTo(outRight);

        int remaining = _count - frameCount;
        if (remaining > 0)
        {
            Array.Copy(_left, frameCount, _left, 0, remaining);
            Array.Copy(_right, frameCount, _right, 0, remaining);
        }
        _count = remaining;
        return true;
    }

    public int DrainRemaining(Span<float> outLeft, Span<float> outRight)
    {
        int toDrain = Math.Min(_count, Math.Min(outLeft.Length, outRight.Length));
        if (toDrain <= 0)
        {
            return 0;
        }

        _left.AsSpan(0, toDrain).CopyTo(outLeft);
        _right.AsSpan(0, toDrain).CopyTo(outRight);
        _count = 0;
        return toDrain;
    }

    private void EnsureCapacity(int needed)
    {
        if (needed <= _left.Length)
        {
            return;
        }

        int newCap = Math.Max(_left.Length * 2, needed + 2048);
        Array.Resize(ref _left, newCap);
        Array.Resize(ref _right, newCap);
    }
}
