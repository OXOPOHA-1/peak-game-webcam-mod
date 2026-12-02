using System;
using System.Collections.Generic;
using System.Diagnostics;
using ExitGames.Client.Photon;
using Photon.Pun;
using Photon.Realtime;
using PeakWebcam.Media;

namespace PeakWebcam
{
    // Thin PUN adapter for protocol 3. All decisions live in VideoSender / VideoReceiver /
    // PropertySync; this class only reads Photon state, raises events and publishes properties.
    // Main thread only (Tick from Plugin.Update; EventReceived is dispatched by PUN on the main thread).
    public sealed class PhotonEventTransport : IDisposable
    {
        public const byte VideoEvent = 199;
        public const double ScanInterval = 1;

        sealed class Link : IVideoLink
        {
            static readonly SendOptions Video3 = new SendOptions { DeliveryMode = DeliveryMode.UnreliableUnsequenced, Channel = PhotonChannels.VideoChannel, Encrypt = false };
            static readonly SendOptions Video0 = new SendOptions { DeliveryMode = DeliveryMode.UnreliableUnsequenced, Channel = 0, Encrypt = false };
            static readonly SendOptions Control3 = new SendOptions { DeliveryMode = DeliveryMode.Reliable, Channel = PhotonChannels.VideoChannel, Encrypt = false };
            static readonly SendOptions Control0 = new SendOptions { DeliveryMode = DeliveryMode.Reliable, Channel = 0, Encrypt = false };
            readonly RaiseEventOptions options = new RaiseEventOptions { CachingOption = EventCaching.DoNotCache };
            // Non-pooled slice over the sender's packet buffer: Photon serialises it like byte[] (same
            // wire bytes) and its Release() is a no-op, so no per-chunk array is allocated.
            readonly ByteArraySlice slice = new ByteArraySlice();
            readonly Action<Exception> fault;
            public LoadBalancingPeer Peer;
            public bool DedicatedLive;
            public Link(Action<Exception> fault) { this.fault = fault; }
            public bool Ready => Peer != null && PhotonNetwork.InRoom && PhotonNetwork.IsMessageQueueRunning && Peer.PeerState == PeerStateValue.Connected;
            public int QueuedOutgoing => Peer != null ? Peer.QueuedOutgoingCommands : 0;
            public int QueuedVideo => DedicatedLive && Peer != null ? PhotonChannels.QueuedOnChannel(Peer, PhotonChannels.VideoChannel) : -1;
            public int ServerTime => PhotonNetwork.ServerTimestamp;
            public bool Send(byte[] packet, int length, int[] targets, bool dedicated, bool reliable)
            {
                if (Peer == null || !PhotonNetwork.InRoom || targets == null || targets.Length == 0) return false;
                // Re-check the field right before sending: channel >= ChannelCount is a SendError.
                if (dedicated && !(DedicatedLive && Peer.ChannelCount > PhotonChannels.VideoChannel)) dedicated = false;
                options.TargetActors = targets; slice.Buffer = packet; slice.Offset = 0; slice.Count = length;
                try
                {
                    return PhotonNetwork.RaiseEvent(VideoEvent, slice, options, reliable ? (dedicated ? Control3 : Control0) : (dedicated ? Video3 : Video0));
                }
                catch (Exception ex)
                {
                    if (dedicated) DedicatedLive = false;
                    fault(ex); return false;
                }
                finally { options.TargetActors = null; slice.Buffer = null; slice.Count = 0; }
            }
        }

