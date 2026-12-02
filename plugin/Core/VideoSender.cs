using System;
using System.Collections.Generic;
using PeakWebcam.Media;

namespace PeakWebcam
{
    // Outgoing video for one published stream. Pure: Photon is reached only through
    // IVideoLink, time is passed in. Main thread only.
    //  - gate: nothing leaves unless the link is ready and the queue that actually holds video
    //    back is short (channel 3's own queue when every recipient is on channel 3, else Photon's whole
    //    outgoing queue); a gate closed for 0.25 s, or that queue above 200 for 1 s, purges and resumes
    //    at a keyframe. Other channels' backlog (e.g. PEAK Director, another mod by the same author) only counts past 1000 for 3 s.
    //  - pacing: two token buckets (bytes, chunks) at 1.4x max(measured encoder output,
    //    configured bitrate), both checked before either is spent; a Pump sends at most what the chunk
    //    bucket earns in that frame (>= 3, >= 6 after a slow frame, <= 12), so the buckets, not the
    //    game's frame rate, set the pace.
    //  - drops: bounded queue, age limits, mid-frame abort; every drop applies the gap rule.
    //    A P-frame's age does not count the time it waited behind a keyframe in flight.
    //  - targets: new recipients join at the next keyframe; leavers are removed at once.
    public sealed class VideoSender
    {
        public const int MaxQueue = 6, MaxTargetsPerSend = 24, ChunksPerUpdate = 3, ChunksPerSlowUpdate = 6, MaxChunksPerUpdate = 12;
        public const int QueueSoftLimit = 60, QueueHardLimit = 200, TotalHardLimit = 1000, ByteBurst = 16 * 1024, EventBurst = 8;
        public const double SlowUpdate = 0.040, FrameMaxAge = 0.25, KeyframeMaxAge = 0.5, AbortAge = 0.6, GateGrace = 0.25, BackpressureSeconds = 1.0, TotalBackpressureSeconds = 3.0;
        public const double BudgetFactor = 1.4, MinByteRate = 15000, MinChunkRate = 20, DefaultByteRate = 40000, DefaultChunkRate = 50;

        struct Entry { public EncodedFrame Frame; public double Born; }

        readonly IVideoLink link;
        readonly TransportStats stats;
        readonly Action<string> log;
        readonly List<Entry> queue = new List<Entry>(MaxQueue + 1);
        readonly List<VideoTarget> active = new List<VideoTarget>(32), pending = new List<VideoTarget>(32);
        readonly List<int> scratch = new List<int>(64);
        readonly int[][] sized = new int[MaxTargetsPerSend + 1][];
        readonly byte[] packet = new byte[WebcamProtocol.MaxPacket];
        readonly TrafficBudget bytes = new TrafficBudget(BudgetFactor * DefaultByteRate, ByteBurst), events = new TrafficBudget(BudgetFactor * DefaultChunkRate, EventBurst);
        long stream;
        bool awaitKey = true, gatePurged, recipientsChanged = true, fecAll;
        EncodedFrame current;
        double currentBorn;
        int span, groups, count, nextData, nextGroup, sendTime;
        double lastPump = -1, closedSince = -1, overSince = -1, totalOverSince = -1, windowStart = -1, windowBytes, windowChunks;
        double byteRate = DefaultByteRate, chunkRate = DefaultChunkRate, byteFloor, chunkFloor;
        double frameTime, slack;          // smoothed seconds between Pumps; extra age/burst allowance
        double keyStart = -1, keyDone = -1;   // flight of the last keyframe; a P-frame's age excuses waiting behind it
        int floorKbps = -1, floorFps = -1;
        bool floorFec;
        int[] recipientActors = Array.Empty<int>();

        public VideoSender(IVideoLink link, TransportStats stats, Action<string> log = null) { this.link = link; this.stats = stats ?? new TransportStats(); this.log = log; }

