using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using BepInEx.Configuration;
using PeakWebcam;
using PeakWebcam.Media;
using PeakWebcam.Ui;
using UnityEngine;
using UnityEngine.InputSystem;
using static TestKit;

// UI: settings model + Schema 7 migration, hotkey names, peer states, Russian texts and the
// pure halves of the menu (camera card, HUD, Connection checklist, Video draft, toasts).
// IMGUI drawing itself cannot run here (no engine).
static class UiSuite
{
    public static IEnumerable<TestCase> Cases()
    {
        yield return new TestCase("settings migration 5→7 (PeakDirector default)", MigratePeakDirector);
        yield return new TestCase("settings migration 5→7 (hand-tuned small preset → LowBandwidth)", MigrateHandTuned);
        yield return new TestCase("settings migration 6→7 (0.4.3 package, unknown triple → Custom)", MigrateSchema6);
        yield return new TestCase("settings fresh install stays on Auto and is idempotent", FreshInstall);
        yield return new TestCase("settings: the shipped default.cfg needs no migration", ProductDefault);
        yield return new TestCase("settings presets, revision, debounce and reset", SettingsBehaviour);
        yield return new TestCase("selected PnP camera id survives a BepInEx save/load", DeviceIdRoundTrip);
        yield return new TestCase("key name mapping", KeyNameMapping);
        yield return new TestCase("hotkey storage, dual-write and capture state", HotkeyStorage);
        yield return new TestCase("peer state derivation order", PeerStateOrder);
        yield return new TestCase("peer state texts, tones and sort rank", PeerStateTexts);
        yield return new TestCase("russian plurals and error translation", PluralsAndErrors);
        yield return new TestCase("camera card states agree with the switch", CameraCardStates);
        yield return new TestCase("hud pill problems mode", HudRules);
        yield return new TestCase("video draft apply rules", VideoDraftRules);
        yield return new TestCase("connection checklist thresholds", HealthRules);
        yield return new TestCase("toasts and timed inspect view", ToastsAndInspect);
        yield return new TestCase("menu language: resolution and no Russian left in English", Languages);
    }

    // ------------------------------------------------------------------ settings

    const string PeakDirectorDefault = @"## Clean combined-install defaults. No device or user data.
[Webcam]
Enabled = false
ShowSelf = true
Broadcast = true
DeviceName =
FfmpegPath =
CaptureWidth = 640
CaptureHeight = 480
CaptureFps = 30
SendFps = 10
BitrateKbps = 180
DisplaySize = 0.95
MaxDisplayDistance = 30
Shape = Circle
Mirror = true
FlipVertical = false
ThirdPersonTest = false
MenuKey = F4
ToggleKey = F3
InspectKey = F5

[Camera]
AutoFallback = false

[Network]
Receive = true
MaxRemote = 16

[Video]
Size = 240

[Display]
HeadGap = 0.06

[Internal]
Schema = 5
";

    // A real 0.4.1 config (device id replaced), including orphaned 0.3.x keys.
    const string HandTunedConfig = @"[Camera]
AutoFallback = true
[Display]
HeadGap = 0.06
[Internal]
Schema = 5
[Network]
Receive = true
MaxRemote = 16
[Video]
Size = 160
[Webcam]
Enabled = false
ShowSelf = true
Broadcast = true
DeviceName = @device_sw_{TEST}\{OBS-VIRTUAL}
CaptureWidth = 320
CaptureHeight = 240
CaptureFps = 30
SendFps = 10
BitrateKbps = 120
DisplaySize = 0.9951763
MaxDisplayDistance = 30
Shape = Circle
Mirror = true
FlipVertical = false
ThirdPersonTest = true
FfmpegPath =
MenuKey = F4
ToggleKey = Alpha5
InspectKey = Mouse3
EncodeWidth = 480
KeyframeSeconds = 4
";

    const string Package043 = @"[Webcam]
Enabled = false
SendFps = 12
BitrateKbps = 250
DisplaySize = 1.333
MaxDisplayDistance = 33.3
ToggleKey = F12
MenuKey = F13
[Camera]
AutoFallback = true
[Video]
Size = 300
[Display]
HeadGap = 0.0749
[Internal]
Schema = 6
";

    // package\default.cfg as shipped by 0.5.0 (Schema 7): loads as-is, no migration.
    const string Package050 = @"## PEAK Webcam product defaults (Schema 7). The camera stays OFF until the player turns it on (F3).
[Webcam]
Enabled = false
ShowSelf = true
Broadcast = true
DeviceName =
CaptureWidth = 640
CaptureHeight = 480
CaptureFps = 30
SendFps = 15
BitrateKbps = 300
DisplaySize = 0.95
MaxDisplayDistance = 250
Shape = Circle
Mirror = true
FlipVertical = false
ThirdPersonTest = false
FfmpegPath =
MenuKey = F4
ToggleKey = F3
InspectKey = F5

[Camera]
AutoFallback = true
CaptureMode = Auto

[Network]
Receive = true
MaxRemote = 16
VideoChannel = Auto
Fec = All

[Video]
Size = 320
Preset = Auto

[Display]
HeadGap = 0.06
SpeakingRing = false

[UI]
HudMode = Problems
HudCorner = TopRight
Toasts = true
Dock = Right
MenuScale = 1

[Hotkeys]
Menu = F4
Camera = F3
Inspect = F5

[Internal]
Schema = 7
";

