using System;
using System.Collections.Generic;
using PeakWebcam.Media;

namespace PeakWebcam
{
    // Receive-side counters for one sender. Main thread only.
    public sealed class PeerVideoStats
    {
        public long Chunks, Bytes, Frames, Keyframes, FecRecovered, Incomplete, Late, Duplicates, Corrupt, Gaps, RedundantParity, KeyRequests;
        public double LastChunkAt, LastFrameAt;
    }

    // Per-sender reassembly for unsequenced delivery: up to three frames in flight,
    // released strictly in sequence order. A complete frame that follows a gap waits up to
    // ReorderWindow for the missing frame before the gap is accepted. A partial frame dies at
    // its deadline (counted from its first chunk). Single losses per parity group are rebuilt.
    public sealed class FrameReassembler
    {
        public const int SlotCount = 3;
        public const double ReorderWindow = 0.1, FrameDeadline = 0.5, KeyframeDeadline = 1.0;
        const int Payload = WebcamProtocol.MaxChunkPayload;

        sealed class Slot
        {
            public bool Used, Complete, Keyframe, SourceStale;
            public uint Sequence;
            public int Width, Height, Fps, Total, Count, Span, SendTime, Received, Groups;
            public double Began, CompletedAt;
            public byte[] Data, Parity = Array.Empty<byte>();
            public readonly bool[] Seen = new bool[WebcamProtocol.MaxChunks], ParitySeen = new bool[WebcamProtocol.MaxChunks];
            public bool Matches(in VideoChunk c) => c.TotalLength == Total && c.DataChunks == Count && c.Width == Width && c.Height == Height && c.Fps == Fps
                && c.Keyframe == Keyframe && c.SourceStale == SourceStale && c.FecSpan == Span && c.SendTime == SendTime;
        }

        readonly Slot[] slots = new Slot[SlotCount];
        readonly Queue<EncodedFrame> ready = new Queue<EncodedFrame>(8);
        long stream, closed;
        uint released;
        bool any;
        public readonly PeerVideoStats Stats;
        public FrameReassembler(PeerVideoStats stats = null) { Stats = stats ?? new PeerVideoStats(); for (int i = 0; i < SlotCount; i++) slots[i] = new Slot(); }
        public long Stream => stream;
        public long Closed => closed;
        // Sequence of the last frame handed out for the current stream (0 = none yet).
        public uint LastReleased => released;
        public int RetainedBytes
        {
            get
            {
                int n = 0; foreach (var s in slots) if (s.Used) n += s.Data.Length;
                foreach (var f in ready) n += f.Data.Length;
                return n;
            }
        }
        public int InFlight { get { int n = 0; foreach (var s in slots) if (s.Used) n++; return n; } }

        // Convenience for in-order callers: Push, then return the next released frame (if any).
        public EncodedFrame Accept(in VideoChunk c, double now) { Push(c, now); return TryTake(now, out var f) ? f : null; }

        // Stop received for `id`: nothing of that stream (or older) is ever delivered again.
        public void Close(long id) { closed = Math.Max(closed, id); if (stream <= closed) Clear(); }
        public void Clear() { foreach (var s in slots) Free(s); ready.Clear(); }

        public void Push(in VideoChunk c, double now)
        {
            if (c.Kind != WebcamProtocol.Video && c.Kind != WebcamProtocol.Parity) return;
            Expire(now);
            if (c.Stream <= closed || c.Stream < stream) { Stats.Late++; return; }
            if (c.Stream > stream) { foreach (var s in slots) Free(s); stream = c.Stream; any = false; released = 0; }
            bool parity = c.Kind == WebcamProtocol.Parity;
            if (any && c.Sequence <= released) { if (parity) Stats.RedundantParity++; else Stats.Late++; return; }
            Slot slot = Find(c.Sequence);
            if (slot == null)
            {
                slot = FreeSlot();
                if (slot == null)
                {
                    Slot low = Lowest(false);
                    if (c.Sequence < low.Sequence) { Stats.Late++; return; }
                    if (low.Complete) Release(low); else { Stats.Incomplete++; Free(low); }
                    slot = low;
                }
                Init(slot, c, now);
            }
            else if (!slot.Matches(c)) { Stats.Corrupt++; Free(slot); return; }
            if (slot.Complete) { if (parity) Stats.RedundantParity++; else Stats.Duplicates++; return; }
            if (!parity)
            {
                if (slot.Seen[c.Index]) { Stats.Duplicates++; return; }
                Buffer.BlockCopy(c.Buffer, WebcamProtocol.HeaderSize, slot.Data, c.Index * Payload, c.Length);
                slot.Seen[c.Index] = true; slot.Received++;
                if (slot.Span > 0) TryRebuild(slot, c.Index / slot.Span);
            }
            else
            {
                if (slot.ParitySeen[c.Index]) { Stats.Duplicates++; return; }
                Buffer.BlockCopy(c.Buffer, WebcamProtocol.HeaderSize, slot.Parity, c.Index * Payload, c.Length);
                slot.ParitySeen[c.Index] = true;
                if (!TryRebuild(slot, c.Index) && GroupComplete(slot, c.Index)) Stats.RedundantParity++;
            }
            if (slot.Received == slot.Count)
            {
                // The keyframe flag drives the receiver's decoder gate; it must match the access unit.
                if (AnnexB.IsRandomAccess(slot.Data) != slot.Keyframe) { Stats.Corrupt++; Free(slot); return; }
                slot.Complete = true; slot.CompletedAt = now;
            }
            Advance(now);
        }