        public long Stream => stream;
        public bool AwaitingKeyframe => awaitKey;
        public int QueuedFrames => queue.Count + (current != null ? 1 : 0);
        public int ActiveCount => active.Count;
        public int PendingCount => pending.Count;
        public double ByteRateLimit => bytes.Rate;
        public double ChunkRateLimit => events.Rate;
        // Actors receiving or about to receive (joining at the next keyframe) my video; sorted, cached.
        public int[] RecipientActors
        {
            get
            {
                if (!recipientsChanged) return recipientActors;
                recipientsChanged = false;
                if (stream == 0 || active.Count + pending.Count == 0) return recipientActors = Array.Empty<int>();
                var all = new int[active.Count + pending.Count]; int n = 0;
                foreach (var t in active) all[n++] = t.Actor;
                foreach (var t in pending) all[n++] = t.Actor;
                Array.Sort(all); return recipientActors = all;
            }
        }
        public bool IsActive(int actor) { foreach (var t in active) if (t.Actor == actor) return true; return false; }
        public bool IsPending(int actor) { foreach (var t in pending) if (t.Actor == actor) return true; return false; }

        // 0 = publish nothing. A change between ids is a soft switch: the queue is dropped and the
        // next frame sent is the new stream's first keyframe; recipients stay as they are.
        public void SetStream(long id)
        {
            if (id < 0) id = 0;
            if (id == stream) return;
            stream = id; Purge(); awaitKey = true; recipientsChanged = true;
        }

        // Replaces the recipient set. Unknown actors join as pending; missing ones leave immediately.
        public void SetRecipients(IReadOnlyList<VideoTarget> targets)
        {
            for (int i = active.Count - 1; i >= 0; i--) if (IndexOf(targets, active[i].Actor) < 0) { active.RemoveAt(i); recipientsChanged = true; }
            for (int i = pending.Count - 1; i >= 0; i--) if (IndexOf(targets, pending[i].Actor) < 0) { pending.RemoveAt(i); recipientsChanged = true; }
            for (int i = 0; i < targets.Count; i++)
            {
                var t = targets[i]; if (t.Actor <= 0) continue;
                int a = IndexOf(active, t.Actor); if (a >= 0) { active[a] = t; continue; }
                int p = IndexOf(pending, t.Actor); if (p >= 0) { pending[p] = t; continue; }
                pending.Add(t); recipientsChanged = true;
            }
        }

        // born: when the encoder produced the frame, on the clock later passed to Pump.
        public void Offer(EncodedFrame frame, double born)
        {
            if (stream == 0 || frame == null || frame.Stream != stream) return;
            if (!WebcamProtocol.ValidFrame(frame)) { stats.InvalidFrames++; return; }
            int chunks = WebcamProtocol.Chunks(frame.Data.Length), parity = frame.Keyframe || fecAll ? Fec.Groups(chunks, Fec.KeyframeSpan) : 0;
            windowBytes += frame.Data.Length + (chunks + parity) * WebcamProtocol.HeaderSize + parity * WebcamProtocol.MaxChunkPayload;
            windowChunks += chunks + parity;
            if (active.Count + pending.Count == 0) { awaitKey = true; return; }
            // Gate closed past its grace (loading screen): queue nothing; resume at a keyframe.
            if (gatePurged) { stats.PausedSkips++; return; }
            if (awaitKey && !frame.Keyframe) { stats.AwaitKeySkips++; return; }
            if (queue.Count >= MaxQueue) Overflow();
            if (awaitKey && !frame.Keyframe) { stats.AwaitKeySkips++; return; }
            queue.Add(new Entry { Frame = frame, Born = born });
            if (frame.Keyframe) awaitKey = false;
        }

