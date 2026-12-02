using System;
using System.Collections.Generic;
using System.Threading;

namespace PeakWebcam.Media
{
    public sealed class DecoderPipe : IDisposable
    {
        // Appended after every access unit. ffmpeg's h264 parser otherwise holds an AU until the
        // next one starts, which adds a whole frame interval (64-96 ms) of latency.
        static readonly byte[] Aud = { 0, 0, 0, 1, 9, 0xF0 };
        static readonly LogLimiter CleanupErrors = new LogLimiter(10);
        readonly object gate = new object();
        readonly Queue<EncodedFrame> queue = new Queue<EncodedFrame>(24);
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly Thread worker;
        readonly string executable;
        readonly Action<string> log;
        volatile OwnedProcess child;
        volatile TripleBuffer frames;
        volatile bool stopped, failed;
        long generation;
        uint last;
        bool awaitKey = true;
        long total, dropped, resyncs;
        double keyFedAt;
        // Includes child liveness: a dead or never-started ffmpeg must be rebuilt by the caller.
        public bool Healthy { get { if (stopped || failed) return false; var p = child; return p == null || p.Alive; } }
        public long Decoded => Interlocked.Read(ref total);
        public long Dropped => Interlocked.Read(ref dropped);
        public long Resyncs => Interlocked.Read(ref resyncs);
        // MediaClock time a keyframe was written while nothing has been decoded since; 0 otherwise.
        // Watchdog input: a decoder that swallows a keyframe and stays silent for seconds is stuck.
        public double KeyframeFedAt => Volatile.Read(ref keyFedAt);
        public int Pid { get { var p = child; return p == null ? 0 : p.Id; } }

        public DecoderPipe(string executable, Action<string> log = null)
        {
            this.executable = executable; this.log = log;
            worker = new Thread(Run) { IsBackground = true, Name = "PWC decode", Priority = ThreadPriority.BelowNormal }; worker.Start();
        }
        public bool Offer(EncodedFrame frame)
        {
            lock (gate)
            {
                if (stopped || failed) return false;
                // A full queue means the decoder fell behind. Drop the oldest access units
                // and resume at the next keyframe instead of killing the process.
                while (queue.Count >= 24) { queue.Dequeue(); Interlocked.Increment(ref dropped); }
                queue.Enqueue(frame); wake.Set(); return true;
            }
        }
        // Latest decoded picture, RGBA rows BOTTOM-UP (Unity texture order, ffmpeg vflip).
        // The array stays owned by the caller until its next successful TryTake; never keep it longer.
        public bool TryTake(out byte[] rgba, out int width, out int height, out long stream, out double at)
        {
            var buffers = frames;
            if (stopped || buffers == null || !buffers.TryAcquire(out rgba, out stream, out at)) { rgba = null; width = height = 0; stream = 0; at = 0; return false; }
            width = buffers.Width; height = buffers.Height; return true;
        }
        void Run()
        {
            Thread reader = null; OwnedProcess p = null;
            try
            {
                while (!stopped && !failed)
                {
                    wake.WaitOne(50);
                    while (!stopped && !failed)
                    {
                        EncodedFrame frame;
                        lock (gate) { frame = queue.Count == 0 ? null : queue.Dequeue(); }
                        if (frame == null) break;
                        if (p == null)
                        {
                            if (!frame.Keyframe) continue;
                            generation = frame.Stream; last = 0; awaitKey = false;
                            bool bridge = executable != null && executable.StartsWith(LinuxBridgeProcess.Prefix, StringComparison.Ordinal);
                            string args = FormattableString.Invariant($"-hide_banner -loglevel {(bridge ? "error" : "quiet")} -nostdin -threads 1 -flags low_delay -probesize 32 -analyzeduration 1 -max_pixels 262144 -f h264 -r {frame.Fps} -i pipe:0 -an -vf scale={frame.Width}:{frame.Height},vflip -filter_threads 1 -threads 1 -fps_mode passthrough -pix_fmt rgba -flush_packets 1 -f rawvideo pipe:1");
                            // One stderr drain thread per remote is 16 extra Mono threads; decoder failures
                            // show up as stdout EOF, write errors and the liveness check instead.
                            p = new OwnedProcess(executable, args, captureErrors: bridge);
                            var buffers = new TripleBuffer(frame.Width, frame.Height);
                            lock (gate) { child = p; frames = buffers; if (stopped) p.SignalStop(); }
                            p.TrackIo();
                            var started = p;
                            reader = new Thread(() => Read(started, buffers)) { IsBackground = true, Name = "PWC decoded frames", Priority = ThreadPriority.BelowNormal }; reader.Start();
                        }
                        if (frame.Stream != generation) { failed = true; break; }
                        if (last != 0 && frame.Sequence != last + 1 && !awaitKey) { awaitKey = true; Interlocked.Increment(ref resyncs); }
                        if (awaitKey && !frame.Keyframe) continue;
                        awaitKey = false; last = frame.Sequence;
                        if (frame.Keyframe && Volatile.Read(ref keyFedAt) == 0) Volatile.Write(ref keyFedAt, MediaClock.Now);
                        var input = p.Input;
                        input.Write(frame.Data, 0, frame.Data.Length); input.Write(Aud, 0, Aud.Length); input.Flush();
                    }
                }
            }
            catch { if (!stopped) failed = true; }
            finally
            {
                try { p?.SignalStop(); p?.Reap(); p?.Join(reader, 2000); p?.Dispose(); }
                catch (Exception ex) { CleanupErrors.Write(log, "decoder cleanup: " + ex.Message); }
            }
        }
        void Read(OwnedProcess p, TripleBuffer buffers)
        {
            try
            {
                p.TrackIo();
                int size = buffers.Width * buffers.Height * 4; var output = p.Output;
                while (!stopped)
                {
                    var target = buffers.Back; int pos = 0;
                    while (pos < size) { int n = output.Read(target, pos, size - pos); if (n == 0) return; pos += n; }
                    if (stopped) return;
                    buffers.Publish(generation, MediaClock.Now);
                    Volatile.Write(ref keyFedAt, 0);
                    Interlocked.Increment(ref total);
                }
            }
            catch { if (!stopped) failed = true; }
        }
        public void Dispose()
        {
            lock (gate) { if (stopped) return; stopped = true; queue.Clear(); child?.SignalStop(); wake.Set(); }
            // Joins happen off the Unity thread.
            ThreadPool.QueueUserWorkItem(_ =>
            {
                // The worker can be inside a pipe write to the killed child; if an inherited pipe end
                // keeps that write blocked, cancel it.
                if (!worker.Join(500)) { var p = child; p?.CancelPendingIo(worker); worker.Join(4500); }
                if (!worker.IsAlive) wake.Dispose();
            });
        }
    }
}