    static string NewConfigPath()
    {
        string dir = Path.Combine(Path.GetTempPath(), "pwc-ui-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "black.peak.webcam.cfg");
    }

    static void WithConfig(string text, Action<string> body)
    {
        string path = NewConfigPath();
        var culture = CultureInfo.CurrentCulture;
        try
        {
            // The game runs on Russian Windows: the file must still use '.' decimals.
            CultureInfo.CurrentCulture = new CultureInfo("ru-RU");
            if (text != null) File.WriteAllText(path, text);
            body(path);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            try { Directory.Delete(Path.GetDirectoryName(path), true); } catch { }
        }
    }

    static WebcamSettings Open(string path) => new WebcamSettings(new ConfigFile(path, false));

    // BepInEx writes strings raw and unescapes them on load: a PnP id lost one of its two leading
    // backslashes on every restart, so the chosen camera never matched again.
    static void DeviceIdRoundTrip()
    {
        const string pnp = @"@device_pnp_\\?\usb#vid_046d&pid_0825&mi_00#7&1a2b3c&0&0000#{65e8773d-8f56-11d0-a3b9-00a0c9223196}\global";
        const string tricky = @"@device_pnp_\\?\root#image#0000#{65e8773d-8f56-11d0-a3b9-00a0c9223196}\tuner\0001 50%";
        var usb = new CameraDevice { Name = "HD Pro Webcam C920", Id = pnp };
        var list = new[] { new CameraDevice { Name = "Integrated Camera", Id = @"@device_pnp_\\?\usb#vid_04f2&pid_b6d9#{65e8773d-8f56-11d0-a3b9-00a0c9223196}\global" }, usb,
            new CameraDevice { Name = "OBS Virtual Camera", Id = @"@device_sw_{860BB310-5D01-11D0-BD3B-00A0C911CE86}\{A3FCE0F5-3493-419F-958A-ABA1250EC20B}", Virtual = true } };
        foreach (string id in new[] { pnp, tricky, "", "OBS-Camera3", @"@device_sw_{TEST}\{OBS-VIRTUAL}" })
        {
            WithConfig(null, path =>
            {
                var s = Open(path);
                s.Device = id; s.DeviceLabel.Value = "label"; s.Save();
                var again = Open(path);
                Equal(id, again.Device, "id survives save and reload: " + id);
                Equal(id, again.Snapshot("ffmpeg.exe", 1).Device, "snapshot carries the decoded id");
                if (id.IndexOf('\\') < 0) Equal(id, again.DeviceName.Value, "plain names are stored unchanged");
                again.Save();
                Equal(id, Open(path).Device, "write, read, write again is stable");
            });
        }
        WithConfig(null, path =>
        {
            var s = Open(path); s.Device = pnp; s.DeviceLabel.Value = usb.Name; s.Save();
            var again = Open(path);
            var order = CameraCatalog.Order(list, again.Device, false, again.DeviceLabel.Value);
            Check(order.Count == 1 && order[0] == usb, "a reloaded PnP id selects its camera with fallback off");
            Check(again.Snapshot("ffmpeg.exe", 1).DeviceLabel == usb.Name, "snapshot carries the label");
        });
        // A 0.5.0 pre-release config already holds the collapsed id: it must still match.
        WithConfig("[Webcam]\nDeviceName = " + pnp + "\n", path =>
        {
            var s = Open(path);
            Check(s.Device != pnp && s.Device.Length == pnp.Length - 1, "BepInEx collapses the raw legacy value (the defect)");
            var order = CameraCatalog.Order(list, s.Device, false);
            Check(order.Count == 1 && order[0] == usb, "a collapsed legacy id still selects its camera");
            Check(new MediaRequest { Device = s.Device }.Key == new MediaRequest { Device = pnp }.Key, "healing the stored id does not change the media key");
        });
    }

    static void HasLine(string file, string line, string message)
    {
        foreach (string l in File.ReadAllLines(file)) if (l.TrimEnd() == line) { Check(true, message); return; }
        Check(false, message + " [" + line + "]");
    }

    static void MigratePeakDirector()
    {
        WithConfig(PeakDirectorDefault, path =>
        {
            var s = Open(path);
            Equal(5, s.MigratedFrom, "PeakDirector file starts at schema 5");
            Equal(7, s.Schema.Value, "schema 7 after migration");
            Equal(250f, s.MaxDisplayDistance.Value, "30 m radius becomes 250 m before schema 7");
            Equal(QualityPreset.Group, s.Preset.Value, "240/10/180 infers Group");
            Equal(150, s.BitrateKbps.Value, "Group is rewritten to 150 kbit/s");
            Equal(240, s.Size.Value, "size kept");
            Equal(10, s.SendFps.Value, "fps kept");
            Check(s.RecommendAuto.Value, "existing users get the one-time Auto hint");
            Check(!s.AutoFallback.Value, "AutoFallback=false from PeakDirector is left untouched");
            Equal("F4", s.MenuHotkey.Value, "menu key copied");
            Equal("F3", s.CameraHotkey.Value, "camera key copied");
            Equal("F5", s.InspectHotkey.Value, "inspect key copied");
            Check(!s.ThirdPersonTest.Value, "inspection never persisted");
            Equal(16, s.MaxRemote.Value, "MaxRemote untouched");
            Check(!s.Enabled.Value && s.DeviceName.Value == "" && s.FfmpegPath.Value == "", "camera stays off with empty device and ffmpeg path");
            Equal(.95f, s.DisplaySize.Value, "display size on the 0.05 grid");
            Equal(.06f, s.HeadGap.Value, "head gap on the 0.01 grid");

            // The installers of PEAK Director (another mod by the same author) grep the written file; keep their four patterns intact.
            string text = File.ReadAllText(path);
            foreach (var needle in new[] { "Enabled = false", "AutoFallback = false", "DeviceName =", "FfmpegPath =" })
                Check(text.Contains(needle), "installer regex line survives: " + needle);
            HasLine(path, "Preset = Group", "preset written");
            HasLine(path, "BitrateKbps = 150", "bitrate written");
            HasLine(path, "MaxDisplayDistance = 250", "radius written");
            HasLine(path, "Schema = 7", "schema written");
            HasLine(path, "[Hotkeys]", "hotkey section written");
            HasLine(path, "Menu = F4", "menu hotkey written");
            HasLine(path, "DisplaySize = 0.95", "invariant decimal point under ru-RU");
            Check(!text.Contains("0,95"), "no comma decimals in the file");

            // Second boot: nothing migrates again and nothing drifts.
            var again = Open(path);
            Equal(7, again.MigratedFrom, "second load is already schema 7");
            Equal(QualityPreset.Group, again.Preset.Value, "preset stable");
            Equal(150, again.BitrateKbps.Value, "bitrate stable");
            Check(again.RecommendAuto.Value, "hint persists until dismissed");
            Check(!again.Fresh, "existing file is not fresh");
        });
    }

    static void MigrateHandTuned()
    {
        WithConfig(HandTunedConfig, path =>
        {
            var s = Open(path);
            Equal(5, s.MigratedFrom, "the config is schema 5");
            Equal(QualityPreset.LowBandwidth, s.Preset.Value, "160/10/120 infers LowBandwidth");
            Equal(160, s.Size.Value, "size kept");
            Equal(120, s.BitrateKbps.Value, "bitrate kept");
            Equal(250f, s.MaxDisplayDistance.Value, "30 m becomes 250 m");
            Equal(1f, s.DisplaySize.Value, "0.9951763 rounds to 1.00");
            Check(!s.ThirdPersonTest.Value, "a persisted inspection view is cleared");
            Equal("Digit5", s.CameraHotkey.Value, "Alpha5 becomes Digit5");
            Equal("F5", s.InspectHotkey.Value, "a mouse button has no Key name: default kept");
            Check(s.AutoFallback.Value, "AutoFallback untouched");
            Equal(@"@device_sw_{TEST}\{OBS-VIRTUAL}", s.DeviceName.Value, "device kept");
            Equal(CaptureModeSetting.Auto, s.CaptureMode.Value, "capture mode defaults to Auto");
            var request = s.Snapshot("ffmpeg.exe", 3);
            Check(request.CaptureModeAuto && request.Size == 160 && request.Fps == 10 && request.Bitrate == 120 && request.Generation == 3, "snapshot reads the stored values");
            Check(File.ReadAllText(path).Contains("KeyframeSeconds = 4"), "orphaned 0.3.x keys are preserved, not dropped");
        });
    }

    static void MigrateSchema6()
    {
        WithConfig(Package043, path =>
        {
            var s = Open(path);
            Equal(6, s.MigratedFrom, "0.4.3 package config is schema 6");
            Equal(QualityPreset.Custom, s.Preset.Value, "unknown triple infers Custom");
            Equal(300, s.Size.Value, "custom size kept");
            Equal(12, s.SendFps.Value, "custom fps kept");
            Equal(250, s.BitrateKbps.Value, "custom bitrate kept");
            Equal(35f, s.MaxDisplayDistance.Value, "schema 6 radius is only rounded to 5 m (no 250 bump)");
            Equal(1.35f, s.DisplaySize.Value, "1.333 rounds to 1.35");
            Equal(.07f, s.HeadGap.Value, "0.0749 rounds to 0.07");
            Equal("F12", s.CameraHotkey.Value, "the F12 fix applies only below schema 5");
            Equal("F13", s.MenuHotkey.Value, "F13 copied");
            Check(s.RecommendAuto.Value, "Auto hint for existing users");
        });
    }

    static void FreshInstall()
    {
        WithConfig(null, path =>
        {
            var s = Open(path);
            Check(s.Fresh, "no file means fresh");
            Equal(QualityPreset.Auto, s.Preset.Value, "fresh installs start on Auto");
            Check(!s.RecommendAuto.Value, "no hint on fresh installs");
            Check(File.Exists(path), "the constructor writes the file");
            Equal(7, s.Schema.Value, "fresh file is schema 7");
            Equal(320, s.Size.Value, "Standard values back Auto");
            Equal(15, s.SendFps.Value, "Standard fps");
            Equal(300, s.BitrateKbps.Value, "Standard bitrate");
            Equal(250f, s.MaxDisplayDistance.Value, "product default radius");
            Equal(16, s.MaxRemote.Value, "product default MaxRemote");
            Check(!s.Enabled.Value && s.AutoFallback.Value, "camera off, fallback on");
            Equal(HudMode.Problems, s.HudMode.Value, "HUD defaults to Problems");
            Equal(HudCorner.TopRight, s.HudCorner.Value, "HUD top-right");
            Equal(MenuDock.Center, s.Dock.Value, "menu opens centred");
            Equal(0f, s.NetSimLossPercent.Value, "loss simulation off");
            Check(!s.SpeakingRing.Value, "speaking ring off (product default)");
            var again = Open(path);
            Check(!again.Fresh, "second load is not fresh");
            Equal(QualityPreset.Auto, again.Preset.Value, "Auto kept");
        });
    }

    static void ProductDefault()
    {
        WithConfig(Package050, path =>
        {
            var s = Open(path);
            Equal(7, s.MigratedFrom, "shipped file is already schema 7");
            Equal(QualityPreset.Auto, s.Preset.Value, "product default is Auto");
            Check(!s.RecommendAuto.Value, "no Auto hint for the product default");
            Check(!s.Enabled.Value && s.AutoFallback.Value && s.MaxDisplayDistance.Value == 250f && s.MaxRemote.Value == 16, "product default values");
            Check(s.MenuHotkey.Value == "F4" && s.CameraHotkey.Value == "F3" && s.InspectHotkey.Value == "F5", "hotkeys");
            Check(s.VideoChannel.Value == VideoChannelMode.Auto && s.Fec.Value == FecMode.All && !s.SpeakingRing.Value, "network and display keys");
            string text = File.ReadAllText(path);
            foreach (var needle in new[] { "Enabled = false", "DeviceName =", "FfmpegPath =" })
                Check(text.Contains(needle), "installer regex line survives: " + needle);
        });
    }

    static void SettingsBehaviour()
    {
        WithConfig(PeakDirectorDefault, path =>
        {
            var s = Open(path);
            s.MaxRemote.Value = 24; s.MaxDisplayDistance.Value = 100; s.Save();
            int revision = s.Revision;
            Check(s.ApplyPreset(QualityPreset.Quality), "preset change reports a change");
            Check(s.Revision > revision, "revision moves on SettingChanged");
            Check(360 == s.Size.Value && 15 == s.SendFps.Value && 450 == s.BitrateKbps.Value, "Quality writes its triple");
            Equal(24, s.MaxRemote.Value, "presets never touch MaxRemote");
            Equal(100f, s.MaxDisplayDistance.Value, "presets never touch the radius");
            Check(!s.ApplyPreset(QualityPreset.Quality), "same preset again is a no-op");
            s.GroupPreset();
            Check(s.Preset.Value == QualityPreset.Group && s.BitrateKbps.Value == 150 && s.MaxRemote.Value == 24 && s.MaxDisplayDistance.Value == 100f, "GroupPreset has no side effects");
            s.ApplyPreset(QualityPreset.LowBandwidth);
            s.ApplyPreset(QualityPreset.Auto);
            Check(s.Preset.Value == QualityPreset.Auto && s.Size.Value == 160, "Auto keeps the stored values (runtime substitutes the tier)");

            // Debounced save: a drag only marks the file dirty.
            s.Flush();
            string before = File.ReadAllText(path);
            revision = s.Revision;
            s.DisplaySize.Value = 1.3f; s.RequestSave();
            Check(s.SavePending, "save requested");
            s.FlushIfDue();
            Equal(before, File.ReadAllText(path), "no write before the 0.5 s debounce");
            Until(() => { s.FlushIfDue(); return !s.SavePending; }, 2, "debounced save happens");
            Check(File.ReadAllText(path).Contains("DisplaySize = 1.3"), "debounced value written");
            Check(s.Revision >= revision + 2, "Save bumps the revision too");

            // Clamp repairs garbage typed into the file.
            s.MenuHotkey.Value = "Banana"; s.CameraHotkey.Value = "none"; s.Size.Value = 333; s.MenuScale.Value = float.NaN; s.LastTab.Value = 9; s.Save();
            Equal("F4", s.MenuHotkey.Value, "invalid key name falls back to the default");
            Equal("None", s.CameraHotkey.Value, "None is a valid unassigned key");
            Equal(332, s.Size.Value, "size forced even");
            Check(s.MenuScale.Value >= .9f && s.MenuScale.Value <= 1.3f, "NaN menu scale repaired");
            Equal(5, s.LastTab.Value, "tab index clamped");

            // Reset keeps the camera state and choice, ffmpeg path and schema.
            s.Enabled.Value = true; s.DeviceName.Value = "@dev"; s.DeviceLabel.Value = "USB"; s.FfmpegPath.Value = @"C:\ff.exe";
            s.HudMode.Value = HudMode.Always; s.SetHotkey(HotkeyAction.Menu, "F13"); s.Receive.Value = false; s.Save();
            s.ResetToDefaults();
            Check(s.Enabled.Value && s.DeviceName.Value == "@dev" && s.DeviceLabel.Value == "USB" && s.FfmpegPath.Value == @"C:\ff.exe", "reset keeps camera, device and ffmpeg path");
            Check(s.Preset.Value == QualityPreset.Auto && s.HudMode.Value == HudMode.Problems && s.Receive.Value && s.MaxRemote.Value == 16, "reset restores defaults");
            Check(s.MenuHotkey.Value == "F4" && s.MenuKey.Value == KeyCode.F4, "reset restores keys (both storages)");
            Equal(7, s.Schema.Value, "schema untouched by reset");
        });
    }

    // ------------------------------------------------------------------ keys

    static void KeyNameMapping()
    {
        int mapped = 0;
        foreach (string name in Enum.GetNames(typeof(KeyCode)))
        {
            string key = KeyNames.MapKeyCodeName(name);
            if (key == null || key == KeyNames.Unassigned) continue;
            mapped++;
            Check(KeyNames.TryParse(key, out Key parsed) && parsed != Key.None, "KeyCode." + name + " maps to a valid Key name (" + key + ")");
            Equal(key, KeyNames.Canonical(parsed), "mapped name is canonical: " + name);
        }
        Check(mapped >= 100, "the table covers the keyboard (" + mapped + " names)");
        var table = new Dictionary<KeyCode, string>
        {
            [KeyCode.Alpha5] = "Digit5",
            [KeyCode.Keypad7] = "Numpad7",
            [KeyCode.Return] = "Enter",
            [KeyCode.BackQuote] = "Backquote",
            [KeyCode.LeftControl] = "LeftCtrl",
            [KeyCode.RightControl] = "RightCtrl",
            [KeyCode.LeftWindows] = "LeftMeta",
            [KeyCode.RightCommand] = "RightMeta",
            [KeyCode.Numlock] = "NumLock",
            [KeyCode.Print] = "PrintScreen",
            [KeyCode.Menu] = "ContextMenu",
            [KeyCode.KeypadEnter] = "NumpadEnter",
            [KeyCode.KeypadPlus] = "NumpadPlus",
            [KeyCode.KeypadPeriod] = "NumpadPeriod",
            [KeyCode.AltGr] = "RightAlt",
            [KeyCode.F4] = "F4",
            [KeyCode.F13] = "F13",
            [KeyCode.F15] = "F15",
            [KeyCode.A] = "A",
            [KeyCode.Space] = "Space",
            [KeyCode.PageDown] = "PageDown",
            [KeyCode.None] = "None",
        };
        foreach (var pair in table) Equal(pair.Value, KeyNames.FromKeyCode(pair.Key), "FromKeyCode " + pair.Key);
        foreach (var code in new[] { KeyCode.Mouse0, KeyCode.Mouse3, KeyCode.JoystickButton0, KeyCode.Exclaim })
            Equal("", KeyNames.FromKeyCode(code), code + " has no Input System key");

        for (int f = 13; f <= 24; f++)
        {
            string name = "F" + f.ToString(CultureInfo.InvariantCulture);
            Check(KeyNames.TryParse(name, out _), name + " accepted");
            Equal(KeyVerdict.Ok, KeyNames.Check(name), name + " is a free key");
        }
        foreach (var refused in new[] { "Escape", "Enter", "Space", "W", "A", "S", "D", "w" })
            Equal(KeyVerdict.Refused, KeyNames.Check(refused), refused + " refused");
        Equal(KeyVerdict.Steam, KeyNames.Check("F12"), "F12 is Steam");
        foreach (var director in new[] { "F6", "F7", "F8", "F9", "F10" }) Equal(KeyVerdict.Director, KeyNames.Check(director), director + " is PeakDirector");
        foreach (var bad in new[] { "", null, "Banana", "5", "F1, F2", "None", "IMESelected", " " })
            Equal(KeyVerdict.Invalid, KeyNames.Check(bad), "invalid: [" + bad + "]");
        Equal("F4", KeyNames.Normalize(" f4 "), "case and spaces normalised");
        Equal("None", KeyNames.Normalize("NONE"), "None normalised");
        Equal("RightAlt", KeyNames.Normalize("AltGr"), "alias resolves to the canonical name");
        Equal("LeftMeta", KeyNames.Normalize("LeftWindows"), "LeftWindows alias");
        Equal(null, KeyNames.Normalize("Mouse0"), "mouse buttons rejected");
        Equal("1", KeyNames.Display("Digit1"), "digit label");
        Equal("Num +", KeyNames.Display("NumpadPlus"), "numpad label");
        Equal("Пробел", KeyNames.Display("Space"), "Russian space label");
        Equal("не назначена", KeyNames.Display("None"), "unassigned label");
        Equal("F20", KeyNames.Display("F20"), "F20 label");
        Equal("F4", KeyNames.Default(HotkeyAction.Menu), "menu default");
        Equal("F3", KeyNames.Default(HotkeyAction.Camera), "camera default");
        Equal("F5", KeyNames.Default(HotkeyAction.Inspect), "inspect default");
        // Round trip for every key that the legacy enum can hold.
        foreach (string name in Enum.GetNames(typeof(Key)))
        {
            if (!KeyNames.TryParse(name, out Key key)) continue;
            string canonical = KeyNames.Canonical(key);
            if (KeyNames.TryToKeyCode(canonical, out KeyCode code)) Equal(canonical, KeyNames.FromKeyCode(code), "round trip " + canonical);
        }
        Check(FirstKeyWithoutKeyCode() != null, "some Input System keys have no legacy KeyCode (OEM keys)");
    }

    static string FirstKeyWithoutKeyCode()
    {
        foreach (string name in Enum.GetNames(typeof(Key)))
            if (KeyNames.TryParse(name, out Key key) && !KeyNames.TryToKeyCode(KeyNames.Canonical(key), out _)) return KeyNames.Canonical(key);
        return null;
    }

    static void HotkeyStorage()
    {
        WithConfig(PeakDirectorDefault, path =>
        {
            var s = Open(path);
            Equal(Key.F4, Hotkeys.KeyOf(HotkeyAction.Menu, s), "menu parses to F4");
            Check(s.SetHotkey(HotkeyAction.Menu, "f13"), "F13 assignable");
            Equal("F13", s.MenuHotkey.Value, "stored canonical");
            Equal(KeyCode.F13, s.MenuKey.Value, "dual-written to the 0.4.x entry");
            Equal(Key.F13, Hotkeys.KeyOf(HotkeyAction.Menu, s), "reader cache follows the new value");
            string modernOnly = FirstKeyWithoutKeyCode();
            Check(s.SetHotkey(HotkeyAction.Menu, modernOnly), modernOnly + " assignable");
            Equal(KeyCode.F13, s.MenuKey.Value, "legacy entry keeps the last representable key");
            Check(s.SetHotkey(HotkeyAction.Menu, "F24"), "F24 assignable");
            if (KeyNames.TryToKeyCode("F24", out KeyCode f24)) Equal(f24, s.MenuKey.Value, "F24 dual-written where Unity has it");
            Check(s.SetHotkey(HotkeyAction.Camera, "None"), "None clears a binding");
            Equal(Key.None, Hotkeys.KeyOf(HotkeyAction.Camera, s), "unassigned parses to None");
            Check(!s.SetHotkey(HotkeyAction.Inspect, "Mouse4"), "invalid names are refused");
            Equal("F5", s.InspectHotkey.Value, "refused name leaves the binding");
            s.SetHotkey(HotkeyAction.Inspect, "Digit7");
            Equal(KeyCode.Alpha7, s.InspectKey.Value, "digit dual-writes as Alpha7");
            s.ResetHotkeys();
            Check(s.MenuHotkey.Value == "F4" && s.CameraHotkey.Value == "F3" && s.InspectHotkey.Value == "F5", "keys reset");
            Check(s.MenuKey.Value == KeyCode.F4 && s.ToggleKey.Value == KeyCode.F3 && s.InspectKey.Value == KeyCode.F5, "legacy keys reset");
            s.Flush();
            HasLine(path, "Camera = F3", "hotkey file entry");

            Check(!Hotkeys.Capturing && !Hotkeys.Blocked, "idle");
            Hotkeys.BeginCapture(HotkeyAction.Camera);
            Check(Hotkeys.Capturing && Hotkeys.Blocked && Hotkeys.CaptureAction == HotkeyAction.Camera, "capture blocks every mod hotkey");
            Hotkeys.CancelCapture();
            Check(!Hotkeys.Capturing && !Hotkeys.TryTakeCaptured(out _, out _), "cancel leaves nothing captured");
            Hotkeys.TypingInMenu = true; Check(Hotkeys.Blocked, "typing in the search box blocks hotkeys"); Hotkeys.TypingInMenu = false;
        });
    }

    // ------------------------------------------------------------------ peer states

    static PeerFacts Base() => new PeerFacts
    {
        Protocol = 3,
        ReceiveOn = true,
        Streaming = true,
        HasCharacter = true,
        Watched = true,
        InRadius = true,
        HasRemote = true,
        Presence = RemoteState.Live,
        PresenceSeconds = 30
    };

    static void PeerStateOrder()
    {
        var cases = new List<(string Name, Func<PeerFacts, PeerFacts> Edit, PeerState Expected)>
        {
            ("self beats everything", f => { f.IsSelf = true; f.Protocol = 0; f.Hidden = true; return f; }, PeerState.Self),
            ("no mod", f => { f.Protocol = 0; f.Hidden = true; f.ReceiveOn = false; return f; }, PeerState.NoMod),
            ("0.4.x is old", f => { f.Protocol = 2; f.Hidden = true; return f; }, PeerState.OldVersion),
            ("newer protocol is also incompatible", f => { f.Protocol = 4; return f; }, PeerState.OldVersion),
            ("hidden beats receive off", f => { f.Hidden = true; f.ReceiveOn = false; f.Streaming = false; return f; }, PeerState.Hidden),
            ("receive off beats camera off", f => { f.ReceiveOn = false; f.Streaming = false; return f; }, PeerState.ReceiveOff),
            ("camera off beats loading", f => { f.Streaming = false; f.HasCharacter = false; return f; }, PeerState.CameraOff),
            ("loading beats presence", f => { f.HasCharacter = false; return f; }, PeerState.Loading),
            ("remote connecting", f => { f.Presence = RemoteState.Connecting; return f; }, PeerState.Connecting),
            ("remote stalled", f => { f.Presence = RemoteState.Stalled; return f; }, PeerState.Stalled),
            ("remote frozen", f => { f.Presence = RemoteState.Frozen; return f; }, PeerState.Freezing),
            ("live but 3 freezes/min", f => { f.FreezesPerMinute = 3; return f; }, PeerState.Freezing),
            ("live with 2 freezes/min", f => { f.FreezesPerMinute = 2; return f; }, PeerState.Live),
            ("live", f => f, PeerState.Live),
            ("short switch keeps the picture", f => { f.Presence = RemoteState.Switching; f.PresenceSeconds = 1; return f; }, PeerState.Live),
            ("long switch reads as freezing", f => { f.Presence = RemoteState.Switching; f.PresenceSeconds = 4; return f; }, PeerState.Freezing),
            ("ended remote waits for the next stream", f => { f.Presence = RemoteState.Ended; return f; }, PeerState.Connecting),
            ("a live remote outside the radius stays live (grace)", f => { f.InRadius = false; f.OverLimit = true; return f; }, PeerState.Live),
            ("watched without a remote yet", f => { f.HasRemote = false; return f; }, PeerState.Connecting),
            ("far", f => { f.HasRemote = false; f.Watched = false; f.InRadius = false; f.OverLimit = true; return f; }, PeerState.Far),
            ("limit", f => { f.HasRemote = false; f.Watched = false; f.OverLimit = true; return f; }, PeerState.Limit),
            ("in radius, not yet watched", f => { f.HasRemote = false; f.Watched = false; return f; }, PeerState.Connecting),
        };
        var covered = new HashSet<PeerState>();
        foreach (var c in cases)
        {
            var (state, _) = PeerStates.Derive(c.Edit(Base()));
            Equal(c.Expected, state, c.Name);
            covered.Add(state);
        }
        foreach (PeerState state in Enum.GetValues(typeof(PeerState))) Check(covered.Contains(state), "table covers " + state);
        var stalled = Base(); stalled.Presence = RemoteState.Stalled; stalled.PresenceSeconds = 3.4;
        Check(Math.Abs(PeerStates.Derive(stalled).Seconds - 15.4) < 1e-9, "stalled seconds count from the last picture");
    }

    static void PeerStateTexts()
    {
        var pills = new Dictionary<PeerState, (string Pill, Tone Tone)>
        {
            [PeerState.NoMod] = ("НЕТ МОДА", Tone.Bad),
            [PeerState.OldVersion] = ("СТАРАЯ ВЕРСИЯ", Tone.Bad),
            [PeerState.Hidden] = ("СКРЫТ ВАМИ", Tone.Neutral),
            [PeerState.ReceiveOff] = ("ПРИЁМ ВЫКЛ", Tone.Neutral),
            [PeerState.CameraOff] = ("КАМЕРА ВЫКЛ", Tone.Neutral),
            [PeerState.Loading] = ("ЗАГРУЖАЕТСЯ", Tone.Neutral),
            [PeerState.Connecting] = ("ПОДКЛЮЧАЕМСЯ", Tone.Info),
            [PeerState.Stalled] = ("НЕТ КАРТИНКИ", Tone.Bad),
            [PeerState.Freezing] = ("ЗАМИРАЕТ", Tone.Warn),
            [PeerState.Live] = ("ВИДЕО ИДЁТ", Tone.Ok),
            [PeerState.Far] = ("ДАЛЕКО", Tone.Neutral),
            [PeerState.Limit] = ("ЛИМИТ", Tone.Neutral),
        };
        foreach (var pair in pills)
        {
            Equal(pair.Value.Pill, PeerStates.Pill(pair.Key, 2), "pill " + pair.Key);
            Equal(pair.Value.Tone, PeerStates.ToneOf(pair.Key), "tone " + pair.Key);
            Check(PeerStates.Explain(pair.Key, 0, 0, 2, 250, 16).Length > 10, "explanation " + pair.Key);
        }
        Equal("НОВЕЕ ВАШЕЙ", PeerStates.Pill(PeerState.OldVersion, 4), "a newer peer is not called old");
        Equal("У игрока 0.4.x — видео между вами не передаётся. Нужна " + BuildInfo.Version + ".", PeerStates.Explain(PeerState.OldVersion, 0, 0, 2, 250, 16), "old version text");
        Equal("Дальше 250 м — подойдите ближе или увеличьте дальность.", PeerStates.Explain(PeerState.Far, 0, 0, 3, 250f, 16), "far text");
        Equal("Показано максимум камер (16).", PeerStates.Explain(PeerState.Limit, 0, 0, 3, 250f, 16), "limit text");
        Equal("Нет новой картинки 15 с — переподключаемся.", PeerStates.Explain(PeerState.Stalled, 15.4, 0, 3, 250f, 16), "stalled text");
        Equal("Связь хорошая.", PeerStates.Explain(PeerState.Live, 0, 0, 3, 250f, 16), "live text");
        Equal("Иногда замирает (2 раза за минуту).", PeerStates.Explain(PeerState.Live, 0, 2, 3, 250f, 16), "live with freezes");
        Equal("Иногда замирает (1 раз за минуту).", PeerStates.Explain(PeerState.Live, 0, 1, 3, 250f, 16), "singular freeze");
        Equal("Игрок не включил камеру (у него F3).", PeerStates.Explain(PeerState.CameraOff, 0, 0, 3, 250f, 16), "camera off text");
        Check(PeerStates.Rank(PeerState.Self) < PeerStates.Rank(PeerState.Live) && PeerStates.Rank(PeerState.Live) < PeerStates.Rank(PeerState.Stalled)
            && PeerStates.Rank(PeerState.Stalled) < PeerStates.Rank(PeerState.Far) && PeerStates.Rank(PeerState.Far) < PeerStates.Rank(PeerState.NoMod), "sort: self, live, problems, neutral, no mod");
        Check(PeerStates.Receiving(PeerState.Freezing) && PeerStates.Receiving(PeerState.Live) && !PeerStates.Receiving(PeerState.Connecting), "receiving states");
        var line = HealthCheck.PeerLine(new PeerView { Name = "Саня", State = PeerState.Freezing, FreezesPerMinute = 4, SeesMe = true, Protocol = 3 });
        Equal("Саня — видит вас · от него: замирает 4/мин", line, "per-player line");
    }

    // ------------------------------------------------------------------ texts

    static void PluralsAndErrors()
    {
        var forms = new Dictionary<long, string>
        {
            [0] = "игроков",
            [1] = "игрок",
            [2] = "игрока",
            [4] = "игрока",
            [5] = "игроков",
            [11] = "игроков",
            [12] = "игроков",
            [14] = "игроков",
            [21] = "игрок",
            [22] = "игрока",
            [25] = "игроков",
            [101] = "игрок",
            [111] = "игроков",
            [-1] = "игрок"
        };
        foreach (var pair in forms) Equal(pair.Value, Strings.Plural(pair.Key, "игрок", "игрока", "игроков"), "plural " + pair.Key);
        Equal("21 камеру", Strings.Cameras(21), "accusative cameras");
        Equal("5 игроков", Strings.Players(5), "players count");
        Equal("2 игрокам", Strings.PlayersDative(2), "dative");
        Equal("15 кадров/с", Strings.FramesPerSecond(14.6), "fps rounds");
        Equal("1 кадр/с", Strings.FramesPerSecond(1), "fps singular");
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ru-RU");
            Equal("0,95", Strings.Decimal(.95, 2), "decimal comma");
            Equal("1234", Strings.Int(1234), "no group separator");
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            Equal("2,5", Strings.Decimal(2.5, 1), "decimal comma whatever the culture");
        }
        finally { CultureInfo.CurrentCulture = culture; }
        Equal("0", Strings.Decimal(double.NaN, 0), "NaN is safe");
        Equal("Вас видят: Саня, Коля, Лёша", Strings.Viewers(new[] { "Саня", "Коля", "Лёша" }, 3), "up to three names");
        Equal("Вас видят 5 игроков", Strings.Viewers(new[] { "a", "b", "c", "d", "e" }, 5), "more than three");
        Equal("Вас видят: Саня", Strings.Viewers(new[] { "Саня" }, 1), "one name");
        Equal("", Strings.Viewers(new string[0], 0), "nobody");

        var raw = new Dictionary<string, string>
        {
            ["ffmpeg.exe not found at C:\\x"] = "Не найден компонент видео (ffmpeg). Переустановите мод установщиком.",
            ["No matching video devices"] = "Камеры не найдены",
            ["[dshow] Could not run graph"] = "Камера занята другой программой",
            ["Device or resource busy"] = "Камера занята другой программой",
            ["av_read_frame: I/O error"] = "Камера занята другой программой",
            ["No first frame within timeout (8 s)"] = "Камера не присылает изображение",
            ["No new frames for 5 seconds"] = "Камера перестала присылать кадры",
            ["Encoder failed: pipe closed"] = "Сбой сжатия видео",
            ["Camera enumeration timed out"] = "Поиск камер завис",
            ["Camera stream stopped"] = "Камера отключилась во время работы.",
            ["Device closed the stream"] = "Камера отключилась во время работы.",
        };
        foreach (var pair in raw)
        {
            string text = Strings.TranslateError(pair.Key);
            Check(text.StartsWith(pair.Value, StringComparison.Ordinal), "translation of [" + pair.Key + "] got [" + text + "]");
            Check(Strings.IsKnownError(pair.Key) && Strings.ShortError(pair.Key) != "не запустилась", "short form of " + pair.Key);
        }
        Equal(Strings.ModeFallbackNote, Strings.TranslateError("Could not set video options"), "mode fallback is information only");
        Check(Strings.IsInfoOnly("dshow: Could not set video options") && Strings.IsKnownError("Could not set video options"), "info-only flag");
        Equal(Strings.GenericError, Strings.TranslateError("something exploded"), "unknown error");
        Check(!Strings.IsKnownError("something exploded"), "unknown errors offer «Подробнее»");
        Equal("", Strings.TranslateError(""), "no error, no text");
        Check(Strings.TranslateError("No camera supplied a frame. A: No first frame within timeout | B: Could not run graph").StartsWith("Камера занята", StringComparison.Ordinal), "the actionable failure wins in a composite message");
        Equal("Камера: занята другой программой. Откройте меню (F4)", Strings.ToastCameraError("Could not run graph", "F4"), "error toast");
        var states = new Dictionary<string, string>
        {
            ["stopped"] = "Выключена",
            ["stopping"] = "Выключается…",
            ["starting"] = "Включается…",
            ["enumerating"] = "Ищем камеру…",
            ["running"] = "Работает",
            ["retrying"] = "Переподключение…",
            ["opening: USB Cam"] = "Подключаемся к «USB Cam»…"
        };
        foreach (var pair in states) Equal(pair.Value, Strings.StateText(pair.Key), "state " + pair.Key);
        Equal(CameraPhase.Opening, CameraCard.PhaseFromState("opening: USB"), "opening phase");
        Equal(CameraPhase.Searching, CameraCard.PhaseFromState("enumerating"), "enumerating phase");
        Equal(CameraPhase.Off, CameraCard.PhaseFromState(null), "null state is off");
        Equal("Качество камеры: Группа — вас смотрят 7", Strings.ToastAutoTier(QualityPreset.Group, 7), "auto tier toast");
        Equal("Клавиша «Открыть это меню»: F13", Strings.ToastKeyAssigned(HotkeyAction.Menu, "F13"), "key toast");
        Check(Strings.ToastOldVersion("Коля").Contains("Коля") && Strings.ToastOldVersion("Коля").Contains(BuildInfo.Version), "old version toast");
        foreach (QualityPreset p in Enum.GetValues(typeof(QualityPreset))) Check(Strings.TierName(p).Length > 0, "tier name " + p);
    }