        public void Pump(double now, TransportOptions options)
        {
            double dt = lastPump < 0 ? 0 : now - lastPump; lastPump = now; fecAll = options.FecAll;
            // A slow game (e.g. 6 fps on a weak laptop) pumps only every ~160 ms, so every frame waits
            // up to one game frame before it can leave. Age limits and bursts stretch with the smoothed
            // frame time; at 60 fps this adds ~25 ms and changes nothing.
            // Slow average (~20 pumps) so a steady low frame rate counts but a single hitch barely does.
            if (dt > 0) frameTime = frameTime <= 0 ? Math.Min(dt, 0.25) : 0.95 * frameTime + 0.05 * Math.Min(dt, 0.25);
            slack = 1.5 * frameTime;
            UpdateFloors(options);
            UpdateRates(now);
            events.Capacity = Math.Max(EventBurst, events.Rate * slack + 1);
            bytes.Capacity = Math.Max(ByteBurst, bytes.Rate * slack);
            if (stream == 0) return;
            bool ready = link.Ready; int total = link.QueuedOutgoing, queued = VideoBacklog(total);
            if (queued > QueueHardLimit)
            {
                if (overSince < 0) overSince = now;
                else if (now - overSince > BackpressureSeconds)
                {
                    overSince = now; stats.BackpressurePurges++; PurgeAsDrops(); awaitKey = true;
                    log?.Invoke("video send backpressure: video queue " + queued + " (Photon total " + total + "), purged; resuming at keyframe");
                }
            }
            else overSince = -1;
            // Safety net while the gate follows channel 3 alone: a runaway backlog on the other channels.
            if (queued != total && total > TotalHardLimit)
            {
                if (totalOverSince < 0) totalOverSince = now;
                else if (now - totalOverSince > TotalBackpressureSeconds)
                {
                    totalOverSince = now; stats.BackpressurePurges++; PurgeAsDrops(); awaitKey = true;
                    log?.Invoke("video send backpressure: Photon total queue " + total + " for " + TotalBackpressureSeconds + " s, purged; resuming at keyframe");
                }
            }
            else totalOverSince = -1;
            if (!ready || queued > QueueSoftLimit)
            {
                if (closedSince < 0) closedSince = now;
                else if (!gatePurged && now - closedSince > GateGrace) { gatePurged = true; stats.GatePurges++; PurgeAsDrops(); awaitKey = true; }
                return;
            }
            closedSince = -1; gatePurged = false;
            int cap = UpdateCap(dt, events.Rate);
            for (int sent = 0; sent < cap;)
            {
                if (current == null && !StartNext(now, options)) return;
                if (now - currentBorn > AbortAge + slack) { stats.AbortDrops++; Abort(); continue; }
                if (active.Count == 0) { current = null; continue; }
                bool parity = span > 0 && nextGroup < groups && nextData >= Math.Min((nextGroup + 1) * span, count);
                int length = WebcamProtocol.HeaderSize + (parity ? Fec.ParityLength(current.Data.Length, nextGroup, span) : WebcamProtocol.ChunkLength(current.Data.Length, nextData));
                if (!bytes.CanSpend(now, length) || !events.CanSpend(now, 1)) { stats.BudgetWaits++; return; }
                if (parity) WebcamProtocol.WriteParity(current, nextGroup, sendTime, span, packet);
                else WebcamProtocol.WriteVideo(current, nextData, sendTime, span, packet);
                if (!SendSplit(length, active, false))
                {
                    stats.RefusedSends++; Abort();
                    if (stats.RefusedSends % 50 == 1) log?.Invoke("video send refused by Photon (" + stats.RefusedSends + "); frame aborted, resuming at keyframe");
                    return;
                }
                bytes.Take(length); events.Take(1);
                stats.ChunksSent++; stats.BytesSent += length;
                if (parity) { stats.ParitySent++; nextGroup++; } else nextData++;
                sent++;
                if (nextData >= count && nextGroup >= groups) { stats.FramesSent++; if (current.Keyframe) keyDone = now; current = null; }
            }
        }

        // Header-only reliable control packet (Stop, KeyReq) to `targets`, split like video.
        public bool SendControl(byte kind, long id, uint sequence, IReadOnlyList<VideoTarget> targets)
        {
            if (id <= 0 || targets == null || targets.Count == 0) return false;
            int length = WebcamProtocol.WriteControl(kind, id, sequence, packet);
            return SendSplit(length, targets, true);
        }

