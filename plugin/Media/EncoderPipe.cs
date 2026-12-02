using System;
using System.Collections.Generic;
using System.Threading;

namespace PeakWebcam.Media
{
    public sealed class EncoderPipe : IDisposable
    {
        // A frame is repeated for at most this long; after that the source counts as stalled
        // (CaptureService's watchdog takes over) and the GOP is allowed to stop.
        const double MaxRepeatSeconds = 1.0;
        readonly OwnedProcess child;
        readonly MediaRequest request;
        readonly SequenceCounter sequence;
        readonly LatestFrame pending = new LatestFrame();
        readonly AutoResetEvent wake = new AutoResetEvent(false), ready = new AutoResetEvent(false);
        readonly Thread writer, reader;
        readonly Queue<EncodedFrame> encoded = new Queue<EncodedFrame>();
        readonly object gate = new object();
        // x264 runs with zerolatency, no B-frames and no lookahead, so output AUs map 1:1 onto
        // written input frames; this FIFO carries the "repeated input" mark across the encoder.
        readonly bool[] staleMarks = new bool[64];
        readonly CancellationTokenRegistration registration;
        int staleHead, staleCount;
        volatile bool stopped, failed;
        bool awaitKey = true;
        long submitted, produced, repeats;
        public long Submitted => Interlocked.Read(ref submitted);
        public long Produced => Interlocked.Read(ref produced);
        // Input frames re-submitted because the camera delivered nothing new.
        public long Repeats => Interlocked.Read(ref repeats);
        public bool Healthy => !failed && child.Alive;
        public string Error => child.Error;
        public int Pid => child.Id;
        public SequenceCounter Sequence => sequence;
        // Signalled whenever an encoded frame becomes available to TryTake.
        public WaitHandle OutputReady => ready;

        public EncoderPipe(MediaRequest r, CancellationToken token, SequenceCounter seq = null)
        {
            request = r;
            sequence = seq ?? new SequenceCounter();
            // Receivers must see a gap between two encoders of one stream id and resync at this
            // encoder's first IDR.
            sequence.Skip(1);
            string args = FormattableString.Invariant($"-hide_banner -loglevel error -nostdin -f rawvideo -pixel_format rgba -video_size {r.Size}x{r.Size} -framerate {r.Fps} -i pipe:0 -an -c:v libx264 -preset veryfast -tune zerolatency -threads 1 -profile:v baseline -pix_fmt yuv420p -b:v {r.Bitrate}k -maxrate {r.Bitrate}k -bufsize {r.Bitrate}k -g {r.Fps} -keyint_min {r.Fps} -sc_threshold 0 -bf 0 -x264-params aud=1:repeat-headers=1:rc-lookahead=0 -flush_packets 1 -f h264 pipe:1");
            child = new OwnedProcess(r.EncoderExecutable ?? r.Executable, args);
            registration = token.Register(child.SignalStop);
            writer = new Thread(WriteLoop) { IsBackground = true, Name = "PWC encode input", Priority = ThreadPriority.BelowNormal };
            reader = new Thread(ReadLoop) { IsBackground = true, Name = "PWC encode output", Priority = ThreadPriority.BelowNormal };
            writer.Start(); reader.Start();
        }
        // Takes its own reference; the caller keeps (and later releases) its own.
        public void Offer(PooledFrame frame)
        {
            if (frame == null || stopped || frame.Generation != request.Generation) return;
            pending.Put(frame.AddRef());
            // Dispose can race a camera reader that outlived its join; never throw into the reader.
            try { wake.Set(); } catch (ObjectDisposedException) { }
            if (stopped) pending.Clear();
        }
        void WriteLoop()
        {
            PooledFrame last = null;
            double step = 1.0 / Math.Max(1, request.Fps), fresh = 0, due = double.MaxValue;
            try
            {
                child.TrackIo();
                var input = child.Input;
                while (!stopped && child.Alive)
                {
                    double now = MediaClock.Now;
                    wake.WaitOne(due == double.MaxValue ? 100 : (int)Math.Max(1, Math.Min(100, Math.Ceiling((due - now) * 1000))));
                    if (stopped) break;
                    var frame = pending.Take(); now = MediaClock.Now;
                    bool stale = false;
                    if (frame != null) { last?.Release(); last = frame; fresh = now; due = now + 1.5 * step; }
                    else if (last != null && now >= due && now - fresh <= MaxRepeatSeconds)
                    {
                        // The camera is slower than SendFps: repeat the last picture on the send
                        // cadence so the frame-count GOP stays about one second of wall time.
                        stale = true; due = Math.Max(due + step, now + step * 0.5);
                    }
                    else { if (last != null && now - fresh > MaxRepeatSeconds) due = double.MaxValue; continue; }
                    lock (gate) { if (staleCount < staleMarks.Length) { staleMarks[(staleHead + staleCount) % staleMarks.Length] = stale; staleCount++; } }
                    input.Write(last.Rgba, 0, last.Rgba.Length); input.Flush();
                    Interlocked.Increment(ref submitted); if (stale) Interlocked.Increment(ref repeats);
                }
            }
            catch { if (!stopped) failed = true; }
            finally { last?.Release(); }
        }
        void ReadLoop()
        {
            try
            {
                child.TrackIo();
                var parser = new AccessUnitParser(); var chunk = new byte[16384]; int n; var output = child.Output;
                Action<byte[]> publish = Publish;
                while (!stopped && (n = output.Read(chunk, 0, chunk.Length)) > 0) parser.Push(chunk, n, publish);
                if (!stopped) parser.Complete(publish);
            }
            catch { if (!stopped) failed = true; }
        }
        void Publish(byte[] bytes)
        {
            if (!AnnexB.Has(bytes, 1) && !AnnexB.Has(bytes, 5)) return;
            bool key = AnnexB.IsRandomAccess(bytes); uint id = sequence.Next();
            Interlocked.Increment(ref produced);
            lock (gate)
            {
                bool stale = false;
                if (staleCount > 0) { stale = staleMarks[staleHead]; staleHead = (staleHead + 1) % staleMarks.Length; staleCount--; }
                if (encoded.Count >= 8) { encoded.Clear(); awaitKey = true; }
                if (awaitKey && !key) return;
                awaitKey = false;
                encoded.Enqueue(new EncodedFrame(bytes, request.Size, request.Size, request.Fps, request.Generation, id, key, stale));
            }
            ready.Set();
        }
        public bool TryTake(out EncodedFrame frame)
        { lock (gate) { frame = encoded.Count == 0 ? null : encoded.Dequeue(); return frame != null; } }
        public void Dispose()
        {
            if (stopped) return; stopped = true; child.SignalStop(); wake.Set();
            try { child.Reap(); } catch { }
            child.Join(writer, 2000); child.Join(reader, 2000); registration.Dispose();
            // A child that cannot be reaped is already detached by its job; never throw from cleanup.
            try { child.Dispose(); } catch { }
            pending.Clear(); lock (gate) encoded.Clear();
            if (!writer.IsAlive) wake.Dispose();
            if (!reader.IsAlive) ready.Dispose();
        }
    }
}
