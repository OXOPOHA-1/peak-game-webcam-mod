using System.Collections.Generic;
using Photon.Pun;
using UnityEngine;
using PeakWebcam.Media;

namespace PeakWebcam
{
    // Actor -> player Character, plus the anchor geometry for billboards. Main thread only.
    public sealed class PlayerRoster
    {
        public const double RendererRefresh = 1;
        public const float HeadClamp = .6f, GhostClamp = 1.2f;

        // Mesh renderers under a head (or ghost), cached because GetComponentsInChildren per
        // billboard per frame was measurable garbage.
        sealed class Parts
        {
            public readonly List<Renderer> Renderers = new List<Renderer>();
            public Object Source;
            public double RefreshedAt = double.NegativeInfinity;
        }

        readonly Dictionary<int, Character> byActor = new Dictionary<int, Character>();
        readonly Dictionary<Object, Parts> parts = new Dictionary<Object, Parts>();
        readonly List<int> stale = new List<int>();
        readonly List<Object> staleParts = new List<Object>();
        static readonly List<Renderer> found = new List<Renderer>();
        Vector3 lastOrigin;
        bool hasOrigin;

        public int Count => byActor.Count;

        public IEnumerable<KeyValuePair<int, Character>> Players => byActor;

        public void Refresh()
        {
            byActor.Clear();
            stale.Clear();
            List<Character> all = Character.AllCharacters;
            if (all != null)
            {
                for (int i = 0; i < all.Count; i++)
                {
                    Character character = all[i];
                    if (character == null) continue;
                    // Excludes bots, the scoutmaster and the master-owned MushroomZombie, which
                    // would otherwise take over the host's actor slot.
                    if (!character.IsPlayerControlled) continue;
                    PhotonView view = character.photonView;
                    if (view == null) continue;
                    int actor = view.OwnerActorNr;
                    if (actor <= 0) continue;
                    byActor[actor] = character;
                }
            }

            foreach (KeyValuePair<int, Character> pair in byActor)
            {
                if (pair.Value == null) stale.Add(pair.Key);
            }

            for (int i = 0; i < stale.Count; i++) byActor.Remove(stale[i]);

            staleParts.Clear();
            foreach (KeyValuePair<Object, Parts> pair in parts)
            {
                if (pair.Key == null || pair.Value.Source == null) staleParts.Add(pair.Key);
            }
            for (int i = 0; i < staleParts.Count; i++) parts.Remove(staleParts[i]);
        }

        public Character Find(int actor)
        {
            if (actor <= 0) return null;
            Character found;
            return byActor.TryGetValue(actor, out found) ? found : null;
        }

        public bool TryGetHead(int actor, out Vector3 head)
        {
            head = Vector3.zero;
            Character character = Find(actor);
            if (character == null) return false;
            return TryGetHeadOf(character, out head);
        }

        public static bool TryGetHeadOf(Character character, out Vector3 head)
        {
            head = Vector3.zero;
            if (character == null) return false;
            if (character.refs != null && character.refs.head != null)
            {
                Transform headTransform = character.refs.head.transform;
                if (headTransform != null)
                {
                    head = headTransform.position;
                    return true;
                }
            }

            try
            {
                head = character.Head;
                return true;
            }
            catch
            {
                return false;
            }
        }

        // Top of the visible head (or of the spectating ghost when dead), clamped so a large
        // accessory or VFX never lifts the billboard far above the player.
        public bool TryGetHeadTop(Character character, out Vector3 top)
        {
            top = Vector3.zero;
            if (character == null) return false;
            // A dead player's avatar is a PlayerGhost object that flies near whoever is
            // being spectated; the corpse stays where they fell. Anchor on the ghost.
            if (character.Ghost != null && TryGetGhostTop(character.Ghost, out top)) return true;
            Vector3 head;
            bool hasHead = TryGetHeadOf(character, out head);
            if (character.refs != null && character.refs.head != null && Highest(character.refs.head, out top))
            {
                // First-person rendering can disable the head renderer. Its bounds
                // still anchor the same visible head when seen in a mirror.
                if (hasHead) top.y = Mathf.Clamp(top.y, head.y, head.y + HeadClamp);
                return true;
            }

            if (!hasHead) return false;
            top = head + Vector3.up * 0.25f;
            return true;
        }

