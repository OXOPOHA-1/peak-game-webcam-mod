using System;

namespace PeakWebcam.Media
{
    // Rate-limited diagnostics for worker-thread cleanup that must never throw:
    // at most one line per interval, with a count of what was suppressed in between.
    public sealed class LogLimiter
    {
        readonly double interval;
        readonly object gate = new object();
        double next;
        int suppressed;
        public LogLimiter(double seconds) { interval = seconds; }
        public void Write(Action<string> log, string message)
        {
            if (log == null) return;
            int skipped;
            lock (gate)
            {
                double now = MediaClock.Now;
                if (now < next) { suppressed++; return; }
                next = now + interval; skipped = suppressed; suppressed = 0;
            }
            try { log(skipped > 0 ? message + " (+" + skipped + " similar suppressed)" : message); } catch { }
        }
    }
}
