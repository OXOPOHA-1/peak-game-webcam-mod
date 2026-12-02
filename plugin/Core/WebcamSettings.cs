using System;
using System.Collections.Generic;
using System.IO;
using BepInEx.Configuration;
using UnityEngine;
using PeakWebcam.Media;

namespace PeakWebcam
{
    // All config entries. Section/key names of 0.4.x entries never move: existing users and the
    // installers of PEAK Director (another mod by the same author) depend on them. New 0.5.0 keys arrive through Schema 7.
    // Main thread only. Unity-free, so tests construct it over a temp ConfigFile.
    public sealed class WebcamSettings
    {
        // 0.4.x entries
        public ConfigEntry<bool> Enabled, ShowSelf, Broadcast, Receive, Mirror, FlipVertical, ThirdPersonTest, AutoFallback;
        public ConfigEntry<string> DeviceName, FfmpegPath;
        public ConfigEntry<int> CaptureWidth, CaptureHeight, CaptureFps, Size, SendFps, BitrateKbps, MaxRemote;
        public ConfigEntry<float> DisplaySize, HeadGap, MaxDisplayDistance;
        public ConfigEntry<DisplayShape> Shape;
        public ConfigEntry<KeyCode> MenuKey, ToggleKey, InspectKey;
        // 0.5.0 entries
        public ConfigEntry<QualityPreset> Preset;
        public ConfigEntry<CaptureModeSetting> CaptureMode;
        public ConfigEntry<string> DeviceLabel;
        public ConfigEntry<VideoChannelMode> VideoChannel;
        public ConfigEntry<FecMode> Fec;
        public ConfigEntry<HudMode> HudMode;
        public ConfigEntry<HudCorner> HudCorner;
        public ConfigEntry<bool> Toasts, SpeakingRing, RecommendAuto;
        public ConfigEntry<MenuDock> Dock;
        public ConfigEntry<UiLanguage> Language;
        public ConfigEntry<float> MenuScale, NetSimLossPercent, MenuX, MenuY;
        public ConfigEntry<int> LastTab, Schema;
        public ConfigEntry<string> MenuHotkey, CameraHotkey, InspectHotkey;

        public static readonly float[] MenuScales = { .9f, 1f, 1.15f, 1.3f };
        readonly ConfigFile config;
        readonly List<ConfigEntryBase> all = new List<ConfigEntryBase>();
        double saveDue = -1;
        // Increments on every value change and every Save(); consumers snapshot only when it moves.
        public int Revision { get; private set; }
        // The config file did not exist before this run (fresh install keeps Preset = Auto).
        public bool Fresh { get; }
        public int MigratedFrom { get; }
        public string ConfigPath => config.ConfigFilePath;

