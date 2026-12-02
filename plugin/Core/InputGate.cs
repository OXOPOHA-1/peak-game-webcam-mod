using System;
using System.Reflection;
using HarmonyLib;

namespace PeakWebcam
{
    public static class InputGate
    {
        static readonly MethodInfo reset = AccessTools.Method(typeof(CharacterInput), "ResetInput");
        public static void Install(Harmony h)
        {
            if (reset == null) throw new MissingMethodException("CharacterInput.ResetInput");
            h.Patch(AccessTools.PropertyGetter(typeof(GUIManager), "windowShowingCursor"), postfix: new HarmonyMethod(typeof(InputGate), nameof(WindowPostfix)));
            h.Patch(AccessTools.PropertyGetter(typeof(GUIManager), "windowBlockingInput"), postfix: new HarmonyMethod(typeof(InputGate), nameof(WindowPostfix)));
            h.Patch(AccessTools.Method(typeof(CharacterInput), "Sample"), prefix: new HarmonyMethod(typeof(InputGate), nameof(SamplePrefix)) { priority = Priority.First });
        }
        // MenuOpen stays true for one frame after closing, so the ESC that closed the menu is
        // never sampled as PEAK's Pause whatever the script order.
        static void WindowPostfix(ref bool __result) { if (SettingsDrawer.MenuOpen) __result = true; }
        static bool SamplePrefix(CharacterInput __instance)
        {
            if (!SettingsDrawer.MenuOpen || Character.localCharacter == null || Character.localCharacter.input != __instance) return true;
            reset.Invoke(__instance, null); __instance.pauseWasPressed = false; return false;
        }
    }
}
