using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ExitGames.Client.Photon;
using PeakWebcam;
using PeakWebcam.Media;
using static TestKit;

// Transport: protocol 3, FEC, reassembly, frame gate, sender, receiver, properties, Photon payload.
static class TransportSuite
{
    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("protocol v3 bounds, flags, kinds, reserved bits", ProtocolBounds);
        yield return new TestCase("protocol v3 fuzz and bounded 32-source assembly", Fuzz);
        yield return new TestCase("Photon EventData CustomData contract", PhotonPayloadContract);
        yield return new TestCase("photon op size stays below fragmentation", OpSize);
        yield return new TestCase("fec rebuilds any single loss per group", FecRebuild);
        yield return new TestCase("reassembler reorder window and deadlines", Reassembly);
        yield return new TestCase("reassembler fec and slot bounds", ReassemblyFecAndSlots);
        yield return new TestCase("receiver drops stale chunks by sendTime", StaleSendTime);
        yield return new TestCase("receiver accepts newer stream before its property", NewerStream);
        yield return new TestCase("stop is final for its id only", StopFinal);
        yield return new TestCase("receiver subscription, budgets, keyreq and zero-advertised end", ReceiverRules);
        yield return new TestCase("framegate restart on keyframe feeds the first GOP", GateFirstGop);
        yield return new TestCase("framegate renumbered stream restarts on keyframe", GateRenumber);
        yield return new TestCase("loss keeps the last frame and resynchronises at the next keyframe", Continuity);
        yield return new TestCase("sender pacing and burst spread", SenderPacing);
        yield return new TestCase("sender keeps up when the game runs at 6 fps", SlowGameSender);
        yield return new TestCase("sender gap rule", SenderGapRule);
        yield return new TestCase("sender pauses with the message queue", SenderPause);
        yield return new TestCase("recipients join at keyframe", JoinAtKeyframe);
        yield return new TestCase("targets are split into <=24 per send", TargetSplit);
        yield return new TestCase("sender to receiver over a lossy reordering link", EndToEnd);
        yield return new TestCase("properties publish changed keys and repair a stale echo", Properties);
    }

    static readonly TransportOptions Defaults = default;

    sealed class FakeLink : IVideoLink
    {
        public struct Sent { public VideoChunk Chunk; public byte[] Packet; public int[] Targets; public bool Dedicated, Reliable; }
        public bool Ready { get; set; } = true;
        public int QueuedOutgoing { get; set; }
        public int QueuedVideo { get; set; } = -1;
        public int ServerTime { get; set; } = 1000;
        public bool Refuse;
        public readonly List<Sent> Log = new List<Sent>();
        public bool Send(byte[] packet, int length, int[] targets, bool dedicated, bool reliable)
        {
            Check(targets.Length >= 1 && targets.Length <= VideoSender.MaxTargetsPerSend, "1..24 targets per RaiseEvent");
            if (Refuse) return false;
            var copy = new byte[length]; Buffer.BlockCopy(packet, 0, copy, 0, length);
            Check(WebcamProtocol.Parse(copy, out var c), "every sent packet parses");
            Log.Add(new Sent { Chunk = c, Packet = copy, Targets = (int[])targets.Clone(), Dedicated = dedicated, Reliable = reliable });
            return true;
        }
        public IEnumerable<Sent> Video => Log.Where(s => s.Chunk.Kind == WebcamProtocol.Video || s.Chunk.Kind == WebcamProtocol.Parity);
        public uint[] Frames => Log.Where(s => s.Chunk.Kind == WebcamProtocol.Video).Select(s => s.Chunk.Sequence).Distinct().ToArray();
    }

    static VideoChunk Parse(byte[] b) { Check(WebcamProtocol.Parse(b, out var c), "parse"); return c; }
    // Packets of one frame in the sender's order: each parity follows its group.
    static List<byte[]> Packets(EncodedFrame f, int span = 0, int sendTime = 0)
    {
        var list = new List<byte[]>(); int chunks = WebcamProtocol.Chunks(f.Data.Length);
        for (int i = 0; i < chunks; i++)
        {
            list.Add(WebcamProtocol.Build(f, i, sendTime, span));
            if (span > 0 && ((i + 1) % span == 0 || i == chunks - 1)) list.Add(WebcamProtocol.BuildParity(f, i / span, span, sendTime));
        }
        return list;
    }
    static List<VideoChunk> Chunks(EncodedFrame f, int span = 0) => Packets(f, span).Select(Parse).ToList();
    static EncodedFrame K(long stream, uint seq, int length = 1500) => Sample(stream, seq, length, true);
    static EncodedFrame F(long stream, uint seq, int length = 900) => Sample(stream, seq, length, false);
    static byte[] Mutate(byte[] source, Action<byte[]> change) { var b = (byte[])source.Clone(); change(b); return b; }

    static void ProtocolBounds()
    {
        var key = Sample(100, 5, 3500, true);
        Equal(1036, WebcamProtocol.MaxPacket, "packet bound");
        Equal(4, WebcamProtocol.Chunks(3500), "data chunks");
        for (int i = 0; i < 4; i++)
        {
            var b = WebcamProtocol.Build(key, i, -12345, 4);
            var c = Parse(b);
            Check(c.Kind == WebcamProtocol.Video && c.Stream == 100 && c.Sequence == 5 && c.Keyframe && !c.SourceStale && c.Fps == 10 && c.Width == 240 && c.Height == 240
                && c.TotalLength == 3500 && c.Index == i && c.DataChunks == 4 && c.FecSpan == 4 && c.SendTime == -12345, "video round trip " + i);
            Equal(Math.Min(1000, 3500 - i * 1000), c.Length, "payload length " + i);
            Check(b.Skip(36).SequenceEqual(key.Data.Skip(i * 1000).Take(c.Length)), "payload bytes " + i);
        }
        var parity = Parse(WebcamProtocol.BuildParity(key, 0, 4, 77));
        Check(parity.Kind == WebcamProtocol.Parity && parity.Index == 0 && parity.Length == 1000 && parity.FecSpan == 4 && parity.SendTime == 77 && parity.Keyframe, "parity envelope");
        Equal(500, Parse(WebcamProtocol.BuildParity(key, 3, 1)).Length, "parity of a short last group is as long as that group");
        Throws<ArgumentException>(() => WebcamProtocol.BuildParity(key, 1, 4), "parity group bound");
        var stale = new EncodedFrame(key.Data, 240, 240, 10, 100, 6, true, true);
        Check(Parse(WebcamProtocol.Build(stale, 0)).SourceStale, "SourceStale flag travels");
        var stop = WebcamProtocol.StopPacket(100);
        Equal(36, stop.Length, "stop is header only");
        var s = Parse(stop); Check(s.Kind == WebcamProtocol.Stop && s.Stream == 100 && s.Sequence == 0 && s.Buffer == stop, "stop envelope");
        var keyReq = WebcamProtocol.KeyRequestPacket(100, 41);
        var k = Parse(keyReq); Check(k.Kind == WebcamProtocol.KeyReq && k.Stream == 100 && k.Sequence == 41 && keyReq.Length == 36, "keyreq envelope");
        Check(Parse(WebcamProtocol.KeyRequestPacket(100, 0)).Sequence == 0, "keyreq without a good frame");

        var good = WebcamProtocol.Build(key, 1, 0, 4);
        var bad = new Dictionary<string, byte[]>
        {
            ["protocol 2 packet"] = Mutate(good, b => b[3] = 2),
            ["bad magic"] = Mutate(good, b => b[1] = 0),
            ["reserved flag bit 2"] = Mutate(good, b => b[5] |= 4),
            ["reserved flag bit 7"] = Mutate(good, b => b[5] |= 0x80),
            ["kind 0"] = Mutate(good, b => b[4] = 0),
            ["kind 5"] = Mutate(good, b => b[4] = 5),
            ["fps 0"] = Mutate(good, b => b[6] = 0),
            ["fps 31"] = Mutate(good, b => b[6] = 31),
            ["fec span 17"] = Mutate(good, b => b[7] = 17),
            ["stream 0"] = Mutate(good, b => { for (int i = 8; i < 16; i++) b[i] = 0; }),
            ["negative stream"] = Mutate(good, b => b[15] = 0x80),
            ["sequence 0"] = Mutate(good, b => WebcamProtocol.I32(b, 16, 0)),
            ["width 62"] = Mutate(good, b => { b[24] = 62; b[25] = 0; }),
            ["width 482"] = Mutate(good, b => { b[24] = 0xE2; b[25] = 1; }),
            ["odd height"] = Mutate(good, b => b[26] = 241),
            ["total 0"] = Mutate(good, b => WebcamProtocol.I32(b, 28, 0)),
            ["total overflow"] = Mutate(good, b => WebcamProtocol.I32(b, 28, uint.MaxValue)),
            ["total above 128 KB"] = Mutate(good, b => WebcamProtocol.I32(b, 28, 200000)),
            ["total disagrees with count"] = Mutate(good, b => WebcamProtocol.I32(b, 28, 4500)),
            ["index beyond count"] = Mutate(good, b => b[32] = 4),
            ["count mismatch"] = Mutate(good, b => b[34] = 5),
            ["payload short"] = good.Take(good.Length - 1).ToArray(),
            ["payload long"] = good.Concat(new byte[1]).ToArray(),
            ["oversize packet"] = good.Concat(new byte[1037 - good.Length]).ToArray(),
            ["header fragment"] = good.Take(35).ToArray(),
            ["stop with fps"] = Mutate(stop, b => b[6] = 1),
            ["stop with sequence"] = Mutate(stop, b => b[16] = 1),
            ["stop with send time"] = Mutate(stop, b => b[20] = 1),
            ["stop with size"] = Mutate(stop, b => b[24] = 64),
            ["stop with payload"] = stop.Concat(new byte[1]).ToArray(),
            ["keyreq with flags"] = Mutate(keyReq, b => b[5] = 1),
            ["keyreq with count"] = Mutate(keyReq, b => b[34] = 1),
            ["parity without span"] = Mutate(WebcamProtocol.BuildParity(key, 0, 4), b => b[7] = 0),
            ["parity group out of range"] = Mutate(WebcamProtocol.BuildParity(key, 0, 4), b => b[32] = 1),
            ["parity wrong length"] = WebcamProtocol.BuildParity(key, 0, 4).Take(1035).ToArray(),
        };
        foreach (var pair in bad) Check(!WebcamProtocol.Parse(pair.Value, out _), "rejects " + pair.Key);
        Check(!WebcamProtocol.Parse(null, out _), "rejects null");

        Throws<ArgumentException>(() => WebcamProtocol.Build(new EncodedFrame(new byte[10], 63, 240, 10, 1, 1, true), 0), "odd size refused");
        Throws<ArgumentException>(() => WebcamProtocol.Build(new EncodedFrame(new byte[10], 240, 240, 10, 0, 1, true), 0), "stream 0 refused");
        Throws<ArgumentException>(() => WebcamProtocol.Build(new EncodedFrame(new byte[10], 240, 240, 10, 1, 0, true), 0), "sequence 0 refused");
        Throws<ArgumentException>(() => WebcamProtocol.Build(new EncodedFrame(new byte[10], 240, 240, 31, 1, 1, true), 0), "fps 31 refused");
        Throws<ArgumentException>(() => WebcamProtocol.Build(new EncodedFrame(new byte[WebcamProtocol.MaxFrameBytes + 1], 240, 240, 10, 1, 1, true), 0), "frame bomb refused");
        Throws<ArgumentException>(() => WebcamProtocol.Build(key, 4), "index bound");
        Throws<ArgumentException>(() => WebcamProtocol.Build(key, 0, 0, 17), "span bound");
        Throws<ArgumentException>(() => WebcamProtocol.WriteVideo(key, 0, 0, 0, new byte[100]), "buffer bound");
        Throws<ArgumentException>(() => WebcamProtocol.WriteControl(WebcamProtocol.Video, 1, 0, new byte[36]), "control kinds only");
    }

    static void Fuzz()
    {
        var random = new Random(819);
        for (int n = 0; n < 10000; n++)
        {
            var b = new byte[random.Next(0, 1200)]; random.NextBytes(b);
            if (b.Length > 8 && random.Next(2) == 0) { b[0] = 80; b[1] = 87; b[2] = 67; b[3] = 3; b[4] = (byte)random.Next(0, 6); }
            WebcamProtocol.Parse(b, out _);
        }
        // Bit-flipped valid packets: whatever still parses must be exact and safe to reassemble.
        var key = Sample(9, 1, 3500, true);
        var valid = Packets(key, 4); valid.Add(WebcamProtocol.StopPacket(9)); valid.Add(WebcamProtocol.KeyRequestPacket(9, 1));
        var sink = new FrameReassembler(); int parsed = 0;
        for (int n = 0; n < 10000; n++)
        {
            var b = (byte[])valid[random.Next(valid.Count)].Clone();
            for (int flips = random.Next(1, 4); flips > 0; flips--) b[random.Next(b.Length)] ^= (byte)(1 << random.Next(8));
            if (!WebcamProtocol.Parse(b, out var c)) continue;
            parsed++;
            Check(c.Length + WebcamProtocol.HeaderSize == b.Length, "parsed payload length is exact");
            sink.Push(c, n * 0.001); while (sink.TryTake(n * 0.001, out _)) { }
        }
        Check(parsed > 100, "mutations that stay valid reach the reassembler: " + parsed);
        Check(sink.RetainedBytes <= FrameReassembler.SlotCount * WebcamProtocol.MaxFrameBytes, "fuzzed reassembler bounded");

        // 32 senders, one loss every 7th frame: everything else arrives, in order, memory bounded.
        var sources = Enumerable.Range(0, 32).Select(_ => new FrameReassembler()).ToArray();
        var got = Enumerable.Range(0, 32).Select(_ => new List<uint>()).ToArray();
        for (int seq = 1; seq <= 60; seq++)
            for (int actor = 0; actor < 32; actor++)
            {
                double now = seq * 0.2;
                var f = Sample(actor + 1, (uint)seq, 2400, seq % 10 == 1);
                var chunks = Chunks(f);
                foreach (int index in new[] { 2, 0, 1 }) { if (seq % 7 == 0 && index == 1) continue; sources[actor].Push(chunks[index], now); }
                while (sources[actor].TryTake(now, out var frame)) got[actor].Add(frame.Sequence);
                Check(sources.Sum(s => s.RetainedBytes) <= 32 * FrameReassembler.SlotCount * 2400, "memory bound with 32 senders");
            }
        var expected = Enumerable.Range(1, 60).Where(s => s % 7 != 0).Select(s => (uint)s).ToArray();
        for (int actor = 0; actor < 32; actor++)
        {
            while (sources[actor].TryTake(100, out var frame)) got[actor].Add(frame.Sequence);
            Check(got[actor].SequenceEqual(expected), "32-way assembly delivers every complete frame in order");
        }
    }

    static void PhotonPayloadContract()
    {
        var data = new EventData { Code = 199 }; var payload = WebcamProtocol.Build(Sample(1, 1, 100), 0);
        data.Parameters[245] = payload; data.Parameters[254] = 7;
        Check(data.Sender == 7, "sender identity");
        Check(ReferenceEquals(data.CustomData, payload), "payload is CustomData, not key zero");
        Check(ReferenceEquals(PhotonPayload.Extract(data), payload), "ordinary Photon payload");
        // EventData caches CustomData on first read, so every slice case needs a fresh event.
        EventData With(object custom) { var e = new EventData { Code = 199 }; e.Parameters[245] = custom; e.Parameters[254] = 7; return e; }
        var storage = new byte[payload.Length + 15]; Buffer.BlockCopy(payload, 0, storage, 7, payload.Length);
        var copied = PhotonPayload.Extract(With(new ByteArraySlice(storage, 7, payload.Length)));
        Check(copied != null && !ReferenceEquals(copied, storage) && copied.SequenceEqual(payload), "pooled Photon slice range");
        Array.Clear(storage, 0, storage.Length);
        Check(copied.SequenceEqual(payload), "owned copy survives Photon pool reuse");
        Check(PhotonPayload.Extract(With(new ByteArraySlice(new byte[2000], 0, WebcamProtocol.MaxPacket + 1))) == null, "oversized slice refused");
        Check(PhotonPayload.Extract(With(new ByteArraySlice(new byte[100], 90, 36))) == null, "slice outside its buffer refused");
        Check(PhotonPayload.Extract(With("text")) == null, "foreign payload type refused");
    }

    static void OpSize()
    {
        var protocolType = typeof(PhotonPeer).Assembly.GetType("ExitGames.Client.Photon.Protocol18", true);
        var protocol = Activator.CreateInstance(protocolType, true);
        var serialize = protocolType.GetMethod("SerializeOperationRequest", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null,
            new[] { typeof(StreamBuffer), typeof(byte), typeof(ParameterDictionary), typeof(bool) }, null);
        Check(serialize != null, "Protocol18.SerializeOperationRequest found");
        // Same parameters as LoadBalancingPeer.OpRaiseEvent with TargetActors and DoNotCache, plus the 2-byte message header.
        byte[] Op(object payload, int[] targets)
        {
            var parameters = new ParameterDictionary();
            parameters.Add((byte)252, targets); parameters.Add((byte)244, (byte)199); parameters.Add((byte)245, payload);
            var buffer = new StreamBuffer(); buffer.Write(new byte[] { 243, 2 }, 0, 2);
            serialize.Invoke(protocol, new object[] { buffer, (byte)253, parameters, false });
            return buffer.ToArray();
        }
        int[] Ids(int count, int first) => Enumerable.Range(first, count).ToArray();
        var packet = new byte[WebcamProtocol.MaxPacket];
        var op = Op(packet, Ids(VideoSender.MaxTargetsPerSend, 8000));
        Check(op.Length <= 1120, "1036-byte chunk to 24 actors 8000-8023: op " + op.Length + " <= 1120");
        Check(op.Length <= 1152, "below the 1152-byte fragmentation threshold");
        var slice = Op(new ByteArraySlice(packet, 0, packet.Length), Ids(24, 8000));
        Check(slice.SequenceEqual(op), "the send path's reused ByteArraySlice serialises exactly like byte[]");
        var big = new byte[2000];
        Check(Op(new ByteArraySlice(big, 0, packet.Length), Ids(24, 8000)).SequenceEqual(op), "slice Count, not buffer length, goes on the wire");
        Check(Op(packet, Ids(64, 8000)).Length > 1152, "64 high actor ids would fragment");
        Check(Op(packet, Ids(24, 1)).Length < op.Length, "small actor ids cost one byte each");
    }

    static void FecRebuild()
    {
        var random = new Random(5); int rebuilt = 0;
        for (int span = 1; span <= 4; span++)
            for (int last = 1; last <= 1000; last++)
            {
                int total = (2 * span - 1) * 1000 + last, chunks = WebcamProtocol.Chunks(total), groups = Fec.Groups(chunks, span);
                var data = new byte[total]; random.NextBytes(data);
                var parity = new byte[groups * 1000];
                for (int g = 0; g < groups; g++) Fec.Encode(data, total, g, span, parity, g * 1000);
                var saved = new byte[1000];
                for (int miss = 0; miss < chunks; miss++)
                {
                    int at = miss * 1000, length = WebcamProtocol.ChunkLength(total, miss);
                    Buffer.BlockCopy(data, at, saved, 0, length);
                    for (int i = 0; i < length; i++) data[at + i] = 0xAA;
                    Fec.Rebuild(data, total, span, miss, parity, (miss / span) * 1000);
                    for (int i = 0; i < length; i++) if (data[at + i] != saved[i]) Check(false, "span " + span + " last " + last + " chunk " + miss + " rebuilt exactly");
                    rebuilt++;
                }
                if (span >= 2 && last % 97 == 0)
                {
                    var copy = (byte[])data.Clone();
                    for (int i = 0; i < 1000; i++) { copy[i] ^= 0x5A; copy[1000 + i] ^= 0x3C; }
                    Fec.Rebuild(copy, total, span, 0, parity, 0);
                    Check(!copy.Take(1000).SequenceEqual(data.Take(1000)), "two losses in one group cannot be rebuilt");
                }
            }
        Check(rebuilt > 10000, "every single loss rebuilt: " + rebuilt);
    }

    static void Reassembly()
    {
        var r = new FrameReassembler(); var got = new List<uint>(); double t = 10;
        void Pull(double now) { while (r.TryTake(now, out var f)) got.Add(f.Sequence); }
        foreach (var c in Chunks(K(5, 1, 3500))) r.Push(c, t);
        Pull(t); Check(got.SequenceEqual(new uint[] { 1 }), "a keyframe starts the stream at once");
        // Chunks of N+1 complete before N's last chunk: both delivered, in order.
        var p2 = Chunks(F(5, 2, 2500)); var p3 = Chunks(F(5, 3, 1500));
        r.Push(p2[0], t + .01); r.Push(p2[1], t + .01);
        foreach (var c in p3) r.Push(c, t + .02);
        Pull(t + .02); Check(got.Count == 1, "N+1 held while N is still arriving");
        r.Push(p2[2], t + .05); Pull(t + .05);
        Check(got.SequenceEqual(new uint[] { 1, 2, 3 }), "N then N+1");
        // Duplicates are ignored.
        var p4 = Chunks(F(5, 4, 2500)); var p5 = Chunks(F(5, 5, 1500));
        r.Push(p4[0], t + 1); r.Push(p4[0], t + 1); r.Push(p4[1], t + 1);
        Equal(1L, r.Stats.Duplicates, "duplicate chunk ignored");
        // N never completes: N+1 waits out the 100 ms window, then the gap is accepted.
        foreach (var c in p5) r.Push(c, t + 1.01);
        Pull(t + 1.05); Check(got.Count == 3, "held inside the 100 ms reorder window");
        Pull(t + 1.12); Check(got.SequenceEqual(new uint[] { 1, 2, 3, 5 }), "released after the window");
        Check(r.Stats.Gaps == 1 && r.Stats.Incomplete == 1, "gap and abandoned frame counted");
        long late = r.Stats.Late;
        r.Push(p4[2], t + 1.13); Pull(t + 1.13);
        Check(r.Stats.Late == late + 1 && got.Count == 4, "a chunk more than 100 ms late is dropped, never delivered out of order");
        // P-frame deadline 0.5 s after its first chunk.
        var p6 = Chunks(F(5, 6, 2500));
        r.Push(p6[0], t + 2); Pull(t + 2.49); Equal(1, r.InFlight, "P-frame alive before 0.5 s");
        Pull(t + 2.51); Equal(0, r.InFlight, "P-frame dropped at 0.5 s"); Equal(2L, r.Stats.Incomplete, "deadline counted");
        // Keyframe deadline 1.0 s: one completing at 0.9 s is still delivered (no predecessor needed).
        var k7 = Chunks(K(5, 7, 3500));
        r.Push(k7[0], t + 3); Pull(t + 3.6); Equal(1, r.InFlight, "keyframe alive at 0.6 s");
        for (int i = 1; i < k7.Count; i++) r.Push(k7[i], t + 3.9);
        Pull(t + 3.9); Equal(7u, got.Last(), "keyframe completing at 0.9 s delivered at once");
        var k8 = Chunks(K(5, 8, 3500));
        r.Push(k8[0], t + 5); Pull(t + 5.99); Equal(1, r.InFlight, "keyframe alive at 0.99 s");
        Pull(t + 6.01); Equal(0, r.InFlight, "keyframe dropped at 1.0 s");
        // A P-frame at stream start waits for a possible earlier keyframe, then goes anyway.
        var fresh = new FrameReassembler(); var first = new List<uint>();
        foreach (var c in Chunks(F(6, 3))) fresh.Push(c, 20);
        while (fresh.TryTake(20.05, out var f)) first.Add(f.Sequence);
        Check(first.Count == 0, "stream-start P-frame held");
        while (fresh.TryTake(20.11, out var f)) first.Add(f.Sequence);
        Check(first.SequenceEqual(new uint[] { 3 }), "stream-start P-frame released after the window");
        // A newer stream replaces everything; the older stream is then late.
        foreach (var c in Chunks(K(7, 1))) fresh.Push(c, 21);
        while (fresh.TryTake(21, out var f)) first.Add(f.Sequence);
        Check(fresh.Stream == 7 && first.Last() == 1, "new stream restarts the sequence");
        long beforeLate = fresh.Stats.Late; fresh.Push(Chunks(F(6, 4))[0], 21); Equal(beforeLate + 1, fresh.Stats.Late, "older stream is late");
        // Close: nothing of the stopped stream is delivered or retained.
        fresh.Push(Chunks(F(7, 2, 2500))[0], 21.1);
        fresh.Close(7); Equal(0, fresh.RetainedBytes, "stop releases buffers");
        foreach (var c in Chunks(F(7, 3))) fresh.Push(c, 21.2);
        Check(!fresh.TryTake(30, out _), "stop cannot be resurrected");
        // A wrong keyframe flag never reaches the decoder gate.
        var liar = new EncodedFrame(F(8, 1).Data, 240, 240, 10, 8, 1, true);
        foreach (var c in Chunks(liar)) fresh.Push(c, 22);
        Check(!fresh.TryTake(23, out _) && fresh.Stats.Corrupt == 1, "keyframe flag must match the access unit");
    }

    static void ReassemblyFecAndSlots()
    {
        // IDR of 10 chunks, span 4: one data chunk lost in each of the three groups.
        var key = K(3, 1, 9500); var packets = Packets(key, Fec.KeyframeSpan);
        Equal(13, packets.Count, "10 data + 3 parity");
        var r = new FrameReassembler(); EncodedFrame got = null;
        foreach (var b in packets) { var c = Parse(b); if (c.Kind == WebcamProtocol.Video && (c.Index == 2 || c.Index == 5 || c.Index == 9)) continue; got = r.Accept(c, 1) ?? got; }
        Check(got != null && got.Data.SequenceEqual(key.Data) && got.Keyframe, "single loss per group rebuilt exactly");
        Equal(3L, r.Stats.FecRecovered, "three recoveries");
        // Two losses in one group: no frame, abandoned at the keyframe deadline.
        var r2 = new FrameReassembler(); got = null;
        foreach (var b in Packets(K(3, 1, 9500), 4)) { var c = Parse(b); if (c.Kind == WebcamProtocol.Video && (c.Index == 0 || c.Index == 1)) continue; got = r2.Accept(c, 1) ?? got; }
        Check(got == null && !r2.TryTake(2.1, out _) && r2.Stats.Incomplete == 1, "two losses in one group lose the frame");
        // Parity of a complete group is redundant, not an error.
        var r3 = new FrameReassembler();
        foreach (var b in Packets(K(3, 1, 3000), 4)) r3.Push(Parse(b), 1);
        Check(r3.TryTake(1, out _) && r3.Stats.RedundantParity == 1 && r3.Stats.Corrupt == 0, "redundant parity counted");
        // Three slots: a fourth frame evicts the oldest partial one.
        var r4 = new FrameReassembler();
        foreach (var c in Chunks(K(4, 1))) r4.Push(c, 1);
        while (r4.TryTake(1, out _)) { }
        for (uint s = 2; s <= 4; s++) r4.Push(Chunks(F(4, s, 2500))[0], 1.01);
        Equal(3, r4.InFlight, "three frames in flight");
        r4.Push(Chunks(F(4, 5, 2500))[0], 1.02);
        Check(r4.InFlight == 3 && r4.Stats.Incomplete == 1, "fourth frame evicts the oldest");
        Check(r4.RetainedBytes <= FrameReassembler.SlotCount * 2500, "memory bounded by three frames");
    }

    static VideoReceiver Receiver(FakeLink link, TransportStats stats, List<EncodedFrame> frames, List<int> ended)
    {
        var rx = new VideoReceiver(link, stats);
        rx.Frame += (actor, f) => frames.Add(f);
        rx.Ended += actor => ended.Add(actor);
        return rx;
    }
    static void Feed(VideoReceiver rx, int actor, EncodedFrame f, long advertised, double now, int sendTime = 0, int serverNow = 0, int protocol = 3)
    {
        foreach (var b in Packets(f, 0, sendTime)) rx.OnPacket(actor, Parse(b), protocol, advertised, false, now, serverNow);
    }

    static void StaleSendTime()
    {
        var stats = new TransportStats(); var frames = new List<EncodedFrame>(); var ended = new List<int>();
        var rx = Receiver(new FakeLink(), stats, frames, ended); rx.SetWatch(new[] { 2 }, 0);
        Feed(rx, 2, K(50, 1), 50, 1, 10000 - 701, 10000);
        Check(frames.Count == 0 && stats.StaleTime == 2, "701 ms old chunks dropped and counted");
        Feed(rx, 2, K(50, 2), 50, 1, 10000 - 700, 10000);
        Equal(1, frames.Count, "700 ms old accepted");
        Feed(rx, 2, F(50, 3), 50, 1.1, int.MaxValue - 100, int.MinValue + 100);
        Equal(2, frames.Count, "server time wrap-around: 201 ms accepted");
        Feed(rx, 2, F(50, 4), 50, 1.2, int.MaxValue - 500, int.MinValue + 400);
        Check(frames.Count == 2 && stats.StaleTime == 3, "server time wrap-around: 901 ms dropped");
        Feed(rx, 2, K(50, 5), 50, 1.3, 0, 10000);
        Equal(3, frames.Count, "unknown send time skips the check");
        Feed(rx, 2, F(50, 6), 50, 1.4, 123, 0);
        Equal(4, frames.Count, "unknown local server time skips the check");
    }

    static void NewerStream()
    {
        var stats = new TransportStats(); var frames = new List<EncodedFrame>(); var ended = new List<int>();
        var rx = Receiver(new FakeLink(), stats, frames, ended); rx.SetWatch(new[] { 2 }, 0);
        Feed(rx, 2, K(101, 1), 100, 1);
        Check(frames.Count == 1 && frames[0].Stream == 101, "stream newer than the advertised one accepted");
        Feed(rx, 2, K(99, 1, 900), 100, 1.1);
        Check(frames.Count == 1 && stats.StaleStream == 1, "stream older than the advertised one dropped and counted");
        rx.OnPacket(2, Parse(WebcamProtocol.StopPacket(101)), 3, 101, false, 1.2, 0);
        Feed(rx, 2, F(101, 2), 101, 1.3);
        Check(frames.Count == 1 && stats.StoppedStream == 1, "stream <= stoppedAt dropped and counted");
        Feed(rx, 2, K(102, 1), 101, 1.4);
        Check(frames.Count == 2 && frames[1].Stream == 102, "next stream after a stop accepted");
    }

    static void StopFinal()
    {
        var stats = new TransportStats(); var frames = new List<EncodedFrame>(); var ended = new List<int>();
        var rx = Receiver(new FakeLink(), stats, frames, ended); rx.SetWatch(new[] { 2 }, 0);
        Feed(rx, 2, K(200, 1), 200, 1);
        rx.OnPacket(2, Parse(WebcamProtocol.StopPacket(200)), 3, 200, false, 1.1, 0);
        Check(ended.SequenceEqual(new[] { 2 }) && rx.StoppedAt(2) == 200 && rx.StreamOf(2) == 0, "Stop(G) ends the remote at once");
        Feed(rx, 2, F(200, 2), 200, 1.2);
        Feed(rx, 2, K(200, 3), 200, 1.2);
        Check(frames.Count == 1 && stats.StoppedStream >= 2, "Stop(G) blocks G, keyframes included");
        // Regression: the camera recovers under a new id and is never blocked by the old Stop.
        Feed(rx, 2, K(201, 1), 200, 1.3); Feed(rx, 2, F(201, 2), 201, 1.4);
        Check(frames.Count == 3 && frames.Skip(1).All(f => f.Stream == 201), "G+1 accepted after Stop(G)");
        rx.OnPacket(2, Parse(WebcamProtocol.StopPacket(200)), 3, 201, false, 1.5, 0);
        Check(ended.Count == 1 && rx.StreamOf(2) == 201, "a late Stop for an older id never ends the newer stream");
        Feed(rx, 2, F(201, 3), 201, 1.6); Equal(4, frames.Count, "newer stream keeps flowing");
        rx.PlayerLeft(2);
        Check(ended.Count == 2 && rx.StoppedAt(2) == 0, "leaving ends the remote and forgets the stop watermark");
        rx.SetWatch(new[] { 2 }, 2); Feed(rx, 2, K(200, 9), 200, 2.1);
        Equal(5, frames.Count, "watermark cleared only by leave / room change");
        rx.Reset(); Check(ended.Count == 3 && !rx.IsSubscribed(2), "room change ends everything");
    }

    static void ReceiverRules()
    {
        var link = new FakeLink(); var stats = new TransportStats(); var frames = new List<EncodedFrame>(); var ended = new List<int>();
        var rx = Receiver(link, stats, frames, ended);
        rx.SetWatch(new[] { 2 }, 0);
        Feed(rx, 3, K(10, 1, 900), 10, 0.1);
        Check(frames.Count == 0 && stats.NotSubscribed == 1, "unsubscribed sender dropped and counted");
        Feed(rx, 2, K(10, 1, 900), 10, 0.1, protocol: 2);
        Check(frames.Count == 0 && stats.NotProtocol3 == 1, "0.4.x sender dropped and counted");
        // Per-sender packet budget: 300 burst.
        var one = Parse(WebcamProtocol.Build(F(10, 2, 300), 0));
        for (int i = 0; i < 301; i++) rx.OnPacket(2, one, 3, 10, false, 0.2, 0);
        Check(stats.OverBudget == 1, "301st packet in a burst is over budget");
        // Bounded number of concurrent senders.
        var many = Enumerable.Range(100, VideoReceiver.MaxSenders + 1).ToArray();
        var wideStats = new TransportStats(); var wide = new VideoReceiver(new FakeLink(), wideStats); wide.SetWatch(many, 0);
        foreach (int actor in many) wide.OnPacket(actor, Parse(WebcamProtocol.Build(K(actor, 1), 0)), 3, actor, false, 1, 0);
        Check(wide.Receiving == VideoReceiver.MaxSenders && wideStats.TooManySenders == 1, "at most 32 senders reassembled");
        var summary = stats.Summary();
        Check(summary.Contains("unsub=1") && summary.Contains("notV3=1") && summary.Contains("budget=1") && summary.Contains(" a2[rx="), "silent drops and per-sender counters reported: " + summary);

        // KeyReq 1.5 s after a new subscription without a keyframe, then rate-limited to one per 2 s.
        var keyLink = new FakeLink(); var keyStats = new TransportStats();
        var kr = new VideoReceiver(keyLink, keyStats); kr.SetWatch(new[] { 4, 5 }, 10);
        kr.UpdatePeer(4, 3, 400, true, 10); kr.UpdatePeer(5, 3, 500, false, 10);
        foreach (var b in Packets(K(500, 1))) kr.OnPacket(5, Parse(b), 3, 500, false, 10.5, 0);
        kr.Tick(11.4); Equal(0, keyLink.Log.Count, "no KeyReq before 1.5 s");
        kr.Tick(11.6);
        Check(keyLink.Log.Count == 1, "one KeyReq after 1.5 s without a keyframe");
        var sent = keyLink.Log[0];
        Check(sent.Reliable && sent.Dedicated && sent.Targets.SequenceEqual(new[] { 4 }) && sent.Chunk.Kind == WebcamProtocol.KeyReq && sent.Chunk.Stream == 400 && sent.Chunk.Sequence == 0,
            "KeyReq is reliable, to the sender only, on its channel, for its advertised stream");
        kr.Tick(20); Equal(1, keyLink.Log.Count, "subscription KeyReq is one-shot; a sender that delivered a keyframe gets none");
        Check(!kr.RequestKeyframe(4, 13.0), "rate-limited inside 2 s");
        Check(kr.RequestKeyframe(4, 13.7), "allowed after 2 s");
        Check(!kr.RequestKeyframe(9, 20), "never to an unsubscribed actor");
        Equal(2L, keyStats.KeyRequestsSent, "KeyReq counted");
        // Incoming KeyReq is reported only for my current stream.
        int requested = 0; kr.KeyframeRequested += a => requested += a; kr.LocalStream = 77;
        kr.OnPacket(6, Parse(WebcamProtocol.KeyRequestPacket(77, 3)), 3, 0, false, 21, 0);
        kr.OnPacket(6, Parse(WebcamProtocol.KeyRequestPacket(76, 3)), 3, 0, false, 21, 0);
        Check(requested == 6 && keyStats.KeyRequestsReceived == 1, "KeyReq for my stream raised once, stale one ignored");

        // A sender advertising 0 for more than 3 s ends once.
        var zeroEnded = new List<int>(); var zr = Receiver(new FakeLink(), new TransportStats(), new List<EncodedFrame>(), zeroEnded);
        zr.SetWatch(new[] { 2 }, 0); Feed(zr, 2, K(300, 1), 300, 1);
        zr.UpdatePeer(2, 3, 0, false, 10); zr.Tick(12.9); Check(zeroEnded.Count == 0, "advertised 0 tolerated for 3 s");
        zr.Tick(13.1); Check(zeroEnded.SequenceEqual(new[] { 2 }), "advertised 0 for over 3 s ends the remote");
        zr.Tick(20); Equal(1, zeroEnded.Count, "ended once");
        // Leaving the watch list drops receive state without Ended (the runtime decided it).
        Feed(zr, 2, K(301, 1), 0, 21); zr.SetWatch(new int[0], 22);
        Check(!zr.IsSubscribed(2) && zr.Receiving == 0 && zeroEnded.Count == 1, "unsubscribe frees state silently");
        zr.SetWatch(new[] { 2 }, 23); zr.Prune(actor => false);
        Check(!zr.IsSubscribed(2), "prune removes players that left");
    }

    static void GateFirstGop()
    {
        var gate = new FrameGate();
        Check(gate.Accept(7, 1, true) == FrameDecision.Restart, "first keyframe restarts the decoder");
        Check(!gate.Suspended, "the restarting keyframe opens the gate");
        for (uint s = 2; s <= 15; s++) Check(gate.Accept(7, s, false) == FrameDecision.Feed, "first GOP P-frame " + s + " is fed");
        Check(gate.Accept(7, 16, true) == FrameDecision.Feed, "next keyframe fed");
        Check(gate.Gaps == 0 && gate.Feeds == 16 && gate.Switches == 0, "no gaps on a clean start: gaps=" + gate.Gaps + " feeds=" + gate.Feeds);
        var late = new FrameGate();
        Check(late.Accept(9, 40, false) == FrameDecision.Restart && late.Suspended, "joining on a P-frame restarts suspended");
        Check(late.Accept(9, 41, false) == FrameDecision.Skip, "waits for random access");
        Check(late.Accept(9, 42, true) == FrameDecision.Feed && !late.Suspended, "keyframe opens the gate");
    }

    static void GateRenumber()
    {
        var gate = new FrameGate();
        Check(gate.Accept(5, 9000, true) == FrameDecision.Restart, "stream start");
        Check(gate.Accept(5, 9001, false) == FrameDecision.Feed, "continuous");
        Check(gate.Accept(5, 3, false) == FrameDecision.Skip, "renumbered P-frame skipped");
        Check(gate.Accept(5, 4, true) == FrameDecision.Restart && gate.Renumbers == 1, "renumbered keyframe restarts");
        for (uint s = 5; s <= 8; s++) Check(gate.Accept(5, s, false) == FrameDecision.Feed, "continuous feeding after renumber " + s);
        Check(gate.Accept(5, 8, true) == FrameDecision.Skip, "duplicate keyframe skipped");
        Check(gate.Accept(5, 1, false) == FrameDecision.Skip, "late P-frame skipped");
        Check(gate.Accept(5, 9, true) == FrameDecision.Feed, "next keyframe in sequence fed");
        Check(gate.Accept(5, 3, true) == FrameDecision.Skip, "an old keyframe within 64 of last is late, not a renumber");
        Check(gate.Last == 9 && gate.Renumbers == 1, "renumber counted once");
    }

    static void Continuity()
    {
        var gate = new FrameGate();
        Check(gate.Accept(7, 1, true) == FrameDecision.Restart, "first frame of a stream restarts the decoder");
        Check(gate.Accept(7, 1, true) == FrameDecision.Skip, "duplicate frame ignored");
        Check(gate.Accept(7, 2, false) == FrameDecision.Feed, "contiguous inter frame");
        Check(gate.Accept(7, 9, false) == FrameDecision.Skip, "lost frames do not feed the decoder");
        Check(gate.Suspended, "picture is held, not blanked");
        Check(gate.Accept(7, 10, false) == FrameDecision.Skip, "still waiting for random access");
        Check(gate.Accept(7, 11, true) == FrameDecision.Feed, "keyframe resynchronises");
        Check(!gate.Suspended, "feeding again after the keyframe");
        Check(gate.Accept(7, 12, false) == FrameDecision.Feed, "continuous after recovery");
        Check(gate.Accept(7, 20, true) == FrameDecision.Feed, "keyframe alone resynchronises without waiting");
        Check(gate.Accept(8, 1, true) == FrameDecision.Restart, "peer stream change restarts the decoder");
        Check(gate.Gaps == 2 && gate.Feeds == 6 && gate.Switches == 1, "gap accounting gaps=" + gate.Gaps + " feeds=" + gate.Feeds + " switches=" + gate.Switches);
        gate.Reset(); Check(gate.Stream == 0 && !gate.BelongsTo(9) && gate.Suspended, "reset clears the stream");
    }

    static (VideoSender tx, FakeLink link, TransportStats stats) Sender(params VideoTarget[] targets)
    {
        var link = new FakeLink(); var stats = new TransportStats(); var tx = new VideoSender(link, stats);
        tx.SetStream(10); tx.SetRecipients(targets);
        return (tx, link, stats);
    }
    static VideoTarget[] Targets(int count, int first = 2, bool dedicated = true) => Enumerable.Range(first, count).Select(a => new VideoTarget(a, dedicated)).ToArray();
    static double Drain(VideoSender tx, double t, double seconds = 0.4)
    {
        for (double end = t + seconds; t < end; t += 1 / 60.0) tx.Pump(t, Defaults);
        return t;
    }

    // A game at ~6 fps (160 ms frames) with video at 15 fps: the sender used to drop ~100
    // frames/min by age because every frame waited a whole game frame before it could leave.
    static void SlowGameSender()
    {
        var (tx, link, stats) = Sender(Targets(1));
        double t = 300, frame = 1 / 15.0, nextFrame = t; uint seq = 0;
        for (double end = t + 30; t < end; t += 0.16)
        {
            while (nextFrame <= t) { seq++; tx.Offer(seq % 15 == 1 ? K(10, seq, 4000) : Sample(10, seq, 1600, false), nextFrame); nextFrame += frame; }
            tx.Pump(t, Defaults);
        }
        double dropRate = (double)stats.DroppedFrames / seq;
        Check(dropRate < 0.02, "6 fps game keeps sending 15 fps video: dropped " + stats.DroppedFrames + " of " + seq);
        Check(stats.FramesSent >= seq * 0.95, "frames sent " + stats.FramesSent + " of " + seq);
    }

    static void SenderPacing()
    {
        var (tx, link, stats) = Sender(Targets(1));
        double t = 100; tx.Pump(t, Defaults);
        tx.Offer(K(10, 1, 10000), t);
        var perPump = new List<int>();
        for (int i = 1; i <= 60 && stats.FramesSent == 0; i++)
        {
            int before = link.Log.Count; tx.Pump(t + i / 60.0, Defaults); perPump.Add(link.Log.Count - before);
            Check(link.Log.Count <= VideoSender.EventBurst + tx.ChunkRateLimit * i / 60.0 + 1e-6, "event bucket honoured after update " + i);
        }
        Check(perPump.All(n => n <= VideoSender.ChunksPerUpdate), "at most 3 chunks per update: " + string.Join(",", perPump));
        Equal(13, link.Log.Count, "IDR of 10 data chunks plus 3 parity");
        Check(perPump.Count >= 5 && perPump.Count <= 15, "IDR spread over " + perPump.Count + " updates");
        var order = string.Join(" ", link.Log.Select(s => (s.Chunk.Kind == WebcamProtocol.Parity ? "p" : "d") + s.Chunk.Index));
        Equal("d0 d1 d2 d3 p0 d4 d5 d6 d7 p1 d8 d9 p2", order, "parity follows its group");
        Check(link.Log.All(s => !s.Reliable && s.Chunk.SendTime == 1000 && s.Chunk.FecSpan == 4), "unreliable, one sendTime per frame, keyframe FEC span 4");
        Check(stats.BudgetWaits > 0, "the bucket, not the update cap alone, spread the burst");
        // A slow frame (> 40 ms) may carry up to 6 chunks.
        var (slow, slowLink, _) = Sender(Targets(1));
        slow.Pump(200, Defaults); slow.Offer(K(10, 1, 10000), 200); slow.Pump(200.05, Defaults);
        Equal(6, slowLink.Log.Count, "6 chunks after a 50 ms frame");
        // P-frames carry parity only with Fec=All.
        var (fec, fecLink, _) = Sender(Targets(1));
        var all = new TransportOptions { FecAll = true };
        fec.Pump(300, all); fec.Offer(K(10, 1), 300); fec.Offer(F(10, 2, 2500), 300);
        for (double x = 300; x < 300.5; x += 1 / 60.0) fec.Pump(x, all);
        Check(fecLink.Log.Count(s => s.Chunk.Kind == WebcamProtocol.Parity && !s.Chunk.Keyframe) == 1, "Fec=All protects P-frames");
        var (plain, plainLink, _) = Sender(Targets(1));
        plain.Pump(300, Defaults); plain.Offer(K(10, 1), 300); plain.Offer(F(10, 2, 2500), 300); Drain(plain, 300);
        Check(plainLink.Log.Count(s => s.Chunk.Kind == WebcamProtocol.Parity && !s.Chunk.Keyframe) == 0 && plainLink.Log.Any(s => s.Chunk.Kind == WebcamProtocol.Parity),
            "Fec=Keyframes protects keyframes only");
        // Nothing is spent when either bucket refuses.
        var events = new TrafficBudget(10, 1); var bytes = new TrafficBudget(10, 5);
        Check(!(events.CanSpend(0, 1) && bytes.CanSpend(0, 100)) && events.Credit == 1 && bytes.Credit == 5, "check both before spending either");
        Check(events.Spend(0, 1) && !events.Spend(0, 1) && events.Spend(0.1, 1), "burst then refill at rate");
    }

    static void SenderGapRule()
    {
        double t = 50;
        // Overflow drops the oldest P-frame; the P-frames after it are undecodable and go too.
        var (tx, link, stats) = Sender(Targets(1)); tx.Pump(t, Defaults);
        tx.Offer(K(10, 1), t); for (uint s = 2; s <= 6; s++) tx.Offer(F(10, s), t);
        Equal(6, tx.QueuedFrames, "queue holds 6 frames");
        tx.Offer(F(10, 7), t);
        Check(stats.OverflowDrops == 1 && stats.GapPurged == 4 && tx.AwaitingKeyframe && tx.QueuedFrames == 1, "overflow: oldest P dropped, dependants purged, awaiting a keyframe");
        tx.Offer(F(10, 8), t); Equal(1, tx.QueuedFrames, "P-frames refused until a keyframe");
        tx.Offer(K(10, 9), t); tx.Offer(F(10, 10), t);
        Drain(tx, t);
        Check(link.Frames.SequenceEqual(new uint[] { 1, 9, 10 }), "after a drop nothing but the next keyframe and its GOP: " + string.Join(",", link.Frames));
        // Only keyframes queued: the oldest goes, never the newest.
        (tx, link, stats) = Sender(Targets(1)); tx.Pump(t, Defaults);
        for (uint s = 1; s <= 7; s++) tx.Offer(K(10, s), t);
        Check(stats.OverflowDrops == 1 && !tx.AwaitingKeyframe, "keyframe overflow needs no await");
        Drain(tx, t);
        Check(link.Frames.SequenceEqual(new uint[] { 2, 3, 4, 5, 6, 7 }), "oldest keyframe dropped, newest kept");
        // A keyframe queued after the dropped frame: purge up to it, no await.
        (tx, link, stats) = Sender(Targets(1)); tx.Pump(t, Defaults);
        tx.Offer(K(10, 1), t); for (uint s = 2; s <= 5; s++) tx.Offer(F(10, s), t); tx.Offer(K(10, 6), t);
        tx.Offer(F(10, 7), t);
        Check(!tx.AwaitingKeyframe && stats.GapPurged == 3, "queued keyframe after the drop: no await");
        Drain(tx, t);
        Check(link.Frames.SequenceEqual(new uint[] { 1, 6, 7 }), "P-frame after the queued keyframe still sent");
        // Age: P-frames older than 250 ms are dropped (gap rule), keyframes go up to 500 ms.
        (tx, link, stats) = Sender(Targets(1)); tx.Pump(t, Defaults);
        tx.Offer(K(10, 1), t - 0.45); tx.Offer(F(10, 2), t - 0.3); tx.Offer(F(10, 3), t - 0.1);
        tx.Pump(t + 0.01, Defaults); Drain(tx, t + 0.02, 0.1);
        Check(stats.AgeDrops == 1 && stats.GapPurged == 1 && tx.AwaitingKeyframe, "old P-frame dropped with its dependants");
        tx.Offer(F(10, 4), t + 0.2); tx.Offer(K(10, 5), t + 0.65); tx.Offer(K(10, 6), t + 0.15);
        Drain(tx, t + 0.7, 0.2);
        Check(link.Frames.SequenceEqual(new uint[] { 1, 5 }) && stats.AgeDrops == 2, "45x ms keyframe sent, 500+ ms keyframe dropped: " + string.Join(",", link.Frames));
        // A refused send aborts the frame and waits for a keyframe.
        (tx, link, stats) = Sender(Targets(1)); tx.Pump(t, Defaults);
        tx.Offer(K(10, 1), t); Drain(tx, t, 0.1);
        link.Refuse = true; tx.Offer(F(10, 2), t + 0.1); tx.Pump(t + 0.11, Defaults);
        Check(stats.RefusedSends == 1 && tx.AwaitingKeyframe && stats.DroppedFrames == 1, "refused send aborts and awaits a keyframe");
        link.Refuse = false; tx.Offer(F(10, 3), t + 0.12); tx.Offer(K(10, 4), t + 0.13); Drain(tx, t + 0.13, 0.1);
        Check(link.Frames.SequenceEqual(new uint[] { 1, 4 }), "no undecodable P-frames after a refusal");
        // A frame still unfinished 600 ms after it was produced is aborted mid-way.
        (tx, link, stats) = Sender(Targets(1)); tx.Pump(t, Defaults);
        tx.Offer(K(10, 1, 60000), t); Drain(tx, t, 1.0);
        Check(stats.AbortDrops == 1 && stats.FramesSent == 0 && tx.AwaitingKeyframe && link.Log.Count > 10, "mid-frame abort at 600 ms");
    }

    static void SenderPause()
    {
        var (tx, link, stats) = Sender(Targets(1)); double t = 10;
        tx.Pump(t, Defaults); tx.Offer(K(10, 1), t); tx.Offer(F(10, 2), t);
        link.Ready = false;
        tx.Pump(t + 0.1, Defaults); tx.Pump(t + 0.2, Defaults);
        Check(link.Log.Count == 0 && stats.GatePurges == 0, "a short pause keeps the queue");
        tx.Pump(t + 0.4, Defaults);
        Check(stats.GatePurges == 1 && tx.QueuedFrames == 0 && tx.AwaitingKeyframe, "pause > 0.25 s purges and awaits a keyframe");
        tx.Offer(F(10, 3), t + 0.5); tx.Offer(K(10, 4), t + 1);
        Check(tx.QueuedFrames == 0 && stats.PausedSkips == 2, "nothing queues while paused");
        for (double x = t + 0.5; x < t + 2; x += 0.1) tx.Pump(x, Defaults);
        Check(link.Log.Count == 0 && stats.GatePurges == 1, "nothing sent while PUN's message queue is paused; purged once");
        link.Ready = true; tx.Pump(t + 2.1, Defaults);
        tx.Offer(F(10, 5), t + 2.1); tx.Offer(K(10, 6), t + 2.12); tx.Offer(F(10, 7), t + 2.15);
        Drain(tx, t + 2.15, 0.2);
        Check(link.Log.Count > 0 && link.Log[0].Chunk.Keyframe && link.Log[0].Chunk.Sequence == 6 && link.Log[0].Chunk.Index == 0, "first chunk after resume is a keyframe's chunk 0");
        Check(link.Frames.SequenceEqual(new uint[] { 6, 7 }), "resumes with the keyframe's GOP");
        // Photon's own queue backs up: skip above 60, purge after 1 s above 200.
        link.QueuedOutgoing = 80; tx.Offer(F(10, 8), t + 3); int before = link.Log.Count; tx.Pump(t + 3, Defaults);
        Equal(before, link.Log.Count, "skips while QueuedOutgoingCommands > 60");
        link.QueuedOutgoing = 250; tx.Pump(t + 3.1, Defaults); tx.Pump(t + 3.7, Defaults);
        Check(stats.BackpressurePurges == 0, "backpressure needs a full second");
        tx.Pump(t + 4.2, Defaults);
        Check(stats.BackpressurePurges == 1 && tx.AwaitingKeyframe, "queue above 200 for 1 s purges and counts");
        Check(tx.RecipientActors.SequenceEqual(new[] { 2 }), "recipients survive a pause");
    }

    static void JoinAtKeyframe()
    {
        var (tx, link, stats) = Sender(new VideoTarget(2, true)); double t = 30;
        tx.Pump(t, Defaults); tx.Offer(K(10, 1), t); t = Drain(tx, t, 0.1);
        Check(tx.IsActive(2), "first keyframe activates the recipient");
        tx.SetRecipients(new[] { new VideoTarget(2, true), new VideoTarget(3, false) });
        Check(tx.IsPending(3) && tx.RecipientActors.SequenceEqual(new[] { 2, 3 }), "new recipient is pending but counted as a viewer");
        int mark = link.Log.Count;
        tx.Offer(F(10, 2), t); tx.Offer(F(10, 3), t); t = Drain(tx, t, 0.1);
        Check(link.Log.Skip(mark).All(s => s.Targets.SequenceEqual(new[] { 2 })), "no P-frames to a recipient before its first keyframe");
        mark = link.Log.Count;
        tx.Offer(K(10, 4, 5000), t); tx.Pump(t + 1 / 60.0, Defaults);
        var first = link.Log.Skip(mark).Where(s => s.Chunk.Sequence == 4).ToList();
        Check(first.Count > 0 && first[0].Chunk.Index == 0 && first[0].Chunk.Kind == WebcamProtocol.Video, "keyframe chunk 0 sent");
        Check(link.Log.Skip(mark).Where(s => s.Chunk.Index == 0 && s.Chunk.Kind == WebcamProtocol.Video).SelectMany(s => s.Targets).OrderBy(a => a).SequenceEqual(new[] { 2, 3 }), "joiner promoted at chunk 0, on its own channel");
        Check(tx.IsActive(3), "joiner active");
        // A leaving recipient is removed mid-frame.
        tx.SetRecipients(new[] { new VideoTarget(3, false) });
        int mid = link.Log.Count; Drain(tx, t + 2 / 60.0, 0.2);
        Check(link.Log.Count > mid && link.Log.Skip(mid).All(s => s.Targets.SequenceEqual(new[] { 3 }) && !s.Dedicated), "leaver dropped from the frame in flight");
        Check(stats.FramesSent == 4, "frame completed for the remaining recipient");
        tx.SetRecipients(new VideoTarget[0]); Check(tx.RecipientActors.Length == 0, "no viewers");
        tx.Offer(K(10, 5), t + 1); Check(tx.QueuedFrames == 0, "nothing queued without recipients");
        tx.SetRecipients(new[] { new VideoTarget(2, true) }); tx.SetStream(0);
        Check(tx.RecipientActors.Length == 0, "not publishing: nobody sees me");
    }

    static void TargetSplit()
    {
        var (tx, link, _) = Sender(Targets(40, 100, true)); double t = 1;
        tx.Pump(t, Defaults); tx.Offer(K(10, 1, 500), t); Drain(tx, t, 0.1);
        var data = link.Log.Where(s => s.Chunk.Kind == WebcamProtocol.Video && s.Chunk.Index == 0).ToList();
        Check(data.Count == 2 && data.All(s => s.Dedicated) && data.Select(s => s.Targets.Length).OrderBy(n => n).SequenceEqual(new[] { 16, 24 }), "40 targets -> 2 sends");
        Check(data.SelectMany(s => s.Targets).OrderBy(a => a).SequenceEqual(Enumerable.Range(100, 40)), "every target exactly once");
        var mixed = Targets(30, 200, true).Concat(Targets(10, 300, false)).ToArray();
        (tx, link, _) = Sender(mixed);
        tx.Pump(t, Defaults); tx.Offer(K(10, 1, 500), t); Drain(tx, t, 0.1);
        data = link.Log.Where(s => s.Chunk.Kind == WebcamProtocol.Video && s.Chunk.Index == 0).ToList();
        Check(data.Count == 3, "30 channel-3 + 10 channel-0 targets -> 3 sends");
        Check(data.Where(s => s.Dedicated).SelectMany(s => s.Targets).OrderBy(a => a).SequenceEqual(Enumerable.Range(200, 30)), "capable peers on channel 3");
        Check(data.Where(s => !s.Dedicated).SelectMany(s => s.Targets).OrderBy(a => a).SequenceEqual(Enumerable.Range(300, 10)), "others on channel 0");
        int before = link.Log.Count;
        Check(tx.SendControl(WebcamProtocol.Stop, 10, 0, mixed), "stop sent");
        var stops = link.Log.Skip(before).ToList();
        Check(stops.Count == 3 && stops.All(s => s.Reliable && s.Chunk.Kind == WebcamProtocol.Stop && s.Chunk.Stream == 10), "Stop is reliable and split the same way");
    }

    static void EndToEnd()
    {
        var random = new Random(7);
        var (tx, link, _) = Sender(new VideoTarget(2, true));
        tx.SetStream(900);
        var rxStats = new TransportStats(); var rx = new VideoReceiver(new FakeLink(), rxStats); rx.SetWatch(new[] { 1 }, 0);
        var gate = new FrameGate(); var delivered = new List<uint>(); int fed = 0;
        rx.Frame += (actor, f) => { delivered.Add(f.Sequence); if (gate.Accept(f.Stream, f.Sequence, f.Keyframe) != FrameDecision.Skip) fed++; };
        double t = 0; uint seq = 0; var wire = new List<byte[]>(); int lost = 0;
        tx.Pump(t, Defaults);
        for (int frame = 0; frame < 300; frame++)
        {
            bool key = frame % 10 == 0; seq++;
            tx.Offer(Sample(900, seq, key ? 6000 : 1600, key), t);
            for (int update = 0; update < 6; update++)
            {
                t += 1 / 60.0;
                int before = link.Log.Count; tx.Pump(t, Defaults);
                for (int i = before; i < link.Log.Count; i++)
                {
                    var c = link.Log[i].Chunk;
                    bool forced = c.Kind == WebcamProtocol.Video && c.Keyframe && c.Index == 1 && c.Sequence % 50 == 1;
                    if (forced || random.NextDouble() < 0.01) { lost++; continue; }
                    wire.Add(link.Log[i].Packet);
                }
                if (wire.Count > 1 && random.NextDouble() < 0.2) { var swap = wire[0]; wire[0] = wire[1]; wire[1] = swap; }
                foreach (var b in wire) rx.OnPacket(1, Parse(b), 3, 900, true, t, 0);
                wire.Clear(); rx.Tick(t);
            }
        }
        rx.Tick(t + 2);
        Check(lost > 0, "the link lost packets: lost=" + lost + " sent=" + link.Log.Count + " delivered=" + delivered.Count);
        for (int i = 1; i < delivered.Count; i++) Check(delivered[i] > delivered[i - 1], "frames delivered strictly in order");
        Check(delivered.Count >= 280, "complete frames delivered: " + delivered.Count + "/300");
        Check(rxStats.Senders[1].FecRecovered > 0, "FEC recovered lost keyframe chunks");
        Check(fed >= 240, "decoder fed " + fed + "/300 frames at 1% loss");
        Console.WriteLine("  e2e: sent " + link.Log.Count + " packets, lost " + lost + ", delivered " + delivered.Count + "/300, fed " + fed + ", fec " + rxStats.Senders[1].FecRecovered + ", gaps " + rxStats.Senders[1].Gaps);
    }

    static void Properties()
    {
        var sync = new PropertySync(); sync.Reset(new Hashtable());
        sync.SetIntent(4, 0, new int[0], "0.5.0+abc");
        var first = sync.Changes();
        Check(first != null && first.Count == 5 && (int)first["pwc3"] == 3 && (int)first["pwc3c"] == 4 && (long)first["pwc3s"] == 0L
            && ((int[])first["pwc3w"]).Length == 0 && (string)first["pwcv"] == "0.5.0+abc", "first publish carries every key");
        Check(sync.Changes() == null, "nothing changed, nothing sent");
        sync.SetIntent(4, 77, new[] { 3, 5 }, "0.5.0+abc");
        var second = sync.Changes();
        Check(second != null && second.Count == 2 && (long)second["pwc3s"] == 77L && ((int[])second["pwc3w"]).SequenceEqual(new[] { 3, 5 }), "only changed keys");
        sync.SetIntent(4, 77, new[] { 3, 5 }, "0.5.0+abc");
        Check(sync.Changes() == null, "same watch content is no change");
        Check(!first.Keys.Concat(second.Keys).Any(k => ((string)k).StartsWith("pwc2")), "no pwc2 keys published");
        var echo = new Hashtable { { "pwc3", 3 }, { "pwc3c", 4 }, { "pwc3s", 77L }, { "pwc3w", new[] { 3, 5 } }, { "pwcv", "0.5.0+abc" } };
        Check(sync.Verify(10, echo) == null, "matching echo");
        var stale = new Hashtable { { "pwc3", 3 }, { "pwc3c", 4 }, { "pwc3s", 12L }, { "pwc3w", new[] { 3, 5 } }, { "pwcv", "0.5.0+abc" } };
        Check(sync.Verify(11, stale) == null, "mismatch starts the timer");
        Check(sync.Verify(11.5, stale) == null, "verified once per second");
        Check(sync.Verify(12, stale) == null, "1 s mismatch tolerated (echo in flight)");
        var repair = sync.Verify(13.01, stale);
        Check(repair != null && repair.Count == 1 && (long)repair["pwc3s"] == 77L && sync.Repairs == 1 && sync.LastRepairKeys == "pwc3s", "2 s mismatch republishes only the stale key");
        Check(sync.Verify(14.02, echo) == null, "repaired echo clears the mismatch");
        var joined = new PropertySync(); joined.Reset(echo); joined.SetIntent(4, 77, new[] { 3, 5 }, "0.5.0+abc");
        Check(joined.Changes() == null, "joining a room with a matching cached table sends nothing");
        joined.SetIntent(4, 0, new int[0], "0.5.0+abc");
        Check(joined.Changes()?.Count == 2, "joining with a stale cached table sends the difference");

        var info = PeerProperties.Read(echo, 5);
        Check(info.Protocol == 3 && info.Stream == 77 && info.Channels == 4 && info.WatchesLocal && info.Build == "0.5.0+abc", "peer info");
        Check(!PeerProperties.Read(echo, 4).WatchesLocal, "not watching me");
        var old = PeerProperties.Read(new Hashtable { { "pwc2", 2 }, { "pwc2s", 5L } }, 1);
        Check(old.Protocol == 2 && old.Stream == 0, "0.4.x peer recognised, its stream ignored");
        Check(PeerProperties.Read(null, 1).Protocol == 0 && PeerProperties.Read(new Hashtable(), 1).Build == "", "no mod");
        var bomb = PeerProperties.Read(new Hashtable { { "pwc3", 3 }, { "pwc3w", Enumerable.Range(1, 40).ToArray() }, { "pwcv", new string('x', 100) }, { "pwc3s", -5L } }, 7);
        Check(!bomb.WatchesLocal && bomb.Build.Length == 32 && bomb.Stream == 0, "peer properties are bounded");
    }
}
