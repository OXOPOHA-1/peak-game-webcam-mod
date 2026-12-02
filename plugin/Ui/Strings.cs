using System;
using System.Collections.Generic;
using System.Globalization;

namespace PeakWebcam.Ui
{
    // Texts (Russian / English / Ukrainian, picked by L.Current) shared by the menu, HUD, toasts
    // and the runtime. No state of its own.
    public static class Strings
    {
        // Russian plural forms: 1 игрок, 2 игрока, 5 игроков, 11 игроков, 21 игрок.
        public static string Plural(long n, string one, string few, string many)
        {
            long a = Math.Abs(n) % 100, b = a % 10;
            if (a >= 11 && a <= 14) return many;
            if (b == 1) return one;
            if (b >= 2 && b <= 4) return few;
            return many;
        }
        // Word form for the current language: Russian and Ukrainian one/few/many, English one/many.
        public static string Plural(long n, string ruOne, string ruFew, string ruMany, string enOne, string enMany, string ukOne, string ukFew, string ukMany) =>
            L.Plural(n, ruOne, ruFew, ruMany, enOne, enMany, ukOne, ukFew, ukMany);
        public static string Count(long n, string one, string few, string many) => Int(n) + " " + Plural(n, one, few, many);
        public static string Count(long n, string ruOne, string ruFew, string ruMany, string enOne, string enMany, string ukOne, string ukFew, string ukMany) =>
            Int(n) + " " + L.Plural(n, ruOne, ruFew, ruMany, enOne, enMany, ukOne, ukFew, ukMany);
        public static string Int(long n) => n.ToString(CultureInfo.InvariantCulture);
        // Decimal comma for Russian and Ukrainian, decimal point for English, whatever the OS
        // culture (Unity's Mono may lack ru-RU data).
        public static string Decimal(double v, int decimals)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) v = 0;
            string text = v.ToString(decimals <= 0 ? "0" : "0." + new string('0', decimals), CultureInfo.InvariantCulture);
            return L.Current == L.En ? text : text.Replace('.', ',');
        }
        public static string Players(long n) => Count(n, "игрок", "игрока", "игроков", "player", "players", "гравець", "гравці", "гравців");
        public static string PlayersDative(long n) => Count(n, "игроку", "игрокам", "игрокам", "player", "players", "гравцю", "гравцям", "гравцям");
        public static string Cameras(long n) => Count(n, "камеру", "камеры", "камер", "camera", "cameras", "камеру", "камери", "камер");
        public static string FramesPerSecond(double fps) { int n = (int)Math.Round(fps); return Count(n, "кадр/с", "кадра/с", "кадров/с", "fps", "fps", "кадр/с", "кадри/с", "кадрів/с"); }

        public static string TierName(QualityPreset preset)
        {
            switch (preset)
            {
                case QualityPreset.Auto: return L.T("Авто", "Auto", "Авто");
                case QualityPreset.Quality: return L.T("Качество", "Quality", "Якість");
                case QualityPreset.Standard: return L.T("Стандарт", "Standard", "Стандарт");
                case QualityPreset.Group: return L.T("Группа", "Group", "Група");
                case QualityPreset.LowBandwidth: return L.T("Слабый интернет", "Slow internet", "Слабкий інтернет");
                default: return L.T("Своё", "Custom", "Своє");
            }
        }

        // CaptureService.State -> short text.
        public static string StateText(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            switch (raw)
            {
                case "stopped": return L.T("Выключена", "Off", "Вимкнено");
                case "stopping": return L.T("Выключается…", "Turning off…", "Вимикається…");
                case "starting": return L.T("Включается…", "Turning on…", "Вмикається…");
                case "enumerating": return L.T("Ищем камеру…", "Looking for a camera…", "Шукаємо камеру…");
                case "running": return L.T("Работает", "Working", "Працює");
                case "retrying": return L.T("Переподключение…", "Reconnecting…", "Перепідключення…");
                case "error": return L.T("Ошибка", "Error", "Помилка");
            }
            if (raw.StartsWith("opening: ", StringComparison.Ordinal)) return L.T("Подключаемся к «", "Connecting to “", "Підключаємося до «") + raw.Substring(9) + L.T("»…", "”…", "»…");
            return raw;
        }

        public static string ModeFallbackNote => L.T("Камера не поддерживает выбранный режим — используется родной режим камеры.", "The camera doesn't support the selected mode, so it's using its own mode.", "Камера не підтримує вибраний режим — працює у власному режимі.");
        public static string GenericError => L.T("Камера не запустилась.", "The camera didn't start.", "Камера не запустилася.");

        // All three languages are stored; Long/Short pick one per call, so a language change needs no rebuild.
        sealed class ErrorText
        {
            public readonly string[] Needles;
            readonly string longRu, shortRu, longEn, shortEn, longUk, shortUk;
            public string Long => L.T(longRu, longEn, longUk);
            public string Short => L.T(shortRu, shortEn, shortUk);
            public ErrorText(string longRu, string shortRu, string longEn, string shortEn, string longUk, string shortUk, params string[] needles)
            {
                this.longRu = longRu; this.shortRu = shortRu;
                this.longEn = longEn; this.shortEn = shortEn;
                this.longUk = longUk; this.shortUk = shortUk;
                Needles = needles;
            }
        }
        // Checked in order: the composite "No camera supplied a frame. A: … | B: …" message holds
        // several device failures, and the most actionable one wins.
        static readonly ErrorText[] errors =
        {
            new ErrorText(
                "Не найден компонент видео (ffmpeg). Переустановите мод установщиком.", "нет компонента видео (ffmpeg)",
                "The video component (ffmpeg) is missing. Reinstall the mod with the installer.", "video component (ffmpeg) is missing",
                "Не знайдено компонент відео (ffmpeg). Перевстановіть мод інсталятором.", "немає компонента відео (ffmpeg)",
                "ffmpeg.exe not found", "ffmpeg not found"),
            new ErrorText(
                "Камера занята другой программой (Discord, Zoom, браузер, OBS). Закройте её или выберите другую камеру.", "занята другой программой",
                "Another app is using the camera (Discord, Zoom, a browser, OBS). Close it or pick a different camera.", "in use by another app",
                "Камеру зайняла інша програма (Discord, Zoom, браузер, OBS). Закрийте її або виберіть іншу камеру.", "зайнята іншою програмою",
                "Could not run graph", "Device or resource busy", "I/O error"),
            new ErrorText(
                "Камера не присылает изображение. Для OBS: нажмите «Запустить виртуальную камеру».", "нет изображения",
                "The camera isn't sending a picture. In OBS, click “Start Virtual Camera”.", "no picture",
                "Камера не надсилає зображення. Для OBS: натисніть «Запустити віртуальну камеру».", "немає зображення",
                "No first frame within timeout"),
            new ErrorText(
                "Камера перестала присылать кадры (кабель, сон камеры). Пробуем переподключить…", "перестала присылать кадры",
                "The camera stopped sending frames (loose cable, or the camera went to sleep). Trying to reconnect…", "stopped sending frames",
                "Камера перестала надсилати кадри (кабель, сон камери). Пробуємо перепідключити…", "перестала надсилати кадри",
                "No new frames for 5 seconds"),
            new ErrorText(
                "Сбой сжатия видео. Нажмите «Перезапустить камеру». Если повторяется — «Скопировать отчёт» и пришлите в чат.", "сбой сжатия видео",
                "Video compression failed. Click “Restart camera”. If it keeps happening, click “Copy report” and send it in chat.", "video compression failed",
                "Збій стиснення відео. Натисніть «Перезапустити камеру». Якщо повторюється — «Скопіювати звіт» і надішліть у чат.", "збій стиснення відео",
                "Encoder failed"),
            new ErrorText(
                "Поиск камер завис. Переподключите камеру и нажмите «Обновить список».", "поиск камер завис",
                "The camera search got stuck. Reconnect your camera and click “Refresh list”.", "camera search got stuck",
                "Пошук камер завис. Перепідключіть камеру й натисніть «Оновити список».", "пошук камер завис",
                "Camera enumeration timed out"),
            new ErrorText(
                "Камера отключилась во время работы.", "отключилась",
                "The camera disconnected while it was running.", "disconnected",
                "Камера відключилася під час роботи.", "відключилася",
                "Camera stream stopped", "Device closed the stream"),
            new ErrorText(
                "Камеры не найдены. Подключите камеру или включите виртуальную камеру OBS и нажмите «Обновить список».", "камеры не найдены",
                "No cameras found. Plug in a camera or start the OBS virtual camera, then click “Refresh list”.", "no cameras found",
                "Камер не знайдено. Підключіть камеру або ввімкніть віртуальну камеру OBS і натисніть «Оновити список».", "камер не знайдено",
                "No matching video devices"),
        };
        static ErrorText Match(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            foreach (var e in errors)
                foreach (var needle in e.Needles)
                    if (raw.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) return e;
            return null;
        }
        // Friendly long text; anything unknown becomes GenericError (the raw text goes behind "Details").
        public static string TranslateError(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            var match = Match(raw);
            if (match != null) return match.Long;
            return IsInfoOnly(raw) ? ModeFallbackNote : GenericError;
        }
        public static string ShortError(string raw) => Match(raw)?.Short ?? L.T("не запустилась", "didn't start", "не запустилася");
        public static bool IsKnownError(string raw) => Match(raw) != null || IsInfoOnly(raw);
        // "Could not set video options" is not a failure: capture continues in the camera's own mode.
        public static bool IsInfoOnly(string raw) => !string.IsNullOrEmpty(raw) && raw.IndexOf("Could not set video options", StringComparison.OrdinalIgnoreCase) >= 0;

        // Toasts (shared with the runtime).
        public static string ToastCameraOn => L.T("Камера включена", "Camera is on", "Камеру ввімкнено");
        public static string ToastCameraOff => L.T("Камера выключена — вас не видят", "Camera is off — nobody can see you", "Камеру вимкнено — вас не бачать");
        public static string ToastReportCopied => L.T("Отчёт скопирован — вставьте его в чат", "Report copied — paste it into chat", "Звіт скопійовано — вставте його в чат");
        public static string ToastVideoApplied => L.T("Видео применено — у других камера замрёт на 1–2 с", "Video settings applied — others will see your camera freeze for 1–2 s", "Відео застосовано — в інших камера завмре на 1–2 с");
        public static string ToastResetAll => L.T("Настройки сброшены", "Settings reset", "Налаштування скинуто");
        public static string ToastResetKeys => L.T("Клавиши сброшены", "Keys reset", "Клавіші скинуто");
        public static string ToastCameraError(string raw, string menuKey) => L.T("Камера: ", "Camera: ", "Камера: ") + ShortError(raw) + L.T(". Откройте меню (", ". Open the menu (", ". Відкрийте меню (") + menuKey + ")";
        public static string ToastOldVersion(string nick) => L.T("У ", "", "У ") + nick + L.T(" старая версия PEAK Webcam — видео между вами не передаётся. Нужна ", " has an old version of PEAK Webcam — you can't see each other's cameras. They need to update to ", " стара версія PEAK Webcam — відео між вами не передається. Потрібна ") + BuildInfo.Version;
        public static string ToastAutoTier(QualityPreset tier, int viewers) => L.T("Качество камеры: ", "Camera quality: ", "Якість камери: ") + TierName(tier) + L.T(" — вас смотрят ", " — seen by ", " — вас бачать ") + Int(viewers);
        public static string ToastKeyAssigned(HotkeyAction action, string key) => L.T("Клавиша «", "Key for “", "Клавіша «") + ActionName(action) + L.T("»: ", "”: ", "»: ") + key;
        public static string ToastInspect(string key) => L.T("Вид со стороны: 10 с (", "Third-person view: 10 s (", "Вигляд збоку: 10 с (") + key + L.T(" — выйти)", " to exit)", " — вийти)");

        public static string ActionName(HotkeyAction action)
        {
            switch (action)
            {
                case HotkeyAction.Menu: return L.T("Открыть это меню", "Open this menu", "Відкрити це меню");
                case HotkeyAction.Camera: return L.T("Включить / выключить камеру", "Turn camera on / off", "Увімкнути / вимкнути камеру");
                default: return L.T("Посмотреть на себя со стороны", "See yourself in third-person view", "Подивитися на себе збоку");
            }
        }

        public static string GameActionName(string name)
        {
            switch (name)
            {
                case "Jump": return L.T("Прыжок", "Jump", "Стрибок");
                case "Sprint": return L.T("Бег", "Sprint", "Біг");
                case "SprintToggle": return L.T("Бег (переключение)", "Sprint (toggle)", "Біг (перемикання)");
                case "Crouch": return L.T("Присесть", "Crouch", "Присісти");
                case "CrouchToggle": return L.T("Присесть (переключение)", "Crouch (toggle)", "Присісти (перемикання)");
                case "Interact": return L.T("Взаимодействие", "Interact", "Взаємодія");
                case "Drop": return L.T("Выбросить предмет", "Drop item", "Викинути предмет");
                case "UsePrimary": return L.T("Использовать", "Use", "Використати");
                case "UseSecondary": return L.T("Доп. действие", "Secondary action", "Дод. дія");
                case "Emote": return L.T("Эмоции", "Emotes", "Емоції");
                case "Ping": return L.T("Метка", "Ping", "Позначка");
                case "Pause": return L.T("Пауза", "Pause", "Пауза");
                case "PushToTalk": return L.T("Голосовой чат", "Push to talk", "Голосовий чат");
                case "MoveForward": return L.T("Вперёд", "Forward", "Вперед");
                case "MoveBackward": return L.T("Назад", "Back", "Назад");
                case "MoveLeft": return L.T("Влево", "Left", "Ліворуч");
                case "MoveRight": return L.T("Вправо", "Right", "Праворуч");
                case "SelectBackpack": return L.T("Рюкзак", "Backpack", "Рюкзак");
                case "UnselectSlot": return L.T("Убрать предмет", "Put item away", "Сховати предмет");
                default: return name ?? "";
            }
        }

        public static string Verdict(KeyVerdict verdict)
        {
            switch (verdict)
            {
                case KeyVerdict.Steam: return L.T("F12 — скриншот Steam.", "F12 takes Steam screenshots.", "F12 — знімок екрана в Steam.");
                case KeyVerdict.Director: return L.T("Эти клавиши использует PEAK Director.", "PEAK Director uses these keys.", "Ці клавіші використовує PEAK Director.");
                case KeyVerdict.Refused: return L.T("Эту клавишу назначить нельзя.", "This key can't be assigned.", "Цю клавішу призначити не можна.");
                case KeyVerdict.Invalid: return L.T("Неизвестная клавиша.", "Unknown key.", "Невідома клавіша.");
                default: return "";
            }
        }

        // "Вас видят: Саня, Коля" (up to 3 names) or "Вас видят 5 игроков".
        // English: "Seen by: Sanya, Kolya" / "5 players see you"; the verb follows the count in English and Ukrainian.
        public static string Viewers(IReadOnlyList<string> names, int count)
        {
            if (count <= 0) return "";
            if (names == null || names.Count != count || count > 3)
                return L.Current == L.En
                    ? Players(count) + (count == 1 ? " sees you" : " see you")
                    : L.Plural(count, "Вас видят ", "Вас видят ", "Вас видят ", "", "", "Вас бачить ", "Вас бачать ", "Вас бачать ") + Players(count);
            return L.T("Вас видят: ", "Seen by: ", "Вас бачать: ") + string.Join(", ", names);
        }
    }
}
