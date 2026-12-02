using System;

namespace PeakWebcam.Ui
{
    public enum CardKind { Off, Stopping, Starting, Retrying, Error, Preview, SelfOnly, Live, NoViewers, Ready }

    // Camera card state. The switch shows settings.Enabled; this derivation never
    // contradicts it: Enabled with an idle supervisor reads as starting, disabled with a busy
    // one reads as stopping, so the switch and the pill always agree.
    public static class CameraCard
    {
        public static CardKind Derive(CameraStatus cam, bool enabled, int viewers, int modPeers)
        {
            if (!enabled && !cam.PreviewOnly)
                return cam.Phase == CameraPhase.Off || cam.Phase == CameraPhase.Error ? CardKind.Off : CardKind.Stopping;
            switch (cam.Phase)
            {
                case CameraPhase.Retrying: return CardKind.Retrying;
                case CameraPhase.Error: return CardKind.Error;
                case CameraPhase.Running:
                    if (cam.PreviewOnly) return CardKind.Preview;
                    if (!cam.BroadcastSetting) return CardKind.SelfOnly;
                    if (viewers > 0) return CardKind.Live;
                    return modPeers > 0 ? CardKind.NoViewers : CardKind.Ready;
                default: return CardKind.Starting;
            }
        }

        // CaptureService.State string -> CameraPhase (helper for the runtime's CameraStatus).
        public static CameraPhase PhaseFromState(string state)
        {
            switch (state)
            {
                case null: case "": case "stopped": return CameraPhase.Off;
                case "stopping": return CameraPhase.Stopping;
                case "starting": return CameraPhase.Starting;
                case "enumerating": return CameraPhase.Searching;
                case "running": return CameraPhase.Running;
                case "retrying": return CameraPhase.Retrying;
                case "error": return CameraPhase.Error;
                default: return state.StartsWith("opening", StringComparison.Ordinal) ? CameraPhase.Opening : CameraPhase.Starting;
            }
        }

        public static string Pill(CardKind kind)
        {
            switch (kind)
            {
                case CardKind.Off: return L.T("ВЫКЛЮЧЕНА", "OFF", "ВИМКНЕНО");
                case CardKind.Stopping: return L.T("ВЫКЛЮЧАЕТСЯ…", "TURNING OFF…", "ВИМИКАЄТЬСЯ…");
                case CardKind.Starting: return L.T("ВКЛЮЧАЕТСЯ…", "TURNING ON…", "ВМИКАЄТЬСЯ…");
                case CardKind.Retrying: return L.T("ПЕРЕПОДКЛЮЧЕНИЕ", "RECONNECTING", "ПЕРЕПІДКЛЮЧЕННЯ");
                case CardKind.Error: return L.T("ОШИБКА", "ERROR", "ПОМИЛКА");
                case CardKind.Preview: return L.T("ПРОВЕРКА", "TEST", "ПЕРЕВІРКА");
                case CardKind.SelfOnly: return L.T("ТОЛЬКО ДЛЯ СЕБЯ", "ONLY YOU", "ЛИШЕ ДЛЯ СЕБЕ");
                case CardKind.Live: return L.T("В ЭФИРЕ", "LIVE", "В ЕТЕРІ");
                case CardKind.NoViewers: return L.T("НИКТО НЕ СМОТРИТ", "NO VIEWERS", "НІХТО НЕ ДИВИТЬСЯ");
                default: return L.T("ГОТОВО", "READY", "ГОТОВО");
            }
        }

        public static Tone ToneOf(CardKind kind)
        {
            switch (kind)
            {
                case CardKind.Live: return Tone.Ok;
                case CardKind.Retrying: case CardKind.SelfOnly: case CardKind.NoViewers: return Tone.Warn;
                case CardKind.Error: return Tone.Bad;
                case CardKind.Starting: case CardKind.Preview: case CardKind.Ready: return Tone.Info;
                default: return Tone.Neutral;
            }
        }

        public static string MainLine(CardKind kind, CameraStatus cam, string viewersLine)
        {
            switch (kind)
            {
                case CardKind.Off: return L.T("Вас никто не видит. Камера свободна для других программ.", "Nobody can see you. The camera is free for other apps.", "Вас ніхто не бачить. Камера вільна для інших програм.");
                case CardKind.Stopping: return L.T("Освобождаем камеру…", "Releasing the camera…", "Звільняємо камеру…");
                case CardKind.Starting:
                    if (!string.IsNullOrEmpty(cam.Device)) return L.T("Подключаемся к «", "Connecting to “", "Підключаємося до «") + cam.Device + L.T("»…", "”…", "»…");
                    return cam.Phase == CameraPhase.Searching ? L.T("Ищем камеру…", "Looking for a camera…", "Шукаємо камеру…") : L.T("Включается…", "Turning on…", "Вмикається…");
                case CardKind.Retrying:
                    return L.T("Камера перестала отвечать — пробуем снова (", "The camera stopped responding — trying again (", "Камера перестала відповідати — пробуємо ще раз (") + Strings.Int(Math.Max(1, cam.RetryAttempt)) + L.T(" из ", " of ", " з ") + Strings.Int(Math.Max(1, cam.RetryMax)) + ")…";
                case CardKind.Error:
                    {
                        string text = Strings.TranslateError(cam.RawError);
                        if (text.Length == 0) text = Strings.GenericError;
                        if (cam.NextRetryIn > 0) text += L.T(" Следующая попытка через ", " Next try in ", " Наступна спроба через ") + Strings.Int((long)Math.Ceiling(cam.NextRetryIn)) + L.T(" с.", " s.", " с.");
                        return text;
                    }
                case CardKind.Preview: return L.T("Проверка камеры: изображение видите только вы.", "Camera test: only you can see the picture.", "Перевірка камери: зображення бачите лише ви.");
                case CardKind.SelfOnly: return L.T("Камера включена, но другим вы её не показываете.", "The camera is on, but you aren't showing it to others.", "Камеру ввімкнено, але іншим ви її не показуєте.");
                case CardKind.Live: return viewersLine;
                case CardKind.NoViewers: return L.T("Камера работает, но рядом нет игроков с модом или они слишком далеко.", "The camera is working, but there are no players with the mod nearby, or they're too far away.", "Камера працює, але поруч немає гравців із модом або вони надто далеко.");
                default: return L.T("Камера работает. Вас увидят, когда в комнате будут игроки с модом.", "The camera is working. Others will see you once players with the mod are in the room.", "Камера працює. Вас побачать, коли в кімнаті з'являться гравці з модом.");
            }
        }
    }