        readonly Action<string> log;
        readonly TransportStats stats = new TransportStats();
        readonly Link link;
        readonly VideoSender sender;
        readonly VideoReceiver receiver;
        readonly PropertySync properties = new PropertySync();
        readonly RecipientSpawnGate spawn = new RecipientSpawnGate();
        readonly HashSet<int> loading = new HashSet<int>();
        readonly List<VideoTarget> recipients = new List<VideoTarget>(32), everyone = new List<VideoTarget>(32);
        readonly List<int> scratch = new List<int>(40);
        readonly Predicate<int> present;
        readonly string build = BuildInfo.Full;
        LoadBalancingClient client;
        LoadBalancingPeer simulatedPeer;
        Room room;
        int[] watchSource, watch = Array.Empty<int>();
        int liveChannels, appliedLoss;
        bool channelLogged;
        long stopSentFor, lastAdvertised, refusedStream, bytesSentAt, bytesReceivedAt;
        double nextScan, rateAt = -1, faultAt = -100;

        public event Action<int, EncodedFrame> Frame;
        public event Action<int> Ended;
        public event Action RoomChanged;
        public event Action<int> KeyframeRequested;
        // Optional diagnostics hook, called after every event-199 dispatch with the Stopwatch
        // timestamp taken on entry (e.g. transport.ReceiveTimer = diag.Receive.Stop).
        public Action<long> ReceiveTimer;

        public PhotonEventTransport(Action<string> log)
        {
            this.log = log;
            link = new Link(Fault);
            sender = new VideoSender(link, stats, log);
            receiver = new VideoReceiver(link, stats);
            receiver.Frame += (actor, frame) => Frame?.Invoke(actor, frame);
            receiver.Ended += actor => Ended?.Invoke(actor);
            receiver.KeyframeRequested += OnKeyRequest;
            present = actor => room != null && room.GetPlayer(actor) != null;
        }

        public bool InRoom => room != null;
        public bool Paused { get { var peer = link.Peer; return !PhotonNetwork.IsMessageQueueRunning || peer == null || peer.PeerState != PeerStateValue.Connected; } }
        public long PublishedStream => sender.Stream;
        public string Status { get; private set; } = "offline";
        public int Recipients => sender.RecipientActors.Length;
        public int[] RecipientActors => sender.RecipientActors;
        public long Sent => stats.ChunksSent;
        public long Received => stats.ChunksReceived;
        public long Rejected => stats.Rejected;
        public long Dropped => stats.DroppedFrames;
        public TransportStats Stats => stats;
        public bool DedicatedChannel => link.DedicatedLive;
        public int[] Watching => watch;
        // Fed by the runtime from its PlayerRoster; Scan leaves out watchers that are still loading.
        public RecipientSpawnGate Spawn => spawn;

        public static void RequestChannels() => PhotonChannels.RequestChannels();

        public static PeerInfo Peer(Photon.Realtime.Player p) => PeerProperties.Read(p?.CustomProperties, PhotonNetwork.LocalPlayer?.ActorNumber ?? 0);
        // 0.4.x helpers kept for existing call sites.
        public static int VersionOf(Photon.Realtime.Player p) => Peer(p).Protocol;
        public static long StreamOf(Photon.Realtime.Player p) => Peer(p).Stream;

        // publishStream > 0 advertises and sends that stream (a change between ids is a soft switch);
        // 0 advertises and sends nothing but does not send Stop (StopBroadcast does).
        public void Tick(long publishStream, int[] watching, TransportOptions options = default)
        {
            double now = MediaClock.Now;
            var networking = PhotonNetwork.NetworkingClient;
            var peer = networking?.LoadBalancingPeer;
            if (peer != null && peer.PeerState == PeerStateValue.Disconnected && peer.ChannelCount < PhotonChannels.RequiredChannels) PhotonChannels.RequestChannels();
            var current = PhotonNetwork.InRoom ? PhotonNetwork.CurrentRoom : null;
            if (current != room || networking != client) ChangeRoom(current, networking);
            link.Peer = peer;
            ApplySimulation(peer, options.NetSimLossPercent);

            long desired = Math.Max(0, publishStream);
            if (desired > 0 && desired == stopSentFor)
            {
                // A stopped id is final for every receiver; publishing it again would show nothing.
                if (refusedStream != desired) { refusedStream = desired; log?.Invoke("stream " + desired + " was stopped; a new stream id is required, not publishing"); }
                desired = 0;
            }
            sender.SetStream(desired); receiver.LocalStream = desired;
            if (desired > 0) lastAdvertised = desired;
            if (room == null) { Status = "offline"; return; }

            int local = PhotonNetwork.LocalPlayer?.ActorNumber ?? 0;
            bool scan = now >= nextScan;
            if (scan || !ReferenceEquals(watching, watchSource)) { watchSource = watching; UpdateWatch(watching, local, now); }
            if (scan) { nextScan = now + ScanInterval; Scan(now, local, options); }
            PublishProperties(now);
            sender.Pump(now, options);
            receiver.Tick(now);
            Status = !link.Ready ? "paused" : link.DedicatedLive ? "connected ch3" : "connected ch0";
        }

