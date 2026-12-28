using System.Runtime.InteropServices;

namespace DesktopRecorder.Capture;

/// <summary>
/// Pre-allocated 3-slot native BGRA32 ring buffer decoupling screen capture timing from H.264/HEVC video encoding.
/// Carries each frame's wall-clock PTS index so dropped frames during capture/encoder stalls never shorten video or break A/V sync.
/// </summary>
internal sealed unsafe class VideoFrameRingBuffer : IDisposable
{
    public const int SlotCount = 3;

    private struct FrameSlot
    {
        public nint BufferPtr;
        public long PtsIndex;
        public bool IsRepeatPreviousOnly;
    }

    private readonly object _lock = new();
    private readonly FrameSlot[] _slots = new FrameSlot[SlotCount];
    private readonly Queue<int> _readyQueue = new(SlotCount);
    private readonly Stack<int> _freeStack = new(SlotCount);
    private readonly AutoResetEvent _itemAvailableEvent = new(false);

    private long _droppedFrames;
    private bool _completed;
    private bool _disposed;

    public int Stride { get; }
    public int ByteLength { get; }
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);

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
    /// Enqueues a captured BGRA32 frame tagged with its wall-clock <paramref name="ptsIndex"/>.
    /// If all 3 slots are awaiting encoding, drops the oldest unconsumed slot while keeping the true wall-clock PTS.
    /// </summary>
    public void EnqueueFrame(nint sourceBgraPtr, long ptsIndex, bool hasNewPixels)
    {
        int slotIndex = -1;
        bool reusedSlotHadPixels = false;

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
                int dropped = _readyQueue.Dequeue();
                reusedSlotHadPixels = !_slots[dropped].IsRepeatPreviousOnly;
                Interlocked.Increment(ref _droppedFrames);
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
        else if (reusedSlotHadPixels)
        {
            // Keep the valid unconsumed pixels that were already copied into this reused slot
            _slots[slotIndex].IsRepeatPreviousOnly = false;
        }
        else
        {
            _slots[slotIndex].IsRepeatPreviousOnly = true;
        }

        _slots[slotIndex].PtsIndex = ptsIndex;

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
        out long ptsIndex,
        out bool isRepeatPreviousOnly)
    {
        slotIndex = -1;
        bufferPtr = nint.Zero;
        ptsIndex = 0;
        isRepeatPreviousOnly = false;

        lock (_lock)
        {
            if (_readyQueue.Count > 0)
            {
                slotIndex = _readyQueue.Dequeue();
                bufferPtr = _slots[slotIndex].BufferPtr;
                ptsIndex = _slots[slotIndex].PtsIndex;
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
                ptsIndex = _slots[slotIndex].PtsIndex;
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
