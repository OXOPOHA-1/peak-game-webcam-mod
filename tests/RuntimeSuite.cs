using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using PeakWebcam;
using static TestKit;

// Runtime-side pure logic: watch membership, presence, quality tiers, prefs, diagnostics.
static class RuntimeSuite
{
    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("distance membership keeps decoders through range flicker", Membership);
        yield return new TestCase("watch cap has rank hysteresis", RankHysteresis);
        yield return new TestCase("watch membership freezes while paused", WatchFreeze);
        yield return new TestCase("presence holds the picture and hides on stop", PresenceHold);
        yield return new TestCase("presence switch keeps the old picture until the new stream decodes", PresenceSwitch);
        yield return new TestCase("presence watchdogs, paused clock and metrics", PresenceWatchdogs);
        yield return new TestCase("quality tiers and fan-out", QualityTierCases);
        yield return new TestCase("player prefs persist by UserId", PlayerPrefs);
        yield return new TestCase("diagnostics windows cover every frame", DiagnosticsMath);
        yield return new TestCase("session log writes in the background and flushes on close", SessionLogWriter);
    }

    static void Membership()
    {
        var watch = new WatchGate(10);
        var list = new List<Candidate> { new Candidate(1, 100), new Candidate(2, 400), new Candidate(3, 2500) };
        var first = watch.Select(list, 0, 625, 16);
        Check(first.Length == 2 && first[0] == 1 && first[1] == 2, "radius selects the nearest candidates");
        // Player 2 walks over the boundary: membership must survive the crossing.
        var flicker = new List<Candidate> { new Candidate(1, 100), new Candidate(2, 700) };
        var second = watch.Select(flicker, .5, 625, 16);
        Check(second.Length == 2 && Array.IndexOf(second, 2) >= 0, "grace keeps the peer subscribed");
        var far = new List<Candidate> { new Candidate(1, 100) };
        Check(watch.Select(far, 5, 625, 16).Length == 2, "grace still active at 5 s");
        var after = watch.Select(far, 20, 625, 16);
        Check(after.Length == 1 && Array.IndexOf(after, 2) < 0, "released after the grace period");
        Check(watch.Select(far, 40, 625, 16).Length == 1, "tracked count drops to released peers");
        Check(watch.Select(null, 60, 625, 16).Length == 0, "no candidates releases everyone");
        // A bounded decoder budget still wins over distance order and never flickers.
        var many = new List<Candidate>(); for (int i = 1; i <= 20; i++) many.Add(new Candidate(i, i * 10));
        for (int round = 0; round < 5; round++) Check(watch.Select(many, round, 100000, 3).Length == 3, "max remote respected");
    }

    static List<Candidate> Metres(params (int actor, float metres)[] items) => items.Select(i => new Candidate(i.actor, i.metres * i.metres)).ToList();
    const double Radius2 = 250.0 * 250.0;

    static void RankHysteresis()
    {
        var watch = new WatchGate(10);
        // 9 mod peers in range, cap 8: actors 8 and 9 trade 8th/9th place every scan.
        List<Candidate> Scene(double t, float nine)
        {
            var list = new List<Candidate>();
            for (int a = 1; a <= 7; a++) list.Add(new Candidate(a, (a * 10f) * (a * 10f)));
            bool flip = ((int)Math.Round(t / .5)) % 2 == 1;
            float eight = flip ? 81 : 80;
            if (nine < 0) nine = flip ? 80 : 81;
            list.Add(new Candidate(8, eight * eight)); list.Add(new Candidate(9, nine * nine));
            return list;
        }
        var start = watch.Select(Scene(0, -1), 0, Radius2, 8);
        Check(start.SequenceEqual(new[] { 1, 2, 3, 4, 5, 6, 7, 8 }), "nearest eight admitted");
        for (double t = .5; t <= 30; t += .5)
        {
            var now = watch.Select(Scene(t, -1), t, Radius2, 8);
            Check(ReferenceEquals(now, start), "rank swaps never change membership (t=" + t + ")");
        }
        // A challenger that is clearly closer (30 %) must hold that for 5 s before it replaces the farthest.
        double began = 30.5;
        for (double t = began; t < began + 5 - .01; t += .5)
            Check(!watch.Select(Scene(t, 56), t, Radius2, 8).Contains(9), "challenger waits for 5 s (t=" + t + ")");
        var swapped = watch.Select(Scene(began + 5, 56), began + 5, Radius2, 8);
        Check(swapped.Contains(9) && !swapped.Contains(8) && swapped.Length == 8, "challenger replaces the farthest incumbent after 5 s");

        // Advantage must be continuous: an interrupted challenger restarts its 5 s.
        var gate = new WatchGate(10);
        gate.Select(Metres((1, 10), (2, 100), (3, 120)), 0, Radius2, 2);
        for (int i = 1; i <= 20; i++)
        {
            double t = i * .5;
            float three = i % 8 == 0 ? 95 : 50;   // every 4 s the advantage disappears for one scan
            Check(!gate.Select(Metres((1, 10), (2, 100), (3, three)), t, Radius2, 2).Contains(3), "interrupted challenger never swaps (t=" + t + ")");
        }
        // Too small an advantage (< 20 %, or < 10 m) never swaps.
        var near = new WatchGate(10);
        near.Select(Metres((1, 10), (2, 30), (3, 40)), 0, Radius2, 2);
        for (int i = 1; i <= 30; i++) Check(!near.Select(Metres((1, 10), (2, 30), (3, 22)), i * .5, Radius2, 2).Contains(3), "8 m closer is not enough");
        // An unplaced incumbent (no Character yet) keeps its slot and is never challenged.
        var load = new WatchGate(10);
        load.Select(Metres((1, 10), (2, 200)), 0, Radius2, 2);
        for (int i = 1; i <= 60; i++)
        {
            var c = Metres((1, 10), (3, 5)); c.Add(Candidate.Unplaced(2));
            var set = load.Select(c, i * .5, Radius2, 2);
            Check(set.Contains(2) && !set.Contains(3), "unplaced incumbent holds its slot (t=" + (i * .5) + ")");
        }
        Check(!load.Select(new List<Candidate> { Candidate.Unplaced(7) }, 31, Radius2, 4).Contains(7), "unplaced peers are never admitted");
        // Lowering the cap evicts the farthest first.
        var cap = new WatchGate(10);
        cap.Select(Metres((1, 10), (2, 20), (3, 30), (4, 40)), 0, Radius2, 4);
        Check(cap.Select(Metres((1, 10), (2, 20), (3, 30), (4, 40)), .5, Radius2, 2).SequenceEqual(new[] { 1, 2 }), "cap decrease keeps the nearest");
        // An absent incumbent (left the candidate list, still in grace) can be replaced by a waiting challenger.
        var absent = new WatchGate(10);
        absent.Select(Metres((1, 10), (2, 20)), 0, Radius2, 2);
        for (double t = .5; t < 5; t += .5) Check(absent.Select(Metres((1, 10), (3, 30)), t, Radius2, 2).Contains(2), "absent incumbent kept during the challenge");
        Check(absent.Select(Metres((1, 10), (3, 30)), 5.5, Radius2, 2).SequenceEqual(new[] { 1, 3 }), "challenger takes an absent incumbent's slot after 5 s");
    }

    static void WatchFreeze()
    {
        var watch = new WatchGate(10);
        var set = watch.Select(Metres((1, 10), (2, 20)), 0, Radius2, 8);
        Check(set.SequenceEqual(new[] { 1, 2 }), "two members");
        watch.Freeze(true);
        for (double t = .5; t <= 60; t += .5)
        {
            var frozen = watch.Select(null, t, Radius2, 8);
            Check(ReferenceEquals(frozen, set), "frozen membership returns the previous set (t=" + t + ")");
        }
        watch.Freeze(false);
        Check(watch.Select(null, 60.5, Radius2, 8).SequenceEqual(new[] { 1, 2 }), "no aging while frozen: grace resumes where it stopped");
        Check(watch.Select(null, 69, Radius2, 8).Length == 2, "grace still running after the freeze");
        Check(watch.Select(null, 71, Radius2, 8).Length == 0, "grace expires 10 s of unfrozen time after the last sighting");
        // Freeze and unfreeze between two scans: that interval does not age either.
        var quick = new WatchGate(10);
        quick.Select(Metres((5, 10)), 0, Radius2, 8);
        quick.Freeze(true); quick.Freeze(false);
        Check(quick.Select(null, 30, Radius2, 8).SequenceEqual(new[] { 5 }), "a freeze toggled between scans also stops aging");
        Check(quick.Select(null, 41, Radius2, 8).Length == 0, "and aging resumes afterwards");
    }

    sealed class Sim
    {
        public readonly PresenceClock Clock = new PresenceClock();
        public double Wall = 1000;
        public Sim() { Clock.Advance(Wall, false); }
        // Steps the clock in 0.1 s frames, calling Update each frame; optionally feeds and decodes.
        public int Run(RemotePresence p, double seconds, long advertised, long decodeStream = 0, bool paused = false, bool stale = false, bool keyFirst = false, bool unhealthy = false)
        {
            int resets = 0; int steps = (int)Math.Round(seconds / .1);
            for (int i = 0; i < steps; i++)
            {
                Wall += .1; Clock.Advance(Wall, paused);
                if (decodeStream != 0) { p.Activity(); p.Fed(keyFirst && i == 0, stale); p.Decoded(decodeStream); }
                if (p.Update(advertised, unhealthy && i == 0) == PresenceAction.SoftReset) resets++;
            }
            return resets;
        }
    }

    static void PresenceHold()
    {
        var sim = new Sim(); var p = new RemotePresence(sim.Clock);
        Equal(RemoteState.Connecting, p.State, "a new remote is connecting");
        Check(!p.Visible, "connecting is hidden");
        p.StreamStarted(7);
        Equal(RemoteState.Connecting, p.State, "first stream without a picture stays connecting");
        sim.Run(p, 3, 7, decodeStream: 7, keyFirst: true);
        Equal(RemoteState.Live, p.State, "decoded frames make it live");
        Check(p.Visible && p.Brightness == 1f, "live is visible at full brightness");
        Equal(0L, p.Freezes, "steady decoding is no freeze");
        // 5 s gap with the sender still advertising: frozen, visible, dimmed.
        sim.Run(p, 1.9, 7);
        Equal(RemoteState.Live, p.State, "under 2 s without a picture is still live");
        sim.Run(p, 3.1, 7);
        Equal(RemoteState.Frozen, p.State, "gap 5 s -> frozen");
        Check(p.Visible && Math.Abs(p.Brightness - RemotePresence.DimBrightness) < 1e-6, "frozen keeps the picture visible and dimmed");
        Equal(1L, p.Freezes, "one gap counts one freeze");
        sim.Run(p, 1, 7, decodeStream: 7);
        Equal(RemoteState.Live, p.State, "new pictures resume live");
        Check(p.Brightness == 1f, "brightness restored");
        // 13 s gap: hidden after 12 s.
        double hiddenBefore = p.HiddenSeconds;
        sim.Run(p, 11.9, 7);
        Equal(RemoteState.Frozen, p.State, "still frozen at 11.9 s");
        sim.Run(p, 1.1, 7);
        Equal(RemoteState.Stalled, p.State, "13 s gap -> stalled");
        Check(!p.Visible, "stalled is hidden");
        Check(Math.Abs(p.HiddenSeconds - hiddenBefore - 1) < .25, "hidden seconds count the stalled time: " + (p.HiddenSeconds - hiddenBefore));
        sim.Run(p, .5, 7, decodeStream: 7);
        Equal(RemoteState.Live, p.State, "a stalled remote recovers on the next decoded frame");
        // The sender stops advertising (0) without a Stop yet: a gap is not held.
        sim.Run(p, 2.1, 0);
        Equal(RemoteState.Stalled, p.State, "no advertised stream -> no frozen hold");
        sim.Run(p, .3, 7, decodeStream: 7);
        // Stop / mute / leave: ended at once, terminal.
        p.End();
        Equal(RemoteState.Ended, p.State, "stop ends immediately");
        Check(!p.Visible && p.Ended, "ended is hidden");
        Check(p.Update(7, true) == PresenceAction.None, "ended never asks for a reset");
        p.Decoded(7); p.StreamStarted(9);
        Equal(RemoteState.Ended, p.State, "nothing revives an ended remote");
        // A subscribed remote that never decodes stalls after 12 s and stays hidden throughout.
        var never = new RemotePresence(sim.Clock); never.StreamStarted(3);
        sim.Run(never, 11.9, 3);
        Equal(RemoteState.Connecting, never.State, "connecting until 12 s");
        sim.Run(never, .2, 3);
        Equal(RemoteState.Stalled, never.State, "connecting -> stalled after 12 s without a picture");
        // Source-stale frames (sender repeating its last camera frame) are shown dimmed.
        var stale = new RemotePresence(sim.Clock); stale.StreamStarted(4);
        sim.Run(stale, 1, 4, decodeStream: 4, stale: true);
        Check(stale.State == RemoteState.Live && Math.Abs(stale.Brightness - RemotePresence.DimBrightness) < 1e-6, "source-stale dims a live picture");
    }

    static void PresenceSwitch()
    {
        var sim = new Sim(); var p = new RemotePresence(sim.Clock);
        p.StreamStarted(10); sim.Run(p, 1, 10, decodeStream: 10);
        Equal(RemoteState.Live, p.State, "live on stream 10");
        p.StreamStarted(11);
        Equal(RemoteState.Switching, p.State, "new stream id while showing a picture -> switching");
        Check(p.Visible && p.Brightness == 1f, "old picture stays visible, not yet dimmed");
        sim.Run(p, 3, 11);
        Equal(RemoteState.Switching, p.State, "still switching after 3 s");
        Check(p.Visible && Math.Abs(p.Brightness - RemotePresence.DimBrightness) < 1e-6, "after 2 s the held picture gets the frozen look");
        p.Decoded(10);
        Equal(RemoteState.Switching, p.State, "a late frame of the old stream does not end the switch");
        Equal(10L, p.PictureStream, "picture still from the old stream");
        p.Decoded(11);
        Equal(RemoteState.Live, p.State, "first decode of the new stream -> live");
        Equal(11L, p.PictureStream, "picture now from the new stream");
        Equal(0L, p.Freezes, "a soft switch is not counted as a freeze");
        // A switch whose new stream never decodes is held at most 10 s.
        p.StreamStarted(12);
        sim.Run(p, 9.9, 12);
        Equal(RemoteState.Switching, p.State, "held until 10 s");
        sim.Run(p, .2, 12);
        Equal(RemoteState.Stalled, p.State, "switch longer than 10 s -> stalled");
        // A stalled (hidden) picture must not come back on screen because a new stream starts.
        p.StreamStarted(13);
        Equal(RemoteState.Connecting, p.State, "new stream after a stall connects without resurrecting the old picture");
        Check(!p.Visible, "hidden while connecting");
        sim.Run(p, .5, 13, decodeStream: 13);
        Equal(RemoteState.Live, p.State, "and goes live on its first decode");
        // The same id again (renumbered restart inside one stream) is not a switch.
        p.StreamStarted(13);
        Equal(RemoteState.Live, p.State, "same stream id is not a switch");
    }

    static void PresenceWatchdogs()
    {
        var sim = new Sim(); var p = new RemotePresence(sim.Clock);
        p.StreamStarted(5);
        // A keyframe goes into the decoder but nothing comes out: one SoftReset after 3 s.
        p.Activity(); p.Fed(true, false);
        int resets = sim.Run(p, 2.9, 5);
        Equal(0, resets, "no reset before 3 s");
        resets = sim.Run(p, .3, 5);
        Equal(1, resets, "keyframe watchdog fires once after 3 s");
        Equal(1L, p.Watchdogs, "watchdog counted");
        Equal(0, sim.Run(p, 5, 5), "watchdog does not repeat without a new keyframe");
        // A healthy decoder clears the watchdog.
        p.Fed(true, false); sim.Run(p, .2, 5); p.Decoded(5);
        Equal(0, sim.Run(p, 4, 5), "a decoded frame disarms the watchdog");
        // Unhealthy decoder: SoftReset plus a 0.5 s rebuild cooldown.
        Equal(1, sim.Run(p, .1, 5, unhealthy: true), "unhealthy decoder -> soft reset");
        Check(!p.DecoderAllowed, "cooldown blocks an immediate rebuild");
        sim.Run(p, .6, 5);
        Check(p.DecoderAllowed, "rebuild allowed after 0.5 s");
        Equal(1L, p.DecoderLosses, "decoder loss counted");

        // Paused clock (message queue stopped): no aging at all.
        var live = new RemotePresence(sim.Clock); live.StreamStarted(6);
        sim.Run(live, 1, 6, decodeStream: 6);
        live.Fed(true, false);
        double hidden = live.HiddenSeconds;
        Equal(0, sim.Run(live, 60, 6, paused: true), "no watchdog while paused");
        Equal(RemoteState.Live, live.State, "60 s paused keeps the remote live");
        Check(live.HiddenSeconds == hidden, "paused time is not hidden time");
        // One huge frame (scene load blocking the main thread) ages at most one second.
        sim.Run(live, .1, 6);
        Equal(RemoteState.Live, live.State, "the first frame after a pause does not age");
        sim.Wall += 30; sim.Clock.Advance(sim.Wall, false); live.Update(6, false);
        Equal(RemoteState.Live, live.State, "a 30 s frame counts as 1 s");
        sim.Run(live, 1.1, 6);
        Equal(RemoteState.Frozen, live.State, "aging resumes normally afterwards");

        // Freezes per minute: three 1 s gaps -> 3, forgotten a minute later.
        var f = new RemotePresence(sim.Clock); f.StreamStarted(7);
        for (int i = 0; i < 3; i++) { sim.Run(f, 2, 7, decodeStream: 7); sim.Run(f, 1, 7); }
        sim.Run(f, .2, 7, decodeStream: 7);
        Equal(3, f.FreezesPerMinute, "three short freezes in a minute");
        Equal(3L, f.Freezes, "total freezes");
        sim.Run(f, 61, 7, decodeStream: 7);
        Equal(0, f.FreezesPerMinute, "freeze rate is a sliding minute");
        Check(f.HiddenSeconds == 0, "a remote that never hid has no hidden seconds");
    }

    static void QualityTierCases()
    {
        Equal(QualityPreset.Quality, QualityTiers.TierFor(0), "alone -> quality");
        Equal(QualityPreset.Quality, QualityTiers.TierFor(2), "R=2 -> quality");
        Equal(QualityPreset.Standard, QualityTiers.TierFor(3), "R=3 -> standard");
        Equal(QualityPreset.Standard, QualityTiers.TierFor(4), "R=4 -> standard");
        Equal(QualityPreset.Group, QualityTiers.TierFor(5), "R=5 -> group (P-frame parity costs fan-out)");
        Equal(QualityPreset.Group, QualityTiers.TierFor(6), "R=6 -> group");
        Equal(QualityPreset.Group, QualityTiers.TierFor(8), "R=8 -> group");
        Equal(QualityPreset.LowBandwidth, QualityTiers.TierFor(9), "R=9 -> low bandwidth");
        Equal(QualityPreset.LowBandwidth, QualityTiers.TierFor(10), "R=10 -> low bandwidth");
        Equal(QualityPreset.LowBandwidth, QualityTiers.TierFor(12), "R=12 -> low bandwidth");

        var q = new QualityTiers();
        Equal(QualityPreset.Standard, q.Tier, "starts at the product default tier");
        Check(!q.Update(0, QualityPreset.Auto, 2, false), "no instant change");
        Check(!q.Update(29.9, QualityPreset.Auto, 2, false), "not before 30 s of stability");
        Check(q.Update(30, QualityPreset.Auto, 2, false), "changes after 30 s across the boundary");
        Equal(QualityPreset.Quality, q.Tier, "R=2 -> quality");
        Equal(QualityPreset.Quality, q.Resolve(QualityPreset.Auto), "Auto resolves to the tier");
        // Next boundary crossing: stable after 30 s, but the 120 s spacing still holds it back.
        for (double t = 31; t < 150; t += 1) Check(!q.Update(t, QualityPreset.Auto, 8, false), "min interval holds the change (t=" + t + ")");
        Check(q.Update(150, QualityPreset.Auto, 8, false), "changes once 120 s passed since the last change");
        Equal(QualityPreset.Group, q.Tier, "R=8 -> group");
        // R wobbling back into range resets the stability timer.
        for (double t = 151; t < 500; t += 1) Check(!q.Update(t, QualityPreset.Auto, ((int)t) % 20 == 0 ? 8 : 12, false), "interrupted excursion never switches (t=" + t + ")");
        Equal(QualityPreset.Group, q.Tier, "still group");
        // Fixed and Custom presets never change the Auto tier; Custom resolves to itself.
        var fixedQ = new QualityTiers();
        for (double t = 0; t < 400; t += 5) { Check(!fixedQ.Update(t, QualityPreset.Group, 12, false), "fixed preset: no auto change"); Check(!fixedQ.Update(t, QualityPreset.Custom, 12, false), "custom: no auto change"); }
        Equal(QualityPreset.Standard, fixedQ.Tier, "tier untouched under fixed presets");
        Equal(QualityPreset.Custom, fixedQ.Resolve(QualityPreset.Custom), "custom stays custom");
        QualityValues v; Check(!fixedQ.TryResolve(QualityPreset.Custom, out v), "custom has no preset values");
        Check(fixedQ.TryResolve(QualityPreset.Group, out v) && v.Size == 240 && v.Fps == 10 && v.Kbps == 150, "group values come from Presets");
        // An unapplied video draft blocks the change; once clean, it applies at once.
        var dirty = new QualityTiers();
        for (double t = 0; t <= 60; t += 1) Check(!dirty.Update(t, QualityPreset.Auto, 12, true), "dirty draft blocks auto changes");
        Check(dirty.Update(61, QualityPreset.Auto, 12, false), "clean draft: pending change applies");
        Equal(QualityPreset.LowBandwidth, dirty.Tier, "R=12 -> low bandwidth");
        // A mixed excursion (R alternating 8/12 from Standard) steps only to the nearest tier.
        var mixed = new QualityTiers();
        bool changed = false; for (double t = 0; t <= 30; t += 1) changed |= mixed.Update(t, QualityPreset.Auto, ((int)t) % 2 == 0 ? 8 : 12, false);
        Check(changed && mixed.Tier == QualityPreset.Group, "mixed excursion picks the nearest tier");
        // Reset picks immediately (camera start, no stream live).
        var reset = new QualityTiers(); reset.Reset(11);
        Equal(QualityPreset.LowBandwidth, reset.Tier, "reset applies without waiting");
        // Fan-out estimate (parity included; Fec=All is the default): each tier keeps R x chunks/s at
        // or below ~280 at its upper R.
        double quality = QualityTiers.EstimateChunksPerSecond(Presets.Quality), standard = QualityTiers.EstimateChunksPerSecond(Presets.Standard);
        double group = QualityTiers.EstimateChunksPerSecond(Presets.Group), low = QualityTiers.EstimateChunksPerSecond(Presets.LowBandwidth);
        Check(quality > standard && standard > group && group >= low, "estimates fall with the tier");
        Check(quality >= 60 && quality <= 100 && standard >= 45 && standard <= 75 && group >= 25 && group <= 40 && low >= 20 && low <= 40, "estimates with parity: " + quality + "/" + standard + "/" + group + "/" + low);
        Equal(87.0, quality, "quality: 14 P x (4 data + 1 parity) + IDR 13 + 4 parity");
        double keyOnly = QualityTiers.EstimateChunksPerSecond(Presets.Standard, false), data = QualityTiers.EstimateDataChunksPerSecond(Presets.Standard);
        Check(data < keyOnly && keyOnly < standard, "data < keyframe-only FEC < FEC on every frame: " + data + "/" + keyOnly + "/" + standard);
        Check(QualityTiers.EstimateFanOut(Presets.Quality, 2) <= 280 && QualityTiers.EstimateFanOut(Presets.Standard, 4) <= 280 && QualityTiers.EstimateFanOut(Presets.Group, 8) <= 280,
            "tier fan-out at the upper R stays <= 280: " + QualityTiers.EstimateFanOut(Presets.Quality, 2) + "/" + QualityTiers.EstimateFanOut(Presets.Standard, 4) + "/" + QualityTiers.EstimateFanOut(Presets.Group, 8));
    }

    static string TempDir(string name)
    {
        string dir = Path.Combine(Path.GetTempPath(), "pwc-runtime-tests", name + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(dir); return dir;
    }

    static void PlayerPrefs()
    {
        string dir = TempDir("prefs");
        try
        {
            string path = Path.Combine(dir, "black.peak.webcam.players.json");
            var logs = new List<string>();
            var store = new PlayerPrefsStore(path, logs.Add); store.Load();
            Equal(0, store.Count, "missing file -> empty");
            store.SetHidden("steam-111", true, "Саня");
            store.SetScale("steam-222", 1.4f, "Коля");
            store.SetScale("steam-333", 1f, "Обычный");
            store.SetHidden("", true, "nobody");
            Equal(2, store.Count, "default and empty-id entries are not stored");
            Check(store.Dirty && store.Save() && !store.Dirty, "save clears dirty");
            Check(!File.Exists(path + ".tmp"), "no temp file left behind");

            var reload = new PlayerPrefsStore(path); reload.Load();
            Check(reload.IsHidden("steam-111") && !reload.IsHidden("steam-222") && !reload.IsHidden("unknown"), "hidden round trip");
            Check(Math.Abs(reload.ScaleOf("steam-222") - 1.4f) < 1e-4 && reload.ScaleOf("steam-111") == 1f && reload.ScaleOf(null) == 1f, "scale round trip");
            PlayerPrefsStore.Entry entry;
            Check(reload.TryGet("steam-111", out entry) && entry.Name == "Саня", "cyrillic name round trip");
            // Offline players are never pruned: load and save without touching them.
            reload.Remember("steam-111", "Саня 2"); Check(reload.Save(), "save");
            var again = new PlayerPrefsStore(path); again.Load();
            Check(again.IsHidden("steam-111") && again.TryGet("steam-111", out entry) && entry.Name == "Саня 2", "offline hidden entry kept, name refreshed");
            again.SetHidden("steam-111", false);
            Equal(1, again.Count, "unhiding a player with default size drops the entry");
            again.SetScale("steam-222", 50f);
            Check(again.ScaleOf("steam-222") == PlayerPrefsStore.MaxScale, "scale clamped");
            again.Save();

            // Corrupt file: backed up, recreated, never fatal.
            File.WriteAllText(path, "{\"steam-111\":{\"hidden\":tru");
            var broken = new PlayerPrefsStore(path, logs.Add); broken.Load();
            Equal(0, broken.Count, "corrupt file -> empty store");
            Check(broken.LastBackup != null && File.Exists(broken.LastBackup), "corrupt file backed up");
            Equal("{\"steam-111\":{\"hidden\":tru", File.ReadAllText(broken.LastBackup), "backup holds the original bytes");
            Check(File.Exists(path) && File.ReadAllText(path).Trim() == "{}", "fresh file recreated");
            broken.SetHidden("steam-9", true, "X"); Check(broken.Save(), "store usable after recovery");
            // Wrong root type is corruption too.
            File.WriteAllText(path, "[1,2,3]");
            var array = new PlayerPrefsStore(path); array.Load();
            Check(array.Count == 0 && array.LastBackup != null, "array root backed up");
            // One bad entry is skipped, the rest survive without a backup.
            File.WriteAllText(path, "{\"a\":{\"hidden\":\"zz\"},\"b\":{\"hidden\":true,\"name\":\"B\"},\"c\":5,\"d\":{\"scale\":\"NaN\"}}");
            var partial = new PlayerPrefsStore(path); partial.Load();
            Check(partial.IsHidden("b") && !partial.TryGet("a", out entry) && !partial.TryGet("c", out entry) && partial.LastBackup == null, "bad entries skipped, good ones kept");
            // Empty file is simply empty.
            File.WriteAllText(path, "  ");
            var empty = new PlayerPrefsStore(path); empty.Load();
            Check(empty.Count == 0 && empty.LastBackup == null, "blank file is not corruption");
            // Numbers are written invariantly regardless of the UI culture.
            var culture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("ru-RU");
                var ru = new PlayerPrefsStore(path); ru.Load(); ru.SetScale("r", 1.25f, "R"); ru.Save();
                Check(File.ReadAllText(path).Contains("1.25"), "invariant decimal point");
                var back = new PlayerPrefsStore(path); back.Load();
                Check(Math.Abs(back.ScaleOf("r") - 1.25f) < 1e-4, "ru-RU round trip");
            }
            finally { CultureInfo.CurrentCulture = culture; }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    static void DiagnosticsMath()
    {
        var lines = new List<string>();
        var d = new Diagnostics(lines.Add);
        double now = 0; int gc = 10;
        d.Frame(.016, gc, now);
        for (int i = 0; i < 99; i++) { now += .016; d.Frame(.016, gc, now); }
        now += .06; d.Frame(.06, gc, now);
        now += .15; gc = 12; d.Frame(.15, gc, now);
        Equal(1, lines.Count, "a frame over 100 ms is logged at once");
        Check(lines[0].Contains("frameMs=150") && lines[0].Contains("gc+2"), "hitch line carries the GC delta: " + lines[0]);
        now += .2; d.Frame(.2, gc, now);
        Equal(1, lines.Count, "hitch lines are rate-limited");
        now += 1.2; d.Frame(.12, gc, now);
        Equal(2, lines.Count, "next hitch after the interval is logged");
        Check(lines[1].Contains("+1 more"), "suppressed hitches are reported: " + lines[1]);
        // Stage costs: max per window, and the per-frame sum is the mod cost.
        d.Tick.Add(2); d.Tick.Add(5); d.LateTick.Add(1); d.Receive.Add(.5); d.Receive.Add(-1); d.Receive.Add(double.NaN);
        now += .016; d.Frame(.016, gc, now);
        Equal(1, d.Receive.Calls, "negative and NaN samples ignored");
        long ts = StageTimer.Start(); Thread.Sleep(2); d.LateTick.Stop(ts);
        Check(d.LateTick.MaxMs >= 1.5, "stopwatch timing in ms");
        var w = d.CloseWindow(15, 13, 64L << 20);
        Equal(105, w.Frames, "every frame counted");
        Check(Math.Abs(w.WorstMs - 200) < 1e-9, "worst frame over the whole window");
        Equal(4, w.Over50, "frames over 50 ms");
        Equal(3, w.Over100, "frames over 100 ms");
        Equal(3, w.GcCollections, "GC delta per window");
        Equal(64L, w.HeapMb, "heap MB");
        Check(Math.Abs(w.TickMaxMs - 5) < 1e-9 && Math.Abs(w.ReceiveMaxMs - .5) < 1e-9 && w.LateTickMaxMs >= 1.5, "stage maxima");
        Check(Math.Abs(w.ModPeakMs - 8.5) < 1e-9, "mod peak is the costliest frame: " + w.ModPeakMs);
        Check(Math.Abs(w.Seconds - 15) < 1e-9, "window covers wall time since its start");
        Equal(16, w.HitchesPerMinute, "hitches per minute");
        Equal(12, w.GcPerMinute, "GC per minute");
        Equal(3L, d.Hitches, "total hitches");
        Equal(105, d.Last.Frames, "last window kept for the UI");
        var next = d.CloseWindow(30, 13, 0);
        Check(next.Frames == 0 && next.Over50 == 0 && next.GcCollections == 0 && next.TickMaxMs == 0 && next.WorstMs == 0, "windows do not overlap");
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ru-RU");
            string text = w.Format();
            Check(text.Contains("worstFrameMs=200.0") && text.Contains("over50=4") && text.Contains("gc=+3") && !text.Contains(","), "report is culture-invariant: " + text);
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }

    static string ReadShared(string path)
    {
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var reader = new StreamReader(stream)) return reader.ReadToEnd();
    }

    static void SessionLogWriter()
    {
        string dir = TempDir("log");
        try
        {
            int mirrored = 0;
            SessionLog.Init(dir, s => Interlocked.Increment(ref mirrored));
            Check(SessionLog.Active && SessionLog.File != null && SessionLog.File.StartsWith(dir), "log active in the target directory");
            const int Threads = 4, PerThread = 500;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var workers = new Thread[Threads];
            for (int k = 0; k < Threads; k++) { int id = k; workers[k] = new Thread(() => { for (int i = 0; i < PerThread; i++) SessionLog.Write("t" + id + " line " + i); }); workers[k].Start(); }
            foreach (var t in workers) t.Join();
            double perWriteUs = clock.Elapsed.TotalMilliseconds * 1000 / (Threads * PerThread);
            Until(() => ReadShared(SessionLog.File).Contains("t0 line 1"), 3, "background thread writes without Close");
            SessionLog.Close();
            Check(!SessionLog.Active, "closed");
            string[] text = File.ReadAllLines(SessionLog.File);
            Check(text[0].Contains("session start; plugin 0.6.0+") && text[0].Contains("protocol"), "session start names the build: " + text[0]);
            for (int k = 0; k < Threads; k++)
            {
                var mine = text.Where(l => l.Contains(" t" + k + " line ")).Select(l => int.Parse(l.Substring(l.LastIndexOf(' ') + 1), CultureInfo.InvariantCulture)).ToArray();
                Check(mine.Length == PerThread && mine.SequenceEqual(Enumerable.Range(0, PerThread)), "thread " + k + " lines complete and ordered");
            }
            Check(text.Skip(1).All(l => l.Length > 13 && l[2] == ':' && l[8] == '.'), "every line timestamped");
            Equal(Threads * PerThread + 1, Volatile.Read(ref mirrored), "every line mirrored to BepInEx");
            Check(perWriteUs < 200, "Write only enqueues: " + perWriteUs.ToString("F1", CultureInfo.InvariantCulture) + " us");
            SessionLog.Write("after close");
            Check(!File.ReadAllText(SessionLog.File).Contains("after close"), "lines after Close only reach the mirror");
            Equal(Threads * PerThread + 2, Volatile.Read(ref mirrored), "mirror still receives lines after Close");
            SessionLog.Close();
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