        public void Offer(EncodedFrame frame) { if (frame != null) sender.Offer(frame, Math.Min(frame.At, MediaClock.Now)); }

        public void RequestKeyframe(int actor) { if (room != null) receiver.RequestKeyframe(actor, MediaClock.Now); }

        // Explicit OFF / Broadcast off / quit: reliable Stop to every protocol-3 peer, advertise 0.
        public void StopBroadcast()
        {
            long id = sender.Stream > 0 ? sender.Stream : lastAdvertised;
            if (room != null && id > 0 && id != stopSentFor)
            {
                CollectEveryone(PhotonNetwork.LocalPlayer?.ActorNumber ?? 0);
                if (everyone.Count > 0 && sender.SendControl(WebcamProtocol.Stop, id, 0, everyone)) stats.StopsSent++;
                stopSentFor = id;
                log?.Invoke("stream " + id + " stopped; Stop sent to " + everyone.Count + " peer(s)");
            }
            lastAdvertised = 0;
            sender.SetStream(0); receiver.LocalStream = 0;
            if (room != null) PublishProperties(MediaClock.Now);
        }

        void ChangeRoom(Room current, LoadBalancingClient networking)
        {
            if (client != null) client.EventReceived -= Receive;
            receiver.Reset();
            sender.Purge(); sender.ClearRecipients();
            stopSentFor = 0; refusedStream = 0; watchSource = null; watch = Array.Empty<int>(); nextScan = 0; channelLogged = false;
            loading.Clear();
            // Left the room: PUN merges LocalPlayer.CustomProperties into the next join request, so a
            // stale watch list would make peers of the next room stream to me while I am still loading,
            // and a stale stream id would advertise a stream that no longer exists. Local cache only.
            if (current == null) PeerProperties.ForgetRoomState(PhotonNetwork.LocalPlayer?.CustomProperties);
            room = current; client = networking;
            if (room != null && client != null)
            {
                client.EventReceived += Receive;
                properties.Reset(PhotonNetwork.LocalPlayer?.CustomProperties);
                Status = "joined";
                log?.Invoke("room joined: " + room.Name + "; protocol " + WebcamProtocol.Version + "; build " + build);
            }
            else Status = "offline";
            RoomChanged?.Invoke();
        }

        void UpdateWatch(int[] watching, int local, double now)
        {
            scratch.Clear();
            if (watching != null)
                foreach (int actor in watching) if (actor > 0 && actor != local && !scratch.Contains(actor)) scratch.Add(actor);
            scratch.Sort();
            if (scratch.Count > PeerProperties.MaxWatch) scratch.RemoveRange(PeerProperties.MaxWatch, scratch.Count - PeerProperties.MaxWatch);
            bool same = scratch.Count == watch.Length;
            for (int i = 0; same && i < watch.Length; i++) same = watch[i] == scratch[i];
            if (same) return;
            watch = scratch.ToArray();
            receiver.SetWatch(watch, now);
        }

