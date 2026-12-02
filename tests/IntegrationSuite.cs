using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using BepInEx.Configuration;
using PeakWebcam;
using PeakWebcam.Media;
using static TestKit;

// Integration: cross-module contracts that no single module's suite covers:
//  - the reflection contract with PEAK Director (another mod by the same author), checked exactly the way
//    that mod binds it, on the source-compiled types AND on the built PeakWebcam.dll;
//  - version identity (BuildInfo.Version == Plugin.Version == assembly version);
//  - the local stream lifecycle (soft switch, Stop rules, never reusing a stopped id);
//  - the wiring sender -> receiver -> FrameGate -> RemotePresence across a soft switch and a Stop;
//  - quality resolution into the MediaRequest (Auto tier / fixed presets / Custom).
static class IntegrationSuite
{
    public const string ExpectedVersion = "0.6.0";

    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("integration: PeakDirector reflection contract (source types and built DLL)", Contract);
        yield return new TestCase("integration: version identity (BuildInfo, Plugin, assembly, BepInPlugin)", Versions);
        yield return new TestCase("integration: stream lifecycle soft switch, stop rules, fresh ids", Lifecycle);
        yield return new TestCase("integration: soft switch keeps the remote, Stop ends it (sender->receiver->gate->presence)", SoftSwitchWire);
        yield return new TestCase("integration: quality resolution feeds the media request", QualityRequest);
    }

    static string PluginDll => Path.Combine(Root, "build", "plugin", "PeakWebcam.dll");

    // ------------------------------------------------------------------ PEAK Director contract

    static void Contract()
    {
        // 1. The types compiled into this test assembly from plugin\**.
        CheckContract(typeof(PeakWebcam.Plugin), "source");

        // 2. The DLL that ships. Loaded into a collectible context; its Unity/Photon references
        //    resolve from the default context (the same assemblies this test references).
        Check(File.Exists(PluginDll), "built plugin present at " + PluginDll + " (build plugin\\PeakWebcam.csproj first)");
        var context = new AssemblyLoadContext("peakwebcam-contract", isCollectible: true);
        try
        {
            var assembly = context.LoadFromAssemblyPath(PluginDll);
            Equal("PeakWebcam", assembly.GetName().Name, "assembly simple name");
            var plugin = assembly.GetType("PeakWebcam.Plugin", false);
            Check(plugin != null, "PeakWebcam.Plugin in the built DLL");
            CheckContract(plugin, "dll");
            byte[] bytes = File.ReadAllBytes(PluginDll);
            Check(Contains(bytes, Encoding.UTF8.GetBytes("black.peak.webcam")), "DLL keeps the byte string black.peak.webcam");
            Check(Contains(bytes, Encoding.Unicode.GetBytes("-peakWebcamAudit")), "DLL keeps the -peakWebcamAudit flag");
            Check(Contains(bytes, Encoding.Unicode.GetBytes("-peakWebcamRenderAudit")), "DLL keeps the -peakWebcamRenderAudit flag");
        }
        finally { context.Unload(); }
    }

    // Mirrors the way PEAK Director resolves these members by reflection.
    static void CheckContract(Type plugin, string where)
    {
        const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var instance = plugin.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Check(instance != null && instance.GetGetMethod(true).IsStatic && instance.PropertyType == plugin, where + ": static property Plugin.Instance of type Plugin");
        Check(instance.GetGetMethod(false) != null, where + ": Plugin.Instance getter is public");
        var runtimeProp = plugin.GetProperty("Runtime", Any);
        Check(runtimeProp != null && runtimeProp.GetGetMethod(true) != null, where + ": instance property Plugin.Runtime");
        var runtime = runtimeProp.PropertyType;
        Equal("PeakWebcam.WebcamRuntime", runtime.FullName, where + ": Runtime's property type is the runtime class");

        var remotes = runtime.GetField("remotes", Any);
        Check(remotes != null, where + ": private FIELD 'remotes' on the runtime");
        Check(remotes.IsPrivate && !remotes.IsStatic, where + ": 'remotes' is a private instance field");
        Check(typeof(IDictionary).IsAssignableFrom(remotes.FieldType), where + ": 'remotes' castable to non-generic IDictionary");
        Check(remotes.FieldType.IsGenericType && remotes.FieldType.GetGenericTypeDefinition() == typeof(Dictionary<,>), where + ": 'remotes' is a Dictionary<,>");
        var args = remotes.FieldType.GetGenericArguments();
        Check(args[0] == typeof(int), where + ": 'remotes' keyed by int actor");

        var remote = runtime.GetNestedType("Remote", BindingFlags.Public | BindingFlags.NonPublic);
        Check(remote != null, where + ": nested type Runtime.Remote");
        Check(args[1] == remote, where + ": 'remotes' values are Runtime.Remote");
        var texture = remote.GetField("Texture", Any);
        Check(texture != null, where + ": Remote has a FIELD (not a property) named Texture");
        Check(remote.GetProperty("Texture", Any) == null, where + ": Remote.Texture is not also a property");
        Equal("PeakWebcam.VideoTexture", texture.FieldType.FullName, where + ": Remote.Texture is a VideoTexture");
        var videoTexture = texture.FieldType.GetProperty("Texture", Any);
        Check(videoTexture != null && IsTexture(videoTexture.PropertyType), where + ": VideoTexture.Texture returns a UnityEngine.Texture");
        Equal("UnityEngine.Texture2D", videoTexture.PropertyType.FullName, where + ": VideoTexture.Texture is a Texture2D");

        PropertyInfo self = null;
        try { self = runtime.GetProperty("SelfPreview", Any); }
        catch (AmbiguousMatchException) { Check(false, where + ": SelfPreview must resolve to exactly one property"); }
        Check(self != null && self.GetGetMethod(true) != null && IsTexture(self.PropertyType), where + ": property SelfPreview returns a Texture");

        // PEAK Director's resolved flag.
        bool resolved = remotes != null && texture != null && videoTexture != null;
        Check(resolved, where + ": WebcamSource would resolve");

        // RuntimeAudit and PEAK Director tooling: members used by name.
        Check(plugin.GetField("Version", BindingFlags.Public | BindingFlags.Static)?.IsLiteral == true, where + ": Plugin.Version const");
        var panel = plugin.GetProperty("ScreenPanel", Any);
        Check(panel != null && panel.PropertyType.GetMethod("SetVisible", new[] { typeof(bool) }) != null, where + ": ScreenPanel.SetVisible(bool)");
        Check(panel.PropertyType.GetProperty("Visible") != null && panel.PropertyType.GetProperty("ScreenRect") != null, where + ": ScreenPanel.Visible/ScreenRect");
        var media = runtime.GetProperty("Media", Any);
        Check(media != null && media.PropertyType.GetProperty("State") != null && media.PropertyType.GetProperty("Stopped") != null, where + ": Runtime.Media.State/Stopped");
        var transport = runtime.GetProperty("Transport", Any);
        Check(transport != null && transport.PropertyType.GetProperty("PublishedStream") != null, where + ": Runtime.Transport.PublishedStream");
        Check(runtime.GetMethod("Apply", Type.EmptyTypes) != null && runtime.GetMethod("Shutdown", Type.EmptyTypes) != null
            && runtime.GetMethod("SetCamera", new[] { typeof(bool) }) != null, where + ": Runtime.Apply/Shutdown/SetCamera(bool)");
        Check(runtime.GetInterfaces().Any(i => i.FullName == "PeakWebcam.IWebcamUi"), where + ": runtime implements IWebcamUi");
    }

    static bool IsTexture(Type t)
    {
        for (; t != null; t = t.BaseType) if (t.FullName == "UnityEngine.Texture") return true;
        return false;
    }

    static bool Contains(byte[] haystack, byte[] needle)
    {
        for (int i = 0; i + needle.Length <= haystack.Length; i++)
        {
            int j = 0;
            while (j < needle.Length && haystack[i + j] == needle[j]) j++;
            if (j == needle.Length) return true;
        }
        return false;
    }

    // ------------------------------------------------------------------ versions

    static void Versions()
    {
        Equal(ExpectedVersion, BuildInfo.Version, "BuildInfo.Version");
        Equal(ExpectedVersion, PeakWebcam.Plugin.Version, "Plugin.Version (compiled branch)");
        // Both #if branches of Plugin.Version (Windows and LINUX_BRIDGE builds).
        string source = File.ReadAllText(Path.Combine(Root, "plugin", "Plugin.cs"));
        int branches = System.Text.RegularExpressions.Regex.Matches(source, "public const string Version\\s*=\\s*\"" + ExpectedVersion.Replace(".", "\\.") + "\"").Count;
        Equal(2, branches, "Plugin.Version is " + ExpectedVersion + " in both #if branches");
        Check(!System.Text.RegularExpressions.Regex.IsMatch(source, "public const string Version\\s*=\\s*\"(?!" + ExpectedVersion.Replace(".", "\\.") + "\")"), "no other Plugin.Version literal");
        string csproj = File.ReadAllText(Path.Combine(Root, "plugin", "PeakWebcam.csproj"));
        Check(csproj.Contains("<Version>" + ExpectedVersion + "</Version>"), "csproj <Version> " + ExpectedVersion);

        Check(File.Exists(PluginDll), "built plugin present");
        var name = AssemblyName.GetAssemblyName(PluginDll);
        Equal(new Version(ExpectedVersion + ".0"), name.Version, "built assembly version");
        var context = new AssemblyLoadContext("peakwebcam-version", isCollectible: true);
        try
        {
            var assembly = context.LoadFromAssemblyPath(PluginDll);
            var plugin = assembly.GetType("PeakWebcam.Plugin", true);
            Equal(ExpectedVersion, (string)plugin.GetField("Version", BindingFlags.Public | BindingFlags.Static).GetRawConstantValue(), "built Plugin.Version");
            var buildInfo = assembly.GetType("PeakWebcam.BuildInfo", true);
            Equal(ExpectedVersion, (string)buildInfo.GetField("Version", BindingFlags.Public | BindingFlags.Static).GetRawConstantValue(), "built BuildInfo.Version");
            var protocol = assembly.GetType("PeakWebcam.WebcamProtocol", true);
            Equal((byte)3, (byte)protocol.GetField("Version", BindingFlags.Public | BindingFlags.Static).GetRawConstantValue(), "built protocol 3");
            var attribute = plugin.GetCustomAttributesData().FirstOrDefault(a => a.AttributeType.FullName == "BepInEx.BepInPlugin");
            Check(attribute != null, "BepInPlugin attribute present");
            Equal("black.peak.webcam", (string)attribute.ConstructorArguments[0].Value, "BepInPlugin GUID");
            Equal(ExpectedVersion, (string)attribute.ConstructorArguments[2].Value, "BepInPlugin version");
            var info = assembly.GetCustomAttributesData().FirstOrDefault(a => a.AttributeType == typeof(AssemblyInformationalVersionAttribute) || a.AttributeType.FullName == typeof(AssemblyInformationalVersionAttribute).FullName);
            Check(info != null && ((string)info.ConstructorArguments[0].Value).StartsWith(ExpectedVersion, StringComparison.Ordinal), "informational version starts with " + ExpectedVersion);
        }
        finally { context.Unload(); }
    }

    // ------------------------------------------------------------------ stream lifecycle (pure)

    static void Lifecycle()
    {
        var l = new StreamLifecycle(1000);
        var ids = new List<long>();
        double t = 10;
        void Publish() { if (l.Outgoing > 0 && (ids.Count == 0 || ids[ids.Count - 1] != l.Outgoing)) ids.Add(l.Outgoing); }

        Equal(StreamAction.None, l.Update(t, false, false, "", false, false), "nothing wanted, nothing done");
        Check(!l.StopPending && l.Outgoing == 0, "idle: no stop, nothing published");

        Equal(StreamAction.Start, l.Update(t, true, true, "A", false, false), "camera on starts capture");
        long g1 = l.Generation;
        Check(!l.StopPending && l.Outgoing == g1 && g1 > 1000, "start publishes a fresh id without Stop");
        Publish();
        Equal(StreamAction.None, l.Update(t += .1, true, true, "A", false, true), "same key: nothing to do");
        Equal(StreamAction.None, l.Update(t += .1, true, true, "A", false, true), "still nothing");

        // Soft switch: any configuration change.
        Equal(StreamAction.Switch, l.Update(t += .1, true, true, "B", false, true), "config change is a switch");
        long g2 = l.Generation;
        Check(g2 > g1 && l.Outgoing == g2 && !l.StopPending, "soft switch: new id, published at once, NO Stop");
        Publish();

        // Retries keep publishing; a final error is tolerated for 5 s, then Stop + a new id (adopted).
        for (int i = 0; i < 49; i++) { Check(l.Update(t += .1, true, true, "B", false, false) == StreamAction.None && !l.StopPending && l.Outgoing == g2, "error < 5 s keeps the stream (receivers hold the picture)"); }
        var adopt = l.Update(t += .3, true, true, "B", false, false);
        Equal(StreamAction.Adopt, adopt, "final error for 5 s retires the id");
        Check(l.StopPending && l.StopReason == StreamLifecycle.ReasonFinalError && l.Outgoing == 0 && l.Generation > g2, "Stop sent, nothing published, new id requested");
        long g3 = l.Generation;
        Equal(StreamAction.None, l.Update(t += 1, true, true, "B", false, false), "no repeated Stop while still down");
        Check(!l.StopPending && l.Outgoing == 0, "still down: nothing published");
        l.Update(t += 1, true, true, "B", false, true);
        Check(l.Outgoing == g3 && !l.StopPending && g3 != g2, "recovery publishes the NEW id, never the stopped one");
        Publish();

        // Broadcast off (key changes too: MediaRequest.Broadcast) -> Stop; on again -> another new id.
        var off = l.Update(t += .1, true, false, "B-nobroadcast", false, true);
        Check(off == StreamAction.Switch && l.StopPending && l.StopReason == StreamLifecycle.ReasonBroadcastOff && l.Outgoing == 0, "broadcast off: Stop, capture keeps running");
        Equal(StreamAction.None, l.Update(t += .1, true, false, "B-nobroadcast", false, true), "broadcast stays off");
        Check(!l.StopPending, "Stop sent once");
        Check(l.Update(t += .1, true, true, "B", false, true) == StreamAction.Switch && l.Outgoing > g3 && !l.StopPending, "broadcast on: new id without Stop");
        Publish();

        // Broadcast off with an unchanged key (generic case): the id is still retired.
        long beforeRetire = l.Generation;
        l.Update(t += .1, true, false, "B", false, true);
        Check(l.StopPending && l.Outgoing == 0 && l.Generation == beforeRetire, "broadcast off with same key: Stop");
        Equal(StreamAction.Adopt, l.Update(t += .1, true, true, "B", false, true), "broadcast back: the stopped id is replaced");
        Check(l.Outgoing > beforeRetire && !l.StopPending, "fresh id after a Stop even with an unchanged key");
        Publish();

        // Forced restart (RetryCamera while running) is a soft switch too.
        long beforeForce = l.Generation;
        Check(l.Update(t += .1, true, true, "B", true, true) == StreamAction.Switch && l.Outgoing > beforeForce && !l.StopPending, "forced restart: new id, no Stop");
        Publish();

        // Camera OFF -> Stop; ON -> new id.
        Equal(StreamAction.Stop, l.Update(t += .1, false, false, "B", false, true), "camera off stops capture");
        Check(l.StopPending && l.StopReason == StreamLifecycle.ReasonOff && l.Outgoing == 0 && !l.Active, "off: Stop, nothing published");
        Equal(StreamAction.None, l.Update(t += .1, false, false, "B", false, false), "off stays off");
        long beforeOn = l.Generation;
        Equal(StreamAction.Start, l.Update(t += .1, true, true, "B", false, false), "on again starts");
        Check(l.Outgoing > beforeOn && !l.StopPending, "camera on after off: fresh id");
        Publish();

        // Halt (SetCamera(false)/Shutdown already stopped everything).
        l.Halt(); Check(!l.Active && l.Outgoing == 0, "halt clears");
        Equal(StreamAction.Start, l.Update(t += .1, true, true, "B", false, false), "start after halt");
        Publish();

        // Preview only: capture without broadcast, no Stop when nothing was published.
        var p = new StreamLifecycle(5);
        Equal(StreamAction.Start, p.Update(1, true, false, "P", false, false), "preview-only starts capture");
        Check(p.Outgoing == 0 && !p.StopPending, "preview-only publishes nothing");
        for (int i = 0; i < 80; i++) p.Update(1 + i * .1, true, false, "P", false, false);
        Check(!p.StopPending && p.Outgoing == 0, "no final-error Stop when nothing is broadcast");

        Check(ids.Distinct().Count() == ids.Count, "every published id is unique: " + string.Join(",", ids));
        for (int i = 1; i < ids.Count; i++) Check(ids[i] > ids[i - 1], "published ids only grow");
    }

    // ------------------------------------------------------------------ wire level (pure)

    sealed class Wire : IVideoLink
    {
        public readonly List<byte[]> Packets = new List<byte[]>();
        public bool Ready => true;
        public int QueuedOutgoing => 0;
        public int QueuedVideo => -1;
        public int ServerTime => 0;
        public bool Send(byte[] packet, int length, int[] targets, bool dedicated, bool reliable)
        { var copy = new byte[length]; Buffer.BlockCopy(packet, 0, copy, 0, length); Packets.Add(copy); return true; }
    }

    // The runtime's receive wiring (OnFrame + Remotes) for one remote, without Unity.
    sealed class Viewer
    {
        public readonly PresenceClock Clock = new PresenceClock();
        public readonly FrameGate Gate = new FrameGate();
        public RemotePresence Presence;
        public int Restarts, Fed, Ended;
        public bool HasRemote => Presence != null;
        public void OnFrame(EncodedFrame f)
        {
            if (Presence == null) Presence = new RemotePresence(Clock);
            Presence.Activity();
            long before = Gate.Stream;
            var d = Gate.Accept(f.Stream, f.Sequence, f.Keyframe);
            if (d == FrameDecision.Skip) return;
            if (d == FrameDecision.Restart) { Presence.StreamStarted(f.Stream); if (f.Stream != before) Restarts++; if (!f.Keyframe) return; }
            Fed++; Presence.Fed(f.Keyframe, f.SourceStale);
            Presence.Decoded(f.Stream);   // stand-in for a decoder that decodes every fed frame
        }
        public void OnEnded() { if (Presence != null) { Presence.End(); Ended++; Presence = null; } }
    }

    static void SoftSwitchWire()
    {
        const int Sender = 1, Receiver = 2;
        var wire = new Wire(); var txStats = new TransportStats();
        var tx = new VideoSender(wire, txStats);
        var rx = new VideoReceiver(new Wire(), new TransportStats());
        var viewer = new Viewer();
        rx.Frame += (actor, f) => viewer.OnFrame(f);
        rx.Ended += actor => viewer.OnEnded();
        rx.SetWatch(new[] { Sender }, 0);
        tx.SetRecipients(new[] { new VideoTarget(Receiver, false) });
        var life = new StreamLifecycle(500);
        double t = 100; uint seq = 0; long advertised = 0;

        void Step(bool wantCapture, bool wantBroadcast, string key, bool publishing, bool produce)
        {
            var action = life.Update(t, wantCapture, wantBroadcast, key, false, publishing);
            if (life.StopPending && tx.Stream > 0) { tx.SendControl(WebcamProtocol.Stop, tx.Stream, 0, new[] { new VideoTarget(Receiver, false) }); txStats.StopsSent++; }
            if (action == StreamAction.Start || action == StreamAction.Switch || action == StreamAction.Adopt) seq = 0;
            tx.SetStream(life.Outgoing); advertised = life.Outgoing;
            if (produce && life.Outgoing > 0) { seq++; tx.Offer(Sample(life.Outgoing, seq, seq % 10 == 1 ? 3000 : 900, seq % 10 == 1), t); }
            tx.Pump(t, default);
            foreach (var packet in wire.Packets) { Check(WebcamProtocol.Parse(packet, out var c), "packet parses"); rx.OnPacket(Sender, c, 3, advertised, false, t, 0); }
            wire.Packets.Clear();
            rx.UpdatePeer(Sender, 3, advertised, false, t);
            rx.Tick(t);
            viewer.Clock.Advance(t, false);
            viewer.Presence?.Update(advertised, false);
            t += 1 / 15.0;
        }

        for (int i = 0; i < 60; i++) Step(true, true, "A", true, true);
        Check(viewer.HasRemote && viewer.Presence.State == RemoteState.Live, "remote live on stream A");
        long first = viewer.Presence.Stream;

        // Soft switch: the sender pauses ~1 s for the camera reopen, then the new id flows.
        Step(true, true, "B", true, false);
        long second = life.Outgoing;
        Check(second > first && txStats.StopsSent == 0, "switch published a new id without Stop");
        bool everHidden = false, sawSwitching = false;
        for (int i = 0; i < 15; i++) { Step(true, true, "B", true, false); everHidden |= !viewer.HasRemote || !viewer.Presence.Visible; }
        for (int i = 0; i < 45; i++)
        {
            Step(true, true, "B", true, true);
            if (viewer.HasRemote && viewer.Presence.State == RemoteState.Switching) sawSwitching = true;
            everHidden |= !viewer.HasRemote || !viewer.Presence.Visible && viewer.Presence.State != RemoteState.Switching;
        }
        Check(viewer.Ended == 0, "soft switch never ends the remote (no Stop, PeakDirector keeps the texture)");
        Check(!everHidden, "the picture stays visible (frozen/switching) through the switch");
        Check(sawSwitching || viewer.Presence.State == RemoteState.Live, "presence passed through the switch");
        Check(viewer.Presence.State == RemoteState.Live && viewer.Presence.PictureStream == second, "live on the new stream");
        Equal(1, viewer.Restarts - 1, "exactly one stream restart after the first");

        // Camera OFF: Stop on the wire, remote ended at once (privacy).
        Step(false, false, "B", false, false);
        Check(txStats.StopsSent == 1, "OFF sends exactly one Stop");
        Check(viewer.Ended == 1 && !viewer.HasRemote, "Stop ends the remote immediately");

        // Camera ON: a fresh id is accepted again (Stop is final only for its id).
        for (int i = 0; i < 30; i++) Step(true, true, "B", true, true);
        Check(life.Outgoing > second, "new id after OFF");
        Check(viewer.HasRemote && viewer.Presence.State == RemoteState.Live && viewer.Presence.Stream == life.Outgoing, "receiver accepts the new id after a Stop");
    }

    // ------------------------------------------------------------------ quality resolution

    static void QualityRequest()
    {
        string path = Path.Combine(Path.GetTempPath(), "pwc-integration-" + Guid.NewGuid().ToString("N") + ".cfg");
        try
        {
            var s = new WebcamSettings(new ConfigFile(path, false));
            Equal(QualityPreset.Auto, s.Preset.Value, "fresh install defaults to Auto");
            var tiers = new QualityTiers();
            tiers.Reset(12);
            var v = WebcamRuntime.ResolveQuality(s, tiers, out QualityPreset tier);
            Check(tier == QualityPreset.LowBandwidth && v.Size == 160 && v.Fps == 10 && v.Kbps == 120, "Auto with 12 viewers -> LowBandwidth");
            var auto12 = WebcamRuntime.ComposeRequest(s, "ffmpeg.exe", v, false, null);
            Check(auto12.Size == 160 && auto12.Fps == 10 && auto12.Bitrate == 120 && auto12.Broadcast, "Auto tier overrides Size/Fps/Bitrate");
            tiers.Reset(2);
            var auto2 = WebcamRuntime.ComposeRequest(s, "ffmpeg.exe", WebcamRuntime.ResolveQuality(s, tiers, out tier), false, null);
            Check(tier == QualityPreset.Quality && auto2.Size == 360 && auto2.Bitrate == 450, "Auto with 2 viewers -> Quality");
            Check(auto2.Key != auto12.Key, "a tier change changes the media key (soft switch)");

            s.Preset.Value = QualityPreset.Group; s.Size.Value = 480; s.SendFps.Value = 20; s.BitrateKbps.Value = 600;
            v = WebcamRuntime.ResolveQuality(s, tiers, out tier);
            Check(tier == QualityPreset.Group && v.Size == 240 && v.Fps == 10 && v.Kbps == 150, "fixed preset uses the table, not stale entries");

            s.Preset.Value = QualityPreset.Custom; s.Size.Value = 301; s.SendFps.Value = 12; s.BitrateKbps.Value = 250;
            v = WebcamRuntime.ResolveQuality(s, tiers, out tier);
            Check(tier == QualityPreset.Custom && v.Size == 300 && v.Fps == 12 && v.Kbps == 250, "Custom uses the entries (even size)");

            var live = WebcamRuntime.ComposeRequest(s, "ffmpeg.exe", v, false, null);
            var preview = WebcamRuntime.ComposeRequest(s, "ffmpeg.exe", v, true, null);
            Check(live.Broadcast && !preview.Broadcast && live.Key != preview.Key, "preview-only never encodes or sends");
            string before = live.Key;
            s.HudMode.Value = HudMode.Always; s.LastTab.Value = 3; s.DisplaySize.Value = 1.3f; s.MaxRemote.Value = 8;
            Equal(before, WebcamRuntime.ComposeRequest(s, "ffmpeg.exe", WebcamRuntime.ResolveQuality(s, tiers, out tier), false, null).Key, "UI/display settings do not restart the camera");
            s.Mirror.Value = !s.Mirror.Value;
            Check(before != WebcamRuntime.ComposeRequest(s, "ffmpeg.exe", WebcamRuntime.ResolveQuality(s, tiers, out tier), false, null).Key, "mirror is part of the stream config");
        }
        finally { try { File.Delete(path); } catch { } }
    }
}
