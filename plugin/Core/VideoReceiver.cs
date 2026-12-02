using System;
using System.Collections.Generic;
using PeakWebcam.Media;

namespace PeakWebcam
{
    // Incoming video from every subscribed sender. Pure: Photon is reached only through
    // IVideoLink, peer facts and time are passed in. Main thread only.
    // A chunk is accepted only from a protocol-3 peer I subscribe to, for a stream at least as new
    // as the one it advertises (the property travels on another channel), newer than its
    // last Stop, at most 700 ms old by server time, and within the per-sender budgets.
    public sealed class VideoReceiver
    {
        public const int MaxSenders = 32, StaleMilliseconds = 700, BytesPerSecond = 240000, PacketsPerSecond = 300;
        public const double ZeroAdvertisedSeconds = 3, KeyRequestDelay = 1.5, KeyRequestInterval = 2;

        sealed class Peer
        {
            public int Protocol;
            public long Advertised;
            public bool Dedicated, KeyframeSeen, AutoRequested;
            public double SubscribedAt, ZeroSince = -1, LastKeyRequest = double.NegativeInfinity;
            public FrameReassembler Frames;
            public TrafficBudget Bytes, Packets;
        }

        readonly IVideoLink link;
        readonly TransportStats stats;
        readonly Dictionary<int, Peer> peers = new Dictionary<int, Peer>();
        readonly Dictionary<int, long> stopped = new Dictionary<int, long>();
        readonly List<int> scratch = new List<int>(32);
        readonly byte[] packet = new byte[WebcamProtocol.HeaderSize];
        readonly int[] single = new int[1];
        int receiving;

        public event Action<int, EncodedFrame> Frame;
        public event Action<int> Ended;
        public event Action<int> KeyframeRequested;
        // My own published stream; incoming KeyReq for anything else is stale and ignored.
        public long LocalStream { get; set; }

        public VideoReceiver(IVideoLink link, TransportStats stats) { this.link = link; this.stats = stats ?? new TransportStats(); }

        public bool IsSubscribed(int actor) => peers.ContainsKey(actor);
        public int Receiving => receiving;
        public long StoppedAt(int actor) => stopped.TryGetValue(actor, out long s) ? s : 0;
        public long StreamOf(int actor) => peers.TryGetValue(actor, out var p) && p.Frames != null ? p.Frames.Stream : 0;
        public int RetainedBytes { get { int n = 0; foreach (var p in peers.Values) if (p.Frames != null) n += p.Frames.RetainedBytes; return n; } }

        // The actors I subscribe to (my pwc3w). Leaving the set drops receive state without Ended:
        // the runtime decided it and tears its own remote down.
        public void SetWatch(IReadOnlyList<int> actors, double now)
        {
            scratch.Clear();
            foreach (var pair in peers) if (!Contains(actors, pair.Key)) scratch.Add(pair.Key);
            foreach (int actor in scratch) { Drop(actor); peers.Remove(actor); }
            for (int i = 0; i < actors.Count; i++)
            {
                int actor = actors[i];
                if (actor > 0 && !peers.ContainsKey(actor)) peers[actor] = new Peer { SubscribedAt = now };
            }
        }

        // Latest advertised facts for a player (1 s scan and every packet).
        public void UpdatePeer(int actor, int protocol, long advertised, bool dedicated, double now)
        {
            if (!peers.TryGetValue(actor, out var p)) return;
            p.Protocol = protocol; p.Dedicated = dedicated; p.Advertised = advertised;
            if (advertised != 0) p.ZeroSince = -1; else if (p.ZeroSince < 0) p.ZeroSince = now;
        }

        public void PlayerLeft(int actor)
        {
            bool had = peers.TryGetValue(actor, out var p) && p.Frames != null;
            Drop(actor); peers.Remove(actor); stopped.Remove(actor); stats.Senders.Remove(actor);
            if (had) Ended?.Invoke(actor);
        }

        // Every player not passing `present` has left.
        public void Prune(Predicate<int> present)
        {
            scratch.Clear();
            foreach (var pair in peers) if (!present(pair.Key)) scratch.Add(pair.Key);
            foreach (var pair in stopped) if (!present(pair.Key) && !scratch.Contains(pair.Key)) scratch.Add(pair.Key);
            foreach (var pair in stats.Senders) if (!present(pair.Key) && !scratch.Contains(pair.Key)) scratch.Add(pair.Key);
            for (int i = 0; i < scratch.Count; i++) PlayerLeft(scratch[i]);
        }

        // Room changed: everything ends, Stop watermarks are forgotten.
        public void Reset()
        {
            scratch.Clear();
            foreach (var pair in peers) if (pair.Value.Frames != null) scratch.Add(pair.Key);
            peers.Clear(); stopped.Clear(); stats.Senders.Clear(); receiving = 0;
            for (int i = 0; i < scratch.Count; i++) Ended?.Invoke(scratch[i]);
        }

