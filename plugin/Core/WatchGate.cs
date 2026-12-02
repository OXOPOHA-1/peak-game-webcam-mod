using System;
using System.Collections.Generic;

namespace PeakWebcam
{
    public struct Candidate
    {
        public int Actor;
        public float DistanceSquared;
        public Candidate(int actor, float distanceSquared) { Actor = actor; DistanceSquared = distanceSquared; }
        // A mod peer whose position is unknown (no Character yet, e.g. still loading). It keeps an
        // existing slot alive but is never admitted as a new member and never challenged.
        public static Candidate Unplaced(int actor) => new Candidate(actor, float.NaN);
        public bool Placed => !float.IsNaN(DistanceSquared);
    }

    // Distance membership with hysteresis. Crossing the radius must not tear a decoder
    // down and rebuild it every time two players walk past each other, and when more peers
    // are in range than the cap allows, a rank swap between two of them must not evict a
    // live remote. While frozen (loading screens) nothing ages.
    public sealed class WatchGate
    {
        public const double ChallengeSeconds = 5;
        public const float ChallengeRatio = .8f, ChallengeMetres = 10f;
        readonly Dictionary<int, double> inside = new Dictionary<int, double>();     // actor -> last gate time inside the radius
        readonly Dictionary<int, double> challenge = new Dictionary<int, double>();  // actor -> gate time its advantage began
        readonly Dictionary<int, float> distance = new Dictionary<int, float>();     // this call's placed candidates
        readonly HashSet<int> unplaced = new HashSet<int>();
        readonly List<int> members = new List<int>();
        readonly List<Candidate> pool = new List<Candidate>();
        readonly List<int> scratch = new List<int>();
        readonly double grace;
        int[] result = new int[0];
        double lastNow = double.NaN, frozenTime;
        bool frozen, frozeSinceSelect;
        public WatchGate(double graceSeconds) { grace = graceSeconds < 0 ? 0 : graceSeconds; }
        public int Tracked => inside.Count;
        public bool Frozen => frozen;
        public int Count => members.Count;
        public bool Contains(int actor) => members.Contains(actor);

        // Keep calling Select every scan while frozen: it returns the previous set, and the time
        // spent frozen never counts towards the grace or a challenge.
        public void Freeze(bool on) { frozen = on; if (on) frozeSinceSelect = true; }

        // The returned array is shared: the same instance comes back while membership is unchanged.
        // Do not modify it. Actors are sorted ascending.
        public int[] Select(List<Candidate> candidates, double now, double radiusSquared, int max)
        {
            if (max < 1) max = 1;
            if (!double.IsNaN(lastNow) && (frozen || frozeSinceSelect)) frozenTime += Math.Max(0, now - lastNow);
            lastNow = now;
            if (frozen) return result;
            frozeSinceSelect = false;
            double t = now - frozenTime;
            distance.Clear(); unplaced.Clear();
            if (candidates != null)
                for (int i = 0; i < candidates.Count; i++)
                {
                    Candidate c = candidates[i];
                    if (c.Actor <= 0) continue;
                    if (!c.Placed) { unplaced.Add(c.Actor); continue; }
                    float known;
                    if (distance.TryGetValue(c.Actor, out known) && known <= c.DistanceSquared) continue;
                    distance[c.Actor] = c.DistanceSquared;
                    if (c.DistanceSquared <= radiusSquared) inside[c.Actor] = t;
                }
            foreach (int actor in unplaced) if (members.Contains(actor) && !distance.ContainsKey(actor)) inside[actor] = t;

            // Members stay while inside or within grace.
            for (int i = members.Count - 1; i >= 0; i--)
            {
                double last;
                if (!inside.TryGetValue(members[i], out last) || t - last > grace) members.RemoveAt(i);
            }
            while (members.Count > max) members.Remove(Farthest(true));

            // Free slots go to the nearest non-members inside the radius.
            pool.Clear();
            foreach (KeyValuePair<int, float> pair in distance)
                if (pair.Value <= radiusSquared && !members.Contains(pair.Key)) pool.Add(new Candidate(pair.Key, pair.Value));
            pool.Sort(NearerFirst);
            int next = 0;
            while (members.Count < max && next < pool.Count) members.Add(pool[next++].Actor);

            // The rest are challengers: one replaces the farthest incumbent only after being clearly
            // closer for ChallengeSeconds without interruption.
            for (; next < pool.Count; next++)
            {
                int actor = pool[next].Actor;
                int target = Farthest(false);
                if (target == 0 || !Beats(pool[next].DistanceSquared, target)) { challenge.Remove(actor); continue; }
                double since;
                if (!challenge.TryGetValue(actor, out since)) { challenge[actor] = t; continue; }
                if (t - since < ChallengeSeconds) continue;
                members.Remove(target); members.Add(actor); challenge.Remove(actor);
            }
            Prune(t);
            return Publish();
        }

        bool Beats(float challengerSquared, int incumbent)
        {
            float d;
            if (!distance.TryGetValue(incumbent, out d)) return true; // absent incumbent: only its grace holds it
            float mine = (float)Math.Sqrt(challengerSquared), theirs = (float)Math.Sqrt(d);
            return mine <= theirs * ChallengeRatio && theirs - mine >= ChallengeMetres;
        }

        // Farthest member by this call's distance; absent members count as infinitely far.
        // Unplaced members are only picked when evicting for a lowered cap.
        int Farthest(bool includeUnplaced)
        {
            int best = 0; double bestDistance = double.NegativeInfinity;
            for (int i = 0; i < members.Count; i++)
            {
                int actor = members[i]; float d; double rank;
                if (distance.TryGetValue(actor, out d)) rank = d;
                else if (unplaced.Contains(actor)) { if (!includeUnplaced) continue; rank = -1; }
                else rank = double.PositiveInfinity;
                if (rank > bestDistance || rank == bestDistance && actor > best) { bestDistance = rank; best = actor; }
            }
            return best;
        }

        void Prune(double t)
        {
            scratch.Clear();
            foreach (KeyValuePair<int, double> pair in challenge) if (members.Contains(pair.Key) || !distance.ContainsKey(pair.Key)) scratch.Add(pair.Key);
            for (int i = 0; i < scratch.Count; i++) challenge.Remove(scratch[i]);
            scratch.Clear();
            foreach (KeyValuePair<int, double> pair in inside) if (!members.Contains(pair.Key) && t - pair.Value > grace) scratch.Add(pair.Key);
            for (int i = 0; i < scratch.Count; i++) inside.Remove(scratch[i]);
        }

        int[] Publish()
        {
            members.Sort();
            bool same = result.Length == members.Count;
            for (int i = 0; same && i < members.Count; i++) same = result[i] == members[i];
            if (!same) result = members.ToArray();
            return result;
        }

        static readonly Comparison<Candidate> NearerFirst = Nearer;
        static int Nearer(Candidate a, Candidate b)
        {
            if (a.DistanceSquared != b.DistanceSquared) return a.DistanceSquared < b.DistanceSquared ? -1 : 1;
            return a.Actor.CompareTo(b.Actor);
        }

        public void Forget(int actor) { inside.Remove(actor); challenge.Remove(actor); if (members.Remove(actor)) result = members.ToArray(); }
        public void Clear() { inside.Clear(); challenge.Clear(); members.Clear(); result = new int[0]; }
    }
}
