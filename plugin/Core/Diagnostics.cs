using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Photon.Pun;
using UnityEngine;
using UnityEngine.Scripting;

namespace PeakWebcam
{
    // Max/total of one plugin stage (Tick, LateTick, Receive) over a report window. Pure.
    public sealed class StageTimer
    {
        static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;
        public readonly string Name;
        public int Calls { get; private set; }
        public double TotalMs { get; private set; }
        public double MaxMs { get; private set; }
        internal double FrameMs;          // cost inside the current frame, folded into the mod cost by Diagnostics.Frame
        public StageTimer(string name) { Name = name; }
        public static long Start() => Stopwatch.GetTimestamp();
        public void Stop(long started) => Add((Stopwatch.GetTimestamp() - started) * TicksToMs);
        public void Add(double ms)
        {
            if (!(ms >= 0)) return;
            Calls++; TotalMs += ms; FrameMs += ms;
            if (ms > MaxMs) MaxMs = ms;
        }
        internal void ResetWindow() { Calls = 0; TotalMs = 0; MaxMs = 0; }
    }

    // One report window of main-thread frames. Every frame lands in exactly one window, so the
    // worst frame and the hitch counts cover the whole interval, not a sample of it. Pure.
    public struct FrameWindow
    {
        public double Seconds;            // wall time covered by the window
        public int Frames;
        public double WorstMs;
        public int Over50, Over100;
        public int GcCollections;
        public long HeapMb;
        public double TickMaxMs, LateTickMaxMs, ReceiveMaxMs;
        public double ModAverageMs, ModPeakMs;   // plugin main-thread cost per frame
        public double AverageFrameMs => Frames > 0 ? Seconds * 1000 / Frames : 0;
        public double PerMinute(int count) => Seconds > 0 ? count * 60 / Seconds : 0;
        public int HitchesPerMinute => (int)Math.Round(PerMinute(Over50));
        public int GcPerMinute => (int)Math.Round(PerMinute(GcCollections));
        public string Format()
        {
            var c = CultureInfo.InvariantCulture;
            return string.Format(c, "frames={0} window={1:F1}s avgFrameMs={2:F1} worstFrameMs={3:F1} over50={4} over100={5} gc=+{6} heapMB={7} tickMaxMs={8:F2} lateMaxMs={9:F2} recvMaxMs={10:F2} modAvgMs={11:F3} modPeakMs={12:F2}",
                Frames, Seconds, AverageFrameMs, WorstMs, Over50, Over100, GcCollections, HeapMb, TickMaxMs, LateTickMaxMs, ReceiveMaxMs, ModAverageMs, ModPeakMs);
        }
    }

    // Frame-time instrumentation. Main thread only; all inputs are passed in so the math is testable
    // without Unity. Frame() once per Update; CloseWindow() from the periodic report.
    public sealed class Diagnostics
    {
        public const double SlowFrameMs = 50, HitchMs = 100, HitchLogInterval = 1;
        public readonly StageTimer Tick = new StageTimer("tick"), LateTick = new StageTimer("late"), Receive = new StageTimer("receive");
        readonly Action<string> log;
        double windowStart = double.NaN, frameSeconds, worst, modTotal, modPeak, nextHitchLog;
        int frames, over50, over100, gcAtWindow = -1, gcAtFrame = -1, suppressedHitches;
        public FrameWindow Last { get; private set; }   // the last closed window (UI reads this)
        public long Hitches { get; private set; }       // frames over HitchMs since start
        public Diagnostics(Action<string> log) { this.log = log; }

        // deltaSeconds = Time.unscaledDeltaTime of this frame; gcCount = GC.CollectionCount(0).
        // The plugin's stage costs recorded since the previous call are attributed to the previous frame.
        public void Frame(double deltaSeconds, int gcCount, double now)
        {
            if (double.IsNaN(windowStart)) { windowStart = now; gcAtWindow = gcCount; }
            int gcDelta = gcAtFrame < 0 ? 0 : Math.Max(0, gcCount - gcAtFrame);
            gcAtFrame = gcCount;
            double modMs = Tick.FrameMs + LateTick.FrameMs + Receive.FrameMs;
            Tick.FrameMs = LateTick.FrameMs = Receive.FrameMs = 0;
            modTotal += modMs; if (modMs > modPeak) modPeak = modMs;
            if (!(deltaSeconds >= 0)) return;
            double ms = deltaSeconds * 1000;
            frames++; frameSeconds += deltaSeconds;
            if (ms > worst) worst = ms;
            if (ms > SlowFrameMs) over50++;
            if (ms <= HitchMs) return;
            over100++; Hitches++;
            if (now < nextHitchLog) { suppressedHitches++; return; }
            nextHitchLog = now + HitchLogInterval;
            var c = CultureInfo.InvariantCulture;
            log?.Invoke(string.Format(c, "hitch frameMs={0:F0} gc+{1} modMs={2:F2}{3}", ms, gcDelta, modMs, suppressedHitches > 0 ? " (+" + suppressedHitches.ToString(c) + " more since last line)" : ""));
            suppressedHitches = 0;
        }

