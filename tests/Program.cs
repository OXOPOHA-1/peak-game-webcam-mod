using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using PeakWebcam.Media;

// Test runner. Suites live in tests\*Suite.cs and are discovered by TestKit.Discover().
//   MediaTests.exe                      all default cases
//   MediaTests.exe --only "<text>"      cases whose name contains <text>
//   MediaTests.exe --load --soak ...    also flag-gated cases
// MediaTests.exe also impersonates ffmpeg as a fake camera (see FakeCamera) for capture tests.
static class Program
{
    static readonly List<object> results = new();
    static string only;
    static void Case(string name, Action test)
    {
        if (only != null && name.IndexOf(only, StringComparison.OrdinalIgnoreCase) < 0) return;
        var clock = Stopwatch.StartNew(); test(); results.Add(new { name, passed = true, seconds = clock.Elapsed.TotalSeconds }); Console.WriteLine("PASS " + name);
    }
    public static int Main(string[] args)
    {
        // Every ffmpeg-style invocation (ends in pipe:1) goes to the fake, so a test that forgets
        // EncoderExecutable gets an error instead of a recursive test run.
        if (args.Contains("-list_devices") || args.Contains("pipe:1")) return FakeCamera(args);
        if (args.Contains("--orphan"))
        {
            using var p = new OwnedProcess(TestKit.Ffmpeg, "-hide_banner -loglevel error -re -f lavfi -i color=black:s=16x16:r=1 -f null -");
            Console.WriteLine(p.Id); Console.Out.Flush(); Thread.Sleep(60000); return 0;
        }
        int onlyAt = Array.IndexOf(args, "--only"); if (onlyAt >= 0 && onlyAt + 1 < args.Length) only = args[onlyAt + 1];
        try
        {
            foreach (var suite in TestKit.Discover()) if (suite.Flag == null || args.Contains(suite.Flag)) Case(suite.Name, suite.Run);
            var report = new { passed = true, checks = TestKit.Checks, results };
            if (only == null) File.WriteAllText(Path.Combine(TestKit.Root, "build", args.Contains("--soak") ? "soak-tests.json" : args.Contains("--busy") ? "hardware-switch-tests.json" : "media-tests.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine("ALL PASS; cases=" + results.Count + " assertions=" + TestKit.Checks); return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            try { File.WriteAllText(Path.Combine(TestKit.Root, "build", "media-tests-failure.txt"), ex.ToString()); } catch { }
            return 1;
        }
    }

    // Fake dshow camera: MediaTests.exe is passed as the capture "ffmpeg" executable.
    // Default devices (PWC_FAKE_DEVICES unset): @busy, @virtual ("OBS test"), @good ("USB test"), @hang.
    //   @busy           -> "Could not run graph"            @hang -> never produces output
    //   @good           -> busy at 160 px, works at other sizes (exercises auto fallback order)
    //   @stall          -> frames for PWC_FAKE_STALL_SECONDS (default 2), then alive without output
    //   @stall-dead     -> like @stall on its first open, "Could not run graph" on every later open
    //   @flaky          -> PWC_FAKE_FLAKY="frames:deaths" (default 45:5): dies after N frames, M times
    //   @virtual-strict, @strict -> "Could not set video options" when -video_size is requested
    //   @gate           -> "Could not run graph" while <PWC_FAKE_STATE>\blocked exists
    //   others          -> 30 fps of solid frames at the size requested by the scale= filter
    // PWC_FAKE_DEVICES="Name|Id;Name|Id" replaces the device list; PWC_FAKE_LOG receives one line per
    // launch ("<utc ticks> <args>"); PWC_FAKE_STATE is the directory for per-device counters.
    static int FakeCamera(string[] args)
    {
        string log = Environment.GetEnvironmentVariable("PWC_FAKE_LOG"), state = Environment.GetEnvironmentVariable("PWC_FAKE_STATE") ?? Path.GetTempPath();
        if (!string.IsNullOrEmpty(log)) FakeAppend(log, DateTime.UtcNow.Ticks + " " + string.Join(" ", args));
        if (args.Contains("-list_devices"))
        {
            string list = Environment.GetEnvironmentVariable("PWC_FAKE_DEVICES");
            if (string.IsNullOrEmpty(list)) list = "Busy camera|@busy;OBS test|@virtual;USB test|@good;OBS hang test|@hang";
            foreach (var entry in list.Split(';')) { var p = entry.Split('|'); Console.Error.WriteLine("\"" + p[0] + "\" (video)\nAlternative name \"" + p[1] + "\""); }
            return 1;
        }
        int at = Array.IndexOf(args, "-i");
        if (at < 0 || at + 1 >= args.Length || !args[at + 1].StartsWith("video=")) { Console.Error.WriteLine("fake camera: unsupported invocation"); return 1; }
        string id = args[at + 1].Substring(6); bool requested = args.Contains("-video_size");
        if (id == "@busy") { Console.Error.WriteLine("Could not run graph (device already in use)"); return 1; }
        if (id == "@hang") { Thread.Sleep(60000); return 1; }
        if ((id == "@virtual-strict" || id == "@strict") && requested) { Console.Error.WriteLine("[dshow @ 0000020f] Could not set video options\nvideo=" + id + ": I/O error"); return 1; }
        if (id == "@gate" && File.Exists(Path.Combine(state, "blocked"))) { Console.Error.WriteLine("Could not run graph (device already in use)"); return 1; }
        string marker = Path.Combine(state, "stall-dead.opened");
        if (id == "@stall-dead") { if (File.Exists(marker)) { Console.Error.WriteLine("Could not run graph (device already in use)"); return 1; } File.WriteAllText(marker, "1"); }
        string vf = args[Array.IndexOf(args, "-vf") + 1]; var m = System.Text.RegularExpressions.Regex.Match(vf, "scale=(\\d+):(\\d+)"); int w = int.Parse(m.Groups[1].Value);
        // Make the second physical device busy in auto order, but usable at requested 240 size.
        if (id == "@good" && w == 160) { Console.Error.WriteLine("Could not run graph (device already in use)"); return 1; }
        int frames = 1000; bool die = false; double stallAfter = double.MaxValue;
        if (id == "@stall" || id == "@stall-dead") stallAfter = double.Parse(Environment.GetEnvironmentVariable("PWC_FAKE_STALL_SECONDS") ?? "2", System.Globalization.CultureInfo.InvariantCulture);
        if (id == "@flaky")
        {
            var spec = (Environment.GetEnvironmentVariable("PWC_FAKE_FLAKY") ?? "45:5").Split(':'); string counter = Path.Combine(state, "flaky.deaths");
            int deaths = File.Exists(counter) ? int.Parse(File.ReadAllText(counter)) : 0;
            if (deaths < int.Parse(spec[1])) { frames = int.Parse(spec[0]); die = true; File.WriteAllText(counter, (deaths + 1).ToString()); }
        }
        var bytes = new byte[w * w * 4]; for (int i = 0; i < bytes.Length; i += 4) { bytes[i] = 230; bytes[i + 3] = 255; }
        try
        {
            var output = Console.OpenStandardOutput(); var clock = Stopwatch.StartNew();
            for (int i = 0; i < frames; i++)
            {
                if (clock.Elapsed.TotalSeconds >= stallAfter) { Thread.Sleep(60000); return 1; }
                bytes[4] = (byte)i; output.Write(bytes); output.Flush();
                int wait = (int)((i + 1) * 33.3 - clock.Elapsed.TotalMilliseconds); if (wait > 0) Thread.Sleep(wait);
            }
        }
        catch (IOException) { return 1; }
        if (die) { Console.Error.WriteLine("video=" + id + ": I/O error"); return 1; }
        return 0;
    }
    static void FakeAppend(string path, string line) { for (int i = 0; i < 50; i++) { try { File.AppendAllText(path, line + Environment.NewLine); return; } catch (IOException) { Thread.Sleep(5); } } }
}