        public bool TryGetGhostTop(PlayerGhost ghost, out Vector3 top)
        {
            top = Vector3.zero;
            if (ghost == null) return false;
            float baseY = ghost.transform.position.y;
            // The owner hides its own ghost renderers (enabled=false); their bounds still anchor
            // the ghost for mirrors, so only inactive objects are skipped.
            if (Highest(ghost, out top))
            {
                top.y = Mathf.Clamp(top.y, baseY, baseY + GhostClamp);
                return true;
            }
            top = ghost.transform.position + Vector3.up * 0.55f;
            return true;
        }

        bool Highest(Component root, out Vector3 top)
        {
            top = Vector3.zero;
            List<Renderer> renderers = RenderersOf(root);
            bool any = false;
            float best = float.NegativeInfinity;
            for (int i = 0; i < renderers.Count; i++)
            {
                Renderer renderer = renderers[i];
                if (renderer == null || !renderer.gameObject.activeInHierarchy) continue;
                Bounds bounds = renderer.bounds;
                float candidate = bounds.center.y + bounds.extents.y;
                if (candidate <= best) continue;
                best = candidate;
                top = new Vector3(bounds.center.x, candidate, bounds.center.z);
                any = true;
            }
            return any;
        }

        // Only skinned and plain mesh renderers: particles and trails under the head must not
        // move the anchor. Refreshed every RendererRefresh seconds per head/ghost.
        List<Renderer> RenderersOf(Component root)
        {
            Parts entry;
            if (!parts.TryGetValue(root, out entry))
            {
                entry = new Parts { Source = root };
                parts[root] = entry;
            }
            double now = MediaClock.Now;
            if (now - entry.RefreshedAt < RendererRefresh) return entry.Renderers;
            entry.RefreshedAt = now;
            entry.Renderers.Clear();
            found.Clear();
            root.GetComponentsInChildren(true, found);
            for (int i = 0; i < found.Count; i++)
            {
                Renderer renderer = found[i];
                if (renderer is SkinnedMeshRenderer || renderer is MeshRenderer) entry.Renderers.Add(renderer);
            }
            found.Clear();
            return entry.Renderers;
        }

        // Where the local viewer is: the game camera, else the local character, else the
        // last position that was known. Returns false when neither live source exists - the
        // caller then freezes watch membership instead of measuring from a stale point.
        public bool TryGetViewerOrigin(Camera camera, out Vector3 origin)
        {
            if (camera != null)
            {
                origin = lastOrigin = camera.transform.position;
                hasOrigin = true;
                return true;
            }
            Character local = Character.localCharacter;
            if (local != null)
            {
                origin = lastOrigin = local.Center;
                hasOrigin = true;
                return true;
            }
            origin = hasOrigin ? lastOrigin : Vector3.zero;
            return false;
        }

        public bool HasViewerOrigin => hasOrigin;

        // Where a player visually is right now: the spectating ghost when dead, the body otherwise.
        public static Vector3 PresenceCenter(Character character)
        {
            if (character == null) return Vector3.zero;
            if (character.Ghost != null) return character.Ghost.transform.position;
            return character.Center;
        }

        public static int ActorOf(Character character)
        {
            if (character == null) return 0;
            PhotonView view = character.photonView;
            return view == null ? 0 : view.OwnerActorNr;
        }

        public static string NameOf(Character character)
        {
            if (character == null) return string.Empty;
            if (!string.IsNullOrEmpty(character.characterName)) return character.characterName;
            PhotonView view = character.photonView;
            if (view == null || view.Owner == null) return string.Empty;
            return view.Owner.NickName ?? string.Empty;
        }
    }
}