    public enum HudKind { Hidden, Live, NoViewers, Off, Error, Retrying, Starting, Freezing, Drops, SelfOnly, Preview, Ready }

    // HUD pill decision. Outside Always mode the pill shows only for trouble: error, retrying, off, freezes, drops, no viewers.
    public sealed class HudModel
    {
        public const double NoViewersAfter = 20;
        public const int FreezesThreshold = 6, DropsThreshold = 60;
        double zeroSince = -1;

        public HudKind Evaluate(double now, HudMode mode, CardKind card, int modPeers, int maxFreezesPerMinute, int dropsPerMinute)
        {
            if (card == CardKind.NoViewers) { if (zeroSince < 0) zeroSince = now; }
            else zeroSince = -1;
            if (mode == HudMode.Off) return HudKind.Hidden;
            if (card == CardKind.Error) return HudKind.Error;
            if (card == CardKind.Retrying) return HudKind.Retrying;
            if ((card == CardKind.Off || card == CardKind.Stopping) && modPeers > 0) return HudKind.Off;
            if (maxFreezesPerMinute >= FreezesThreshold) return HudKind.Freezing;
            if (dropsPerMinute >= DropsThreshold) return HudKind.Drops;
            if (card == CardKind.NoViewers && now - zeroSince > NoViewersAfter) return HudKind.NoViewers;
            if (mode != HudMode.Always) return HudKind.Hidden;
            switch (card)
            {
                case CardKind.Off: case CardKind.Stopping: return HudKind.Off;
                case CardKind.Starting: return HudKind.Starting;
                case CardKind.Preview: return HudKind.Preview;
                case CardKind.SelfOnly: return HudKind.SelfOnly;
                case CardKind.Live: return HudKind.Live;
                case CardKind.NoViewers: return HudKind.NoViewers;
                default: return HudKind.Ready;
            }
        }

        public static string Text(HudKind kind, int viewers, string menuKey)
        {
            switch (kind)
            {
                case HudKind.Live: return viewers == 1 ? L.T("Камера · видит 1", "Camera · seen by 1", "Камера · бачить 1") : L.T("Камера · видят ", "Camera · seen by ", "Камера · бачать ") + Strings.Int(viewers);
                case HudKind.NoViewers: return L.T("Камера · никто не видит", "Camera · nobody sees you", "Камера · ніхто не бачить");
                case HudKind.Off: return L.T("Камера выключена", "Camera is off", "Камеру вимкнено");
                case HudKind.Error: return L.T("Камера: ошибка — ", "Camera: error — ", "Камера: помилка — ") + menuKey;
                case HudKind.Retrying: return L.T("Камера: переподключение…", "Camera: reconnecting…", "Камера: перепідключення…");
                case HudKind.Starting: return L.T("Камера включается…", "Camera is turning on…", "Камера вмикається…");
                case HudKind.Freezing: return L.T("Камеры замирают", "Cameras are freezing", "Камери завмирають");
                case HudKind.Drops: return L.T("Ваша камера замирает у других", "Your camera freezes for others", "Ваша камера завмирає в інших");
                case HudKind.SelfOnly: return L.T("Камера только для вас", "Camera: only you can see it", "Камера лише для вас");
                case HudKind.Preview: return L.T("Проверка камеры", "Camera test", "Перевірка камери");
                case HudKind.Ready: return L.T("Камера готова", "Camera is ready", "Камера готова");
                default: return "";
            }
        }

        public static string Icon(HudKind kind)
        {
            switch (kind)
            {
                case HudKind.Off: return "○";
                case HudKind.Error: case HudKind.Retrying: case HudKind.Freezing: case HudKind.Drops: return "▲";
                default: return "●";
            }
        }

        public static Tone ToneOf(HudKind kind)
        {
            switch (kind)
            {
                case HudKind.Live: return Tone.Ok;
                case HudKind.Error: return Tone.Bad;
                case HudKind.Off: return Tone.Neutral;
                case HudKind.Starting: case HudKind.Preview: case HudKind.Ready: return Tone.Info;
                default: return Tone.Warn;
            }
        }
    }
}