        public WebcamSettings(ConfigFile c)
        {
            config = c; config.SaveOnConfigSet = false;
            Fresh = !File.Exists(c.ConfigFilePath);
            Enabled = Bind("Webcam", "Enabled", false, L.T("Главный выключатель вашей камеры. Выкл — камера освобождена, вас никто не видит.", "Master switch for your camera. Off — the camera is released and nobody sees you.", "Головний вимикач вашої камери. Вимк — камеру звільнено, вас ніхто не бачить."));
            ShowSelf = Bind("Webcam", "ShowSelf", true, L.T("Показывать себя в зеркалах и фотобудке. Не включает камеру.", "Show yourself in mirrors and the photo booth. Does not turn the camera on.", "Показувати себе в дзеркалах і фотобудці. Не вмикає камеру."));
            Broadcast = Bind("Webcam", "Broadcast", true, L.T("Делиться своей камерой с игроками в комнате, у которых есть мод.", "Share your camera with players in the room who have the mod.", "Ділитися своєю камерою з гравцями в кімнаті, які мають мод."));
            Receive = Bind("Network", "Receive", true, L.T("Показывать камеры других игроков (даже когда ваша камера выключена).", "Show other players' cameras (even when your own camera is off).", "Показувати камери інших гравців (навіть коли ваша камера вимкнена)."));
            DeviceName = Bind("Webcam", "DeviceName", "", L.T("Выбранная камера: идентификатор DirectShow или имя. Пусто — автоматически.", "Selected camera: DirectShow identifier or name. Empty — chosen automatically.", "Вибрана камера: ідентифікатор DirectShow або назва. Порожньо — автоматично."));
            DeviceLabel = Bind("Webcam", "DeviceLabel", "", L.T("Понятное имя выбранной камеры (для подсказок в меню).", "Readable name of the selected camera (for hints in the menu).", "Зрозуміла назва вибраної камери (для підказок у меню)."));
            AutoFallback = Bind("Camera", "AutoFallback", true, L.T("Если выбранная камера не работает при включении — попробовать другие (сначала обычные, потом виртуальные). Один проход, без бесконечных повторов.", "If the selected camera fails to start, try the others (regular cameras first, then virtual ones). One pass, no endless retries.", "Якщо вибрана камера не запускається — спробувати інші (спочатку звичайні, потім віртуальні). Один прохід, без нескінченних повторів."));
            CaptureMode = Bind("Camera", "CaptureMode", CaptureModeSetting.Auto, L.T("Режим камеры. Auto — виртуальные камеры (OBS) сразу открываются в своём режиме; Requested — всегда просить CaptureWidth × CaptureHeight.", "Camera mode. Auto — virtual cameras (OBS) open in their own mode right away; Requested — always ask for CaptureWidth × CaptureHeight.", "Режим камери. Auto — віртуальні камери (OBS) одразу відкриваються у власному режимі; Requested — завжди просити CaptureWidth × CaptureHeight."));
            CaptureWidth = Bind("Webcam", "CaptureWidth", 640, L.T("Желаемая ширина кадра камеры. Если камера не поддерживает режим, используется её родной.", "Preferred camera frame width. If the camera does not support this mode, its native mode is used.", "Бажана ширина кадру камери. Якщо камера не підтримує режим, використовується її рідний."), new AcceptableValueRange<int>(160, 1920));
            CaptureHeight = Bind("Webcam", "CaptureHeight", 480, L.T("Желаемая высота кадра камеры.", "Preferred camera frame height.", "Бажана висота кадру камери."), new AcceptableValueRange<int>(120, 1080));
            CaptureFps = Bind("Webcam", "CaptureFps", 30, L.T("Желаемая частота кадров камеры.", "Preferred camera frame rate.", "Бажана частота кадрів камери."), new AcceptableValueRange<int>(5, 30));
            Preset = Bind("Video", "Preset", QualityPreset.Auto, L.T("Качество видео. Auto — подбирается по числу зрителей; Quality / Standard / Group / LowBandwidth — фиксированные; Custom — значения Size, SendFps и BitrateKbps.", "Video quality. Auto — chosen by the number of viewers; Quality / Standard / Group / LowBandwidth — fixed; Custom — uses the Size, SendFps and BitrateKbps values.", "Якість відео. Auto — добирається за кількістю глядачів; Quality / Standard / Group / LowBandwidth — фіксовані; Custom — значення Size, SendFps і BitrateKbps."));
            Size = Bind("Video", "Size", 320, L.T("Размер передаваемой картинки (квадрат), 160–480 пикселей, чётный. Действует при Preset = Custom.", "Size of the picture that is sent (a square), 160–480 pixels, an even number. Applies when Preset = Custom.", "Розмір картинки, що передається (квадрат), 160–480 пікселів, парний. Діє, коли Preset = Custom."), new AcceptableValueRange<int>(160, 480));
            SendFps = Bind("Webcam", "SendFps", 15, L.T("Кадров в секунду для отправки, 5–20. Действует при Preset = Custom.", "Frames per second to send, 5–20. Applies when Preset = Custom.", "Кадрів за секунду для надсилання, 5–20. Діє, коли Preset = Custom."), new AcceptableValueRange<int>(5, 20));
            BitrateKbps = Bind("Webcam", "BitrateKbps", 300, L.T("Битрейт видео, 120–600 кбит/с. Действует при Preset = Custom.", "Video bitrate, 120–600 kbps. Applies when Preset = Custom.", "Бітрейт відео, 120–600 кбіт/с. Діє, коли Preset = Custom."), new AcceptableValueRange<int>(120, 600));
            MaxRemote = Bind("Network", "MaxRemote", 16, L.T("Сколько камер других игроков показывать одновременно, 1–32. Не меняет размер лобби.", "How many other players' cameras to show at once, 1–32. Does not change the lobby size.", "Скільки камер інших гравців показувати одночасно, 1–32. Не змінює розмір лобі."), new AcceptableValueRange<int>(1, 32));
            VideoChannel = Bind("Network", "VideoChannel", VideoChannelMode.Auto, L.T("Канал Photon для видео. Auto — отдельный канал 3 у совместимых игроков; Shared — общий канал 0 (аварийный режим).", "Photon channel for video. Auto — dedicated channel 3 with compatible players; Shared — shared channel 0 (emergency mode).", "Канал Photon для відео. Auto — окремий канал 3 у сумісних гравців; Shared — спільний канал 0 (аварійний режим)."));
            Fec = Bind("Network", "Fec", FecMode.All, L.T("Защита от потерь пакетов. All — все кадры (по умолчанию: без заморозок при потерях через VPN/Wi-Fi, примерно +30 % пакетов); Keyframes — только ключевые кадры (меньше трафика).", "Packet loss protection. All — every frame (default: no freezes when packets get lost over VPN/Wi-Fi, about +30% packets); Keyframes — key frames only (less traffic).", "Захист від втрат пакетів. All — усі кадри (типово: без завмирань у разі втрат через VPN/Wi-Fi, приблизно +30 % пакетів); Keyframes — лише ключові кадри (менше трафіку)."));
            DisplaySize = Bind("Webcam", "DisplaySize", .95f, L.T("Размер камеры над головой (ширина в метрах игры), 0,3–2,5.", "Size of the camera above the head (width in game meters), 0.3–2.5.", "Розмір камери над головою (ширина в метрах гри), 0,3–2,5."), new AcceptableValueRange<float>(.3f, 2.5f));
            HeadGap = Bind("Display", "HeadGap", .06f, L.T("Зазор между головой и камерой, метры (0–0,6).", "Gap between the head and the camera, in meters (0–0.6).", "Проміжок між головою та камерою, метри (0–0,6)."), new AcceptableValueRange<float>(0f, .6f));
            MaxDisplayDistance = Bind("Webcam", "MaxDisplayDistance", 250f, L.T("Дальность показа, метры (5–400). Уже показанная камера не исчезает сразу — держится ещё 10 секунд.", "Display distance, in meters (5–400). A camera that is already shown does not vanish at once — it stays for another 10 seconds.", "Дальність показу, метри (5–400). Уже показана камера не зникає одразу — тримається ще 10 секунд."), new AcceptableValueRange<float>(5f, 400f));
            Shape = Bind("Webcam", "Shape", DisplayShape.Circle, L.T("Форма камеры над головой.", "Shape of the camera above the head.", "Форма камери над головою."));
            SpeakingRing = Bind("Display", "SpeakingRing", false, L.T("Подсвечивать камеру игрока, который говорит (зелёный ободок).", "Highlight the camera of the player who is speaking (green ring).", "Підсвічувати камеру гравця, який говорить (зелений обідок)."));
            Mirror = Bind("Webcam", "Mirror", true, L.T("Отражать картинку как в зеркале. Так её увидят все: надписи на одежде будут зеркальными.", "Flip the picture like a mirror. Everyone will see it this way: text on your clothes will be mirrored.", "Віддзеркалювати картинку. Такою її побачать усі: написи на одязі будуть дзеркальними."));
            FlipVertical = Bind("Webcam", "FlipVertical", false, L.T("Перевернуть картинку вверх ногами (только если камера отдаёт её перевёрнутой).", "Turn the picture upside down (only if the camera delivers it upside down).", "Перевернути картинку догори ногами (лише якщо камера віддає її перевернутою)."));
            ThirdPersonTest = Bind("Webcam", "ThirdPersonTest", false, L.T("Не используется с 0.5.0: вид со стороны больше не сохраняется между запусками.", "Unused since 0.5.0: the third-person view is no longer kept between launches.", "Не використовується з 0.5.0: вигляд збоку більше не зберігається між запусками."));
            FfmpegPath = Bind("Webcam", "FfmpegPath", "", L.T("Необязательный полный путь к ffmpeg.exe. По умолчанию используется ffmpeg из папки мода.", "Optional full path to ffmpeg.exe. By default the ffmpeg from the mod folder is used.", "Необов'язковий повний шлях до ffmpeg.exe. Типово використовується ffmpeg із папки мода."));
            MenuKey = Bind("Webcam", "MenuKey", KeyCode.F4, L.T("Устарело (для версий до 0.5.0). Клавиша меню теперь в [Hotkeys] Menu.", "Obsolete (for versions before 0.5.0). The menu key is now in [Hotkeys] Menu.", "Застаріло (для версій до 0.5.0). Клавіша меню тепер у [Hotkeys] Menu."));
            ToggleKey = Bind("Webcam", "ToggleKey", KeyCode.F3, L.T("Устарело (для версий до 0.5.0). Клавиша камеры теперь в [Hotkeys] Camera.", "Obsolete (for versions before 0.5.0). The camera key is now in [Hotkeys] Camera.", "Застаріло (для версій до 0.5.0). Клавіша камери тепер у [Hotkeys] Camera."));
            InspectKey = Bind("Webcam", "InspectKey", KeyCode.F5, L.T("Устарело (для версий до 0.5.0). Клавиша вида со стороны теперь в [Hotkeys] Inspect.", "Obsolete (for versions before 0.5.0). The third-person view key is now in [Hotkeys] Inspect.", "Застаріло (для версій до 0.5.0). Клавіша вигляду збоку тепер у [Hotkeys] Inspect."));
            MenuHotkey = Bind("Hotkeys", "Menu", "F4", L.T("Открыть/закрыть меню. Имя клавиши Unity Input System: F4, F13, M, Digit1, Numpad5… None — не назначена.", "Open/close the menu. Unity Input System key name: F4, F13, M, Digit1, Numpad5… None — not assigned.", "Відкрити/закрити меню. Назва клавіші Unity Input System: F4, F13, M, Digit1, Numpad5… None — не призначено."));
            CameraHotkey = Bind("Hotkeys", "Camera", "F3", L.T("Включить/выключить вашу камеру. F12 занята скриншотами Steam.", "Turn your camera on/off. F12 is taken by Steam screenshots.", "Увімкнути/вимкнути вашу камеру. F12 зайнята знімками екрана Steam."));
            InspectHotkey = Bind("Hotkeys", "Inspect", "F5", L.T("Посмотреть на себя со стороны (10 секунд).", "Look at yourself in third person (10 seconds).", "Подивитися на себе збоку (10 секунд)."));
            HudMode = Bind("UI", "HudMode", PeakWebcam.HudMode.Problems, L.T("Значок состояния камеры на экране: Off — никогда, Problems — только при проблемах, Always — всегда.", "Camera status icon on screen: Off — never, Problems — only when something is wrong, Always — always.", "Значок стану камери на екрані: Off — ніколи, Problems — лише коли є проблеми, Always — завжди."));
            HudCorner = Bind("UI", "HudCorner", PeakWebcam.HudCorner.TopRight, L.T("Угол экрана для значка.", "Screen corner for the icon.", "Кут екрана для значка."));
            Toasts = Bind("UI", "Toasts", true, L.T("Короткие уведомления вверху экрана (ошибки камеры показываются всегда).", "Short notifications at the top of the screen (camera errors are always shown).", "Короткі сповіщення вгорі екрана (помилки камери показуються завжди)."));
            Dock = Bind("UI", "Dock", MenuDock.Center, "Not used since 0.6.0: the menu is a window that can be dragged (see MenuX, MenuY). Kept so that older configs load.");
            MenuX = Bind("UI", "MenuX", -1f, "Menu window position after dragging, 0..1 of the free width; -1 = centred.", new AcceptableValueRange<float>(-1f, 1f));
            MenuY = Bind("UI", "MenuY", -1f, "Menu window position after dragging, 0..1 of the free height; -1 = centred.", new AcceptableValueRange<float>(-1f, 1f));
            Language = Bind("UI", "Language", UiLanguage.Auto, "Язык меню / Menu language: Auto — как в игре / same as the game, English, Russian, Ukrainian.");
            MenuScale = Bind("UI", "MenuScale", 1f, L.T("Масштаб меню: 0.9, 1, 1.15 или 1.3.", "Menu scale: 0.9, 1, 1.15 or 1.3.", "Масштаб меню: 0.9, 1, 1.15 або 1.3."), new AcceptableValueRange<float>(.9f, 1.3f));
            LastTab = Bind("UI", "LastTab", 0, L.T("Последняя открытая вкладка меню.", "Last opened menu tab.", "Остання відкрита вкладка меню."), new AcceptableValueRange<int>(0, 5));
            RecommendAuto = Bind("UI", "RecommendAuto", false, L.T("Показать подсказку «Рекомендуем Авто» во вкладке «Главное» (ставится при обновлении настроек).", "Show the \"We recommend Auto\" hint on the Main tab (set when settings are upgraded).", "Показати підказку «Радимо Авто» у вкладці «Головне» (вмикається під час оновлення налаштувань)."));
            NetSimLossPercent = Bind("Debug", "NetSimLossPercent", 0f, L.T("Только для отладки: имитация потери пакетов Photon, %. 0 — выключено.", "Debug only: simulated Photon packet loss, %. 0 — off.", "Лише для налагодження: імітація втрати пакетів Photon, %. 0 — вимкнено."), new AcceptableValueRange<float>(0f, 50f));
            Schema = Bind("Internal", "Schema", 0, L.T("Версия схемы настроек (служебное).", "Settings schema version (internal).", "Версія схеми налаштувань (службове)."));
            MigratedFrom = SettingsMigration.Run(this, Fresh);
            config.SettingChanged += (sender, args) => Revision++;
            Save();
        }