        // Drops everything queued without counting drops (switch, stop, room change).
        public void Purge() { queue.Clear(); current = null; keyStart = -1; keyDone = -1; }

        // Chunks one Pump may send: what the chunk bucket earns over dt (+1), at least 3 (6 after a
        // frame slower than 40 ms) and at most 12. A game at 25-40 fps is then not throttled below the
        // bucket rate, and one long hitch still cannot dump the whole queue at once.
        public static int UpdateCap(double dt, double chunkRate)
        {
            int floor = dt > SlowUpdate ? ChunksPerSlowUpdate : ChunksPerUpdate;
            double earned = Math.Max(0, dt) * Math.Max(0, chunkRate);
            int cap = earned >= MaxChunksPerUpdate ? MaxChunksPerUpdate : (int)Math.Ceiling(earned) + 1;
            return Math.Min(MaxChunksPerUpdate, Math.Max(floor, cap));
        }
        public void ClearRecipients() { active.Clear(); pending.Clear(); recipientsChanged = true; }

        bool StartNext(double now, TransportOptions options)
        {
            while (queue.Count > 0)
            {
                var e = queue[0];
                if (Age(e, now) > (e.Frame.Keyframe ? KeyframeMaxAge : FrameMaxAge) + slack)
                {
                    queue.RemoveAt(0); stats.AgeDrops++; stats.DroppedFrames++; GapRule(0); continue;
                }
                queue.RemoveAt(0);
                if (e.Frame.Keyframe && pending.Count > 0)
                {
                    // Joiners start with this keyframe's chunk 0, never mid-GOP.
                    foreach (var t in pending) Insert(active, t);
                    pending.Clear(); recipientsChanged = true;
                }
                if (active.Count == 0) continue;
                current = e.Frame; currentBorn = e.Born;
                if (current.Keyframe) { keyStart = now; keyDone = -1; }
                count = WebcamProtocol.Chunks(current.Data.Length);
                span = current.Keyframe || options.FecAll ? Fec.KeyframeSpan : 0;
                groups = Fec.Groups(count, span); nextData = 0; nextGroup = 0;
                sendTime = link.ServerTime;
                return true;
            }
            return false;
        }

        // The in-flight frame is abandoned. Receivers miss data only if some data chunk is unsent;
        // trailing parity alone is not a gap.
        void Abort()
        {
            bool gap = nextData < count;
            if (current != null && current.Keyframe) keyDone = Math.Max(keyStart, lastPump);
            current = null;
            if (!gap) { stats.FramesSent++; return; }
            stats.DroppedFrames++; GapRule(0);
        }

        // After a frame is dropped, every queued P-frame up to the next keyframe is undecodable
        // for the receivers. Purge them; if no keyframe is queued, wait for the next one.
        void GapRule(int from)
        {
            while (from < queue.Count && !queue[from].Frame.Keyframe) { queue.RemoveAt(from); stats.GapPurged++; stats.DroppedFrames++; }
            if (from >= queue.Count) awaitKey = true;
        }

        void Overflow()
        {
            int victim = -1;
            for (int i = 0; i < queue.Count; i++) if (!queue[i].Frame.Keyframe) { victim = i; break; }
            if (victim < 0) victim = 0; // only keyframes queued: drop the oldest, never the newest
            queue.RemoveAt(victim); stats.OverflowDrops++; stats.DroppedFrames++; GapRule(victim);
        }

        void PurgeAsDrops()
        {
            if (current != null && nextData < count) stats.DroppedFrames++;
            stats.DroppedFrames += queue.Count;
            Purge();
        }

        // Seconds a queued frame has waited, minus the time a P-frame spent behind a keyframe in flight:
        // that wait is the keyframe's burst draining, not staleness. AbortAge still bounds the latency.
        double Age(Entry e, double now)
        {
            double age = now - e.Born;
            if (e.Frame.Keyframe || keyStart < 0 || keyDone < 0) return age;
            double excused = Math.Min(keyDone, now) - Math.Max(e.Born, keyStart);
            return excused > 0 ? age - excused : age;
        }

