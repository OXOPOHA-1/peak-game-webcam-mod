using System.Globalization;
using System.Runtime.CompilerServices;
using UnityEngine;
using PeakWebcam.Media;

namespace PeakWebcam
{
    // Keeps L.Current in step with [UI] Language. "Auto" follows the language chosen in PEAK's
    // own settings, so the menu changes with the game without a restart.
    internal static class LanguageSource
    {
        static double next;

        // Before the config exists (its descriptions are written once, at first launch).
        public static void ApplySystem()
        {
            string culture = null;
            try { culture = CultureInfo.CurrentUICulture.Name; } catch { }
            L.Set(L.Resolve(UiLanguage.Auto, null, culture));
        }

        // Cheap enough for every frame: re-reads the sources once a second.
        public static void Apply(WebcamSettings s, bool force = false)
        {
            double now = MediaClock.Now;
            if (!force && now < next) return;
            next = now + 1;
            var setting = s.Language.Value;
            if (setting == UiLanguage.Auto) L.Set(L.Resolve(setting, GameLanguage(), SystemLanguage()));
            else L.Set(L.Resolve(setting, null, null));
        }

        static string GameLanguage()
        {
            try { return ReadGame(); } catch { return null; }
        }

        // Separate method: a renamed game type must fail here, inside the try above.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static string ReadGame() => LocalizedText.CURRENT_LANGUAGE.ToString();

        static string SystemLanguage()
        {
            try { return Application.systemLanguage.ToString(); } catch { return null; }
        }
    }
}