        void Scan(double now, int local, TransportOptions options)
        {
            var peer = link.Peer;
            liveChannels = PhotonChannels.LiveChannels(peer);
            bool live = !options.SharedChannel && PhotonChannels.VideoChannelLive(peer, liveChannels);
            if (live != link.DedicatedLive || !channelLogged) log?.Invoke("video channel: " + (live ? "3 (dedicated)" : "0 (shared, unsequenced)") + "; live channels " + liveChannels);
            link.DedicatedLive = live; channelLogged = true;
            recipients.Clear();
            foreach (var p in room.Players.Values)
            {
                if (p == null || p.ActorNumber == local) continue;
                var info = PeerProperties.Read(p.CustomProperties, local);
                bool dedicated = live && info.Channels >= PhotonChannels.RequiredChannels;
                if (info.Protocol == PeerProperties.CurrentProtocol && info.WatchesLocal)
                {
                    if (spawn.Allows(p.ActorNumber, now))
                    {
                        recipients.Add(new VideoTarget(p.ActorNumber, dedicated));
                        if (loading.Remove(p.ActorNumber)) log?.Invoke("actor " + p.ActorNumber + " has a character again; video resumes at the next keyframe");
                    }
                    else if (loading.Add(p.ActorNumber)) log?.Invoke("actor " + p.ActorNumber + " watches me but has no character (loading); video held until it spawns");
                }
                else loading.Remove(p.ActorNumber);
                receiver.UpdatePeer(p.ActorNumber, info.Protocol, info.Stream, dedicated, now);
            }
            sender.SetRecipients(recipients);
            receiver.Prune(present);
            spawn.Prune(present); loading.RemoveWhere(actor => !present(actor));
            if (peer != null)
            {
                stats.RoundTripTime = peer.RoundTripTime; stats.RoundTripVariance = peer.RoundTripTimeVariance;
                stats.QueuedIncoming = peer.QueuedIncomingCommands; stats.QueuedOutgoing = peer.QueuedOutgoingCommands;
                stats.ResentReliable = peer.ResentReliableCommands; stats.Discarded = peer.CountDiscarded;
            }
            stats.LiveChannels = liveChannels;
            if (rateAt > 0 && now > rateAt)
            {
                double seconds = now - rateAt;
                stats.SendKbps = (stats.BytesSent - bytesSentAt) * 8 / 1000.0 / seconds;
                stats.ReceiveKbps = (stats.BytesReceived - bytesReceivedAt) * 8 / 1000.0 / seconds;
            }
            rateAt = now; bytesSentAt = stats.BytesSent; bytesReceivedAt = stats.BytesReceived;
        }

        void PublishProperties(double now)
        {
            var local = PhotonNetwork.LocalPlayer; if (local == null) return;
            properties.SetIntent(liveChannels, sender.Stream, watch, build);
            var diff = properties.Changes();
            // Queued by PUN while paused; it goes out when the message queue resumes.
            if (diff != null) local.SetCustomProperties(diff);
            // While PUN's message queue is paused (loading) no echo can arrive and nothing is sent, so a
            // mismatch says nothing; restart the repair timer instead of queueing repeats.
            if (!link.Ready) { properties.Hold(now); return; }
            var repair = properties.Verify(now, local.CustomProperties);
            if (repair != null)
            {
                local.SetCustomProperties(repair); stats.PropertyRepairs++;
                log?.Invoke("player properties differed from the server for 2 s; re-published " + properties.LastRepairKeys);
            }
        }

        void CollectEveryone(int local)
        {
            everyone.Clear();
            if (room == null) return;
            bool live = link.DedicatedLive;
            foreach (var p in room.Players.Values)
            {
                if (p == null || p.ActorNumber == local) continue;
                var info = PeerProperties.Read(p.CustomProperties, local);
                if (info.Protocol == PeerProperties.CurrentProtocol) everyone.Add(new VideoTarget(p.ActorNumber, live && info.Channels >= PhotonChannels.RequiredChannels));
            }
        }