    // ------------------------------------------------------------------ camera card and HUD

    static CameraStatus Cam(CameraPhase phase, bool broadcast = true, bool preview = false) => new CameraStatus
    {
        Phase = phase,
        Device = "USB Cam",
        RetryAttempt = 2,
        RetryMax = 3,
        BroadcastSetting = broadcast,
        Broadcasting = broadcast && phase == CameraPhase.Running,
        PreviewOnly = preview,
        InRoom = true,
        CaptureFps = 30,
        EncodeFps = 15
    };

    static void CameraCardStates()
    {
        Equal(CardKind.Live, CameraCard.Derive(Cam(CameraPhase.Running), true, 3, 4), "on air");
        Equal(CardKind.NoViewers, CameraCard.Derive(Cam(CameraPhase.Running), true, 0, 4), "nobody watching");
        Equal(CardKind.Ready, CameraCard.Derive(Cam(CameraPhase.Running), true, 0, 0), "alone");
        Equal(CardKind.Starting, CameraCard.Derive(Cam(CameraPhase.Opening), true, 0, 0), "opening");
        Equal(CardKind.Starting, CameraCard.Derive(Cam(CameraPhase.Off), true, 0, 0), "enabled but idle supervisor reads as starting");
        Equal(CardKind.Retrying, CameraCard.Derive(Cam(CameraPhase.Retrying), true, 2, 2), "retrying");
        Equal(CardKind.Error, CameraCard.Derive(Cam(CameraPhase.Error), true, 0, 2), "error");
        Equal(CardKind.SelfOnly, CameraCard.Derive(Cam(CameraPhase.Running, false), true, 0, 3), "broadcast off");
        Equal(CardKind.Off, CameraCard.Derive(Cam(CameraPhase.Off), false, 0, 3), "off");
        Equal(CardKind.Off, CameraCard.Derive(Cam(CameraPhase.Error), false, 0, 3), "off after an error");
        Equal(CardKind.Stopping, CameraCard.Derive(Cam(CameraPhase.Running), false, 3, 3), "switch off while still running");
        Equal(CardKind.Preview, CameraCard.Derive(Cam(CameraPhase.Running, true, true), false, 0, 3), "check-camera preview");
        // The pill never contradicts the switch.
        foreach (CameraPhase phase in Enum.GetValues(typeof(CameraPhase)))
        {
            var on = CameraCard.Derive(Cam(phase), true, 1, 1);
            var off = CameraCard.Derive(Cam(phase), false, 1, 1);
            Check(on != CardKind.Off && on != CardKind.Stopping, "enabled never shows ВЫКЛЮЧЕНА (" + phase + ")");
            Check(off == CardKind.Off || off == CardKind.Stopping, "disabled never shows an on state (" + phase + ")");
        }
        var pills = new Dictionary<CardKind, string>
        {
            [CardKind.Live] = "В ЭФИРЕ",
            [CardKind.NoViewers] = "НИКТО НЕ СМОТРИТ",
            [CardKind.Ready] = "ГОТОВО",
            [CardKind.Starting] = "ВКЛЮЧАЕТСЯ…",
            [CardKind.Retrying] = "ПЕРЕПОДКЛЮЧЕНИЕ",
            [CardKind.Error] = "ОШИБКА",
            [CardKind.SelfOnly] = "ТОЛЬКО ДЛЯ СЕБЯ",
            [CardKind.Off] = "ВЫКЛЮЧЕНА"
        };
        foreach (var pair in pills) Equal(pair.Value, CameraCard.Pill(pair.Key), "pill " + pair.Key);
        Equal(Tone.Ok, CameraCard.ToneOf(CardKind.Live), "live is ok");
        Equal(Tone.Warn, CameraCard.ToneOf(CardKind.NoViewers), "no viewers is warn");
        Equal(Tone.Info, CameraCard.ToneOf(CardKind.Ready), "ready is info");
        Equal(Tone.Bad, CameraCard.ToneOf(CardKind.Error), "error is bad");
        Equal(Tone.Neutral, CameraCard.ToneOf(CardKind.Off), "off is grey");
        Equal("Подключаемся к «USB Cam»…", CameraCard.MainLine(CardKind.Starting, Cam(CameraPhase.Opening), ""), "starting line");
        Equal("Камера перестала отвечать — пробуем снова (2 из 3)…", CameraCard.MainLine(CardKind.Retrying, Cam(CameraPhase.Retrying), ""), "retry line");
        var error = Cam(CameraPhase.Error); error.RawError = "Could not run graph"; error.NextRetryIn = 29.2;
        Check(CameraCard.MainLine(CardKind.Error, error, "").EndsWith("Следующая попытка через 30 с.", StringComparison.Ordinal), "background retry countdown");
        Equal("Вас видят: Саня", CameraCard.MainLine(CardKind.Live, Cam(CameraPhase.Running), "Вас видят: Саня"), "live line");
        Equal("Вас никто не видит. Камера свободна для других программ.", CameraCard.MainLine(CardKind.Off, Cam(CameraPhase.Off), ""), "off line");
    }

