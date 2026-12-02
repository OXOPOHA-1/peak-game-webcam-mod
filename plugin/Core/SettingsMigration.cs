using System;
using BepInEx.Configuration;
using UnityEngine;

namespace PeakWebcam
{
    // Config schema upgrades, run once from the WebcamSettings constructor.
    // Steps are cumulative, so the Schema 5 file shipped by PEAK Director (another mod by the same author) at 30 m
    // first gets the Schema 6 radius fix and then the Schema 7 preset inference. Unity-free (enum metadata only).
    public static class SettingsMigration
    {
        public const int Current = 7;

        // Returns the schema the file had before migration.
        public static int Run(WebcamSettings s, bool fresh)
        {
            int from = s.Schema.Value;
            if (from >= Current) return from;
            if (from < 4)
            {
                // Older builds used FlipVertical to compensate a row-order bug.
                s.FlipVertical.Value = false; s.MenuKey.Value = KeyCode.F4; s.ThirdPersonTest.Value = false;
            }
            if (from < 5 && s.ToggleKey.Value == KeyCode.F12) s.ToggleKey.Value = KeyCode.F3;
            // The old 30-35 m radius made webcams vanish whenever players moved apart.
            if (from < 6 && s.MaxDisplayDistance.Value <= 35f) s.MaxDisplayDistance.Value = 250f;

            s.DisplaySize.Value = RoundTo(s.DisplaySize.Value, .05);
            s.HeadGap.Value = RoundTo(s.HeadGap.Value, .01);
            s.MaxDisplayDistance.Value = RoundTo(s.MaxDisplayDistance.Value, 5);
            if (!fresh)
            {
                // Existing users keep their quality; only fresh installs start on Auto.
                QualityPreset preset = Presets.Infer(s.Size.Value, s.SendFps.Value, s.BitrateKbps.Value);
                s.Preset.Value = preset;
                if (preset == QualityPreset.Group) s.BitrateKbps.Value = Presets.Group.Kbps;
                s.RecommendAuto.Value = true;
            }
            CopyKey(s.MenuKey, s.MenuHotkey);
            CopyKey(s.ToggleKey, s.CameraHotkey);
            CopyKey(s.InspectKey, s.InspectHotkey);
            // The inspection view is never restored at boot any more.
            s.ThirdPersonTest.Value = false;
            s.Schema.Value = Current;
            return from;
        }

        static void CopyKey(ConfigEntry<KeyCode> legacy, ConfigEntry<string> target)
        {
            string name = KeyNames.FromKeyCode(legacy.Value);
            target.Value = string.IsNullOrEmpty(name) ? (string)target.DefaultValue : name;
        }

        public static float RoundTo(float value, double step)
        {
            if (float.IsNaN(value) || float.IsInfinity(value)) return value;
            return (float)(Math.Round(value / step, MidpointRounding.AwayFromZero) * step);
        }
    }
}
