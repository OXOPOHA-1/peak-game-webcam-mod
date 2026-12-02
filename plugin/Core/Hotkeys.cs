using System;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;

namespace PeakWebcam
{
    // Hotkey reader and rebinding capture. Main thread only.
    // Plugin.Update order: PumpCapture() first; while it returns true no mod hotkey or ESC
    // handling may run this frame. Then WasPressed(...) for each action.
    public static class Hotkeys
    {
        static readonly string[] parsedFrom = new string[3];
        static readonly Key[] parsedKey = new Key[3];
        static bool legacyBroken, capturing, captured;
        static HotkeyAction captureAction, capturedAction;
        static string capturedKey;

        public static bool Capturing => capturing;
        public static HotkeyAction CaptureAction => captureAction;
        // Set by the menu while a text field has focus, so typing a name never fires a hotkey.
        public static bool TypingInMenu { get; set; }
        public static bool Blocked => capturing || TypingInMenu;

        public static void BeginCapture(HotkeyAction action) { capturing = true; captureAction = action; captured = false; }
        public static void CancelCapture() { capturing = false; }

        // Returns true while a capture is running (including the frame it ends on).
        public static bool PumpCapture()
        {
            if (!capturing) return false;
            try
            {
                var keyboard = Keyboard.current;
                if (keyboard == null) { capturing = false; return true; }
                if (keyboard.escapeKey.wasPressedThisFrame) { capturing = false; return true; }
                if (!keyboard.anyKey.wasPressedThisFrame) return true;
                var all = keyboard.allKeys;
                for (int i = 0; i < all.Count; i++)
                {
                    KeyControl control = all[i];
                    if (control == null || !control.wasPressedThisFrame) continue;
                    capturedKey = KeyNames.Canonical(control.keyCode);
                    capturedAction = captureAction; captured = true; capturing = false;
                    break;
                }
            }
            catch { capturing = false; }
            return true;
        }

        // The key chosen by the last capture; consumed once by the Keys tab for validation.
        public static bool TryTakeCaptured(out HotkeyAction action, out string keyName)
        {
            action = capturedAction; keyName = capturedKey;
            if (!captured) return false;
            captured = false; return true;
        }

        public static bool WasPressed(HotkeyAction action, WebcamSettings s)
        {
            if (Blocked || s == null) return false;
            Key key = KeyOf(action, s);
            if (key == Key.None) return false;
            var keyboard = Keyboard.current;
            if (keyboard != null)
            {
                try { return keyboard[key].wasPressedThisFrame; }
                catch { return false; }
            }
            // Legacy Input only without an Input System keyboard (it throws when the game
            // disables the legacy backend).
            if (legacyBroken) return false;
            try { return KeyNames.TryToKeyCode(s.HotkeyEntry(action).Value, out KeyCode code) && Input.GetKeyDown(code); }
            catch { legacyBroken = true; return false; }
        }

        // Parsed key for an action; cached by string reference so the per-frame poll does not allocate.
        public static Key KeyOf(HotkeyAction action, WebcamSettings s)
        {
            int i = (int)action;
            string name = s.HotkeyEntry(action).Value;
            if (!ReferenceEquals(name, parsedFrom[i]))
            {
                parsedFrom[i] = name;
                parsedKey[i] = KeyNames.TryParse(name, out Key key) ? key : Key.None;
            }
            return parsedKey[i];
        }

        // Layout-aware label ("Й" on a Russian layout), falling back to the layout-independent name.
        public static string Display(string keyName)
        {
            if (!KeyNames.TryParse(keyName, out Key key)) return KeyNames.Display(keyName);
            try
            {
                var keyboard = Keyboard.current;
                string shown = keyboard != null ? keyboard[key].displayName : null;
                if (!string.IsNullOrEmpty(shown) && shown.Length <= 3 && char.IsLetter(shown[0])) return shown.ToUpperInvariant();
            }
            catch { }
            return KeyNames.Display(keyName);
        }

        public static string Display(HotkeyAction action, WebcamSettings s) => Display(s.HotkeyEntry(action).Value);

        // Name of the PEAK input action bound to this key, or null. Only used on capture (allocates).
        // Enabled actions cover whatever asset the game uses; the project-wide asset catches
        // gameplay maps that are disabled while the menu is open.
        public static string GameBindingFor(string keyName)
        {
            try
            {
                var keyboard = Keyboard.current;
                if (keyboard == null || !KeyNames.TryParse(keyName, out Key key)) return null;
                var control = keyboard[key];
                foreach (var action in InputSystem.ListEnabledActions())
                    if (IsGameAction(action) && Binds(action, control)) return action.name;
                var asset = InputSystem.actions;
                if (asset == null) return null;
                foreach (var map in asset.actionMaps)
                    foreach (var action in map.actions)
                        if (IsGameAction(action) && Binds(action, control)) return action.name;
            }
            catch { }
            return null;
        }

        static bool IsGameAction(InputAction action) =>
            action != null && (action.actionMap == null || !string.Equals(action.actionMap.name, "UI", StringComparison.OrdinalIgnoreCase));

        static bool Binds(InputAction action, InputControl control)
        {
            var bindings = action.bindings;
            for (int i = 0; i < bindings.Count; i++)
            {
                string path = bindings[i].effectivePath;
                if (!string.IsNullOrEmpty(path) && InputControlPath.Matches(path, control)) return true;
            }
            return false;
        }
    }
}