        // Next frame in sequence order, or false. Also applies deadlines and the reorder window,
        // so callers poll it every Update even without new chunks.
        public bool TryTake(double now, out EncodedFrame frame)
        {
            Advance(now);
            if (ready.Count > 0) { frame = ready.Dequeue(); return true; }
            frame = null; return false;
        }

        void Advance(double now)
        {
            while (true)
            {
                Expire(now);
                Slot next = Lowest(true); if (next == null) return;
                bool lowerPartial = false;
                foreach (var s in slots) if (s.Used && !s.Complete && s.Sequence < next.Sequence) lowerPartial = true;
                // A keyframe needs no predecessor; only a frame still arriving below it is worth waiting for.
                bool release = any && next.Sequence == released + 1
                    || next.Keyframe && !lowerPartial
                    || now - next.CompletedAt >= ReorderWindow;
                if (!release) return;
                foreach (var s in slots) if (s.Used && !s.Complete && s.Sequence < next.Sequence) { Stats.Incomplete++; Free(s); }
                Release(next);
            }
        }
        void Release(Slot s)
        {
            if (any && s.Sequence != released + 1) Stats.Gaps++;
            ready.Enqueue(new EncodedFrame(s.Data, s.Width, s.Height, s.Fps, stream, s.Sequence, s.Keyframe, s.SourceStale));
            released = s.Sequence; any = true; Stats.Frames++; if (s.Keyframe) Stats.Keyframes++;
            Free(s);
        }
        void Expire(double now)
        {
            foreach (var s in slots)
                if (s.Used && !s.Complete && now - s.Began > (s.Keyframe ? KeyframeDeadline : FrameDeadline)) { Stats.Incomplete++; Free(s); }
        }
        bool TryRebuild(Slot s, int group)
        {
            if (!s.ParitySeen[group]) return false;
            int first = group * s.Span, end = first + Fec.GroupSize(s.Count, group, s.Span), missing = -1;
            for (int i = first; i < end; i++) if (!s.Seen[i]) { if (missing >= 0) return false; missing = i; }
            if (missing < 0) return false;
            Fec.Rebuild(s.Data, s.Total, s.Span, missing, s.Parity, group * Payload);
            s.Seen[missing] = true; s.Received++; Stats.FecRecovered++;
            return true;
        }
        static bool GroupComplete(Slot s, int group)
        {
            int first = group * s.Span, end = first + Fec.GroupSize(s.Count, group, s.Span);
            for (int i = first; i < end; i++) if (!s.Seen[i]) return false;
            return true;
        }
        static void Init(Slot s, in VideoChunk c, double now)
        {
            s.Used = true; s.Complete = false; s.Sequence = c.Sequence; s.Keyframe = c.Keyframe; s.SourceStale = c.SourceStale;
            s.Width = c.Width; s.Height = c.Height; s.Fps = c.Fps; s.Total = c.TotalLength; s.Count = c.DataChunks; s.Span = c.FecSpan; s.SendTime = c.SendTime;
            s.Received = 0; s.Began = now; s.CompletedAt = 0; s.Data = new byte[s.Total];
            Array.Clear(s.Seen, 0, s.Count);
            s.Groups = Fec.Groups(s.Count, s.Span);
            if (s.Groups > 0)
            {
                Array.Clear(s.ParitySeen, 0, s.Groups);
                if (s.Parity.Length < s.Groups * Payload) s.Parity = new byte[s.Groups * Payload];
            }
        }
        static void Free(Slot s) { s.Used = false; s.Complete = false; s.Data = null; }
        Slot Find(uint sequence) { foreach (var s in slots) if (s.Used && s.Sequence == sequence) return s; return null; }
        Slot FreeSlot() { foreach (var s in slots) if (!s.Used) return s; return null; }
        Slot Lowest(bool completeOnly)
        {
            Slot best = null;
            foreach (var s in slots) if (s.Used && (!completeOnly || s.Complete) && (best == null || s.Sequence < best.Sequence)) best = s;
            return best;
        }
    }

    // Token bucket. Check every bucket with CanSpend before taking from any of them.
    public sealed class TrafficBudget
    {
        double rate, credit, last;
        double capacity;
        bool started;
        public TrafficBudget(double perSecond, double burst) { rate = perSecond; capacity = burst; credit = burst; }
        public double Rate { get => rate; set => rate = Math.Max(0, value); }
        public double Capacity { get => capacity; set => capacity = Math.Max(0, value); }
        public double Credit => credit;
        void Refill(double now)
        {
            if (started) credit = Math.Min(capacity, credit + Math.Max(0, now - last) * rate);
            started = true; last = Math.Max(last, now);
        }
        public bool CanSpend(double now, int amount) { Refill(now); return amount >= 0 && amount <= credit; }
        public void Take(int amount) { credit -= amount; }
        public bool Spend(double now, int amount) { if (!CanSpend(now, amount)) return false; Take(amount); return true; }
    }
}