        ConfigEntry<T> Bind<T>(string section, string key, T value, string description, AcceptableValueBase acceptable = null)
        {
            var entry = config.Bind(section, key, value, new ConfigDescription(description, acceptable));
            all.Add(entry); return entry;
        }

        public void Clamp()
        {
            CaptureWidth.Value = Math.Max(160, Math.Min(1920, CaptureWidth.Value)); CaptureHeight.Value = Math.Max(120, Math.Min(1080, CaptureHeight.Value));
            CaptureFps.Value = Math.Max(5, Math.Min(30, CaptureFps.Value)); Size.Value = Math.Max(160, Math.Min(480, Size.Value)) & ~1;
            SendFps.Value = Math.Max(5, Math.Min(20, SendFps.Value)); BitrateKbps.Value = Math.Max(120, Math.Min(600, BitrateKbps.Value));
            MaxRemote.Value = Math.Max(1, Math.Min(32, MaxRemote.Value));
            DisplaySize.Value = Finite(DisplaySize.Value, .3f, 2.5f, .95f); HeadGap.Value = Finite(HeadGap.Value, 0, .6f, .06f);
            MaxDisplayDistance.Value = Finite(MaxDisplayDistance.Value, 5, 400, 250);
            MenuScale.Value = Finite(MenuScale.Value, .9f, 1.3f, 1f); NetSimLossPercent.Value = Finite(NetSimLossPercent.Value, 0, 50, 0);
            LastTab.Value = Math.Max(0, Math.Min(5, LastTab.Value));
            ValidKey(MenuHotkey); ValidKey(CameraHotkey); ValidKey(InspectHotkey);
        }
        static float Finite(float v, float lo, float hi, float fallback) => float.IsNaN(v) || float.IsInfinity(v) ? fallback : Math.Max(lo, Math.Min(hi, v));
        static void ValidKey(ConfigEntry<string> entry) { string name = KeyNames.Normalize(entry.Value); entry.Value = name ?? (string)entry.DefaultValue; }