    static void HudRules()
    {
        var hud = new HudModel();
        Equal(HudKind.Hidden, hud.Evaluate(0, HudMode.Problems, CardKind.Live, 3, 0, 0), "healthy: hidden in Problems mode");
        Equal(HudKind.Live, hud.Evaluate(0, HudMode.Always, CardKind.Live, 3, 0, 0), "Always shows the ok state");
        Equal(HudKind.Off, hud.Evaluate(0, HudMode.Problems, CardKind.Off, 2, 0, 0), "camera off with mod peers (RC6)");
        Equal(HudKind.Hidden, hud.Evaluate(0, HudMode.Problems, CardKind.Off, 0, 0, 0), "camera off alone is not a problem");
        Equal(HudKind.Error, hud.Evaluate(0, HudMode.Problems, CardKind.Error, 0, 0, 0), "error");
        Equal(HudKind.Retrying, hud.Evaluate(0, HudMode.Problems, CardKind.Retrying, 0, 0, 0), "retrying");
        Equal(HudKind.Hidden, hud.Evaluate(0, HudMode.Off, CardKind.Error, 3, 9, 99), "Off hides everything");
        Equal(HudKind.Freezing, hud.Evaluate(1, HudMode.Problems, CardKind.Live, 3, 6, 0), "6 freezes/min");
        Equal(HudKind.Hidden, hud.Evaluate(1, HudMode.Problems, CardKind.Live, 3, 5, 59), "below both thresholds");
        Equal(HudKind.Drops, hud.Evaluate(1, HudMode.Problems, CardKind.Live, 3, 0, 60), "60 drops/min");
        Equal(HudKind.Hidden, hud.Evaluate(100, HudMode.Problems, CardKind.NoViewers, 2, 0, 0), "nobody watching starts the 20 s timer");
        Equal(HudKind.Hidden, hud.Evaluate(119, HudMode.Problems, CardKind.NoViewers, 2, 0, 0), "still within 20 s");
        Equal(HudKind.NoViewers, hud.Evaluate(120.5, HudMode.Problems, CardKind.NoViewers, 2, 0, 0), "after 20 s");
        Equal(HudKind.Hidden, hud.Evaluate(121, HudMode.Problems, CardKind.Live, 2, 0, 0), "a viewer resets it");
        Equal(HudKind.Hidden, hud.Evaluate(130, HudMode.Problems, CardKind.NoViewers, 2, 0, 0), "timer restarts");
        Equal("Камера · видят 3", HudModel.Text(HudKind.Live, 3, "F4"), "live text");
        Equal("Камера · видит 1", HudModel.Text(HudKind.Live, 1, "F4"), "singular viewer");
        Equal("Камера · никто не видит", HudModel.Text(HudKind.NoViewers, 0, "F4"), "nobody text");
        Equal("Камера выключена", HudModel.Text(HudKind.Off, 0, "F4"), "off text");
        Equal("Камера: ошибка — F13", HudModel.Text(HudKind.Error, 0, "F13"), "error text uses the configured key");
        Equal("Камеры замирают", HudModel.Text(HudKind.Freezing, 0, "F4"), "freezing text");
        Equal("●", HudModel.Icon(HudKind.Live), "live icon"); Equal("○", HudModel.Icon(HudKind.Off), "off icon"); Equal("▲", HudModel.Icon(HudKind.Error), "error icon");
        Equal(Tone.Ok, HudModel.ToneOf(HudKind.Live), "hud live tone");
        Equal(Tone.Neutral, HudModel.ToneOf(HudKind.Off), "hud off is grey (warn border drawn separately)");
    }