        // Ends the current window and starts the next. heapBytes = GC.GetTotalMemory(false).
        public FrameWindow CloseWindow(double now, int gcCount, long heapBytes)
        {
            var w = new FrameWindow
            {
                Seconds = double.IsNaN(windowStart) ? 0 : Math.Max(frameSeconds, now - windowStart),
                Frames = frames,
                WorstMs = worst,
                Over50 = over50,
                Over100 = over100,
                GcCollections = gcAtWindow < 0 ? 0 : Math.Max(0, gcCount - gcAtWindow),
                HeapMb = heapBytes >> 20,
                TickMaxMs = Tick.MaxMs,
                LateTickMaxMs = LateTick.MaxMs,
                ReceiveMaxMs = Receive.MaxMs,
                ModAverageMs = frames > 0 ? modTotal / frames : 0,
                ModPeakMs = modPeak
            };
            windowStart = now; gcAtWindow = gcCount; frameSeconds = 0; worst = 0; modTotal = 0; modPeak = 0; frames = 0; over50 = 0; over100 = 0;
            Tick.ResetWindow(); LateTick.ResetWindow(); Receive.ResetWindow();
            Last = w;
            return w;
        }

        // Live probe for the periodic report line: closes the window and formats it.
        public string Report(double now) => CloseWindow(now, GC.CollectionCount(0), GC.GetTotalMemory(false)).Format();
    }

    // Unity/Photon probes for the log; kept apart so the pure classes above load without Unity.
    public static class DiagnosticsProbe
    {
        // One-time boot line: GC mode settles whether hitches can be incremental-GC slices.
        // Unity calls; main thread.
        public static string BootLine(string extra)
        {
            var c = CultureInfo.InvariantCulture;
            var text = new StringBuilder("boot plugin=").Append(BuildInfo.Full);
            try
            {
                text.Append(" unity=").Append(Application.unityVersion)
                    .Append(" gcIncremental=").Append(GarbageCollector.isIncremental ? "true" : "false")
                    .Append(" gcSliceNs=").Append(GarbageCollector.incrementalTimeSliceNanoseconds.ToString(c))
                    .Append(" gcMode=").Append(GarbageCollector.GCMode.ToString())
                    .Append(" heapMB=").Append((GC.GetTotalMemory(false) >> 20).ToString(c))
                    .Append(" cpus=").Append(SystemInfo.processorCount.ToString(c))
                    .Append(" os=\"").Append(SystemInfo.operatingSystem).Append('"');
            }
            catch (Exception ex) { text.Append(" probeError=").Append(ex.GetType().Name); }
            if (!string.IsNullOrEmpty(extra)) text.Append(' ').Append(extra);
            return text.ToString();
        }

        // Photon peer health for the periodic report. channels = configured ChannelCount.
        public static string PhotonLine()
        {
            try
            {
                var client = PhotonNetwork.NetworkingClient;
                var peer = client?.LoadBalancingPeer;
                if (peer == null) return "photon=none";
                var c = CultureInfo.InvariantCulture;
                return string.Format(c, "photon state={0} rtt={1} rttVar={2} resent={3} discarded={4} queuedIn={5} queuedOut={6} channelCount={7} mq={8} cause={9}",
                    peer.PeerState, peer.RoundTripTime, peer.RoundTripTimeVariance, peer.ResentReliableCommands, peer.CountDiscarded,
                    peer.QueuedIncomingCommands, peer.QueuedOutgoingCommands, peer.ChannelCount, PhotonNetwork.IsMessageQueueRunning ? "run" : "paused", client.DisconnectedCause);
            }
            catch (Exception ex) { return "photon=error:" + ex.GetType().Name; }
        }
    }
}