        public MediaRequest Snapshot(string executable, long generation) => new MediaRequest
        {
            Executable = executable,
            Generation = generation,
            Device = Device,
            DeviceLabel = DeviceLabel.Value ?? "",
            CaptureWidth = CaptureWidth.Value,
            CaptureHeight = CaptureHeight.Value,
            CaptureFps = CaptureFps.Value,
            Size = Size.Value,
            Fps = SendFps.Value,
            Bitrate = BitrateKbps.Value,
            Mirror = Mirror.Value,
            Flip = FlipVertical.Value,
            Broadcast = Broadcast.Value,
            AutoFallback = AutoFallback.Value,
            CaptureModeAuto = CaptureMode.Value == CaptureModeSetting.Auto
        };

        // The selected camera id. BepInEx 5 writes string values raw but unescapes them on load, so a
        // DirectShow PnP id ("@device_pnp_" + two backslashes + "?\usb#...") lost a backslash on every
        // restart and no longer matched. An id with a backslash is therefore stored as
        // "id:" + the id with '%' -> "%25" and '\' -> "%5C"; plain names and "" are stored as they are.
        // Values without the prefix (0.4.x, PEAK Director, hand edits) are read raw.
        public const string DevicePrefix = "id:";
        public string Device { get => DecodeDevice(DeviceName.Value); set => DeviceName.Value = EncodeDevice(value); }
        public static string EncodeDevice(string id)
        {
            if (string.IsNullOrEmpty(id)) return "";
            if (id.IndexOf('\\') < 0 && id.IndexOf('%') < 0 && !id.StartsWith(DevicePrefix, StringComparison.Ordinal)) return id;
            return DevicePrefix + id.Replace("%", "%25").Replace("\\", "%5C");
        }
        public static string DecodeDevice(string stored)
        {
            if (stored == null || !stored.StartsWith(DevicePrefix, StringComparison.Ordinal)) return stored ?? "";
            var b = new System.Text.StringBuilder(stored.Length);
            for (int i = DevicePrefix.Length; i < stored.Length; i++)
            {
                if (stored[i] == '%' && i + 2 < stored.Length)
                {
                    string code = stored.Substring(i + 1, 2);
                    if (code == "5C" || code == "5c") { b.Append('\\'); i += 2; continue; }
                    if (code == "25") { b.Append('%'); i += 2; continue; }
                }
                b.Append(stored[i]);
            }
            return b.ToString();
        }

