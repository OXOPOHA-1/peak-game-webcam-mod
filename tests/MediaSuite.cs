using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PeakWebcam;
using PeakWebcam.Media;
using static TestKit;

// Media: capture, encoder, decoder, owned processes, camera catalog.
// The fake camera lives in Program.FakeCamera (MediaTests.exe acts as ffmpeg); FakeScope selects
// its devices and records every launch.
static class MediaSuite
{
    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("RGBA order and top-down to Unity conversion", Colors);
        yield return new TestCase("single cadence: 30 input frames produce 15 fps", Timing);
        yield return new TestCase("camera inventory and deterministic physical/virtual order", Catalog);
        yield return new TestCase("owned ffmpeg runs below normal priority; Alive is cached and exact", Ownership);
        yield return new TestCase("owned ffmpeg closes its pipes; teardown joins cancel blocked pipe I/O", PipeTeardown);
        yield return new TestCase("access unit parser is byte-identical to the 0.4.x parser", ParserEquivalence);
        yield return new TestCase("real decoder recovery after dropped access units", Recovery);
        yield return new TestCase("decoder survives a mid-GOP gap without restarting ffmpeg", Resync);
        yield return new TestCase("camera busy fallback, switch, cancel, no restart storm", Lifecycle);
        yield return new TestCase("capture retry keeps stream id and continues sequence", RetryContinuity);
        yield return new TestCase("capture never exposes error for a retryable failure", NoTransientError);
        yield return new TestCase("retry budget resets after a healthy run", BudgetReset);
        yield return new TestCase("retries reopen the same device", RetryPinning);
        yield return new TestCase("soft switch reopens the last camera without enumeration or fallback", SoftSwitch);
        yield return new TestCase("virtual devices open native first; mode remembered per device", NativeFirst);
        yield return new TestCase("final error retries in the background and adopts a new stream id", BackgroundRetry);
        yield return new TestCase("background retries stop after the window; RetryNow restarts", BackgroundWindow);
        yield return new TestCase("capture decimation under ru-RU culture", Decimation);
        yield return new TestCase("capture frames are pooled between reader, preview and encoder", CapturePool);
        yield return new TestCase("encoder cadence fill keeps 1 s GOP at low camera fps", CadenceFill);
        yield return new TestCase("triple buffer and frame pool hand-off", Handoff);
        yield return new TestCase("decoder path is allocation-free", DecoderAllocations);
        yield return new TestCase("decoder output arrives bottom-up", BottomUp);
        yield return new TestCase("decoder AUD cuts latency", AudLatency);
        yield return new TestCase("decoder health tracks process liveness; keyframe watchdog", DecoderHealth);
        yield return new TestCase("owned ffmpeg exits when its parent dies", Orphan);
        yield return new TestCase("16 concurrent real ffmpeg decoders", Load, "--load");
        yield return new TestCase("real camera enumerate/start/stop/reopen", Physical, "--camera");
        yield return new TestCase("real occupied USB camera -> active virtual -> USB switch", BusyPhysical, "--busy");
        yield return new TestCase("three-minute live codec and repeated stop/restart soak", Soak, "--soak");
    }

    static string FakeExe => Path.Combine(AppContext.BaseDirectory, "MediaTests.exe");
    static PooledFrame Frame(byte[] rgba, int size, long generation) => new PooledFrame(null, rgba, size, size, generation, MediaClock.Now);
    static byte[] Solid(int size, byte r, byte g, byte b) { var bytes = new byte[size * size * 4]; for (int i = 0; i < bytes.Length; i += 4) { bytes[i] = r; bytes[i + 1] = g; bytes[i + 2] = b; bytes[i + 3] = 255; } return bytes; }
    static bool TakeDecoded(DecoderPipe d, out byte[] rgba) => d.TryTake(out rgba, out _, out _, out _, out _);

    // Selects fake devices through environment variables inherited by the fake camera processes.
    sealed class FakeScope : IDisposable
    {
        public readonly string Dir, LogPath;
        readonly Dictionary<string, string> saved = new();
        public readonly List<string> Logs = new();
        public FakeScope(string devices, params (string key, string value)[] extra)
        {
            Dir = Path.Combine(Path.GetTempPath(), "pwc-fake-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(Dir); LogPath = Path.Combine(Dir, "launches.log");
            Set("PWC_FAKE_DEVICES", devices); Set("PWC_FAKE_LOG", LogPath); Set("PWC_FAKE_STATE", Dir);
            foreach (var (key, value) in extra) Set(key, value);
        }
        void Set(string key, string value) { if (!saved.ContainsKey(key)) saved[key] = Environment.GetEnvironmentVariable(key); Environment.SetEnvironmentVariable(key, value); }
        public void Log(string line) { lock (Logs) Logs.Add(line); }
        // Camera launches in order: (utc ticks, argument text).
        public List<(long at, string args)> Launches()
        {
            if (!File.Exists(LogPath)) return new();
            string text; using (var s = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) using (var r = new StreamReader(s)) text = r.ReadToEnd();
            return text.Split('\n').Select(l => l.Trim()).Where(l => l.Contains("video=")).Select(l => { int sp = l.IndexOf(' '); return (long.Parse(l.Substring(0, sp)), l.Substring(sp + 1)); }).ToList();
        }
        public void Dispose() { foreach (var pair in saved) Environment.SetEnvironmentVariable(pair.Key, pair.Value); try { Directory.Delete(Dir, true); } catch { } }
    }

    static void Colors()
    {
        byte[] top = { 255, 0, 0, 255, 0, 0, 255, 255, 0, 255, 0, 255, 255, 255, 0, 255 }; var bottom = new byte[16]; Pixels.ToUnity(top, bottom, 2, 2);
        Check(bottom.SequenceEqual(new byte[] { 0, 255, 0, 255, 255, 255, 0, 255, 255, 0, 0, 255, 0, 0, 255, 255 }), "RGBA and vertical mapping");
        var twice = new byte[16]; Pixels.ToUnity(bottom, twice, 2, 2); Check(twice.SequenceEqual(top), "flip involution");
    }
    static void Timing() { var c = new Cadence(); int count = 0; for (int i = 0; i < 3000; i++) if (c.Due(i / 30.0, 15)) count++; Check(count == 1500, "no half-fps double throttle: " + count); }
    static void Catalog()
    {
        var list = CameraCatalog.Parse("[dshow] \"USB\" (video)\n[dshow] Alternative name \"@usb\"\n[dshow] \"OBS Virtual Camera\" (video)\n[dshow] Alternative name \"@virtual\"\n[dshow] \"Mic\" (audio)\n[dshow] Alternative name \"@audio\"");
        Check(list.Length == 2 && list[0].Id == "@usb" && list[1].Id == "@virtual", "names and exact IDs");
        Check(CameraCatalog.Order(list, "", true)[0].Name == "USB", "physical first"); Check(CameraCatalog.Order(list, "@virtual", true)[0].Virtual, "explicit device first");
        Check(CameraCatalog.Order(list, "missing", false).Count == 0, "no silent device switch when disabled");
        Check(OwnedProcess.Quote("a\"b\\") == "\"a\\\"b\\\\\"", "Windows argument quoting");
        var byId = CameraCatalog.Reopen(list, new CameraDevice { Name = "renamed", Id = "@usb" }); Check(byId.Count == 1 && byId[0].Id == "@usb", "retry reopens the pinned id");
        var byName = CameraCatalog.Reopen(list, new CameraDevice { Name = "USB", Id = "@usb-old-port" }); Check(byName.Count == 1 && byName[0].Id == "@usb", "a replugged camera is found by name");
        var gone = CameraCatalog.Reopen(list, new CameraDevice { Name = "Gone", Id = "@gone" }); Check(gone.Count == 1 && gone[0].Id == "@gone", "a missing pinned camera is never replaced by another device");
        Check(CameraCatalog.Parse(null).Length == 0, "null enumeration text");
        // Tolerant matching of saved ids (BepInEx unescapes strings on load).
        string pnp = "@device_pnp_\\\\?\\usb#vid_1#{65e8773d}\\tuner";
        var usb = new CameraDevice { Name = "Cam", Id = pnp };
        Check(CameraCatalog.ConfigRoundTrip(pnp) == "@device_pnp_\\?\\usb#vid_1#{65e8773d}\tuner", "round trip mirrors BepInEx Unescape");
        Check(CameraCatalog.Matches(usb, CameraCatalog.ConfigRoundTrip(pnp)), "an id mangled by the config round trip still matches");
        Check(CameraCatalog.Matches(usb, "@DEVICE_PNP_\\?\\USB#VID_1#{65E8773D}\\TUNER"), "collapsed backslashes and case are ignored");
        Check(!CameraCatalog.Matches(usb, "@device_pnp_\\?\\usb#vid_2#{65e8773d}\\tuner"), "another camera's id never matches");
        var replugged = CameraCatalog.Order(list, "@usb-old-port", false, "USB"); Check(replugged.Count == 1 && replugged[0].Id == "@usb", "a replugged camera is found by its saved label");
        Check(CameraCatalog.Order(list, "@usb-old-port", false, "Gone").Count == 0, "an unknown label does not select anything");
    }
    static void Ownership()
    {
        using (var p = new OwnedProcess(Ffmpeg, "-hide_banner -loglevel error -re -f lavfi -i color=black:s=16x16:r=5 -f null -"))
        {
            using (var proc = Process.GetProcessById(p.Id)) Equal(ProcessPriorityClass.BelowNormal, proc.PriorityClass, "job pins ffmpeg to BELOW_NORMAL");
            Check(p.Alive, "alive after start");
            long before = GC.GetAllocatedBytesForCurrentThread(); int alive = 0;
            for (int i = 0; i < 20000; i++) if (p.Alive) alive++;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Check(alive == 20000 && bytes < 1024, "Alive polls without allocating: " + bytes + " B");
            using (var proc = Process.GetProcessById(p.Id)) proc.Kill();
            Until(() => !p.Alive, 2, "Alive tracks an external exit");
            Check(p.ExitCode != int.MinValue, "exit code after exit");
        }
        using (var quiet = new OwnedProcess(Ffmpeg, "-hide_banner -loglevel quiet -f lavfi -i color=black:s=16x16:r=5 -t 0.2 -f null -", captureErrors: false))
        {
            Check(quiet.Wait(5000), "quiet child finished"); Check(quiet.Error.Length == 0, "no stderr collected without redirect");
        }
        Throws<FileNotFoundException>(() => new OwnedProcess(Path.Combine(AppContext.BaseDirectory, "missing-ffmpeg.exe"), ""), "missing ffmpeg is reported");
    }

    // The 0.4.x List<byte> parser, kept verbatim as the reference for the byte-identical check.
    sealed class ReferenceParser
    {
        readonly List<byte> buffer = new();
        public void Push(byte[] bytes, int count, Action<byte[]> emit)
        {
            if (buffer.Count + count > AccessUnitParser.Limit * 2) throw new InvalidOperationException("H264 access unit exceeds bound");
            for (int i = 0; i < count; i++) buffer.Add(bytes[i]);
            int first = -1;
            for (int i = 0; i + 3 < buffer.Count; i++)
            {
                if (buffer[i] != 0 || buffer[i + 1] != 0) continue;
                int n = buffer[i + 2] == 1 ? i + 3 : i + 4 < buffer.Count && buffer[i + 2] == 0 && buffer[i + 3] == 1 ? i + 4 : -1;
                if (n < 0 || (buffer[n] & 31) != 9) continue;
                if (first < 0) { first = i; i = n; continue; }
                var au = buffer.GetRange(0, i).ToArray();
                buffer.RemoveRange(0, i); emit(au); i = -1; first = -1;
            }
            if (buffer.Count > AccessUnitParser.Limit) throw new InvalidOperationException("H264 frame too large");
        }
        public void Complete(Action<byte[]> emit) { if (buffer.Count > 0) { emit(buffer.ToArray()); buffer.Clear(); } }
    }
    static byte[] EncodeClip(int size, int fps, int frames, string source = null)
    {
        string file = Path.Combine(Path.GetTempPath(), "pwc-clip-" + Guid.NewGuid().ToString("N") + ".h264");
        try
        {
            string input = source ?? $"testsrc2=size={size}x{size}:rate={fps}";
            var p = Process.Start(new ProcessStartInfo(Ffmpeg, $"-hide_banner -loglevel error -nostdin -y -f lavfi -i {input} -frames:v {frames} -an -c:v libx264 -preset veryfast -tune zerolatency -threads 1 -profile:v baseline -pix_fmt yuv420p -b:v 300k -maxrate 300k -bufsize 300k -g {fps} -keyint_min {fps} -sc_threshold 0 -bf 0 -x264-params aud=1:repeat-headers=1:rc-lookahead=0 -f h264 \"{file}\"") { UseShellExecute = false, CreateNoWindow = true });
            Check(p.WaitForExit(30000) && p.ExitCode == 0, "reference clip encoded"); p.Dispose();
            return File.ReadAllBytes(file);
        }
        finally { try { File.Delete(file); } catch { } }
    }
    static List<EncodedFrame> Clip(int size, int fps, int frames, long stream)
    {
        var aus = new List<byte[]>(); var parser = new AccessUnitParser(); var bytes = EncodeClip(size, fps, frames);
        for (int pos = 0; pos < bytes.Length; pos += 16384) { int n = Math.Min(16384, bytes.Length - pos); var chunk = new byte[n]; Buffer.BlockCopy(bytes, pos, chunk, 0, n); parser.Push(chunk, n, aus.Add); }
        parser.Complete(aus.Add);
        return aus.Select((d, i) => new EncodedFrame(d, size, size, fps, stream, (uint)(i + 1), AnnexB.IsRandomAccess(d))).ToList();
    }
    static void ParserEquivalence()
    {
        var streams = new List<(string name, byte[] data)> { ("x264 160px", EncodeClip(160, 15, 60)) };
        var random = new Random(11);
        for (int s = 0; s < 6; s++)
        {
            // Adversarial: garbage prefix, AUDs behind 3- and 4-byte start codes, zero runs, near-misses.
            var data = new List<byte>(); for (int i = 0; i < random.Next(0, 40); i++) data.Add((byte)random.Next(256));
            for (int au = 0; au < 120; au++)
            {
                switch (random.Next(4)) { case 0: data.AddRange(new byte[] { 0, 0, 1, 9 }); break; case 1: data.AddRange(new byte[] { 0, 0, 0, 1, 9, 0xF0 }); break; case 2: data.AddRange(new byte[] { 0, 0, 0, 0, 1, 9 }); break; default: data.AddRange(new byte[] { 0, 0, 1, 0x29 }); break; }
                int body = random.Next(0, 300); for (int i = 0; i < body; i++) { int k = random.Next(20); data.Add(k < 6 ? (byte)0 : k < 8 ? (byte)1 : k == 8 ? (byte)9 : (byte)random.Next(256)); }
            }
            streams.Add(("adversarial " + s, data.ToArray()));
        }
        foreach (var (name, data) in streams)
        {
            var chunkings = new List<Func<int, int>> { _ => 3, _ => 4, _ => 5, _ => 7, _ => 64, _ => 1000, _ => 4096, _ => 16384, _ => data.Length };
            if (data.Length < 20000) chunkings.Insert(0, _ => 1);
            for (int seed = 0; seed < 4; seed++) { var rnd = new Random(seed); chunkings.Add(_ => rnd.Next(1, 9000)); }
            foreach (var size in chunkings)
            {
                var expected = new List<byte[]>(); var actual = new List<byte[]>(); var reference = new ReferenceParser(); var fast = new AccessUnitParser();
                for (int pos = 0, k = 0; pos < data.Length; k++) { int n = Math.Min(Math.Max(1, size(k)), data.Length - pos); var chunk = new byte[n]; Buffer.BlockCopy(data, pos, chunk, 0, n); reference.Push(chunk, n, expected.Add); fast.Push(chunk, n, actual.Add); pos += n; }
                reference.Complete(expected.Add); fast.Complete(actual.Add);
                Check(expected.Count == actual.Count && expected.Zip(actual).All(t => t.First.AsSpan().SequenceEqual(t.Second)), "identical access units for " + name);
            }
        }
        // Same bound behaviour: an AU larger than the limit throws in both.
        var huge = new byte[AccessUnitParser.Limit + 5000]; huge[0] = 0; huge[1] = 0; huge[2] = 1; huge[3] = 9;
        Throws<InvalidOperationException>(() => new ReferenceParser().Push(huge, huge.Length, _ => { }), "reference bound");
        Throws<InvalidOperationException>(() => new AccessUnitParser().Push(huge, huge.Length, _ => { }), "fast parser bound");
    }

    static void Lifecycle()
    {
        string fake = FakeExe;
        using var service = new CaptureService(Console.WriteLine);
        var first = new MediaRequest { Executable = fake, Device = "@busy", AutoFallback = true, Broadcast = false, Generation = 10, Size = 160 };
        var sw = Stopwatch.StartNew(); service.Request(first); Check(sw.ElapsedMilliseconds < 50, "request never waits for camera on caller");
        Until(() => service.State == "running", 12, "auto fallback failed: " + service.Error); Check(service.ActiveDevice == "OBS test", "busy -> virtual fallback");
        var latest = service.TakePreview(); Check(latest?.Generation == 10, "generation10"); latest?.Release();
        service.Request(new MediaRequest { Executable = fake, Device = "@good", AutoFallback = false, Broadcast = false, Generation = 11, Size = 240 });
        Until(() => service.State == "running" && service.ActiveDevice == "USB test", 10, "explicit switch");
        Until(() => { var frame = service.TakePreview(); bool ok = frame != null && frame.Generation == 11 && frame.Width == 240; frame?.Release(); return ok; }, 3, "new generation only");
        service.Request(null); Until(() => service.Stopped, 5, "stop releases device");
        service.Request(new MediaRequest { Executable = fake, Device = "@busy", AutoFallback = false, Broadcast = false, Generation = 12, Size = 160 });
        // Wait for the FINAL error: a failure that will be retried never reads as "error".
        Until(() => service.State == "error" && !service.Busy, 10, "busy explicit state");
        Check(service.RetryAttempt == service.RetryMax && service.FinalErrorSince > 0, "final error after the attempt budget");
        long captured = service.Captured; Thread.Sleep(1000); Check(service.Captured == captured && !service.Busy && service.State == "error", "no retry storm");
        service.Request(new MediaRequest { Executable = fake, Device = "@good", AutoFallback = false, Broadcast = false, Generation = 13, Size = 240 }); Until(() => service.State == "running", 10, "retry after error");
        service.Request(null); Until(() => service.Stopped, 5, "final release");
        service.Request(new MediaRequest { Executable = fake, Device = "@hang", AutoFallback = false, Broadcast = false, Generation = 14, Size = 160 });
        Thread.Sleep(300); sw.Restart(); service.Request(null); Check(sw.ElapsedMilliseconds < 50, "cancel opening is nonblocking"); Until(() => service.Stopped, 5, "cancel hung camera");
        Check(service.TakePreview() == null, "preview released on stop");
    }

    static void RetryContinuity()
    {
        using var fake = new FakeScope("Stall cam|@stall", ("PWC_FAKE_STALL_SECONDS", "1.5"));
        var timings = new CaptureTimings { Stall = 0.5, RetryDelay = 0.2, FirstFrame = 5, VirtualFirstFrame = 5, BackgroundRetry = 60, SupervisorPoll = 0.05 };
        using var service = new CaptureService(fake.Log, timings);
        service.Request(new MediaRequest { Executable = FakeExe, EncoderExecutable = Ffmpeg, Device = "@stall", AutoFallback = false, Size = 160, Fps = 15, Bitrate = 180, Mirror = false, Generation = 4242 });
        using var decoder = new DecoderPipe(Ffmpeg); var gate = new FrameGate();
        var seen = new List<EncodedFrame>(); var decodedAt = new List<double>(); double end = MediaClock.Now + 25;
        while (MediaClock.Now < end)
        {
            while (service.TryTake(out var f)) { seen.Add(f); if (gate.Accept(f.Stream, f.Sequence, f.Keyframe) != FrameDecision.Skip) decoder.Offer(f); }
            while (TakeDecoded(decoder, out _)) decodedAt.Add(MediaClock.Now);
            if (service.State == "error" && !service.Busy) break;
            Thread.Sleep(5);
        }
        Check(service.State == "error", "three stalls end in the final error: " + service.State);
        Check(seen.Count > 30, "encoded frames across attempts: " + seen.Count);
        Check(seen.All(f => f.Stream == 4242), "every attempt keeps the stream id");
        int gaps = 0;
        for (int i = 1; i < seen.Count; i++)
        {
            Check(seen[i].Sequence > seen[i - 1].Sequence, "sequence never goes backwards inside a stream id (" + seen[i - 1].Sequence + " -> " + seen[i].Sequence + ")");
            if (seen[i].Sequence == seen[i - 1].Sequence + 1) continue;
            gaps++; Check(seen[i].Keyframe, "a retry resumes at its encoder's first IDR");
            double resumed = seen[i].At; Check(decodedAt.Any(t => t >= resumed && t - resumed < 1.0), "receiver path decodes again within one GOP after retry " + gaps);
        }
        Check(gaps >= 2, "both retries are visible to receivers as a sequence gap: " + gaps);
        Check(fake.Launches().All(l => l.args.Contains("video=@stall")), "all attempts opened the stalled camera");
    }

    static void NoTransientError()
    {
        using var fake = new FakeScope("Stall cam|@stall", ("PWC_FAKE_STALL_SECONDS", "1"));
        var timings = new CaptureTimings { Stall = 0.3, RetryDelay = 0.3, FirstFrame = 5, VirtualFirstFrame = 5, BackgroundRetry = 30, SupervisorPoll = 0.05 };
        using var service = new CaptureService(fake.Log, timings);
        service.Request(new MediaRequest { Executable = FakeExe, Device = "@stall", AutoFallback = false, Broadcast = false, Size = 160, Generation = 51 });
        bool publishing = true; int retrying = 0; string previous = ""; double end = MediaClock.Now + 20, errorAt = 0; long samples = 0;
        while (MediaClock.Now < end)
        {
            string state = service.State; bool pub = service.Publishing; samples++;
            if (state == "error") { errorAt = MediaClock.Now; break; }
            if (!pub) publishing = false;
            if (state != previous) { if (state == "retrying") retrying++; previous = state; }
            Thread.Yield();
        }
        Check(errorAt > 0, "the budget eventually ends in an error");
        Check(samples > 10000, "state polled densely: " + samples);
        Check(retrying == timings.MaxAttempts - 1, "every retry was announced as retrying: " + retrying);
        Check(publishing, "Publishing stayed true for the whole retry sequence");
        Check(service.RetryAttempt == service.RetryMax && service.FinalErrorSince > 0 && service.NextRetryAt > MediaClock.Now, "the first visible error is the final one, with a background retry scheduled");
        double hold = MediaClock.Now + 0.3; while (MediaClock.Now < hold) { Check(service.State == "error" && !service.Publishing, "final error is stable"); Thread.Sleep(5); }
    }

    static void BudgetReset()
    {
        using var fake = new FakeScope("Flaky cam|@flaky", ("PWC_FAKE_FLAKY", "45:5"));
        var timings = new CaptureTimings { Stall = 1, RetryDelay = 0.2, HealthyReset = 1.0, FirstFrame = 5, VirtualFirstFrame = 5, BackgroundRetry = 30, SupervisorPoll = 0.05 };
        using var service = new CaptureService(fake.Log, timings);
        service.Request(new MediaRequest { Executable = FakeExe, Device = "@flaky", AutoFallback = false, Broadcast = false, Size = 160, Generation = 61 });
        string counter = Path.Combine(fake.Dir, "flaky.deaths"); bool sawError = false; double runningSince = 0, end = MediaClock.Now + 40;
        while (MediaClock.Now < end)
        {
            string state = service.State; if (state == "error") sawError = true;
            // Five dying lives plus the healthy sixth launch.
            int deaths = ReadCounter(counter);
            if (deaths >= 5 && fake.Launches().Count >= 6 && state == "running") { if (runningSince == 0) runningSince = MediaClock.Now; else if (MediaClock.Now - runningSince > 1) break; } else runningSince = 0;
            Thread.Sleep(5);
        }
        Check(!sawError, "five failures spaced by healthy runs never reach the final error");
        Check(runningSince > 0 && service.State == "running", "camera recovered after the fifth failure");
        Check(fake.Logs.Count(l => l.StartsWith("capture attempt 1/")) >= 5, "each failure was the first of a refilled budget: " + string.Join(" || ", fake.Logs));
    }

    static int ReadCounter(string path) { try { return File.Exists(path) ? int.Parse(File.ReadAllText(path).Trim()) : 0; } catch (IOException) { return 0; } catch (FormatException) { return 0; } }

    static void RetryPinning()
    {
        using var fake = new FakeScope("Stall cam|@stall-dead;OBS test|@virtual", ("PWC_FAKE_STALL_SECONDS", "1"));
        var timings = new CaptureTimings { Stall = 0.3, RetryDelay = 0.2, BackgroundRetry = 0.5, FirstFrame = 5, VirtualFirstFrame = 5, SupervisorPoll = 0.05 };
        using var service = new CaptureService(fake.Log, timings);
        service.Request(new MediaRequest { Executable = FakeExe, Device = "@stall-dead", AutoFallback = true, Broadcast = false, Size = 160, Generation = 71 });
        bool virtualActive = false;
        Until(() => { virtualActive |= service.ActiveDevice == "OBS test"; return virtualActive || fake.Launches().Count >= 5; }, 20, "retries and background retries happened");
        var launches = fake.Launches();
        Check(launches.All(l => l.args.Contains("video=@stall-dead")), "every retry targets the stalled camera, never the virtual one: " + string.Join(" | ", launches.Select(l => l.args.Substring(l.args.IndexOf("video=")))));
        Check(!virtualActive && service.State != "running", "no silent switch to OBS Virtual Camera");
    }

    // An Auto tier change, Apply or preview toggle (new Key, same Device setting)
    // must reopen the camera that was running - no ffmpeg -list_devices run, and a busy reopen must
    // never fall through to OBS Virtual Camera. A user start (camera on) still uses the fallback order.
    static void SoftSwitch()
    {
        using var fake = new FakeScope("Gate cam|@gate;OBS test|@virtual");
        var timings = new CaptureTimings { RetryDelay = 0.2, BackgroundRetry = 0.5, ReopenSettle = 0.3, FirstFrame = 5, VirtualFirstFrame = 5, SupervisorPoll = 0.05 };
        using var service = new CaptureService(fake.Log, timings);
        int Enumerations() => File.Exists(fake.LogPath) ? File.ReadAllLines(fake.LogPath).Count(l => l.Contains("-list_devices")) : 0;
        string blocked = Path.Combine(fake.Dir, "blocked");
        service.Request(new MediaRequest { Executable = FakeExe, Device = "", AutoFallback = true, Broadcast = false, Size = 160, Generation = 1 });
        Until(() => service.State == "running" && service.ActiveDevice == "Gate cam", 10, "auto start opens the physical camera: " + service.Error);
        Equal(1, Enumerations(), "the first start enumerates once");
        service.Request(new MediaRequest { Executable = FakeExe, Device = "", AutoFallback = true, Broadcast = false, Size = 240, Generation = 2 });
        Until(() => service.State == "running" && fake.Launches().Count == 2, 10, "soft switch reopened the camera");
        Equal(1, Enumerations(), "a soft switch opens the camera from the cached list, no -list_devices run");
        Check(fake.Launches()[1].args.Contains("video=@gate"), "soft switch kept the running camera");
        // The camera is held by another app for a while during the next soft switch.
        File.WriteAllText(blocked, "1");
        var states = new HashSet<string>();
        service.Request(new MediaRequest { Executable = FakeExe, Device = "", AutoFallback = true, Broadcast = false, Size = 160, Generation = 3 });
        Until(() => { states.Add(service.State); return fake.Launches().Count >= 6; }, 15, "busy reopen retried");
        Check(fake.Launches().All(l => !l.args.Contains("video=@virtual")), "a busy reopen never falls through to the virtual camera: " + string.Join(" | ", fake.Launches().Select(l => l.args.Substring(l.args.IndexOf("video=")))));
        Check(!states.Contains("running"), "no frames while the camera is held");
        var first = fake.Launches()[2].at; var second = fake.Launches()[3].at;
        Check(TimeSpan.FromTicks(second - first).TotalSeconds >= 0.25, "the same device is reopened once more after the settle pause");
        File.Delete(blocked);
        Until(() => service.State == "running" && service.ActiveDevice == "Gate cam", 15, "the camera comes back once released: " + service.Error);
        // A user start (camera off -> on) is allowed to fall back.
        service.Request(null); Until(() => service.Stopped, 5, "camera off");
        File.WriteAllText(blocked, "1");
        service.Request(new MediaRequest { Executable = FakeExe, Device = "", AutoFallback = true, Broadcast = false, Size = 160, Generation = 4 });
        Until(() => service.State == "running" && service.ActiveDevice == "OBS test", 10, "a user start still uses AutoFallback: " + service.Error);
    }

    static void PipeTeardown()
    {
        // Parent pipe ends are closed by Dispose (Mono's Process.Dispose skips them).
        var p = new OwnedProcess(Ffmpeg, "-hide_banner -loglevel error -re -f lavfi -i color=black:s=16x16:r=5 -f null -");
        var input = p.Input; var output = p.Output;
        p.Dispose();
        Check(!input.CanWrite && !output.CanRead, "Dispose closes the parent's stdin and stdout");
        // A reader blocked on a pipe that stays open (here: a live child that writes nothing to stdout,
        // standing in for a leaked inherited write end) is released by the teardown join.
        using (var q = new OwnedProcess(Ffmpeg, "-hide_banner -loglevel error -re -f lavfi -i color=black:s=16x16:r=5 -f null -"))
        {
            bool unblocked = false;
            var reader = new Thread(() => { q.TrackIo(); try { q.Output.Read(new byte[16], 0, 16); } catch { } unblocked = true; }) { IsBackground = true };
            reader.Start(); Thread.Sleep(300);
            Check(reader.IsAlive, "reader is blocked on the pipe");
            var sw = Stopwatch.StartNew(); bool joined = q.Join(reader, 3000);
            Check(joined && unblocked && sw.ElapsedMilliseconds < 1500, "Join cancels the blocked synchronous read: " + sw.ElapsedMilliseconds + " ms");
        }
        // Parallel starts (decoder workers, supervisor, enumeration) each tear down promptly.
        var children = new OwnedProcess[8]; var readers = new Thread[8];
        Parallel.For(0, children.Length, i =>
        {
            var c = new OwnedProcess(Ffmpeg, "-hide_banner -loglevel quiet -re -f lavfi -i color=black:s=16x16:r=5 -f rawvideo -pix_fmt rgba pipe:1", captureErrors: false);
            children[i] = c;
            readers[i] = new Thread(() => { c.TrackIo(); var b = new byte[4096]; try { while (c.Output.Read(b, 0, b.Length) > 0) { } } catch { } }) { IsBackground = true };
            readers[i].Start();
        });
        Thread.Sleep(300);
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < children.Length; i++) { children[i].SignalStop(); children[i].Reap(); Check(children[i].Join(readers[i], 2000), "reader " + i + " ended"); children[i].Dispose(); }
        Check(watch.ElapsedMilliseconds < 1600, "8 parallel children tear down quickly: " + watch.ElapsedMilliseconds + " ms");
    }

    static void NativeFirst()
    {
        using var fake = new FakeScope("OBS strict|@virtual-strict;USB strict|@strict");
        var timings = new CaptureTimings { ModeProbeDelay = 2, FirstFrame = 5, VirtualFirstFrame = 5, SupervisorPoll = 0.05 };
        using var service = new CaptureService(fake.Log, timings);
        service.Request(new MediaRequest { Executable = FakeExe, Device = "@virtual-strict", AutoFallback = false, Broadcast = false, Size = 160, Generation = 81 });
        Until(() => service.State == "running", 10, "virtual camera opened: " + service.Error);
        var launches = fake.Launches();
        Check(launches.Count == 1 && !launches[0].args.Contains("-video_size"), "virtual camera: first launch is native, no failed probe");
        service.Request(new MediaRequest { Executable = FakeExe, Device = "@strict", AutoFallback = false, Broadcast = false, Size = 160, Generation = 82 });
        Until(() => service.State == "running" && service.ActiveDevice == "USB strict", 10, "strict physical camera opened: " + service.Error);
        launches = fake.Launches().Skip(1).ToList();
        Check(launches.Count == 2 && launches[0].args.Contains("-video_size") && !launches[1].args.Contains("-video_size"), "physical camera: requested mode first, native second");
        Check(TimeSpan.FromTicks(launches[1].at - launches[0].at).TotalSeconds < 1.5, "'Could not set video options' skips the probe pause");
        Check(!service.Error.Contains("Could not set video options"), "rejected mode is not reported as an error");
        service.Request(new MediaRequest { Executable = FakeExe, Device = "@strict", AutoFallback = false, Broadcast = false, Size = 240, Generation = 83 });
        Until(() => service.State == "running" && fake.Launches().Count == 4, 10, "reopen with remembered mode");
        Check(!fake.Launches()[3].args.Contains("-video_size"), "the working mode is remembered per device");
        service.Request(new MediaRequest { Executable = FakeExe, Device = "@virtual-strict", AutoFallback = false, Broadcast = false, Size = 160, Generation = 84, CaptureModeAuto = false });
        Until(() => service.State == "running" && service.ActiveDevice == "OBS strict" && fake.Launches().Count == 6, 10, "Requested mode setting");
        launches = fake.Launches(); Check(launches[4].args.Contains("-video_size") && !launches[5].args.Contains("-video_size"), "CaptureMode=Requested probes the requested mode first");
    }

    static void BackgroundRetry()
    {
        using var fake = new FakeScope("Gate cam|@gate");
        File.WriteAllText(Path.Combine(fake.Dir, "blocked"), "1");
        var timings = new CaptureTimings { RetryDelay = 0.1, BackgroundRetry = 2, FirstFrame = 5, VirtualFirstFrame = 5, SupervisorPoll = 0.05 };
        using var service = new CaptureService(fake.Log, timings);
        var request = new MediaRequest { Executable = FakeExe, EncoderExecutable = Ffmpeg, Device = "@gate", AutoFallback = false, Size = 160, Fps = 10, Bitrate = 150, Generation = 500 };
        service.Request(request);
        Until(() => service.State == "error" && !service.Busy, 10, "final error");
        Check(!service.Publishing && service.FinalErrorSince > 0 && service.NextRetryAt > MediaClock.Now && service.RetryAttempt == service.RetryMax, "final error schedules a background retry");
        Until(() => fake.Launches().Count >= 4, 4, "a background attempt ran");
        Check(service.State == "error" && !service.Publishing, "a failing background attempt stays quiet");
        // The runtime retires the stopped id by requesting the same configuration under a new id.
        Until(() => !service.Busy && service.NextRetryAt - MediaClock.Now > 1.2, 4, "between background attempts");
        int launched = fake.Launches().Count; double scheduled = service.NextRetryAt;
        service.Request(new MediaRequest { Executable = FakeExe, EncoderExecutable = Ffmpeg, Device = "@gate", AutoFallback = false, Size = 160, Fps = 10, Bitrate = 150, Generation = 501 });
        Thread.Sleep(500);
        Check(service.State == "error" && fake.Launches().Count == launched && service.NextRetryAt == scheduled, "a same-configuration request keeps the back-off schedule");
        File.Delete(Path.Combine(fake.Dir, "blocked"));
        var states = new HashSet<string>();
        Until(() => { states.Add(service.State); return service.State == "running"; }, 5, "background retry recovered the camera");
        Check(states.All(s => s == "error" || s == "running"), "background attempts never show opening states: " + string.Join(",", states));
        Check(service.FinalErrorSince == 0 && service.NextRetryAt == 0 && service.Error == "", "recovery clears the error");
        EncodedFrame frame = null; Until(() => service.TryTake(out frame), 5, "frames after recovery");
        Check(frame.Stream == 501 && frame.Keyframe, "recovered stream uses the adopted id and starts at an IDR");
        var preview = service.TakePreview(); Check(preview == null || preview.Generation == 501, "preview carries the adopted id"); preview?.Release();
    }

    static void BackgroundWindow()
    {
        using var fake = new FakeScope("Gate cam|@gate");
        File.WriteAllText(Path.Combine(fake.Dir, "blocked"), "1");
        var timings = new CaptureTimings { RetryDelay = 0.1, BackgroundRetry = 0.4, BackgroundWindow = 2.0, FirstFrame = 5, VirtualFirstFrame = 5, SupervisorPoll = 0.05 };
        using var service = new CaptureService(fake.Log, timings);
        service.Request(new MediaRequest { Executable = FakeExe, Device = "@gate", AutoFallback = false, Broadcast = false, Size = 160, Generation = 600 });
        Until(() => service.State == "error" && !service.Busy && service.NextRetryAt == 0 && MediaClock.Now - service.FinalErrorSince > 2.0, 12, "background window expired");
        int launched = fake.Launches().Count; Check(launched >= 4, "background attempts ran inside the window: " + launched);
        Thread.Sleep(1000); Check(fake.Launches().Count == launched && service.State == "error", "no attempts after the window");
        File.Delete(Path.Combine(fake.Dir, "blocked"));
        var states = new HashSet<string>();
        service.RetryNow();
        Until(() => { states.Add(service.State); return service.State == "running"; }, 5, "RetryNow reopened the camera");
        Check(states.Contains("enumerating") || states.Contains("starting") || states.Any(s => s.StartsWith("opening")), "a user retry shows its progress");
        Check(service.RetryAttempt == 1, "a user retry starts a fresh budget");
    }

    static void Decimation()
    {
        var saved = (CultureInfo.CurrentCulture, CultureInfo.DefaultThreadCurrentCulture);
        var ru = CultureInfo.GetCultureInfo("ru-RU");
        CultureInfo.CurrentCulture = ru; CultureInfo.DefaultThreadCurrentCulture = ru;
        try
        {
            Check((1.5).ToString().Contains(","), "ru-RU decimal comma active");
            string filter = CaptureService.CaptureFilter(new MediaRequest { Fps = 15, Size = 160, Mirror = true });
            Check(filter.StartsWith("select='isnan(prev_selected_t)+gte(t-prev_selected_t\\,0.0633)+lt(t\\,prev_selected_t)',crop=") && filter.EndsWith(",hflip"), "invariant drop-only selector before crop: " + filter);
            using var service = new CaptureService(Console.WriteLine, new CaptureTimings { SupervisorPoll = 0.05 });
            foreach (int fps in new[] { 15, 10 })
            {
                service.Request(new MediaRequest { Executable = Ffmpeg, Generation = 900 + fps, Size = 160, Fps = fps, Broadcast = false, Mirror = false, SyntheticInput = "testsrc2=size=320x240:rate=60" });
                Until(() => service.State == "running", 10, "60 fps source opened under ru-RU: " + service.Error);
                Thread.Sleep(800); long before = service.Captured; double start = MediaClock.Now;
                Thread.Sleep(3000); double rate = (service.Captured - before) / (MediaClock.Now - start);
                Console.WriteLine("  decimated 60 -> " + fps + ": " + rate.ToString("F2", CultureInfo.InvariantCulture) + " fps delivered");
                Check(Math.Abs(rate - fps) <= fps * 0.1, "delivered rate within 10% of SendFps " + fps + ": " + rate);
            }
            service.Request(null); Until(() => service.Stopped, 5, "stop");
        }
        finally { CultureInfo.CurrentCulture = saved.Item1; CultureInfo.DefaultThreadCurrentCulture = saved.Item2; }
    }

    static void CapturePool()
    {
        using var service = new CaptureService(Console.WriteLine, new CaptureTimings { SupervisorPoll = 0.05 });
        service.Request(new MediaRequest { Executable = Ffmpeg, Generation = 950, Size = 160, Fps = 15, Bitrate = 180, Mirror = false, SyntheticInput = "testsrc2=size=320x240:rate=30" });
        Until(() => service.State == "running", 10, "synthetic capture: " + service.Error);
        var buffers = new HashSet<byte[]>(ReferenceEqualityComparer.Instance); int previews = 0, encoded = 0; double end = MediaClock.Now + 3;
        while (MediaClock.Now < end)
        {
            var frame = service.TakePreview();
            if (frame != null) { previews++; buffers.Add(frame.Rgba); Check(frame.Width == 160 && frame.Rgba.Length == 160 * 160 * 4 && frame.Generation == 950, "preview frame shape"); frame.Release(); }
            while (service.TryTake(out _)) encoded++;
            Thread.Sleep(10);
        }
        Check(previews > 30 && encoded > 30, "preview and encoder both fed: " + previews + "/" + encoded);
        Check(buffers.Count <= 6, "capture buffers are recycled, not allocated per frame: " + buffers.Count + " distinct for " + previews + " previews");
        service.Request(null); Until(() => service.Stopped, 5, "stop");
    }

    static void CadenceFill()
    {
        var request = new MediaRequest { Executable = Ffmpeg, Generation = 77, Size = 160, Fps = 15, Bitrate = 300 };
        // Camera at 5 fps into a 15 fps encoder: without the fill the 15-frame GOP lasts 3 s.
        var (frames, _, repeats) = Feed(request, 5, 5.0);
        var keys = frames.Where(f => f.Keyframe).Select(f => f.At).ToList();
        Check(keys.Count >= 4, "several GOPs: " + keys.Count);
        var intervals = keys.Zip(keys.Skip(1), (a, b) => b - a).Skip(1).ToList();
        Console.WriteLine("  5 fps camera, IDR intervals: " + string.Join(" ", intervals.Select(i => i.ToString("F2", CultureInfo.InvariantCulture))));
        Check(intervals.All(i => Math.Abs(i - 1.0) <= 0.2), "IDR interval 1.0 +- 0.2 s");
        int stale = frames.Count(f => f.SourceStale);
        Check(repeats > 0 && Math.Abs(stale - repeats) <= 1, "SourceStale marks exactly the repeated inputs: " + stale + " vs " + repeats);
        Check(stale > frames.Count / 3, "at 5 fps two of three sent frames are repeats: " + stale + "/" + frames.Count);
        // Camera at SendFps: nothing to fill.
        var (steady, steadyRepeats, steadyTotal) = Feed(new MediaRequest { Executable = Ffmpeg, Generation = 78, Size = 160, Fps = 15, Bitrate = 300 }, 15, 3.0);
        Check(steadyRepeats <= 2, "no repeats while the camera keeps up: " + steadyRepeats);
        Check(Math.Abs(steady.Count(f => f.SourceStale) - steadyTotal) <= 1, "only the trailing repeats after the camera stopped are marked");
    }
    // Returns the encoded frames, the repeats while the camera was feeding, and all repeats.
    static (List<EncodedFrame>, long, long) Feed(MediaRequest request, int cameraFps, double seconds)
    {
        var frames = new List<EncodedFrame>();
        using var encoder = new EncoderPipe(request, CancellationToken.None);
        var clock = Stopwatch.StartNew(); int index = 0;
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            if (clock.Elapsed.TotalSeconds >= index / (double)cameraFps)
            {
                var bytes = Solid(request.Size, (byte)(index * 40), 90, (byte)(255 - index * 40)); var frame = Frame(bytes, request.Size, request.Generation);
                encoder.Offer(frame); frame.Release(); index++;
            }
            while (encoder.TryTake(out var f)) frames.Add(f);
            Thread.Sleep(2);
        }
        long whileFeeding = encoder.Repeats;
        // Let the trailing repeats (at most 1 s) finish and drain everything but the AU the parser still holds.
        double settle = MediaClock.Now + 1.5;
        while (MediaClock.Now < settle) { while (encoder.TryTake(out var f)) frames.Add(f); Thread.Sleep(5); }
        while (encoder.TryTake(out var last)) frames.Add(last);
        Check(encoder.Healthy, "encoder healthy");
        return (frames, whileFeeding, encoder.Repeats);
    }

    static void Handoff()
    {
        var triple = new TripleBuffer(240, 240); int torn = 0, acquired = 0; bool stop = false;
        var producer = new Thread(() => { long seq = 0; while (!Volatile.Read(ref stop)) { var b = triple.Back; byte v = (byte)(++seq); for (int i = 0; i < b.Length; i += 64) b[i] = v; b[b.Length - 1] = v; triple.Publish(seq, 0); } });
        producer.Start(); var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 1500) { if (triple.TryAcquire(out var px, out long g, out _)) { acquired++; byte v = (byte)g; for (int i = 0; i < px.Length; i += 64) if (px[i] != v) { torn++; break; } if (px[px.Length - 1] != v) torn++; } }
        Volatile.Write(ref stop, true); producer.Join();
        Check(acquired > 100 && torn == 0, "triple buffer: " + acquired + " acquisitions, torn=" + torn);
        var pool = new FramePool(240 * 240 * 4, 6); var preview = new LatestFrame(); var encoder = new LatestFrame(); int torn2 = 0, used = 0; stop = false;
        var prod = new Thread(() => { long seq = 0; while (!Volatile.Read(ref stop)) { var b = pool.Rent(); byte v = (byte)(++seq); for (int i = 0; i < b.Length; i += 64) b[i] = v; var f = new PooledFrame(pool, b, 240, 240, seq, 0); encoder.Put(f.AddRef()); preview.Put(f); } });
        var cons = new Thread(() => { while (!Volatile.Read(ref stop)) { var f = encoder.Take(); if (f == null) continue; byte v = (byte)f.Generation; for (int i = 0; i < f.Rgba.Length; i += 64) if (f.Rgba[i] != v) { Interlocked.Increment(ref torn2); break; } f.Release(); } });
        prod.Start(); cons.Start(); clock.Restart();
        while (clock.ElapsedMilliseconds < 1500) { var f = preview.Take(); if (f == null) continue; used++; byte v = (byte)f.Generation; for (int i = 0; i < f.Rgba.Length; i += 64) if (f.Rgba[i] != v) { torn2++; break; } f.Release(); }
        Volatile.Write(ref stop, true); prod.Join(); cons.Join(); preview.Clear(); encoder.Clear();
        Check(used > 100 && torn2 == 0, "pooled frames: " + used + " previews, torn=" + torn2);
        Check(pool.Allocated <= 6, "at most 6 pool buffers ever: " + pool.Allocated);
        var once = new PooledFrame(pool, pool.Rent(), 240, 240, 1, 0); once.Release();
        Throws<InvalidOperationException>(() => once.Release(), "double Release throws");
    }

    static void DecoderAllocations()
    {
        var clip = Clip(240, 10, 230, 1); Check(clip.Count >= 225, "clip access units: " + clip.Count);
        using var decoder = new DecoderPipe(Ffmpeg); int timeouts = 0;
        void FeedRange(int from, int to)
        {
            for (int i = from; i < to; i++)
            {
                decoder.Offer(clip[i]); double deadline = MediaClock.Now + 1;
                while (decoder.Decoded < i + 1 && MediaClock.Now < deadline) Thread.Sleep(1);
                if (decoder.Decoded < i + 1) timeouts++;
                decoder.TryTake(out _, out _, out _, out _, out _);
            }
        }
        FeedRange(0, 20);
        GC.Collect(); GC.WaitForPendingFinalizers();
        long before = GC.GetTotalAllocatedBytes(true);
        FeedRange(20, 220);
        long bytes = GC.GetTotalAllocatedBytes(true) - before;
        Console.WriteLine("  200 decoded 240x240 frames allocated " + bytes + " B (0.4.x: ~46 MB)");
        Check(decoder.Decoded >= 215 && timeouts <= 5, "decoder kept up: " + decoder.Decoded + " decoded, " + timeouts + " waits timed out");
        Check(bytes < 2 * 1024 * 1024, "decode path allocation under 2 MB: " + bytes);
    }

    static void BottomUp()
    {
        const int size = 160; var bytes = new byte[size * size * 4];
        for (int y = 0; y < size; y++) for (int x = 0; x < size; x++) { int i = (y * size + x) * 4; bool top = y < size / 2; bytes[i] = (byte)(top ? 240 : 10); bytes[i + 1] = 20; bytes[i + 2] = (byte)(top ? 10 : 240); bytes[i + 3] = 255; }
        var request = new MediaRequest { Executable = Ffmpeg, Generation = 31, Size = size, Fps = 10, Bitrate = 400 };
        using var encoder = new EncoderPipe(request, CancellationToken.None); using var decoder = new DecoderPipe(Ffmpeg);
        byte[] rgba = null; int width = 0, height = 0; long stream = 0;
        Until(() =>
        {
            var f = Frame(bytes, size, 31); encoder.Offer(f); f.Release(); Thread.Sleep(100);
            while (encoder.TryTake(out var e)) decoder.Offer(e);
            return decoder.TryTake(out rgba, out width, out height, out stream, out _);
        }, 10, "decoded picture");
        Check(width == size && height == size && stream == 31, "decoded shape and stream id");
        int Row(int row) => (row * size + size / 2) * 4;
        Check(rgba[Row(8) + 2] > 200 && rgba[Row(8)] < 60, "buffer row 0 is the source BOTTOM (blue)");
        Check(rgba[Row(size - 9)] > 200 && rgba[Row(size - 9) + 2] < 60, "last buffer row is the source TOP (red)");
    }

    static void AudLatency()
    {
        var clip = Clip(240, 10, 45, 2);
        using var decoder = new DecoderPipe(Ffmpeg); var latencies = new List<double>(); var clock = Stopwatch.StartNew();
        for (int i = 0; i < clip.Count; i++)
        {
            double due = i * 0.1; while (clock.Elapsed.TotalSeconds < due) Thread.Sleep(1);
            double offered = clock.Elapsed.TotalSeconds; decoder.Offer(clip[i]);
            while (decoder.Decoded < i + 1 && clock.Elapsed.TotalSeconds - offered < 0.25) Thread.Yield();
            latencies.Add((clock.Elapsed.TotalSeconds - offered) * 1000);
            decoder.TryTake(out _, out _, out _, out _, out _);
        }
        var sorted = latencies.Skip(5).OrderBy(x => x).ToList(); double p50 = sorted[sorted.Count / 2];
        Console.WriteLine("  Offer -> decoded p50 " + p50.ToString("F1", CultureInfo.InvariantCulture) + " ms, p95 " + sorted[(int)(sorted.Count * .95)].ToString("F1", CultureInfo.InvariantCulture) + " ms");
        Check(p50 < 30, "AUD after each write: p50 under 30 ms (was 64-96 ms): " + p50);
    }

    static void DecoderHealth()
    {
        var clip = Clip(160, 10, 12, 3);
        var decoder = new DecoderPipe(Ffmpeg);
        try
        {
            Check(decoder.Healthy && decoder.KeyframeFedAt == 0, "fresh decoder healthy, nothing fed");
            for (int i = 0; i < 5; i++) decoder.Offer(clip[i]);
            Until(() => decoder.Decoded >= 5, 5, "decoding started");
            Until(() => decoder.KeyframeFedAt == 0, 1, "a decoded frame clears the keyframe watchdog");
            int pid = decoder.Pid; Check(pid > 0, "decoder child pid");
            using (var p = Process.GetProcessById(pid)) p.Kill();
            Until(() => !decoder.Healthy, 0.2, "Healthy follows the killed child within 200 ms");
        }
        finally { decoder.Dispose(); }
        Check(!decoder.Healthy && !decoder.Offer(clip[5]), "disposed decoder refuses input");
        // A keyframe that never decodes keeps the watchdog armed.
        using var stuck = new DecoderPipe(Ffmpeg); stuck.Offer(Sample(9, 1));
        Until(() => stuck.KeyframeFedAt > 0, 3, "keyframe written");
        Thread.Sleep(500); Check(stuck.KeyframeFedAt > 0 && stuck.Decoded == 0, "watchdog stays armed while nothing decodes");
    }

    static void Resync()
    {
        using var enc = new EncoderPipe(new MediaRequest { Executable = Ffmpeg, Generation = 900, Size = 160, Fps = 10, Bitrate = 180 }, CancellationToken.None);
        using var decoder = new DecoderPipe(Ffmpeg);
        int dropped = 0, decodedAfterLoss = 0; bool sawLoss = false;
        for (int n = 0; n < 70; n++)
        {
            var frame = Frame(Solid(160, 240, 30, 10), 160, 900); enc.Offer(frame); frame.Release(); Thread.Sleep(100);
            while (enc.TryTake(out var f))
            {
                // Nothing filters the stream here: the decoder has to refuse to decode
                // across the hole on its own and resume at the next keyframe.
                if (f.Sequence >= 40 && f.Sequence <= 42) { dropped++; sawLoss = true; continue; }
                decoder.Offer(f);
            }
            if (TakeDecoded(decoder, out _) && sawLoss) decodedAfterLoss++;
        }
        Check(dropped == 3, "frames were dropped mid stream");
        Check(decoder.Healthy, "decoder process survived the gap");
        Check(decoder.Resyncs >= 1, "decoder resynchronised internally");
        Check(decodedAfterLoss >= 10, "decoding continued after the loss: " + decodedAfterLoss);
        Check(decoder.Decoded > 20, "total decoded frames " + decoder.Decoded);
    }
    static void Recovery()
    {
        using var enc = new EncoderPipe(new MediaRequest { Executable = Ffmpeg, Generation = 701, Size = 160, Fps = 10, Bitrate = 180 }, CancellationToken.None);
        DecoderPipe decoder = new DecoderPipe(Ffmpeg); bool waiting = false; int dropped = 0, recoveries = 0; uint last = 0; int decodedCount = 0;
        try
        {
            for (int n = 0; n < 65; n++)
            {
                var frame = Frame(Solid(160, 240, 20, 10), 160, 701); enc.Offer(frame); frame.Release(); Thread.Sleep(100);
                while (enc.TryTake(out var f))
                {
                    if (f.Sequence == 7 || f.Sequence == 27) { dropped++; continue; }
                    if (last > 0 && f.Sequence != last + 1 && !f.Keyframe) { decoder.Dispose(); decoder = new DecoderPipe(Ffmpeg); waiting = true; }
                    last = f.Sequence; if (waiting && !f.Keyframe) continue; if (waiting) { waiting = false; recoveries++; }
                    decoder.Offer(f);
                }
                if (TakeDecoded(decoder, out var rgba)) { decodedCount++; int middle = (80 * 160 + 80) * 4; Check(Math.Abs(rgba[middle] - 240) < 25 && rgba[middle + 2] < 40, "codec retains red/blue semantics"); }
            }
            Check(dropped == 2 && recoveries == 2 && decodedCount > 25, "IDR recovery after loss");
        }
        finally { decoder.Dispose(); }
    }
    static void Orphan()
    {
        var p = Process.Start(new ProcessStartInfo(FakeExe, "--orphan") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true });
        int id = int.Parse(p.StandardOutput.ReadLine()); p.Kill(); p.WaitForExit(3000); p.Dispose();
        Until(() => { try { using var child = Process.GetProcessById(id); return child.HasExited; } catch (ArgumentException) { return true; } }, 4, "owned child outlived parent");
    }
    static void Load()
    {
        using var enc = new EncoderPipe(new MediaRequest { Executable = Ffmpeg, Generation = 99, Size = 160, Fps = 10, Bitrate = 120 }, CancellationToken.None);
        var decoders = Enumerable.Range(0, 16).Select(_ => new DecoderPipe(Ffmpeg)).ToArray();
        try
        {
            for (int n = 0; n < 65; n++)
            {
                var frame = Frame(Solid(160, (byte)(n * 3), 70, 120), 160, 99); enc.Offer(frame); frame.Release(); Thread.Sleep(100);
                while (enc.TryTake(out var f)) foreach (var d in decoders) Check(d.Offer(f), "decoder accepts continuous sequence");
            }
            Until(() => decoders.All(d => d.Decoded >= 30), 8, "16-way decoding stalled"); Check(decoders.All(d => d.Healthy), "16 decoders healthy");
            Console.WriteLine("16 real decoder counts: " + string.Join(",", decoders.Select(d => d.Decoded)));
        }
        finally { foreach (var d in decoders) d.Dispose(); }
    }
    static void Physical()
    {
        var list = CameraCatalog.Enumerate(Ffmpeg, CancellationToken.None); Check(list.Length > 0, "physical inventory"); Console.WriteLine("Devices: " + string.Join(", ", list.Select(x => x.Name)));
        using var service = new CaptureService(Console.WriteLine);
        for (int pass = 0; pass < 2; pass++)
        {
            service.Request(new MediaRequest { Executable = Ffmpeg, Device = list[0].Id, Generation = 500 + pass, Size = 320, Fps = 15, Bitrate = 300 });
            Until(() => service.State == "running", 25, "physical open: " + service.Error);
            long before = service.Captured; double start = MediaClock.Now;
            Thread.Sleep(6000); double rate = (service.Captured - before) / (MediaClock.Now - start); Console.WriteLine("Physical capture rate=" + rate.ToString("F2"));
            Check(rate > 10, "physical capture >10 fps"); service.Request(null); Until(() => service.Stopped, 5, "physical stop");
        }
    }
    static void Soak()
    {
        using var service = new CaptureService(Console.WriteLine);
        double start = MediaClock.Now; long epoch = 2000; int cycles = 0; long received = 0;
        while (MediaClock.Now - start < 180)
        {
            service.Request(new MediaRequest { Executable = Ffmpeg, Generation = epoch++, Size = 240, Fps = 10, Bitrate = 180, Mirror = false, SyntheticInput = "testsrc2=size=320x240:rate=30" });
            using var decoder = new DecoderPipe(Ffmpeg);
            double until = MediaClock.Now + 10;
            while (MediaClock.Now < until) { while (service.TryTake(out var f)) { Check(decoder.Offer(f), "soak decoder input"); received++; } TakeDecoded(decoder, out _); service.TakePreview()?.Release(); Thread.Sleep(10); }
            Check(decoder.Decoded >= 65, "soak sustained decoding"); service.Request(null); Until(() => service.Stopped, 5, "soak stop"); cycles++;
        }
        Check(cycles >= 12 && received > 1000, "soak cycles"); Console.WriteLine("Soak restarts=" + cycles + " encoded=" + received);
    }
    static void BusyPhysical()
    {
        var devices = CameraCatalog.Enumerate(Ffmpeg, CancellationToken.None); var physical = devices.First(d => !d.Virtual);
        using var holder = new OwnedProcess(Ffmpeg, "-hide_banner -loglevel info -f dshow -video_size 640x480 -framerate 30 -i " + OwnedProcess.Quote("video=" + physical.Id) + " -t 70 -an -f null -");
        Until(() => holder.Error.Contains("Input #0"), 12, "USB holder failed: " + holder.Error);
        using var service = new CaptureService(Console.WriteLine);
        service.Request(new MediaRequest { Executable = Ffmpeg, Device = physical.Id, AutoFallback = true, Broadcast = false, Generation = 801, Size = 240 });
        Until(() => service.State == "running" || service.State == "error" && !service.Busy, 110, "busy fallback timeout");
        Check(service.State == "running" && service.ActiveDevice != physical.Name, "a real alternate source must produce frames: " + service.Error);
        Console.WriteLine("Occupied " + physical.Name + " -> " + service.ActiveDevice);
        holder.SignalStop(); Check(holder.Reap(), "USB holder reaped");
        service.Request(new MediaRequest { Executable = Ffmpeg, Device = physical.Id, AutoFallback = false, Broadcast = false, Generation = 802, Size = 320 });
        Until(() => service.State == "running" && service.ActiveDevice == physical.Name, 35, "switch back to physical: " + service.Error);
        Console.WriteLine("Switched back to " + service.ActiveDevice);
        service.Request(null); Until(() => service.Stopped, 5, "hardware switch release");
    }
}
