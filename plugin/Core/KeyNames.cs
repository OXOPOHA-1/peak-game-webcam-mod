using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

namespace PeakWebcam
{
    public enum HotkeyAction { Menu, Camera, Inspect }

    // Result of checking a key for a webcam hotkey. Conflicts with Steam, PEAK Director (another mod by the same author) or the game
    // are warnings the player may override; Refused and Invalid are never assigned.
    public enum KeyVerdict { Ok, Invalid, Refused, Steam, Director }

    // Pure name tables between legacy KeyCode, Input System Key and the [Hotkeys] strings.
    // Only enum metadata is used here (no engine calls), so the tables are unit-testable.
    public static class KeyNames
    {
        public const string Unassigned = "None";
        static readonly Dictionary<string, Key> keys = new Dictionary<string, Key>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<int, string> canonical = new Dictionary<int, string>();
        static readonly Dictionary<int, string> fromKeyCode = new Dictionary<int, string>();
        static readonly Dictionary<string, KeyCode> toKeyCode = new Dictionary<string, KeyCode>(StringComparer.OrdinalIgnoreCase);

        static KeyNames()
        {
            foreach (string name in Enum.GetNames(typeof(Key)))
            {
                if (name == "None" || name == "IMESelected") continue;
                var key = (Key)Enum.Parse(typeof(Key), name);
                keys[name] = key;
                // Key has aliases (AltGr=RightAlt, LeftWindows=LeftMeta...): Enum.ToString is
                // ambiguous for them, so the stored name always comes from this table.
                int value = (int)key;
                if (!canonical.TryGetValue(value, out string existing) || Preferred(name) && !Preferred(existing)) canonical[value] = name;
            }
            foreach (string name in Enum.GetNames(typeof(KeyCode)))
            {
                string mapped = MapKeyCodeName(name);
                if (mapped == null) continue;
                var code = (KeyCode)Enum.Parse(typeof(KeyCode), name);
                if (!fromKeyCode.ContainsKey((int)code)) fromKeyCode[(int)code] = mapped;
                if (!toKeyCode.ContainsKey(mapped)) toKeyCode[mapped] = code;
            }
        }

        static bool Preferred(string name) => name == "RightAlt" || name == "LeftMeta" || name == "RightMeta";

        // KeyCode enum name -> canonical Key name, or null when the Input System has no such key
        // (mouse and joystick buttons, shifted symbols like Exclaim).
        public static string MapKeyCodeName(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            switch (name)
            {
                case "None": return Unassigned;
                case "Return": return "Enter";
                case "BackQuote": return "Backquote";
                case "LeftControl": return "LeftCtrl";
                case "RightControl": return "RightCtrl";
                case "LeftWindows": case "LeftCommand": case "LeftApple": case "LeftMeta": return "LeftMeta";
                case "RightWindows": case "RightCommand": case "RightApple": case "RightMeta": return "RightMeta";
                case "AltGr": return "RightAlt";
                case "Numlock": return "NumLock";
                case "Print": return "PrintScreen";
                case "Menu": return "ContextMenu";
                case "KeypadEnter": return "NumpadEnter";
                case "KeypadPlus": return "NumpadPlus";
                case "KeypadMinus": return "NumpadMinus";
                case "KeypadMultiply": return "NumpadMultiply";
                case "KeypadDivide": return "NumpadDivide";
                case "KeypadPeriod": return "NumpadPeriod";
                case "KeypadEquals": return "NumpadEquals";
            }
            if (name.Length == 6 && name.StartsWith("Alpha", StringComparison.Ordinal) && char.IsDigit(name[5])) return "Digit" + name[5];
            if (name.Length == 7 && name.StartsWith("Keypad", StringComparison.Ordinal) && char.IsDigit(name[6])) return "Numpad" + name[6];
            return keys.TryGetValue(name, out Key key) ? Canonical(key) : null;
        }

        // Accepts any Key name (case-insensitive, aliases included). Numbers, combinations and
        // "None" are rejected, so Enum.TryParse quirks ("5", "F1, F2") cannot slip through.
        public static bool TryParse(string name, out Key key)
        {
            key = Key.None;
            if (string.IsNullOrEmpty(name)) return false;
            name = name.Trim();
            if (name.Length == 0 || !char.IsLetter(name[0])) return false;
            return keys.TryGetValue(name, out key);
        }

        public static string Canonical(Key key) => canonical.TryGetValue((int)key, out string name) ? name : Unassigned;

