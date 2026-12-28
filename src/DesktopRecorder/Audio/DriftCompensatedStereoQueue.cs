namespace DesktopRecorder.Audio;

/// <summary>
/// Adaptive 48 kHz stereo float buffer that compensates for crystal-oscillator clock drift between
/// hardware audio endpoints and the system Stopwatch over multi-hour recordings.
/// Adjusts fractional consumption step rate within ±0.5% based on smoothed buffer fullness,
/// while passing clean digital silence when a WASAPI loopback endpoint stops emitting packets during silence.
/// </summary>
public sealed class DriftCompensatedStereoQueue
{
    private const int TargetFillFrames = 2400;   // ~50 ms @ 48 kHz target cushion
    private const int PrebufferFrames = 1440;    // ~30 ms initial cushion before active playback starts
    private const int MaxAllowedFrames = 19200;  // ~400 ms hard ceiling before soft drop
    private const double MaxRateAdjustment = 0.005; // ±0.5% max rate trim (5,000 ppm)

    private float[] _left;
    private float[] _right;
    private int _head;
    private int _count;
    private int _capacity;

    private double _fractionalOffset;
    private double _smoothedFill = TargetFillFrames;
    private bool _isStreamingActive;
    private int _consecutiveEmptyTicks;

    public int BufferedFrames => _count;
    public double CurrentRateRatio { get; private set; } = 1.0;

    public DriftCompensatedStereoQueue(int initialCapacityFrames = 32768)
    {
        _capacity = Math.Max(4096, initialCapacityFrames);
        _left = new float[_capacity];
        _right = new float[_capacity];
    }

    public void Clear()
    {
        _head = 0;
        _count = 0;
        _fractionalOffset = 0.0;
        _smoothedFill = TargetFillFrames;
        _isStreamingActive = false;
        _consecutiveEmptyTicks = 0;
        CurrentRateRatio = 1.0;
    }

    public void EnqueueInterleaved(ReadOnlySpan<float> interleavedStereo, int frameCount)
    {
        if (frameCount <= 0)
        {
            return;
        }

        _consecutiveEmptyTicks = 0;
        EnsureCapacity(_count + frameCount);

        for (int i = 0; i < frameCount; i++)
        {
            int writeIdx = (_head + _count + i) % _capacity;
            _left[writeIdx] = interleavedStereo[i * 2];
            _right[writeIdx] = interleavedStereo[i * 2 + 1];
        }
        _count += frameCount;

        // Guard against extreme multi-second OS stalls by trimming excess latency back to target cushion
        if (_count > MaxAllowedFrames)
        {
            int drop = _count - TargetFillFrames;
            AdvanceHead(drop);
            _fractionalOffset = 0.0;
            _smoothedFill = TargetFillFrames;
        }
    }

    /// <summary>
    /// Produces exactly <paramref name="outputFrames"/> interleaved stereo samples for the wall-clock timeline,
    /// slightly stretching or compressing consumption rate to keep buffer fullness centered near <see cref="TargetFillFrames"/>.
    /// </summary>
    public void PullDriftCompensated(Span<float> destInterleaved, int outputFrames, bool receivedNewInputThisTick)
    {
        int outSamples = outputFrames * 2;
        if (outputFrames <= 0)
        {
            return;
        }

        if (!receivedNewInputThisTick)
        {
            _consecutiveEmptyTicks++;
        }

        if (!_isStreamingActive)
        {
            // Wait until at least PrebufferFrames arrive (unless stream just went silent with a tiny tail)
            if (_count < PrebufferFrames)
            {
                if (_count > 0 && _consecutiveEmptyTicks >= 3)
                {
                    // Drain final tail before silence
                    _isStreamingActive = true;
                }
                else
                {
                    destInterleaved[..outSamples].Clear();
                    CurrentRateRatio = 1.0;
                    return;
                }
            }
            else
            {
                _isStreamingActive = true;
                _smoothedFill = _count;
            }
        }

        if (_count == 0)
        {
            // Endpoint stopped pushing data (e.g. WASAPI loopback silence)
            _isStreamingActive = false;
            _fractionalOffset = 0.0;
            _smoothedFill = TargetFillFrames;
            CurrentRateRatio = 1.0;
            destInterleaved[..outSamples].Clear();
            return;
        }

        // Exponential moving average of buffer occupancy
        _smoothedFill = _smoothedFill * 0.90 + _count * 0.10;
        double fillError = _smoothedFill - TargetFillFrames;

        // Deadband ±240 frames (±5 ms) around target so steady clocks stay at 1.0000x
        double rateOffset = 0.0;
        if (Math.Abs(fillError) > 240.0)
        {
            double activeErr = fillError > 0 ? fillError - 240.0 : fillError + 240.0;
            rateOffset = Math.Clamp(activeErr / 72000.0, -MaxRateAdjustment, MaxRateAdjustment);
        }

        double step = 1.0 + rateOffset;
        CurrentRateRatio = step;

        double pos = _fractionalOffset;
        for (int i = 0; i < outputFrames; i++)
        {
            int idx0 = (int)pos;
            float frac = (float)(pos - idx0);

            if (idx0 >= _count)
            {
                // Buffer drained completely into silence
                destInterleaved[(i * 2)..outSamples].Clear();
                AdvanceHead(_count);
                _fractionalOffset = 0.0;
                _isStreamingActive = false;
                return;
            }

            int ring0 = (_head + idx0) % _capacity;
            int ring1 = idx0 + 1 < _count ? (_head + idx0 + 1) % _capacity : ring0;

            float l0 = _left[ring0];
            float r0 = _right[ring0];
            float l1 = _left[ring1];
            float r1 = _right[ring1];

            destInterleaved[i * 2] = l0 + frac * (l1 - l0);
            destInterleaved[i * 2 + 1] = r0 + frac * (r1 - r0);

            pos += step;
        }

        int wholeConsumed = Math.Min(_count, (int)pos);
        AdvanceHead(wholeConsumed);
        _fractionalOffset = _count > 0 ? (pos - wholeConsumed) : 0.0;
    }

    private void AdvanceHead(int frames)
    {
        if (frames <= 0)
        {
            return;
        }
        int actual = Math.Min(frames, _count);
        _head = (_head + actual) % _capacity;
        _count -= actual;
        if (_count == 0)
        {
            _head = 0;
        }
    }

    private void EnsureCapacity(int requiredFrames)
    {
        if (requiredFrames <= _capacity)
        {
            return;
        }

        int newCap = Math.Max(_capacity * 2, requiredFrames + 4096);
        float[] newLeft = new float[newCap];
        float[] newRight = new float[newCap];

        for (int i = 0; i < _count; i++)
        {
            int idx = (_head + i) % _capacity;
            newLeft[i] = _left[idx];
            newRight[i] = _right[idx];
        }

        _left = newLeft;
        _right = newRight;
        _head = 0;
        _capacity = newCap;
    }
}
