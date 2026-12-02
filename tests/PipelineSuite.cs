using System;
using System.Collections.Generic;
using System.Linq;
using PeakWebcam;
using PeakWebcam.Media;
using static TestKit;

// Integration: end-to-end capture -> x264 -> protocol 3 (VideoSender) -> VideoReceiver ->
// FrameGate -> DecoderPipe, with the buffer contracts: pooled preview frames (PooledFrame,
// Release exactly once) and the zero-copy bottom-up decoder hand-off (DecoderPipe.TryTake).
static class PipelineSuite
{
    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("synthetic capture + x264 + protocol v3 sender/receiver + decoder live pipes", Codec);
    }

    // Loopback link: records every packet the sender raises (copied, as Photon serialises at once).
    sealed class Loop : IVideoLink
    {
        public readonly List<byte[]> Packets = new List<byte[]>();
        public bool Ready => true;
        public int QueuedOutgoing => 0;
        public int QueuedVideo => -1;
        public int ServerTime => 0;
        public bool Send(byte[] packet, int length, int[] targets, bool dedicated, bool reliable)
        {
            Check(targets != null && targets.Length >= 1 && targets.Length <= VideoSender.MaxTargetsPerSend, "1..24 targets per send");
            var copy = new byte[length]; Buffer.BlockCopy(packet, 0, copy, 0, length); Packets.Add(copy);
            return true;
        }
    }

    const long Stream = 7;
    const int Size = 160, Fps = 15;
    const int SenderActor = 1, ReceiverActor = 2;

    static void Codec()
    {
        using var service = new CaptureService(Console.WriteLine);
        service.Request(new MediaRequest { Executable = Ffmpeg, Generation = Stream, Size = Size, Fps = Fps, Bitrate = 180, Mirror = false, SyntheticInput = "testsrc2=size=320x240:rate=30" });

        var link = new Loop();
        var txStats = new TransportStats();
        var sender = new VideoSender(link, txStats);
        sender.SetStream(Stream);
        sender.SetRecipients(new[] { new VideoTarget(ReceiverActor, false) });
        var rxStats = new TransportStats();
        var receiver = new VideoReceiver(new Loop(), rxStats);
        receiver.SetWatch(new[] { SenderActor }, MediaClock.Now);
        var gate = new FrameGate();
        DecoderPipe decoder = null;
        var recorded = new List<EncodedFrame>(); var delivered = new List<EncodedFrame>(); var ended = new List<int>();
        int fed = 0;
        receiver.Ended += actor => ended.Add(actor);
        receiver.Frame += (actor, f) =>
        {
            Check(actor == SenderActor, "frame attributed to the sender");
            delivered.Add(f);
            var d = gate.Accept(f.Stream, f.Sequence, f.Keyframe);
            if (d == FrameDecision.Skip) return;
            if (d == FrameDecision.Restart) { decoder?.Dispose(); decoder = new DecoderPipe(Ffmpeg); if (!f.Keyframe) return; }
            if (decoder != null && decoder.Offer(f)) fed++;
        };

        int frames = 0, previews = 0; bool match = false; double started = MediaClock.Now, firstPreview = 0; long capturedAtFirst = 0;
        try
        {
            Until(() =>
            {
                double now = MediaClock.Now;
                while (service.TryTake(out var f)) { recorded.Add(f); sender.Offer(f, f.At); }
                sender.Pump(now, default);
                foreach (var packet in link.Packets)
                {
                    Check(WebcamProtocol.Parse(packet, out var chunk), "protocol v3 packet parses");
                    Check(chunk.Stream == Stream && packet[3] == WebcamProtocol.Version, "v3 header carries the stream id");
                    receiver.OnPacket(SenderActor, chunk, 3, Stream, false, now, 0);
                }
                link.Packets.Clear();
                receiver.Tick(now);

                // Pooled preview: top-down RGBA, Size x Size, owned by the caller until Release().
                var p = service.TakePreview();
                if (p != null)
                {
                    try
                    {
                        if (previews++ == 0) { firstPreview = now; capturedAtFirst = service.Captured; }
                        Check(p.Width == Size && p.Height == Size && p.Rgba.Length >= Size * Size * 4 && p.Generation == Stream, "pooled preview frame size and stream");
                    }
                    finally { p.Release(); }
                }

                // Zero-copy decoder hand-off: bottom-up RGBA valid until the next TryTake.
                if (decoder != null && decoder.TryTake(out byte[] rgba, out int w, out int h, out long s, out double at))
                {
                    frames++;
                    Check(w == Size && h == Size && rgba.Length >= Size * Size * 4, "decoded dimensions");
                    Check(s == Stream && at > 0, "decoded frame carries its stream");
                    for (int i = 3; i < Size * Size * 4; i += 4) Check(rgba[i] == 255, "decoded opaque");
                    int max = 0; for (int i = 0; i < Size * Size * 4; i++) if ((i & 3) != 3 && rgba[i] > max) max = rgba[i];
                    match |= max > 180;
                }
                return frames >= 35 && now - started > 3;
            }, 20, "real encoder -> v3 transport -> decoder did not deliver 35 frames; " + service.Error);

            Check(match, "decoded nonblack content");
            Check(previews > 0, "preview frames delivered");
            var next = recorded.Skip(3).ToArray(); Check(next.Length > 20, "continuous access units");
            Check(next.Count(f => f.Keyframe) >= 2, "recurring recovery keyframes");
            for (int i = 1; i < recorded.Count; i++) Check(recorded[i].Sequence > recorded[i - 1].Sequence && recorded[i].Stream == Stream, "sequence strictly increases within the stream");
            Check(delivered.Count > 20 && delivered[0].Keyframe, "receiver delivered frames, starting at a keyframe");
            for (int i = 1; i < delivered.Count; i++) Check(delivered[i].Sequence > delivered[i - 1].Sequence, "frames delivered in order");
            Check(fed >= delivered.Count - 2, "frame gate fed the decoder (" + fed + "/" + delivered.Count + ")");
            Check(txStats.ChunksSent > 0 && rxStats.ChunksReceived > 0 && rxStats.Rejected == 0, "chunks flowed without rejects");
            // Capture is decimated to SendFps inside ffmpeg (30 fps synthetic source).
            double seconds = MediaClock.Now - firstPreview;
            double rate = (service.Captured - capturedAtFirst) / Math.Max(.5, seconds);
            Check(rate > Fps * .5 && rate < Fps * 1.5, "capture decimated to SendFps: " + rate.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " fps");

            // Stop is final for its id: the receiver ends the remote at once and refuses the old id.
            Check(sender.SendControl(WebcamProtocol.Stop, Stream, 0, new[] { new VideoTarget(ReceiverActor, false) }), "stop sent");
            foreach (var packet in link.Packets) { Check(WebcamProtocol.Parse(packet, out var chunk), "stop parses"); receiver.OnPacket(SenderActor, chunk, 3, Stream, false, MediaClock.Now, 0); }
            link.Packets.Clear();
            Check(ended.Count == 1 && ended[0] == SenderActor, "Stop ends the remote immediately");
        }
        finally { decoder?.Dispose(); }

        service.Request(null); Until(() => service.Stopped, 5, "capture release");
        var after = service.TakePreview(); Check(after == null, "preview cleared on stop"); after?.Release();
        Check(!service.TryTake(out _), "no packets after stop");
        var pooled = new PooledFrame(new FramePool(16, 2), new byte[16], 2, 2, 1, 0);
        pooled.Release(); Throws<InvalidOperationException>(() => pooled.Release(), "double Release throws");
    }
}
