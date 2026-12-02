using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace PeakWebcam.Media
{
    // A single supervisor owns capture -> encode. No Start, Wait, Join or Sleep runs
    // in Unity Update/OnGUI; cancellation kills only the child's job immediately.
    //
    // Failure policy for one request (one stream id):
    // - a failed attempt is retried up to MaxAttempts; the state reads "retrying", never "error",
    //   and Publishing stays true so receivers hold the picture;
    // - every encoder of the request stamps from one SequenceCounter, so a retry continues the
    //   sequence of the same stream id after a one-number gap;
    // - a run that delivered frames for HealthyReset seconds refills the budget;
    // - after the final error the camera is retried quietly every BackgroundRetry seconds for
    //   BackgroundWindow seconds; the state stays "error" until frames arrive again;
    // - retries reopen only the device that last delivered frames;
    // - a soft switch (new Key from an Auto tier change, Apply or a preview toggle, same Device
    //   setting) reopens the device that last delivered frames straight from the cached list:
    //   no enumeration run and no AutoFallback. Fallback order is used only after a user start
    //   (camera on, RetryNow) or a Device change.
    public sealed class CaptureService : IDisposable
    {
        readonly object gate = new object();
        readonly AutoResetEvent changed = new AutoResetEvent(false), kick = new AutoResetEvent(false);
        readonly Thread supervisor;
        readonly Action<string> log;
        readonly CaptureTimings timings;
        readonly LatestFrame preview = new LatestFrame();
        readonly Queue<EncodedFrame> output = new Queue<EncodedFrame>();
        // Device id -> whether native mode (no -video_size/-framerate) delivered frames. Supervisor thread only.
        readonly Dictionary<string, bool> nativeMode = new Dictionary<string, bool>();
        CancellationTokenSource cancel = new CancellationTokenSource();
        MediaRequest desired;
        long revision, frames, units;
        int refreshing;
        volatile bool disposed, busy;
        volatile string state = "stopped", error = "", activeDevice = "", enumerationError = "";
        volatile CameraDevice[] devices = new CameraDevice[0];
        volatile int retryAttempt;
        double nextRetryAt, finalSince, enumeratedAt, enumerationTried;
        bool waitingKey = true;
        // The device that last delivered frames and the Device setting it was opened under; survives
        // across Serves so a soft switch reopens it. Cleared when the camera is turned off. Supervisor thread only.
        CameraDevice lastGood; string lastGoodSetting = "";
        public string State => state;
        public string Error => error;
        public string ActiveDevice => activeDevice;
        // An attempt (enumeration, open or a running camera) is in progress. False while waiting to retry.
        public bool Busy => busy;
        public CameraDevice[] Devices => devices;
        public bool Refreshing => refreshing != 0;
        public long Captured => Interlocked.Read(ref frames);
        public long Encoded => Interlocked.Read(ref units);
        public bool Stopped => state == "stopped" && !busy;
        // Transient states (starting, enumerating, opening, retrying) still publish: receivers hold
        // the last frame instead of tearing the remote down for a hiccup.
        public bool Publishing { get { var s = state; return s != "stopped" && s != "stopping" && s != "error"; } }
        // 1-based index of the current or next attempt in the budget; RetryMax after a final error.
        public int RetryAttempt => retryAttempt;
        public int RetryMax => timings.MaxAttempts;
        // MediaClock seconds of the next scheduled attempt (retry delay or background retry), 0 = none.
        // During a background attempt it holds that attempt's start time (<= now).
        public double NextRetryAt => Volatile.Read(ref nextRetryAt);
        // MediaClock seconds when the current final error began, 0 = not in final error.
        public double FinalErrorSince => Volatile.Read(ref finalSince);
        public string LastEnumerationError => enumerationError;
        // MediaClock seconds of the last successful enumeration, 0 = never.
        public double EnumeratedAt => Volatile.Read(ref enumeratedAt);

        public CaptureService(Action<string> log, CaptureTimings timings = null)
        {
            this.log = log; this.timings = timings ?? new CaptureTimings();
            supervisor = new Thread(Run) { IsBackground = true, Name = "PWC capture supervisor", Priority = ThreadPriority.BelowNormal }; supervisor.Start();
        }
        public void Request(MediaRequest request)
        {
            lock (gate)
            {
                if (disposed) return;
                if (request != null && desired != null && request.Key == desired.Key)
                {
                    if (request.Generation == desired.Generation) return;
                    // Same configuration under a new stream id while in final-error back-off (how the
                    // runtime retires an id it sent Stop for): adopt the id, keep the back-off schedule,
                    // so a re-request cannot turn the background retry into a restart storm.
                    if (finalSince > 0) { desired = request; return; }
                }
                cancel.Cancel(); desired = request; revision++; preview.Clear(); output.Clear(); waitingKey = true;
                finalSince = 0; nextRetryAt = 0;
                state = request == null ? "stopping" : "starting";
                changed.Set();
            }
        }
        // User "retry": the next attempt starts now with a full budget and AutoFallback, also after
        // the background window ran out. Has no effect while a camera is running.
        public void RetryNow()
        {
            lock (gate) { if (disposed || desired == null || state == "running") return; }
            try { kick.Set(); } catch (ObjectDisposedException) { }
        }
        public void Refresh(string executable)
        {
            if (disposed || Interlocked.Exchange(ref refreshing, 1) != 0) return;
            Volatile.Write(ref enumerationTried, MediaClock.Now);
            // Enumeration runs independently and never opens a device.
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { Enumerated(CameraCatalog.Enumerate(executable, CancellationToken.None)); }
                catch (Exception ex) { if (!disposed) { enumerationError = ex.Message; log?.Invoke("enumeration: " + ex.Message); } }
                finally { Interlocked.Exchange(ref refreshing, 0); }
            });
        }
        // Enumerates only when the last try is older than maxAge seconds (menu opens reuse the list).
        public void RefreshIfStale(string executable, double maxAge)
        {
            double tried = Volatile.Read(ref enumerationTried);
            if (tried <= 0 || MediaClock.Now - tried > maxAge) Refresh(executable);
        }
        // Latest captured picture, top-down RGBA. The caller owns the returned reference and MUST Release() it.
        public PooledFrame TakePreview() => preview.Take();
        public bool TryTake(out EncodedFrame frame)
        { lock (gate) { frame = output.Count == 0 ? null : output.Dequeue(); return frame != null; } }

        void Enumerated(CameraDevice[] found)
        {
            if (disposed) return;
            devices = found; enumerationError = ""; Volatile.Write(ref enumeratedAt, MediaClock.Now);
        }
        bool SetState(CancellationToken token, string value)
        { lock (gate) { if (token.IsCancellationRequested) return false; state = value; return true; } }
        static int Ms(double seconds) => (int)Math.Max(0, Math.Min(int.MaxValue, Math.Ceiling(seconds * 1000)));
        static bool Has(string text, string part) => text.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;

        void Run()
        {
            long handled = -1;
            while (!disposed)
            {
                changed.WaitOne(250); if (disposed) break;
                MediaRequest request; long rev; CancellationToken token;
                lock (gate)
                {
                    if (handled == revision) continue;
                    handled = rev = revision; request = desired;
                    cancel.Dispose(); cancel = new CancellationTokenSource(); token = cancel.Token;
                    error = ""; retryAttempt = request == null ? 0 : 1;
                    if (request == null) { state = "stopped"; activeDevice = ""; lastGood = null; continue; }
                }
                try { Serve(request, rev, token); }
                catch (Exception ex)
                {
                    lock (gate) { if (!token.IsCancellationRequested) { state = "error"; error = ex.Message; } }
                    log?.Invoke("capture supervisor: " + ex);
                }
                finally { busy = false; }
                lock (gate) { if (desired == null) { state = "stopped"; activeDevice = ""; preview.Clear(); output.Clear(); } }
            }
            lock (gate) state = "stopped";
            busy = false;
        }

        void Serve(MediaRequest first, long rev, CancellationToken token)
        {
            var pool = new FramePool(first.Size * first.Size * 4, 6);
            var waits = new WaitHandle[] { token.WaitHandle, kick };
            var r = first; var sequence = new SequenceCounter(); long sequenceStream = r.Generation;
            // Soft switch: same Device setting as the device that last delivered frames -> reopen it.
            bool soft = r.SyntheticInput == null && lastGood != null && CameraCatalog.SameId(lastGoodSetting, r.Device ?? "");
            CameraDevice pinned = soft ? lastGood : null; bool userOpen = !soft, quiet = false, cached = soft; int failures = 0;
            while (!token.IsCancellationRequested)
            {
                lock (gate) { if (desired != null) r = desired; }
                if (r.Generation != sequenceStream) { sequence = new SequenceCounter(); sequenceStream = r.Generation; }
                kick.Reset();
                busy = true;
                Outcome outcome;
                try { outcome = Attempt(r, rev, token, sequence, pool, ref pinned, userOpen, quiet, cached); }
                finally { busy = false; }
                // Only the first attempt of a soft switch skips enumeration; a failed open re-enumerates
                // (a replugged camera gets a new instance id).
                cached = false;
                if (token.IsCancellationRequested) return;
                if (outcome.Restamp) continue;
                if (outcome.Healthy >= timings.HealthyReset) failures = 0;
                failures++;
                bool final = failures >= timings.MaxAttempts || r.SyntheticInput != null;
                double now = MediaClock.Now, next;
                // The state changes before anything is logged: the log call can be slow, and the main
                // thread must never observe "error" for a failure that will be retried.
                lock (gate)
                {
                    if (token.IsCancellationRequested) return;
                    error = outcome.Failure;
                    if (!final) { state = "retrying"; nextRetryAt = now + timings.RetryDelay; retryAttempt = failures + 1; }
                    else
                    {
                        state = "error"; retryAttempt = timings.MaxAttempts;
                        if (finalSince <= 0) finalSince = now;
                        nextRetryAt = r.SyntheticInput != null || now - finalSince >= timings.BackgroundWindow ? 0 : now + timings.BackgroundRetry;
                    }
                    next = nextRetryAt;
                }
                if (!final) log?.Invoke("capture attempt " + failures + "/" + timings.MaxAttempts + " failed, retrying: " + outcome.Failure);
                else log?.Invoke("capture error: " + outcome.Failure + (next > 0 ? FormattableString.Invariant($"; background retry in {timings.BackgroundRetry:0.#} s") : ""));
                int signalled = WaitHandle.WaitAny(waits, next > 0 ? Ms(next - MediaClock.Now) : Timeout.Infinite);
                if (token.IsCancellationRequested) return;
                if (signalled == 1)
                {
                    failures = 0; userOpen = true; quiet = false;
                    lock (gate) { if (token.IsCancellationRequested) return; finalSince = 0; nextRetryAt = 0; retryAttempt = 1; state = "starting"; }
                    log?.Invoke("capture retry requested");
                    continue;
                }
                userOpen = false; quiet = final;
            }
        }

        struct Outcome { public string Failure; public double Healthy; public bool Restamp; }
        sealed class FrameCounters { public long Count; public double First, Last; public volatile string ReadError = ""; }
        struct CameraRun { public long Frames; public double Healthy; public string Failure; public bool Restamp; }

        Outcome Attempt(MediaRequest r, long rev, CancellationToken token, SequenceCounter sequence, FramePool pool, ref CameraDevice pinned, bool userOpen, bool quiet, bool cached)
        {
            var result = new Outcome { Failure = "" };
            if (!quiet) lock (gate) { if (!token.IsCancellationRequested) nextRetryAt = 0; }
            List<CameraDevice> choices; bool reopen = false;
            if (r.SyntheticInput != null) choices = new List<CameraDevice> { new CameraDevice { Name = r.SyntheticInput.StartsWith(MediaRequest.ImagePrefix, StringComparison.Ordinal) ? System.IO.Path.GetFileName(r.SyntheticInput.Substring(MediaRequest.ImagePrefix.Length)) : "Synthetic diagnostic", Id = "synthetic" } };
            else if (cached && pinned != null)
            {
                // Soft switch: the device is known; a separate ffmpeg -list_devices run would only
                // lengthen the freeze receivers see.
                choices = CameraCatalog.Reopen(devices, pinned); reopen = true;
            }
            else
            {
                if (!quiet && !SetState(token, "enumerating")) return result;
                CameraDevice[] found;
                try { found = CameraCatalog.Enumerate(r.Executable, token); Enumerated(found); }
                catch (OperationCanceledException) { return result; }
                catch (Exception ex)
                {
                    enumerationError = ex.Message; found = devices;
                    if (found.Length == 0 && pinned == null) { result.Failure = ex.Message; return result; }
                    log?.Invoke("enumeration failed, using the cached device list: " + ex.Message);
                }
                // Falling back to another camera (often a black OBS Virtual Camera) is reserved for the
                // first open after a user action; retries reopen the device that last delivered frames.
                reopen = pinned != null && !userOpen;
                if (reopen) choices = CameraCatalog.Reopen(found, pinned);
                else
                {
                    choices = CameraCatalog.Order(found, r.Device, r.AutoFallback, r.DeviceLabel);
                    // A user retry under the same Device setting tries the camera that worked last first.
                    var good = lastGood;
                    if (good != null && CameraCatalog.SameId(lastGoodSetting, r.Device ?? ""))
                    {
                        int k = choices.FindIndex(d => d.Id == good.Id);
                        if (k > 0) { var d = choices[k]; choices.RemoveAt(k); choices.Insert(0, d); }
                    }
                }
            }
            if (choices.Count == 0) { result.Failure = "No matching video devices. Refresh the device list."; return result; }
            var failures = new List<string>(); bool settled = false;
            foreach (var device in choices)
            {
                bool nativeFirst = NativeFirst(r, device);
                for (int mode = 0; mode < 2; mode++)
                {
                    if (token.IsCancellationRequested) return result;
                    bool native = r.SyntheticInput == null && (mode == 0) == nativeFirst;
                    if (!quiet) lock (gate) { if (token.IsCancellationRequested) return result; state = "opening: " + device.Name; activeDevice = device.Name; }
                    var run = RunCamera(r, rev, device, native, token, sequence, pool, quiet);
                    if (token.IsCancellationRequested) return result;
                    if (run.Restamp) { result.Restamp = true; return result; }
                    if (run.Frames > 0)
                    {
                        pinned = device;
                        result.Failure = "Camera stream stopped: " + run.Failure; result.Healthy = run.Healthy;
                        return result;
                    }
                    string modeName = r.SyntheticInput != null ? "synthetic" : native ? "native mode" : "requested mode";
                    failures.Add(device.Name + " (" + modeName + "): " + run.Failure);
                    log?.Invoke("camera attempt ended: " + device.Name + " (" + modeName + "); " + run.Failure);
                    bool inUse = Has(run.Failure, "Could not run graph") || Has(run.Failure, "Device or resource busy");
                    // Reopening the device that just ran: its driver (or the Camera Frame Server) can
                    // release it a moment after the old ffmpeg was killed. Give the same device one
                    // more try after a pause instead of spending an attempt (never another device).
                    if (reopen && inUse && !settled && r.SyntheticInput == null)
                    {
                        settled = true;
                        if (token.WaitHandle.WaitOne(Ms(timings.ReopenSettle))) return result;
                        mode--; continue;
                    }
                    if (r.SyntheticInput != null || mode == 1 || inUse) break;
                    // The camera only offers its own mode: information, not a failure; no probe pause.
                    if (!native && Has(run.Failure, "Could not set video options")) { nativeMode[device.Id] = true; continue; }
                    if (token.WaitHandle.WaitOne(Ms(timings.ModeProbeDelay))) return result;
                }
            }
            result.Failure = "No camera supplied a frame. " + string.Join(" | ", failures);
            return result;
        }

        // Auto mode: the mode that last worked for this device, else native first for virtual cameras,
        // which reject requested modes ("Could not set video options") on every start.
        bool NativeFirst(MediaRequest r, CameraDevice device)
        {
            if (!r.CaptureModeAuto || r.SyntheticInput != null) return false;
            bool native;
            return nativeMode.TryGetValue(device.Id, out native) ? native : device.Virtual;
        }

        // Drop-only decimation to the send rate ahead of crop/scale. Unlike fps=, select never
        // synthesizes frames, so CaptureRate keeps counting delivered pictures. The lt() term re-arms the
        // selector if the device clock jumps backwards. A ru-RU "0,0633" would break the graph, hence invariant.
        public static string CaptureFilter(MediaRequest r)
        {
            string step = (0.95 / Math.Max(1, r.Fps)).ToString("0.####", CultureInfo.InvariantCulture);
            return "select='isnan(prev_selected_t)+gte(t-prev_selected_t\\," + step + ")+lt(t\\,prev_selected_t)'," +
                FormattableString.Invariant($"crop=min(iw\\,ih):min(iw\\,ih),scale={r.Size}:{r.Size}:flags=bilinear") + (r.Mirror ? ",hflip" : "") + (r.Flip ? ",vflip" : "");
        }
        public static string CaptureArguments(MediaRequest r, CameraDevice device, bool native)
        {
            // SyntheticInput is a lavfi graph or "image:<path>" (a still picture looped at the send
            // rate). Both come only from the in-game audit; players always send a real camera.
            string input = r.SyntheticInput != null ? (r.SyntheticInput.StartsWith(MediaRequest.ImagePrefix, StringComparison.Ordinal)
                    ? FormattableString.Invariant($"-re -loop 1 -framerate {r.Fps} -i ") + OwnedProcess.Quote(r.SyntheticInput.Substring(MediaRequest.ImagePrefix.Length))
                    : "-re -f lavfi -i " + OwnedProcess.Quote(r.SyntheticInput)) :
                "-f dshow " + (native ? "" : FormattableString.Invariant($"-video_size {r.CaptureWidth}x{r.CaptureHeight} -framerate {r.CaptureFps} ")) + "-rtbufsize 8M -i " + OwnedProcess.Quote("video=" + device.Id);
            return "-hide_banner -loglevel error -nostdin -filter_threads 1 " + input + " -an -vf " + OwnedProcess.Quote(CaptureFilter(r)) + " -threads 1 -fps_mode passthrough -pix_fmt rgba -flush_packets 1 -f rawvideo pipe:1";
        }

        CameraRun RunCamera(MediaRequest r, long rev, CameraDevice device, bool native, CancellationToken token, SequenceCounter sequence, FramePool pool, bool quiet)
        {
            var run = new CameraRun { Failure = "" };
            OwnedProcess child;
            try { child = new OwnedProcess(r.Executable, CaptureArguments(r, device, native)); }
            catch (Exception ex) { run.Failure = ex.Message; return run; }
            var counters = new FrameCounters();
            EncoderPipe encoder = null; string watchdog = "";
            try
            {
                using (token.Register(child.SignalStop))
                {
                    if (r.Broadcast) encoder = new EncoderPipe(r, token, sequence);
                    var enc = encoder;
                    var reader = new Thread(() => ReadFrames(child, r, rev, token, enc, pool, counters)) { IsBackground = true, Name = "PWC camera frames", Priority = ThreadPriority.BelowNormal };
                    reader.Start();
                    var waits = encoder != null ? new WaitHandle[] { token.WaitHandle, encoder.OutputReady } : new WaitHandle[] { token.WaitHandle };
                    double start = MediaClock.Now, firstFrame = device.Virtual ? timings.VirtualFirstFrame : timings.FirstFrame;
                    int poll = Math.Max(1, Ms(timings.SupervisorPoll)); bool announced = false;
                    while (child.Alive && !token.IsCancellationRequested)
                    {
                        bool ready = Interlocked.Read(ref counters.Count) > 0;
                        if (ready && !announced)
                        {
                            announced = true;
                            lock (gate)
                            {
                                if (token.IsCancellationRequested) break;
                                // A stream id was adopted while this background attempt was opening:
                                // restart under the new id before anything of the old one is published.
                                if (quiet && desired != r) run.Restamp = true;
                                else { state = "running"; activeDevice = device.Name; error = ""; finalSince = 0; nextRetryAt = 0; }
                            }
                            if (run.Restamp) break;
                            quiet = false;
                            if (r.SyntheticInput == null)
                            {
                                nativeMode[device.Id] = native; lastGood = device; lastGoodSetting = r.Device ?? "";
                                if (!string.IsNullOrEmpty(r.Device) && !CameraCatalog.Matches(device, r.Device) && device.Name != r.DeviceLabel)
                                    log?.Invoke("camera fallback: the selected camera did not open, broadcasting " + device.Name + " instead");
                            }
                            log?.Invoke("camera running: " + device.Name + (r.SyntheticInput != null ? "" : native ? " (native mode)" : " (requested mode)"));
                        }
                        if (encoder != null && !quiet) Drain(encoder, rev, token);
                        if (encoder != null && !encoder.Healthy) { watchdog = "Encoder failed: " + encoder.Error.Trim(); break; }
                        double now = MediaClock.Now;
                        if (!ready && now - start > firstFrame) { watchdog = "No first frame within timeout"; break; }
                        if (ready && now - Volatile.Read(ref counters.Last) > timings.Stall) { watchdog = FormattableString.Invariant($"No new frames for {timings.Stall:0.###} seconds"); break; }
                        WaitHandle.WaitAny(waits, poll);
                    }
                    child.SignalStop(); child.Reap(); child.Join(reader, 2000);
                }
            }
            catch (Exception ex) { if (watchdog.Length == 0) watchdog = ex.Message; }
            finally
            {
                encoder?.Dispose();
                try { child.Dispose(); } catch (Exception ex) { log?.Invoke("camera release: " + ex.Message); }
            }
            run.Frames = Interlocked.Read(ref counters.Count);
            run.Healthy = run.Frames > 0 ? Volatile.Read(ref counters.Last) - Volatile.Read(ref counters.First) : 0;
            string stderr = child.Error.Trim();
            run.Failure = watchdog.Length > 0 ? watchdog : stderr.Length > 0 ? stderr : counters.ReadError.Length > 0 ? counters.ReadError : "Device closed the stream";
            if (run.Failure.Length > 600) run.Failure = run.Failure.Substring(0, 600);
            return run;
        }

        void ReadFrames(OwnedProcess child, MediaRequest r, long rev, CancellationToken token, EncoderPipe encoder, FramePool pool, FrameCounters counters)
        {
            try
            {
                child.TrackIo();
                int size = r.Size * r.Size * 4; var source = child.Output; var cadence = new Cadence();
                while (!token.IsCancellationRequested)
                {
                    byte[] buffer = pool.Rent(); int pos = 0;
                    while (pos < size) { int n = source.Read(buffer, pos, size - pos); if (n == 0) { pool.Return(buffer); return; } pos += n; }
                    double now = MediaClock.Now;
                    var frame = new PooledFrame(pool, buffer, r.Size, r.Size, r.Generation, now);
                    Interlocked.Increment(ref frames);
                    if (Interlocked.Increment(ref counters.Count) == 1) Volatile.Write(ref counters.First, now);
                    Volatile.Write(ref counters.Last, now);
                    if (encoder != null && cadence.Due(now, r.Fps)) encoder.Offer(frame);
                    // The preview slot takes over the reader's reference.
                    lock (gate) { if (revision != rev || token.IsCancellationRequested) { frame.Release(); return; } preview.Put(frame); }
                }
            }
            catch (Exception ex) { counters.ReadError = ex.Message; }
        }

        void Drain(EncoderPipe encoder, long rev, CancellationToken token)
        {
            EncodedFrame frame;
            while (encoder.TryTake(out frame)) lock (gate)
            {
                if (revision != rev || token.IsCancellationRequested) return;
                if (output.Count >= 8) { output.Clear(); waitingKey = true; }
                if (waitingKey && !frame.Keyframe) continue;
                waitingKey = false; output.Enqueue(frame); Interlocked.Increment(ref units);
            }
        }

        public void Dispose()
        {
            lock (gate) { if (disposed) return; disposed = true; cancel.Cancel(); changed.Set(); }
            preview.Clear(); lock (gate) output.Clear();
            // Cancellation already killed the children; the join runs off the caller's (Unity) thread.
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (!supervisor.Join(6000)) { log?.Invoke("Capture supervisor still stopping"); return; }
                cancel.Dispose(); changed.Dispose(); kick.Dispose();
            });
        }
    }
}