    // ------------------------------------------------------------------ video draft and checklist

    static void VideoDraftRules()
    {
        WithConfig(PeakDirectorDefault, path =>
        {
            var s = Open(path);
            s.ApplyPreset(QualityPreset.Auto); s.Save();
            var current = VideoDraft.Current(s, Presets.Group);
            Check(current.Size == 240 && current.Fps == 10 && current.Kbps == 150, "Auto shows the active tier");
            var draft = new VideoDraft();
            Check(!draft.Dirty(current), "fresh draft is clean (Apply bar hidden)");
            draft.SetSize(240, current);
            Check(!draft.Dirty(current), "picking the current value is a no-op");
            Check(!draft.Apply(s, current), "a no-op Apply changes nothing");
            draft.SetSize(360, current); draft.SetFps(15, current); draft.SetKbps(450, current);
            Check(draft.Dirty(current), "edited draft is dirty");
            draft.SetSize(240, current); draft.SetFps(10, current); draft.SetKbps(150, current);
            Check(!draft.Dirty(current), "editing back clears the draft");
            draft.SetSize(360, current); draft.SetFps(15, current); draft.SetKbps(450, current);
            Check(draft.Apply(s, current), "apply reports a change");
            Equal(QualityPreset.Quality, s.Preset.Value, "an exact preset triple selects that preset");
            Check(!draft.Dirty(VideoDraft.Current(s, Presets.Group)), "draft cleared after apply");
            Check(!s.RecommendAuto.Value, "a manual choice dismisses the Auto hint");

            current = VideoDraft.Current(s, Presets.Group);
            Check(current.Size == 360, "fixed preset shows its own values, not the tier");
            draft.SetKbps(600, current);
            draft.Apply(s, current);
            Equal(QualityPreset.Custom, s.Preset.Value, "an off-table triple is Custom");
            Equal(600, s.BitrateKbps.Value, "custom bitrate stored");

            current = VideoDraft.Current(s, Presets.Group);
            Equal(0, current.Mode, "capture mode Auto");
            draft.SetMode(2, current); draft.SetMirror(!current.Mirror, current);
            int revision = s.Revision;
            Check(draft.Apply(s, current), "mode + mirror apply");
            Check(s.CaptureMode.Value == CaptureModeSetting.Requested && s.CaptureWidth.Value == 640 && s.CaptureHeight.Value == 480, "640×480 requested");
            Check(s.Mirror.Value != current.Mirror && s.Revision > revision, "mirror toggled");
            Check(!s.Snapshot("x", 1).CaptureModeAuto, "Requested reaches the media request");
            current = VideoDraft.Current(s, Presets.Group);
            Equal(2, current.Mode, "mode reads back");
            draft.SetFallback(!current.Fallback, current);
            draft.ClearQuality();
            Check(draft.Dirty(current), "ClearQuality keeps non-quality edits");
            draft.Clear();
            Check(!draft.Dirty(current), "Cancel clears everything");
            Equal(QualityPreset.Group, VideoDraft.PresetFor(240, 10, 150), "group triple");
            Equal(QualityPreset.Custom, VideoDraft.PresetFor(240, 10, 180), "0.4.x group triple is Custom in the editor");
            Equal(3, VideoDraft.IndexOf(VideoDraft.Bitrates, 450), "index lookup");
        });
    }

