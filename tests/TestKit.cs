using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using PeakWebcam.Media;

// Shared helpers for test suites. A suite is any static class in this assembly with
//   public static IEnumerable<TestCase> Cases()
// Program discovers suites by reflection, so a new tests\*.cs file needs no wiring.
// Run a subset with:  MediaTests.exe --only "<substring of case name>"
public sealed class TestCase
{
    public readonly string Name;
    public readonly Action Run;
    // null = always runs; otherwise the case runs only when this flag (e.g. "--load") is passed.
    public readonly string Flag;
    public TestCase(string name, Action run, string flag = null) { Name = name; Run = run; Flag = flag; }
}

public static class TestKit
{
    static int checks;
    public static int Checks => checks;
    // The game folder comes from the build (Directory.Build.props: PeakGameDir).
    public static readonly string GameDir = System.Linq.Enumerable.First(System.Reflection.CustomAttributeExtensions.GetCustomAttributes<System.Reflection.AssemblyMetadataAttribute>(typeof(TestKit).Assembly), a => a.Key == "PeakGameDir").Value;
    public static readonly string Ffmpeg = Path.Combine(GameDir, @"BepInEx\plugins\PeakWebcam\ffmpeg.exe");
    public static readonly string Root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", ".."));
    public static string SelfExe => Environment.ProcessPath;

    public static void Check(bool ok, string message) { Interlocked.Increment(ref checks); if (!ok) throw new Exception(message); }
    public static void Equal<T>(T expected, T actual, string message)
    {
        Interlocked.Increment(ref checks);
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception(message + " (expected " + expected + ", got " + actual + ")");
    }
    public static void Until(Func<bool> condition, double seconds, string message)
    {
        double end = MediaClock.Now + seconds;
        while (MediaClock.Now < end) { if (condition()) { Interlocked.Increment(ref checks); return; } Thread.Sleep(10); }
        Check(false, message);
    }
    public static void Throws<TException>(Action action, string message) where TException : Exception
    {
        try { action(); } catch (TException) { Interlocked.Increment(ref checks); return; }
        Check(false, message);
    }

    // Synthetic access unit: AUD + SPS + PPS + IDR slice when key, AUD + non-IDR slice otherwise.
    public static EncodedFrame Sample(long stream, uint id, int length = 3500, bool key = true)
    {
        var data = new byte[length]; new Random((int)id).NextBytes(data);
        if (key) Array.Copy(new byte[] { 0, 0, 0, 1, 9, 0, 0, 0, 1, 0x67, 0, 0, 0, 1, 0x68, 0, 0, 0, 1, 0x65 }, data, 20);
        else Array.Copy(new byte[] { 0, 0, 0, 1, 9, 0, 0, 0, 1, 0x61 }, data, 10);
        return new EncodedFrame(data, 240, 240, 10, stream, id, key);
    }

    public static IEnumerable<TestCase> Discover()
    {
        foreach (var type in typeof(TestKit).Assembly.GetTypes().OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            if (!type.IsAbstract || !type.IsSealed) continue; // static classes only
            var method = type.GetMethod("Cases", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
            if (method == null || !typeof(IEnumerable<TestCase>).IsAssignableFrom(method.ReturnType)) continue;
            foreach (var c in (IEnumerable<TestCase>)method.Invoke(null, null)) yield return c;
        }
    }
}
