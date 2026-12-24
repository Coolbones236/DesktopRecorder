using System.Runtime.InteropServices;

namespace DesktopRecorder.Capture;

/// <summary>
/// Pre-allocated 3-slot native BGRA32 ring buffer decoupling screen capture timing from H.264/HEVC video encoding.
/// Eliminates micro-stutters on high-DPI 2.8K/4K 60 FPS Ryzen AI 9 laptop displays when keyframes or disk flushes spike.
/// </summary>
internal sealed unsafe class VideoFrameRingBuffer : IDisposable
{
    public const int SlotCount = 3;

    private struct FrameSlot
    {
        public nint BufferPtr;
        public int RepeatCount;
        public bool IsRepeatPreviousOnly;
    }

    private readonly object _lock = new();
    private readonly FrameSlot[] _slots = new FrameSlot[SlotCount];
    private readonly Queue<int> _readyQueue = new(SlotCount);
    private readonly Stack<int> _freeStack = new(SlotCount);
    private readonly AutoResetEvent _itemAvailableEvent = new(false);

    private bool _completed;
    private bool _disposed;

    public int Stride { get; }
    public int ByteLength { get; }

    public VideoFrameRingBuffer(int stride, int height)
    {
        Stride = stride;
        ByteLength = stride * height;

        for (int i = 0; i < SlotCount; i++)
        {
            _slots[i].BufferPtr = Marshal.AllocHGlobal(ByteLength);
            _freeStack.Push(i);
        }
    }

    /// <summary>
    /// Copies a newly captured BGRA32 frame (or queues a repeat-last-frame command) without blocking the capture clock.
    /// If the encoder lags behind all 3 slots, merges the repeat count into the newest queued frame smoothly.
    /// </summary>
    public void EnqueueFrame(nint sourceBgraPtr, int repeatCount, bool hasNewPixels)
    {
        int slotIndex = -1;

        lock (_lock)
        {
            if (_completed || _disposed)
            {
                return;
            }

            if (_freeStack.Count > 0)
            {
                slotIndex = _freeStack.Pop();
            }
            else if (_readyQueue.Count > 0)
            {
                // All 3 slots are awaiting encoding: drop the oldest queued slot and fold its repeat count forward
                int dropped = _readyQueue.Dequeue();
                repeatCount = Math.Min(6, repeatCount + _slots[dropped].RepeatCount);
                slotIndex = dropped;
            }
            else
            {
                return;
            }
        }

        if (hasNewPixels && sourceBgraPtr != nint.Zero)
        {
            Buffer.MemoryCopy((void*)sourceBgraPtr, (void*)_slots[slotIndex].BufferPtr, ByteLength, ByteLength);
            _slots[slotIndex].IsRepeatPreviousOnly = false;
        }
        else
        {
            _slots[slotIndex].IsRepeatPreviousOnly = true;
        }

        _slots[slotIndex].RepeatCount = Math.Clamp(repeatCount, 1, 6);

        lock (_lock)
        {
            if (_completed || _disposed)
            {
                _freeStack.Push(slotIndex);
                return;
            }
            _readyQueue.Enqueue(slotIndex);
        }

        _itemAvailableEvent.Set();
    }

    public bool TryWaitAndAcquireReadSlot(
        int timeoutMs,
        out int slotIndex,
        out nint bufferPtr,
        out int repeatCount,
        out bool isRepeatPreviousOnly)
    {
        slotIndex = -1;
        bufferPtr = nint.Zero;
        repeatCount = 0;
        isRepeatPreviousOnly = false;

        lock (_lock)
        {
            if (_readyQueue.Count > 0)
            {
                slotIndex = _readyQueue.Dequeue();
                bufferPtr = _slots[slotIndex].BufferPtr;
                repeatCount = _slots[slotIndex].RepeatCount;
                isRepeatPreviousOnly = _slots[slotIndex].IsRepeatPreviousOnly;
                return true;
            }

            if (_completed || _disposed)
            {
                return false;
            }
        }

        _itemAvailableEvent.WaitOne(timeoutMs);

        lock (_lock)
        {
            if (_readyQueue.Count > 0)
            {
                slotIndex = _readyQueue.Dequeue();
                bufferPtr = _slots[slotIndex].BufferPtr;
                repeatCount = _slots[slotIndex].RepeatCount;
                isRepeatPreviousOnly = _slots[slotIndex].IsRepeatPreviousOnly;
                return true;
            }
        }

        return false;
    }

    public void ReleaseReadSlot(int slotIndex)
    {
        lock (_lock)
        {
            if (!_disposed && slotIndex >= 0 && slotIndex < SlotCount)
            {
                _freeStack.Push(slotIndex);
            }
        }
    }

    public void CompleteAdding()
    {
        lock (_lock)
        {
            _completed = true;
        }
        _itemAvailableEvent.Set();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _completed = true;
        }

        _itemAvailableEvent.Set();
        _itemAvailableEvent.Dispose();

        for (int i = 0; i < SlotCount; i++)
        {
            if (_slots[i].BufferPtr != nint.Zero)
            {
                Marshal.FreeHGlobal(_slots[i].BufferPtr);
                _slots[i].BufferPtr = nint.Zero;
            }
        }
    }
}