    static void HealthRules()
    {
        var check = new HealthCheck();
        var net = new NetworkHealth { InRoom = true, PingMs = 50, Region = "eu", DedicatedChannel = true };
        var peers = new List<PeerView>
        {
            new PeerView { Actor = 1, IsSelf = true, Name = "Я", Protocol = 3 },
            new PeerView { Actor = 2, Name = "Саня", Protocol = 3, State = PeerState.Live, SeesMe = true },
            new PeerView { Actor = 3, Name = "Коля", Protocol = 3, State = PeerState.Live, SeesMe = true, FreezesPerMinute = 1 },
        };
        var cam = Cam(CameraPhase.Running);
        check.Update(0, cam, true, true, 15, net, peers);
        Equal(Tone.Ok, check.Overall, "healthy room");
        Equal("ВСЁ ХОРОШО", check.OverallPill, "ok pill");
        Equal("Всё в порядке. Вас видят 2 игрока, вы видите 2 камеры.", check.Summary, "ok summary with plurals");
        Equal(2, check.Viewers, "viewers counted");
        Equal(Tone.Ok, check.Server.Tone, "50 ms ok");
        Check(check.Server.Text.Contains("регион eu"), "region shown");

        net.PingMs = 120; check.Update(1, cam, true, true, 15, net, peers);
        Equal(Tone.Warn, check.Server.Tone, "120 ms warn");
        net.PingMs = 200; check.Update(2, cam, true, true, 15, net, peers);
        Equal(Tone.Bad, check.Server.Tone, "200 ms bad");
        Equal(Tone.Bad, check.Overall, "worst row wins");
        Check(check.Summary.StartsWith("Есть проблемы — см. ниже. Сервер игры:", StringComparison.Ordinal), "summary names the first failing row");
        net.PingMs = 40;

        net.DropsPerMinute = 31; check.Update(3, cam, true, true, 15, net, peers);
        Check(check.Send.Tone == Tone.Warn && check.Send.Action == CheckAction.LowBandwidth, "31 drops/min warn with the LowBandwidth action");
        net.DropsPerMinute = 121; check.Update(4, cam, true, true, 15, net, peers);
        Equal(Tone.Bad, check.Send.Tone, "121 drops/min bad");
        net.DropsPerMinute = 0;

        cam.CaptureFps = 8;
        check.Update(10, cam, true, true, 15, net, peers);
        Equal(Tone.Ok, check.Camera.Tone, "one slow sample is not a warning");
        check.Update(21, cam, true, true, 15, net, peers);
        Equal(Tone.Warn, check.Camera.Tone, "slow capture for 10 s warns");
        cam.CaptureFps = 30;

        peers.Add(new PeerView { Actor = 4, Name = "Лёша", Protocol = 0, State = PeerState.NoMod });
        peers.Add(new PeerView { Actor = 5, Name = "Петя", Protocol = 2, State = PeerState.OldVersion });
        peers.Add(new PeerView { Actor = 6, Name = "Ваня", Protocol = 3, State = PeerState.Stalled, StateSeconds = 14 });
        check.Update(30, cam, true, true, 15, net, peers);
        Equal(Tone.Bad, check.Versions.Tone, "missing/old mod is bad");
        Check(check.Versions.Text.Contains("Лёша") && check.Versions.Text.Contains("Петя"), "names listed");
        Check(check.Receive.Tone == Tone.Bad && check.Receive.Action == CheckAction.OpenPlayers, "a stalled player is bad with a Players action");
        Equal(5, check.PeerLines.Count, "one line per other player");

        net.HitchesPerMinute = 3; net.ModAverageMs = 1.5; check.Update(31, cam, true, true, 15, net, peers);
        Equal(Tone.Warn, check.ModLoad.Tone, "1.5 ms warn");
        net.ModAverageMs = 3.5; check.Update(32, cam, true, true, 15, net, peers);
        Equal(Tone.Bad, check.ModLoad.Tone, "3.5 ms bad");
        net.RejectedChunks = 0; check.Update(40, cam, true, true, 15, net, peers);
        net.RejectedChunks = 50; check.Update(45, cam, true, true, 15, net, peers);
        Check(check.Overload.Tone == Tone.Warn && check.RejectedPerMinute > 0, "rejected chunks warn");

        var idle = new HealthCheck();
        idle.Update(0, new CameraStatus(), false, true, 15, new NetworkHealth(), new List<PeerView>());
        Equal(Tone.Neutral, idle.Overall, "nothing to check");
        Equal("НЕЧЕГО ПРОВЕРЯТЬ", idle.OverallPill, "idle pill");
        string report = check.Report();
        Check(report.StartsWith("PEAK Webcam " + BuildInfo.Version, StringComparison.Ordinal) && report.Contains("[X] Версии") && report.Contains("Ваня — "), "report is readable Russian with per-player lines");
    }