        void Receive(EventData data)
        {
            if (data.Code != VideoEvent) return;
            long started = Stopwatch.GetTimestamp();
            try
            {
                if (room == null) return;
                var raw = PhotonPayload.Extract(data);
                if (!WebcamProtocol.Parse(raw, out var chunk)) { stats.Malformed++; stats.Rejected++; return; }
                int actor = data.Sender;
                var player = actor > 0 ? room.GetPlayer(actor) : null;
                if (player == null || player.IsLocal) { stats.UnknownSender++; stats.Rejected++; return; }
                int local = PhotonNetwork.LocalPlayer?.ActorNumber ?? 0;
                var info = PeerProperties.Read(player.CustomProperties, local);
                bool dedicated = link.DedicatedLive && info.Channels >= PhotonChannels.RequiredChannels;
                receiver.OnPacket(actor, chunk, info.Protocol, info.Stream, dedicated, MediaClock.Now, PhotonNetwork.ServerTimestamp);
            }
            catch (Exception ex) { Fault(ex); }
            finally { ReceiveTimer?.Invoke(started); }
        }

        void OnKeyRequest(int actor)
        {
            long count = stats.KeyRequestsReceived;
            if (count == 1 || count % 20 == 0) log?.Invoke("keyframe request from actor " + actor + " (total " + count + "); 0.5.0 senders keep the 1 s GOP");
            KeyframeRequested?.Invoke(actor);
        }

        // [Debug] NetSimLossPercent: loss only. Photon's NetworkSimulationSet defaults to 100 ms lag each
        // way, which would add ~200 ms RTT to ALL game traffic, so lag and jitter are zeroed before the
        // simulation is switched on. Re-applied when the peer instance changes.
        void ApplySimulation(LoadBalancingPeer peer, float percent)
        {
            if (peer == null) return;
            int loss = (int)Math.Round(Math.Max(0, Math.Min(100, percent)));
            // A new peer instance starts with simulation off, so 0 needs nothing there.
            int previous = ReferenceEquals(peer, simulatedPeer) ? appliedLoss : 0;
            appliedLoss = loss; simulatedPeer = peer;
            if (loss == previous) return;
            try
            {
                var sim = peer.NetworkSimulationSettings;
                ConfigureSimulation(sim, loss);    // parameters first: no packet gets the 100 ms default
                peer.IsSimulationEnabled = loss > 0;
                log?.Invoke(loss > 0
                    ? "WARNING: Photon network simulation ON ([Debug] NetSimLossPercent=" + loss + "): " + DescribeSimulation(sim) + ". Debug only: set it to 0 for real sessions"
                    : "Photon network simulation: off");
            }
            catch (Exception ex) { Fault(ex); }
        }

        // Loss only: lag and jitter zeroed in both directions.
        public static void ConfigureSimulation(NetworkSimulationSet sim, int lossPercent)
        {
            if (sim == null) return;
            int loss = Math.Max(0, Math.Min(100, lossPercent));
            sim.IncomingLag = 0; sim.OutgoingLag = 0; sim.IncomingJitter = 0; sim.OutgoingJitter = 0;
            sim.IncomingLossPercentage = loss; sim.OutgoingLossPercentage = loss;
        }

        public static string DescribeSimulation(NetworkSimulationSet sim) => sim == null ? "none" :
            "loss " + sim.IncomingLossPercentage + "/" + sim.OutgoingLossPercentage + " % in/out, lag " + sim.IncomingLag + "/" + sim.OutgoingLag + " ms, jitter " + sim.IncomingJitter + "/" + sim.OutgoingJitter + " ms";

        void Fault(Exception ex)
        {
            double now = MediaClock.Now;
            if (now - faultAt < 5) return;
            faultAt = now; log?.Invoke("transport error: " + ex.GetType().Name + ": " + ex.Message);
        }

        public void Dispose()
        {
            try { StopBroadcast(); } catch (Exception ex) { Fault(ex); }
            if (client != null) client.EventReceived -= Receive;
            receiver.Reset(); sender.Purge(); sender.ClearRecipients();
            room = null; client = null; Status = "offline";
        }
    }
}