        // Stored form of a user-entered name: canonical spelling, "None" for unassigned, null if invalid.
        public static string Normalize(string name)
        {
            if (name != null && string.Equals(name.Trim(), Unassigned, StringComparison.OrdinalIgnoreCase)) return Unassigned;
            return TryParse(name, out Key key) ? Canonical(key) : null;
        }

        public static bool IsAssigned(string name) => TryParse(name, out _);

        // Legacy KeyCode -> Key name ("" when the key has no Input System equivalent).
        public static string FromKeyCode(KeyCode code) => fromKeyCode.TryGetValue((int)code, out string name) ? name : "";

        // Key name -> legacy KeyCode, used to dual-write the 0.4.x [Webcam] *Key entries and for
        // the legacy Input fallback.
        public static bool TryToKeyCode(string keyName, out KeyCode code)
        {
            code = KeyCode.None;
            string name = Normalize(keyName);
            return name != null && toKeyCode.TryGetValue(name, out code);
        }

        public static KeyVerdict Check(string keyName)
        {
            if (!TryParse(keyName, out Key key)) return KeyVerdict.Invalid;
            switch (Canonical(key))
            {
                case "Escape": case "Enter": case "Space": case "W": case "A": case "S": case "D": return KeyVerdict.Refused;
                case "F12": return KeyVerdict.Steam;
                case "F6": case "F7": case "F8": case "F9": case "F10": return KeyVerdict.Director;
                default: return KeyVerdict.Ok;
            }
        }

        // Layout-independent label; Hotkeys prefers the keyboard's layout-aware displayName in game.
        public static string Display(string keyName)
        {
            if (!TryParse(keyName, out Key key)) return L.T("не назначена", "not assigned", "не призначена");
            string name = Canonical(key);
            if (name.Length == 6 && name.StartsWith("Digit", StringComparison.Ordinal)) return name.Substring(5);
            if (name.StartsWith("Numpad", StringComparison.Ordinal))
            {
                string rest = name.Substring(6);
                switch (rest)
                {
                    case "Enter": return "Num Enter";
                    case "Plus": return "Num +";
                    case "Minus": return "Num -";
                    case "Multiply": return "Num *";
                    case "Divide": return "Num /";
                    case "Period": return "Num .";
                    case "Equals": return "Num =";
                    default: return "Num " + rest;
                }
            }
            switch (name)
            {
                case "Space": return L.T("Пробел", "Space", "Пробіл");
                case "Escape": return "Esc";
                case "LeftArrow": return "←";
                case "RightArrow": return "→";
                case "UpArrow": return "↑";
                case "DownArrow": return "↓";
                case "LeftShift": return L.T("Левый Shift", "Left Shift", "Лівий Shift");
                case "RightShift": return L.T("Правый Shift", "Right Shift", "Правий Shift");
                case "LeftCtrl": return L.T("Левый Ctrl", "Left Ctrl", "Лівий Ctrl");
                case "RightCtrl": return L.T("Правый Ctrl", "Right Ctrl", "Правий Ctrl");
                case "LeftAlt": return L.T("Левый Alt", "Left Alt", "Лівий Alt");
                case "RightAlt": return L.T("Правый Alt", "Right Alt", "Правий Alt");
                case "LeftMeta": return L.T("Левый Win", "Left Win", "Лівий Win");
                case "RightMeta": return L.T("Правый Win", "Right Win", "Правий Win");
                case "ContextMenu": return "Menu";
                case "PageUp": return "Page Up";
                case "PageDown": return "Page Down";
                case "PrintScreen": return "Print Screen";
                case "ScrollLock": return "Scroll Lock";
                case "CapsLock": return "Caps Lock";
                case "NumLock": return "Num Lock";
                case "Backquote": return "`";
                case "Quote": return "'";
                case "Semicolon": return ";";
                case "Comma": return ",";
                case "Period": return ".";
                case "Slash": return "/";
                case "Backslash": return "\\";
                case "LeftBracket": return "[";
                case "RightBracket": return "]";
                case "Minus": return "-";
                case "Equals": return "=";
                case "MediaPlayPause": return "Play/Pause";
                case "MediaRewind": return "Media <<";
                case "MediaForward": return "Media >>";
                default: return name;
            }
        }

        public static string Default(HotkeyAction action) => action == HotkeyAction.Menu ? "F4" : action == HotkeyAction.Camera ? "F3" : "F5";
    }
}