    // ------------------------------------------------------------------ toasts and inspect

    static void ToastsAndInspect()
    {
        Toasts.Clear(); Toasts.Enabled = true;
        Check(!Toasts.Active, "no toast");
        Toasts.Show(Strings.ToastCameraOn, ToastKind.Ok);
        Check(Toasts.Active, "toast active");
        Toasts.Enabled = false;
        Toasts.Clear();
        Toasts.Show("info while off");
        Check(!Toasts.Active, "disabled toasts drop info");
        Toasts.Show("Камера: занята другой программой. Откройте меню (F4)", ToastKind.Bad);
        Check(Toasts.Active, "errors are shown even when toasts are off");
        Toasts.Enabled = true;
        Until(() => !Toasts.Active, Toasts.Lifetime + 1, "toast expires after 2.5 s");

        InspectView.Stop();
        Check(!InspectView.Enabled, "inspect off");
        InspectView.ShowFor(.3f);
        Check(InspectView.Enabled && InspectView.SecondsLeft > 0 && InspectView.SecondsLeft <= .31, "timed inspect on");
        Until(() => !InspectView.Enabled, 2, "timed inspect ends on its own");
        InspectView.Toggle(5);
        Check(InspectView.Enabled, "toggle starts a timed view");
        InspectView.Toggle(5);
        Check(!InspectView.Enabled, "toggle ends it");
        InspectView.Enabled = true;
        Check(InspectView.Enabled && InspectView.SecondsLeft == 0, "untimed view for RuntimeAudit");
        InspectView.Enabled = false;
        Equal(.35f, SettingsMigration.RoundTo(.349999f, .05), "round to grid");
        Check(float.IsNaN(SettingsMigration.RoundTo(float.NaN, .05)), "NaN passes through to Clamp");
    }

