using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace PeakWebcam
{
    // The only things the pure sender/receiver need from Photon. PhotonEventTransport implements it
    // over PUN; tests implement it with a recording fake. Main thread only.
    public interface IVideoLink
    {
        // InRoom && IsMessageQueueRunning && PeerState==Connected.
        bool Ready { get; }
        // LoadBalancingPeer.QueuedOutgoingCommands (all channels, game traffic included).
        int QueuedOutgoing { get; }
        // Outgoing commands queued on the video channel 3 alone, or -1 when video is not on channel 3
        // or the count is unknown (the sender then gates on QueuedOutgoing).
        int QueuedVideo { get; }
        // PhotonNetwork.ServerTimestamp in ms; 0 = not synchronised yet.
        int ServerTime { get; }
        // One RaiseEvent of packet[0..length) to exactly `targets` (<= 24 actors). dedicated = channel 3,
        // otherwise channel 0. reliable=false means UnreliableUnsequenced. Photon serialises
        // synchronously, so both arrays may be reused as soon as this returns.
        bool Send(byte[] packet, int length, int[] targets, bool dedicated, bool reliable);
    }

    // A peer that receives my packets. Dedicated: it advertises pwc3c >= 4 and my channel 3 is live.
    public struct VideoTarget
    {
        public int Actor;
        public bool Dedicated;
        public VideoTarget(int actor, bool dedicated) { Actor = actor; Dedicated = dedicated; }
    }

    // From settings: [Network] VideoChannel (Shared = force channel 0), [Network] Fec (All = parity on
    // P-frames too; the product default), [Debug] NetSimLossPercent (Photon network simulation, loss
    // only, 0 = off). ExpectedKbps/ExpectedFps: the encoder's configured rate, a floor for the send
    // budget (0 = unknown, measure only).
    public struct TransportOptions
    {
        public bool SharedChannel;
        public bool FecAll;
        public float NetSimLossPercent;
        public int ExpectedKbps, ExpectedFps;
    }

    // What one remote player advertises in its custom properties.
    public struct PeerInfo
    {
        public int Protocol;       // 0 = no mod, 2 = 0.4.x (pwc2), 3 = current (pwc3)
        public string Build;       // pwcv, "" if missing
        public long Stream;        // pwc3s, 0 = not broadcasting
        public int Channels;       // pwc3c, live channel count of its game peer
        public bool WatchesLocal;  // pwc3w contains the local actor
    }

    // Transport counters. Written on the main thread by the sender, the receiver
    // and the Photon adapter; read by Report() and the UI.
    public sealed class TransportStats
    {
        // 0.4.x totals: chunks out, chunks accepted, rejected packets, dropped outgoing frames.
        public long ChunksSent, ChunksReceived, Rejected, DroppedFrames;
        // Sender
        public long FramesSent, ParitySent, RaiseEvents, OverflowDrops, AgeDrops, AbortDrops, GapPurged, AwaitKeySkips, PausedSkips,
            RefusedSends, GatePurges, BackpressurePurges, BudgetWaits, StopsSent, KeyRequestsReceived, InvalidFrames;
        // Receiver: every silent drop has a reason
        public long Malformed, UnknownSender, NotProtocol3, NotSubscribed, StaleStream, StoppedStream, StaleTime,
            OverBudget, TooManySenders, KeyRequestsSent, StopsReceived;
        public long BytesSent, BytesReceived;
        public double SendKbps, ReceiveKbps;
        // Photon peer health, sampled once per second
        public int RoundTripTime = -1, RoundTripVariance, QueuedIncoming, QueuedOutgoing, ResentReliable, Discarded, LiveChannels;
        public long PropertyRepairs;
        public readonly Dictionary<int, PeerVideoStats> Senders = new Dictionary<int, PeerVideoStats>();

        public PeerVideoStats For(int actor)
        {
            if (!Senders.TryGetValue(actor, out var s)) Senders[actor] = s = new PeerVideoStats();
            return s;
        }

        public string Summary()
        {
            var b = new StringBuilder(512);
            var c = CultureInfo.InvariantCulture;
            b.Append("tx=").Append(ChunksSent).Append('/').Append(FramesSent).Append("f par=").Append(ParitySent)
             .Append(" kbps=").Append(SendKbps.ToString("F0", c)).Append('/').Append(ReceiveKbps.ToString("F0", c))
             .Append(" drops[ovf=").Append(OverflowDrops).Append(" age=").Append(AgeDrops).Append(" abort=").Append(AbortDrops)
             .Append(" gap=").Append(GapPurged).Append(" refused=").Append(RefusedSends).Append(" gate=").Append(GatePurges)
             .Append(" backpressure=").Append(BackpressurePurges).Append(']')
             .Append(" rxDrop[malformed=").Append(Malformed).Append(" unknown=").Append(UnknownSender).Append(" notV3=").Append(NotProtocol3)
             .Append(" unsub=").Append(NotSubscribed).Append(" staleStream=").Append(StaleStream).Append(" stopped=").Append(StoppedStream)
             .Append(" staleTime=").Append(StaleTime).Append(" budget=").Append(OverBudget).Append(" senders=").Append(TooManySenders).Append(']')
             .Append(" keyReq=").Append(KeyRequestsSent).Append('/').Append(KeyRequestsReceived)
             .Append(" photon[rtt=").Append(RoundTripTime).Append('/').Append(RoundTripVariance).Append(" qIn=").Append(QueuedIncoming)
             .Append(" qOut=").Append(QueuedOutgoing).Append(" resent=").Append(ResentReliable).Append(" discarded=").Append(Discarded)
             .Append(" ch=").Append(LiveChannels).Append(" propRepair=").Append(PropertyRepairs).Append(']');
            foreach (var pair in Senders)
            {
                var s = pair.Value;
                b.Append(" a").Append(pair.Key).Append("[rx=").Append(s.Chunks).Append(" f=").Append(s.Frames).Append(" k=").Append(s.Keyframes)
                 .Append(" fec=").Append(s.FecRecovered).Append(" inc=").Append(s.Incomplete).Append(" gap=").Append(s.Gaps)
                 .Append(" late=").Append(s.Late).Append(" bad=").Append(s.Corrupt).Append(']');
            }
            return b.ToString();
        }
    }
}
