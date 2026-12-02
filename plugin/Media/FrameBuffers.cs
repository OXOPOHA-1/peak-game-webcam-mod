using System;
using System.Collections.Generic;
using System.Threading;

namespace PeakWebcam.Media
{
    // Zero-allocation frame hand-off. Per-frame byte[] allocations of 230-410 KB land on the
    // Large Object Heap and, under Unity's non-incremental Boehm GC, turn into stop-the-world
    // hitches (measured 50-600 ms on PEAK's own mono-2.0-bdwgc.dll). Every steady-state frame
    // path must reuse buffers from these types instead.

    // Single producer / single consumer, latest-wins. The producer fills Back and calls Publish();
    // the consumer's TryAcquire() slot stays owned by the consumer until its next successful
    // TryAcquire. No slot is ever shared between the two threads.
    public sealed class TripleBuffer
    {
        readonly byte[][] slots = new byte[3][];
        readonly double[] at = new double[3];
        readonly long[] gen = new long[3];
        int back, front = 1, packed = 2; // packed = middle slot index | 4 when it holds a fresh frame
        public readonly int Width, Height;
        public TripleBuffer(int width, int height)
        {
            Width = width; Height = height;
            for (int i = 0; i < 3; i++) slots[i] = new byte[checked(width * height * 4)];
        }
        public byte[] Back => slots[back];
        public void Publish(long generation, double time)
        {
            gen[back] = generation; at[back] = time;
            int old = Interlocked.Exchange(ref packed, back | 4);
            back = old & 3;
        }
        public bool TryAcquire(out byte[] pixels, out long generation, out double time)
        {
            if ((Volatile.Read(ref packed) & 4) == 0) { pixels = null; generation = 0; time = 0; return false; }
            int old = Interlocked.Exchange(ref packed, front);
            front = old & 3;
            pixels = slots[front]; generation = gen[front]; time = at[front];
            return true;
        }
    }

    // Bounded buffer pool for one frame size.
    public sealed class FramePool
    {
        readonly Stack<byte[]> free = new Stack<byte[]>();
        readonly int max;
        public readonly int Size;
        long allocated;
        public long Allocated => Interlocked.Read(ref allocated);
        public FramePool(int size, int max) { Size = size; this.max = max; }
        public byte[] Rent()
        {
            lock (free) if (free.Count > 0) return free.Pop();
            Interlocked.Increment(ref allocated);
            return new byte[Size];
        }
        public void Return(byte[] buffer)
        {
            if (buffer == null || buffer.Length != Size) return;
            lock (free) if (free.Count < max) free.Push(buffer);
        }
    }

    // Ref-counted pooled frame (top-down RGBA). The creator holds one reference; every extra
    // holder calls AddRef() and every holder calls Release() exactly once.
    public sealed class PooledFrame
    {
        public readonly byte[] Rgba;
        public readonly int Width, Height;
        public readonly long Generation;
        public readonly double At;
        readonly FramePool pool;
        int refs = 1;
        public PooledFrame(FramePool pool, byte[] rgba, int width, int height, long generation, double at)
        { this.pool = pool; Rgba = rgba; Width = width; Height = height; Generation = generation; At = at; }
        public PooledFrame AddRef() { Interlocked.Increment(ref refs); return this; }
        public void Release()
        {
            int r = Interlocked.Decrement(ref refs);
            if (r == 0) pool?.Return(Rgba);
            else if (r < 0) throw new InvalidOperationException("PooledFrame released twice");
        }
    }

    // Latest-wins slot whose Put/Clear release the displaced, never-consumed frame.
    // Take() transfers the reference to the caller, who must Release() it.
    public sealed class LatestFrame
    {
        PooledFrame value;
        public void Put(PooledFrame frame) { Interlocked.Exchange(ref value, frame)?.Release(); }
        public PooledFrame Take() => Interlocked.Exchange(ref value, null);
        public void Clear() { Interlocked.Exchange(ref value, null)?.Release(); }
    }
}
