using System.Reflection;
using HarmonyLib;
using UnityEngine;
using PeakWebcam.Media;

namespace PeakWebcam
{
    // "See yourself in third person": a temporary third-person camera. Never persisted:
    // boot must not restore it, and the timed mode ends on its own so a stray key
    // press cannot leave the gameplay camera changed.
    public static class InspectView
    {
        public const float DefaultSeconds = 10f;
        static bool enabled;
        static double until;
        static FieldInfo cacheCamField;
        static bool patchFailed;

        // Setting true starts an untimed view (kept for RuntimeAudit); false ends any view.
        public static bool Enabled
        {
            get
            {
                if (enabled && until > 0 && MediaClock.Now >= until) { enabled = false; until = 0; }
                return enabled;
            }
            set { enabled = value; until = 0; }
        }

        public static void ShowFor(float seconds)
        {
            enabled = seconds > 0;
            until = enabled ? MediaClock.Now + seconds : 0;
        }

        // F5: start a timed view, or end the current one.
        public static void Toggle(float seconds = DefaultSeconds)
        {
            if (Enabled) Stop(); else ShowFor(seconds);
        }

        public static void Stop() { enabled = false; until = 0; }

        // Remaining seconds of a timed view, 0 when off or untimed.
        public static double SecondsLeft => Enabled && until > 0 ? System.Math.Max(0, until - MediaClock.Now) : 0;

        public static void Install(Harmony harmony, System.Action<string> log)
        {
            try
            {
                cacheCamField = AccessTools.Field(typeof(MainCameraMovement), "cam");
                if (cacheCamField == null) throw new System.MissingFieldException("MainCameraMovement.cam");
                harmony.Patch(AccessTools.Method(typeof(MainCameraMovement), "LateUpdate"),
                    postfix: new HarmonyMethod(typeof(InspectView), nameof(LatePostfix)));
            }
            catch (System.Exception error)
            {
                patchFailed = true;
                log?.Invoke("inspect view unavailable: " + error.Message);
            }
        }

        public static bool PatchFailed => patchFailed;

        static void LatePostfix(MainCameraMovement __instance)
        {
            if (!Enabled) return;
            try
            {
                Character character = Character.localCharacter;
                if (character == null) return;
                var main = cacheCamField.GetValue(__instance) as MainCamera;
                if (main == null) return;
                Camera camera = main.GetComponent<Camera>();
                if (camera == null) return;
                Vector3 head;
                if (!PlayerRoster.TryGetHeadOf(character, out head)) return;

                Vector3 facing = character.transform.forward;
                facing.y = 0f;
                if (facing.sqrMagnitude < 1e-4f) facing = Vector3.forward;
                facing.Normalize();
                Vector3 anchor = head + Vector3.up * 0.1f - facing * 2.9f + Vector3.up * 0.55f;
                camera.transform.position = anchor;
                camera.transform.rotation = Quaternion.LookRotation(head - anchor, Vector3.up);
            }
            catch
            {
            }
        }
    }
}