    static bool HasCyrillic(string text) { foreach (char c in text ?? "") if (c >= 0x0400 && c <= 0x04FF) return true; return false; }

    // Russian is what every other case asserts, so the language is always put back.
    static void Languages()
    {
        Equal(L.Ru, L.Resolve(UiLanguage.Auto, "Russian", "English"), "auto follows the game language");
        Equal(L.Uk, L.Resolve(UiLanguage.Auto, "Ukrainian", "Russian"), "the game wins over the system");
        Equal(L.En, L.Resolve(UiLanguage.Auto, "German", "Russian"), "any other game language gives English");
        Equal(L.Ru, L.Resolve(UiLanguage.Auto, null, "ru-RU"), "no game language: the system decides");
        Equal(L.En, L.Resolve(UiLanguage.Auto, null, null), "nothing known: English");
        Equal(L.Uk, L.Resolve(UiLanguage.Ukrainian, "Russian", "Russian"), "an explicit choice wins");
        try
        {
            foreach (int language in new[] { L.En, L.Uk })
            {
                int version = L.Version;
                L.Set(language);
                Check(L.Version != version, "a change bumps the version");
                var texts = new List<string>();
                foreach (CardKind kind in Enum.GetValues(typeof(CardKind)))
                {
                    texts.Add(CameraCard.Pill(kind));
                    texts.Add(CameraCard.MainLine(kind, new CameraStatus { Device = "Cam", RawError = "Could not run graph", RetryAttempt = 1, RetryMax = 3 }, Strings.Viewers(new[] { "a", "b" }, 2)));
                }
                foreach (PeerState state in Enum.GetValues(typeof(PeerState)))
                {
                    texts.Add(PeerStates.Pill(state, 3)); texts.Add(PeerStates.Pill(state, 2));
                    texts.Add(PeerStates.Explain(state, 15, 2, 3, 250f, 16)); texts.Add(PeerStates.Explain(state, 0, 0, 2, 250f, 16));
                }
                foreach (HudKind kind in Enum.GetValues(typeof(HudKind))) texts.Add(HudModel.Text(kind, 3, "F4"));
                foreach (QualityPreset preset in Enum.GetValues(typeof(QualityPreset))) texts.Add(Strings.TierName(preset));
                foreach (string raw in new[] { "ffmpeg.exe not found", "Could not run graph", "No first frame within timeout", "No new frames for 5 seconds", "something unknown" })
                    texts.Add(Strings.TranslateError(raw));
                texts.Add(Strings.Viewers(new[] { "a", "b", "c", "d", "e" }, 5)); texts.Add(Strings.Players(1)); texts.Add(Strings.Cameras(5)); texts.Add(Strings.FramesPerSecond(15));
                foreach (HotkeyAction action in Enum.GetValues(typeof(HotkeyAction))) texts.Add(Strings.ActionName(action));
                foreach (string text in texts)
                {
                    Check(!string.IsNullOrEmpty(text) || language == L.En || language == L.Uk, "text exists");
                    if (language == L.En) Check(!HasCyrillic(text), "English text has no Cyrillic: " + text);
                }
                if (language == L.En)
                {
                    Equal("1.5", Strings.Decimal(1.5, 1), "English uses a decimal point");
                    Equal("1 player", Strings.Players(1), "English singular");
                    Equal("5 players", Strings.Players(5), "English plural");
                }
                else
                {
                    Equal("1,5", Strings.Decimal(1.5, 1), "Ukrainian uses a decimal comma");
                    Equal("гравець", L.Plural(21, "игрок", "игрока", "игроков", "player", "players", "гравець", "гравці", "гравців"), "Ukrainian one-form");
                    Equal("гравці", L.Plural(3, "игрок", "игрока", "игроков", "player", "players", "гравець", "гравці", "гравців"), "Ukrainian few-form");
                    Check(CameraCard.Pill(CardKind.Off) != "ВЫКЛЮЧЕНА", "Ukrainian differs from Russian");
                }
            }
        }
        finally { L.Set(L.Ru); }
        Equal("ВЫКЛЮЧЕНА", CameraCard.Pill(CardKind.Off), "Russian is back");
    }
}
