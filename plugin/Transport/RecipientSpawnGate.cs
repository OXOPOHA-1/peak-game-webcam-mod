using System;
using System.Collections.Generic;

namespace PeakWebcam
{
    // Sender side: is a watcher able to use my video right now? A player whose PUN message queue is
    // paused (loading screen) cannot say so: its outgoing traffic is held too and its pwc3w stays as
    // it was. Everything sent to it piles up in its incoming CommandQueue and is dispatched in one
    // FixedUpdate when the load ends (a CPU/GC hitch). In PEAK each client spawns its own Character
    // only after its load, so "no Character of that actor in my roster" marks a loading recipient.
    //
    // Rules (pure; time passed in; main thread):
    //  - Nothing is filtered while my own Character is absent (I am loading or in a scene without
    //    characters) or until Observe was called at all: never cut video on missing information.
    //  - A recipient seen with a Character (or first asked about, or present when my own Character
    //    appeared) keeps receiving for Grace seconds after it was last seen, so scene changes and a
    //    roster rebuilt a moment late never cut video.
    //  - The exclusion lasts at most MaxHold seconds per absence: if the actor->Character mapping is
    //    ever wrong, video resumes instead of disappearing for good.
    public sealed class RecipientSpawnGate
    {
        public const double Grace = 1.5, MaxHold = 45;
        readonly Dictionary<int, double> lastSeen = new Dictionary<int, double>();
        readonly List<int> scratch = new List<int>();
        bool known;
        double knownSince = -1;

        public bool Active => known;

        // Call after every roster refresh: localSpawned = my own Character exists; spawned = remote
        // actors that currently have a Character.
        public void Observe(double now, bool localSpawned, IEnumerable<int> spawned)
        {
            if (localSpawned && !known) knownSince = now;
            known = localSpawned;
            if (spawned != null) foreach (int actor in spawned) if (actor > 0) lastSeen[actor] = now;
        }

        public bool Allows(int actor, double now)
        {
            if (!known) return true;
            if (!lastSeen.TryGetValue(actor, out double seen)) { lastSeen[actor] = now; return true; }
            double since = Math.Max(seen, knownSince);
            double absent = now - since;
            return absent <= Grace || absent > Grace + MaxHold;
        }

        // Forget actors no longer in the room.
        public void Prune(Predicate<int> present)
        {
            scratch.Clear();
            foreach (var pair in lastSeen) if (present == null || !present(pair.Key)) scratch.Add(pair.Key);
            foreach (int actor in scratch) lastSeen.Remove(actor);
        }

        public void Reset() { lastSeen.Clear(); known = false; knownSince = -1; }
    }
}
