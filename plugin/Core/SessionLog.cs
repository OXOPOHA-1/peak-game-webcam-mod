using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace PeakWebcam
{
    // BepInEx overwrites LogOutput.log on every launch, which erased the evidence a
    // stream session needed. These append-only files survive restarts and are the
    // authoritative record of what the transport and capture pipeline did.
    // Write() only enqueues (any thread, no IO); a background thread writes the file and the
    // BepInEx mirror every FlushInterval, and Close() drains everything.
    public static class SessionLog
    {
        struct Line { public DateTime At; public string Text; }
        const int KeepFiles = 40, MaxPending = 20000, FlushInterval = 250;
        static readonly object gate = new object();
        static readonly ConcurrentQueue<Line> pending = new ConcurrentQueue<Line>();
        static readonly AutoResetEvent wake = new AutoResetEvent(false);
        static StreamWriter writer;
        static volatile Action<string> mirror;
        static Thread thread;
        static volatile bool closing, active;
        static int queued;
        static long dropped, droppedTotal;
        static string file;
        public static string File => file;
        public static bool Active => active;
        public static long Dropped => Interlocked.Read(ref droppedTotal);

        public static void Init(string directory, Action<string> bepInEx)
        {
            Close();
            lock (gate)
            {
                mirror = bepInEx;
                try
                {
                    Directory.CreateDirectory(directory);
                    file = Path.Combine(directory, "session-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".log");
                    writer = new StreamWriter(new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false));
                    closing = false;
                    thread = new Thread(Run) { IsBackground = true, Name = "PWC session log", Priority = ThreadPriority.BelowNormal };
                    thread.Start();
                    active = true;
                }
                catch (Exception ex)
                {
                    try { writer?.Dispose(); } catch { }
                    writer = null;
                    bepInEx?.Invoke("session log unavailable: " + ex.Message);
                    return;
                }
            }
            Write("session start; plugin " + BuildInfo.Full + "; protocol " + WebcamProtocol.Version);
            Prune(directory);
        }

        // Thread-safe and non-blocking. Before Init or after Close the line only goes to the mirror.
        public static void Write(string message)
        {
            if (message == null) return;
            if (!active)
            {
                try { mirror?.Invoke(message); } catch { }
                return;
            }
            if (Interlocked.Increment(ref queued) > MaxPending) { Interlocked.Decrement(ref queued); Interlocked.Increment(ref dropped); Interlocked.Increment(ref droppedTotal); return; }
            pending.Enqueue(new Line { At = DateTime.Now, Text = message });
        }

        // Writes every queued line, flushes and closes the file. Blocks at most ~2 s (shutdown only).
        public static void Close()
        {
            Thread worker;
            lock (gate) { worker = thread; thread = null; closing = true; active = false; }
            if (worker != null) { wake.Set(); try { worker.Join(2000); } catch { } }
            lock (gate)
            {
                Drain();
                try { writer?.Flush(); writer?.Dispose(); } catch { }
                writer = null;
            }
        }

        static void Run()
        {
            while (!closing)
            {
                wake.WaitOne(FlushInterval);
                lock (gate) Drain();
            }
        }

        // Caller holds gate.
        static void Drain()
        {
            if (writer == null) return;
            Line line; bool any = false;
            while (pending.TryDequeue(out line))
            {
                Interlocked.Decrement(ref queued);
                any = true;
                try { mirror?.Invoke(line.Text); } catch { }
                try { writer.Write(line.At.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)); writer.Write(' '); writer.WriteLine(line.Text); }
                catch { }
            }
            long lost = Interlocked.Exchange(ref dropped, 0);
            if (lost > 0) { try { writer.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " session log dropped " + lost.ToString(CultureInfo.InvariantCulture) + " lines (queue full)"); } catch { } any = true; }
            if (any) { try { writer.Flush(); } catch { } }
        }

        static void Prune(string directory)
        {
            try
            {
                var files = new List<FileInfo>();
                foreach (var path in Directory.GetFiles(directory, "session-*.log")) files.Add(new FileInfo(path));
                if (files.Count <= KeepFiles) return;
                files.Sort(delegate (FileInfo a, FileInfo b) { return b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc); });
                for (int i = KeepFiles; i < files.Count; i++) { try { files[i].Delete(); } catch { } }
            }
            catch { }
        }
    }
}