        public void OnPacket(int actor, in VideoChunk c, int protocol, long advertised, bool dedicated, double now, int serverNow)
        {
            if (c.Kind == WebcamProtocol.KeyReq)
            {
                if (LocalStream > 0 && c.Stream == LocalStream) { stats.KeyRequestsReceived++; KeyframeRequested?.Invoke(actor); }
                return;
            }
            UpdatePeer(actor, protocol, advertised, dedicated, now);
            if (c.Kind == WebcamProtocol.Stop) { OnStop(actor, c.Stream); return; }
            if (protocol != 3) { stats.NotProtocol3++; stats.Rejected++; return; }
            if (!peers.TryGetValue(actor, out var p)) { stats.NotSubscribed++; return; }
            if (c.Stream < advertised) { stats.StaleStream++; return; }
            if (stopped.TryGetValue(actor, out long stoppedAt) && c.Stream <= stoppedAt) { stats.StoppedStream++; return; }
            // Either clock unknown (0) disables the check; ServerTimestamp wraps, hence unchecked.
            if (serverNow != 0 && c.SendTime != 0 && unchecked(serverNow - c.SendTime) > StaleMilliseconds) { stats.StaleTime++; return; }
            if (p.Frames == null)
            {
                if (receiving >= MaxSenders) { stats.TooManySenders++; return; }
                p.Frames = new FrameReassembler(stats.For(actor));
                p.Bytes = new TrafficBudget(BytesPerSecond, BytesPerSecond); p.Packets = new TrafficBudget(PacketsPerSecond, PacketsPerSecond);
                receiving++;
            }
            int length = WebcamProtocol.HeaderSize + c.Length;
            if (!p.Bytes.CanSpend(now, length) || !p.Packets.CanSpend(now, 1)) { stats.OverBudget++; stats.Rejected++; return; }
            p.Bytes.Take(length); p.Packets.Take(1);
            // Chunks can overtake the property that announces their stream: live video restarts the zero timer.
            if (p.ZeroSince >= 0) p.ZeroSince = now;
            stats.ChunksReceived++; stats.BytesReceived += length;
            var s = p.Frames.Stats; s.Chunks++; s.Bytes += length; s.LastChunkAt = now;
            p.Frames.Push(c, now);
            Drain(actor, p, now);
        }

        // Delivers frames whose reorder window or deadline expired, sends the subscription KeyReq,
        // and ends senders that have advertised no stream for 3 s.
        public void Tick(double now)
        {
            scratch.Clear();
            foreach (var pair in peers)
            {
                var p = pair.Value;
                if (p.Frames != null) Drain(pair.Key, p, now);
                if (!p.AutoRequested && !p.KeyframeSeen && p.Protocol == 3 && p.Advertised > 0 && now - p.SubscribedAt > KeyRequestDelay) scratch.Add(-pair.Key);
                if (p.Frames != null && p.Advertised == 0 && p.ZeroSince >= 0 && now - p.ZeroSince > ZeroAdvertisedSeconds) scratch.Add(pair.Key);
            }
            for (int i = 0; i < scratch.Count; i++)
            {
                int actor = scratch[i];
                if (actor < 0) { if (peers.TryGetValue(-actor, out var p)) { p.AutoRequested = true; RequestKeyframe(-actor, now); } continue; }
                Drop(actor); Ended?.Invoke(actor);
            }
        }

        // KeyReq to a subscribed sender; at most one per KeyRequestInterval per sender.
        public bool RequestKeyframe(int actor, double now)
        {
            if (!peers.TryGetValue(actor, out var p) || now - p.LastKeyRequest < KeyRequestInterval) return false;
            long stream = p.Frames != null && p.Frames.Stream > 0 ? p.Frames.Stream : p.Advertised;
            if (stream <= 0 || p.Protocol != 3) return false;
            p.LastKeyRequest = now;
            WebcamProtocol.WriteControl(WebcamProtocol.KeyReq, stream, p.Frames != null && p.Frames.Stream == stream ? p.Frames.LastReleased : 0, packet);
            single[0] = actor;
            if (!link.Send(packet, WebcamProtocol.HeaderSize, single, p.Dedicated, true)) return false;
            stats.KeyRequestsSent++; stats.For(actor).KeyRequests++;
            return true;
        }

        void OnStop(int actor, long stream)
        {
            stats.StopsReceived++;
            stopped.TryGetValue(actor, out long previous);
            stopped[actor] = Math.Max(previous, stream);
            long tracked = peers.TryGetValue(actor, out var p) && p.Frames != null ? p.Frames.Stream : 0;
            // A Stop for a stream older than the one on screen is stale; it only raises the watermark.
            if (stream < tracked) return;
            Drop(actor);
            Ended?.Invoke(actor);
        }

        void Drain(int actor, Peer p, double now)
        {
            while (p.Frames != null && p.Frames.TryTake(now, out var frame))
            {
                if (frame.Keyframe) p.KeyframeSeen = true;
                p.Frames.Stats.LastFrameAt = now;
                Frame?.Invoke(actor, frame);
            }
        }

        // Forgets the receive state of one sender; keeps the subscription and the Stop watermark.
        void Drop(int actor)
        {
            if (peers.TryGetValue(actor, out var p) && p.Frames != null) { p.Frames = null; p.Bytes = null; p.Packets = null; receiving--; }
        }

        static bool Contains(IReadOnlyList<int> list, int value) { for (int i = 0; i < list.Count; i++) if (list[i] == value) return true; return false; }
    }
}