        // The queue that holds my video back. With every recipient on channel 3 that is channel 3's own
        // backlog: other channels (PEAK on 0, PEAK Director speech) never block it in
        // EnetPeer.SendOutgoingCommands. A channel-0 recipient shares channel 0, so then the total counts.
        int VideoBacklog(int total)
        {
            int video = link.QueuedVideo;
            if (video < 0) return total;
            foreach (var t in active) if (!t.Dedicated) return total;
            foreach (var t in pending) if (!t.Dedicated) return total;
            return video;
        }

        // Budget floors from the configured bitrate, so the first GOP after a start or an upward soft
        // switch is not paced at the previous (or default) rate while the measurement catches up.
        void UpdateFloors(TransportOptions options)
        {
            if (options.ExpectedKbps == floorKbps && options.ExpectedFps == floorFps && options.FecAll == floorFec) return;
            floorKbps = options.ExpectedKbps; floorFps = options.ExpectedFps; floorFec = options.FecAll;
            if (floorKbps <= 0 || floorFps <= 0) { byteFloor = 0; chunkFloor = 0; }
            else
            {
                var v = new QualityValues(0, floorFps, floorKbps);
                double data = QualityTiers.EstimateDataChunksPerSecond(v), all = QualityTiers.EstimateChunksPerSecond(v, floorFec);
                chunkFloor = all;
                byteFloor = floorKbps * 125.0 + all * WebcamProtocol.HeaderSize + (all - data) * WebcamProtocol.MaxChunkPayload;
            }
            ApplyRates();
        }

        void UpdateRates(double now)
        {
            if (windowStart < 0) { windowStart = now; return; }
            double elapsed = now - windowStart;
            if (elapsed < 1) return;
            if (windowChunks > 0)
            {
                byteRate = 0.5 * byteRate + 0.5 * windowBytes / elapsed;
                chunkRate = 0.5 * chunkRate + 0.5 * windowChunks / elapsed;
            }
            windowStart = now; windowBytes = 0; windowChunks = 0;
            ApplyRates();
        }

        void ApplyRates()
        {
            bytes.Rate = BudgetFactor * Math.Max(MinByteRate, Math.Max(byteRate, byteFloor));
            events.Rate = BudgetFactor * Math.Max(MinChunkRate, Math.Max(chunkRate, chunkFloor));
        }

        bool SendSplit(int length, IReadOnlyList<VideoTarget> targets, bool reliable)
        {
            bool ok = SendSet(length, targets, true, reliable);
            return SendSet(length, targets, false, reliable) && ok;
        }
        bool SendSet(int length, IReadOnlyList<VideoTarget> targets, bool dedicated, bool reliable)
        {
            scratch.Clear();
            for (int i = 0; i < targets.Count; i++) if (targets[i].Dedicated == dedicated) scratch.Add(targets[i].Actor);
            bool ok = true;
            for (int start = 0; start < scratch.Count; start += MaxTargetsPerSend)
            {
                int n = Math.Min(MaxTargetsPerSend, scratch.Count - start);
                var array = sized[n] ?? (sized[n] = new int[n]);
                for (int i = 0; i < n; i++) array[i] = scratch[start + i];
                stats.RaiseEvents++;
                if (!link.Send(packet, length, array, dedicated, reliable)) ok = false;
            }
            return ok;
        }

        static int IndexOf(IReadOnlyList<VideoTarget> list, int actor) { for (int i = 0; i < list.Count; i++) if (list[i].Actor == actor) return i; return -1; }
        static void Insert(List<VideoTarget> list, VideoTarget t)
        {
            int i = 0; while (i < list.Count && list[i].Actor < t.Actor) i++;
            if (i < list.Count && list[i].Actor == t.Actor) list[i] = t; else list.Insert(i, t);
        }
    }
}