        // Immediate write (Clamp + file). UI code prefers RequestSave so drags do not hit the disk.
        public void Save() { saveDue = -1; Clamp(); config.Save(); Revision++; }
        // Debounced write: the file is written 0.5 s after the last request (FlushIfDue) or on Flush.
        public void RequestSave() { saveDue = MediaClock.Now + .5; }
        public bool SavePending => saveDue > 0;
        public void FlushIfDue() { if (saveDue > 0 && MediaClock.Now >= saveDue) Save(); }
        public void Flush() { if (saveDue > 0) Save(); }

        // Fixed presets set only Size/SendFps/BitrateKbps (never MaxRemote or the radius).
        // Auto keeps the stored values; the runtime substitutes the tier. Returns true if anything changed.
        public bool ApplyPreset(QualityPreset preset)
        {
            int before = Revision;
            Preset.Value = preset;
            if (Presets.TryGet(preset, out QualityValues v)) { Size.Value = v.Size; SendFps.Value = v.Fps; BitrateKbps.Value = v.Kbps; }
            RequestSave();
            return Revision != before;
        }
        // Kept for RuntimeAudit; no longer touches MaxRemote or MaxDisplayDistance.
        public void GroupPreset() { ApplyPreset(QualityPreset.Group); Save(); }

        public ConfigEntry<string> HotkeyEntry(HotkeyAction action) => action == HotkeyAction.Menu ? MenuHotkey : action == HotkeyAction.Camera ? CameraHotkey : InspectHotkey;
        ConfigEntry<KeyCode> LegacyKey(HotkeyAction action) => action == HotkeyAction.Menu ? MenuKey : action == HotkeyAction.Camera ? ToggleKey : InspectKey;

        // Stores a canonical Key name and dual-writes the legacy KeyCode entry when it can
        // represent the key, so a downgrade to 0.4.x keeps the same binding.
        public bool SetHotkey(HotkeyAction action, string keyName)
        {
            string name = KeyNames.Normalize(keyName);
            if (name == null) return false;
            HotkeyEntry(action).Value = name;
            if (KeyNames.TryToKeyCode(name, out KeyCode code)) LegacyKey(action).Value = code;
            RequestSave(); return true;
        }
        public void ResetHotkeys() { foreach (HotkeyAction a in new[] { HotkeyAction.Menu, HotkeyAction.Camera, HotkeyAction.Inspect }) SetHotkey(a, KeyNames.Default(a)); }

        // "Reset all settings": every entry back to its default except the camera state and
        // choice, ffmpeg path and schema. Player prefs live elsewhere and are kept.
        public void ResetToDefaults()
        {
            foreach (var entry in all)
            {
                if (entry == Enabled || entry == DeviceName || entry == DeviceLabel || entry == FfmpegPath || entry == Schema) continue;
                entry.BoxedValue = entry.DefaultValue;
            }
            ResetHotkeys(); Save();
        }
    }
}
