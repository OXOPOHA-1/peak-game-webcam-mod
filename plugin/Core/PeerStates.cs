using System;
using System.Globalization;

namespace PeakWebcam
{
    // Colour class of a status (pill, dot, HUD, checklist row).
    public enum Tone { Neutral, Info, Ok, Warn, Bad }

    // Why another player's webcam is (not) visible, in priority order, plus the
    // pill and explanation for each state (in the current language). The runtime calls Derive per refresh.
    public static class PeerStates
    {
        public const int CurrentProtocol = 3;
        // RemotePresence enters Stalled after this long without a decoded frame.
        public const double StalledAfterSeconds = 12;
        // Live with at least this many freezes per minute is shown as FREEZES.
        public const int FreezingPerMinute = 3;
        // RemotePresence dims a Switching picture once it is this old.
        public const double SwitchDimAfterSeconds = 2;

        // Seconds = time the player has been without a picture (Stalled), else time in the
        // current presence state; the UI uses it only for the Stalled text.
        public static (PeerState State, double Seconds) Derive(PeerFacts f)
        {
            if (f.IsSelf) return (PeerState.Self, 0);
            if (f.Protocol == 0) return (PeerState.NoMod, 0);
            if (f.Protocol != CurrentProtocol) return (PeerState.OldVersion, 0);
            if (f.Hidden) return (PeerState.Hidden, 0);
            if (!f.ReceiveOn) return (PeerState.ReceiveOff, 0);
            if (!f.Streaming) return (PeerState.CameraOff, 0);
            if (!f.HasCharacter) return (PeerState.Loading, 0);
            if (f.HasRemote)
            {
                switch (f.Presence)
                {
                    case RemoteState.Live:
                        return (f.FreezesPerMinute >= FreezingPerMinute ? PeerState.Freezing : PeerState.Live, f.PresenceSeconds);
                    case RemoteState.Frozen: return (PeerState.Freezing, f.PresenceSeconds);
                    case RemoteState.Stalled: return (PeerState.Stalled, StalledAfterSeconds + Math.Max(0, f.PresenceSeconds));
                    // Switching keeps the old picture on screen until the new stream decodes (a
                    // quality change); it only reads as a problem once that picture is visibly old.
                    case RemoteState.Switching:
                        if (f.PresenceSeconds >= SwitchDimAfterSeconds) return (PeerState.Freezing, f.PresenceSeconds);
                        return (f.FreezesPerMinute >= FreezingPerMinute ? PeerState.Freezing : PeerState.Live, f.PresenceSeconds);
                    default: return (PeerState.Connecting, f.PresenceSeconds);
                }
            }
            if (f.Watched) return (PeerState.Connecting, 0);
            if (!f.InRadius) return (PeerState.Far, 0);
            if (f.OverLimit) return (PeerState.Limit, 0);
            return (PeerState.Connecting, 0);
        }

        public static string Pill(PeerState state, int protocol = CurrentProtocol)
        {
            switch (state)
            {
                case PeerState.Self: return L.T("ВЫ", "YOU", "ВИ");
                case PeerState.NoMod: return L.T("НЕТ МОДА", "NO MOD", "НЕМАЄ МОДУ");
                case PeerState.OldVersion: return protocol > CurrentProtocol ? L.T("НОВЕЕ ВАШЕЙ", "NEWER THAN YOURS", "НОВІША ЗА ВАШУ") : L.T("СТАРАЯ ВЕРСИЯ", "OLD VERSION", "СТАРА ВЕРСІЯ");
                case PeerState.Hidden: return L.T("СКРЫТ ВАМИ", "HIDDEN BY YOU", "ВИ ПРИХОВАЛИ");
                case PeerState.ReceiveOff: return L.T("ПРИЁМ ВЫКЛ", "RECEIVING OFF", "ПРИЙОМ ВИМК");
                case PeerState.CameraOff: return L.T("КАМЕРА ВЫКЛ", "CAMERA OFF", "КАМЕРА ВИМК");
                case PeerState.Loading: return L.T("ЗАГРУЖАЕТСЯ", "LOADING", "ЗАВАНТАЖУЄТЬСЯ");
                case PeerState.Connecting: return L.T("ПОДКЛЮЧАЕМСЯ", "CONNECTING", "ПІДКЛЮЧАЄМОСЯ");
                case PeerState.Stalled: return L.T("НЕТ КАРТИНКИ", "NO PICTURE", "НЕМАЄ КАРТИНКИ");
                case PeerState.Freezing: return L.T("ЗАМИРАЕТ", "FREEZES", "ЗАВМИРАЄ");
                case PeerState.Live: return L.T("ВИДЕО ИДЁТ", "VIDEO ON", "ВІДЕО ЙДЕ");
                case PeerState.Far: return L.T("ДАЛЕКО", "FAR AWAY", "ДАЛЕКО");
                case PeerState.Limit: return L.T("ЛИМИТ", "LIMIT", "ЛІМІТ");
                default: return "";
            }
        }

        public static Tone ToneOf(PeerState state)
        {
            switch (state)
            {
                case PeerState.NoMod: case PeerState.OldVersion: case PeerState.Stalled: return Tone.Bad;
                case PeerState.Freezing: return Tone.Warn;
                case PeerState.Live: return Tone.Ok;
                case PeerState.Connecting: return Tone.Info;
                default: return Tone.Neutral;
            }
        }

        public static string Explain(PeerState state, double seconds, int freezesPerMinute, int protocol, float radius, int maxRemote)
        {
            switch (state)
            {
                case PeerState.Self: return L.T("Это вы.", "That's you.", "Це ви.");
                case PeerState.NoMod: return L.T("У игрока не установлен PEAK Webcam.", "This player doesn't have PEAK Webcam installed.", "У гравця не встановлено PEAK Webcam.");
                case PeerState.OldVersion:
                    if (protocol > CurrentProtocol) return L.T("У игрока более новая версия мода — видео между вами не передаётся. Обновите PEAK Webcam.", "This player has a newer version of the mod, so you can't see each other's cameras. Update your PEAK Webcam.", "У гравця новіша версія моду — відео між вами не передається. Оновіть PEAK Webcam.");
                    return L.T("У игрока ", "This player has ", "У гравця ") + (protocol == 2 ? L.T("0.4.x", "version 0.4.x", "0.4.x") : L.T("старая версия", "an old version", "стара версія")) + L.T(" — видео между вами не передаётся. Нужна ", " — you can't see each other's cameras. They need to update to ", " — відео між вами не передається. Потрібна ") + BuildInfo.Version + ".";
                case PeerState.Hidden: return L.T("Скрытые камеры не загружаются — это экономит интернет.", "Hidden cameras aren't downloaded, so they don't use your internet.", "Приховані камери не завантажуються — це заощаджує інтернет.");
                case PeerState.ReceiveOff: return L.T("Вы выключили показ чужих камер.", "You turned off other players' cameras.", "Ви вимкнули показ чужих камер.");
                case PeerState.CameraOff: return L.T("Игрок не включил камеру (у него F3).", "This player hasn't turned on their camera (F3 on their end).", "Гравець не ввімкнув камеру (у нього це F3).");
                case PeerState.Loading: return L.T("Персонаж ещё не появился.", "Their character hasn't appeared yet.", "Персонаж ще не з'явився.");
                case PeerState.Connecting: return L.T("Ждём первую картинку.", "Waiting for the first picture.", "Чекаємо на першу картинку.");
                case PeerState.Stalled: return L.T("Нет новой картинки ", "No new picture for ", "Немає нової картинки вже ") + Whole(seconds) + L.T(" с — переподключаемся.", " s — reconnecting.", " с — перепідключаємося.");
                case PeerState.Freezing: return L.T("Картинка часто замирает: плохая связь у игрока или у вас.", "The picture freezes a lot: a bad connection on their end or yours.", "Картинка часто завмирає: поганий зв'язок у гравця або у вас.");
                case PeerState.Live:
                    return freezesPerMinute <= 0 ? L.T("Связь хорошая.", "The connection is good.", "Зв'язок добрий.") : L.T("Иногда замирает (", "Freezes now and then (", "Іноді завмирає (") + freezesPerMinute.ToString(CultureInfo.InvariantCulture) + " " + L.Plural(freezesPerMinute, "раз", "раза", "раз", "time", "times", "раз", "рази", "разів") + L.T(" за минуту).", " a minute).", " за хвилину).");
                case PeerState.Far: return L.T("Дальше ", "More than ", "Далі ніж ") + Whole(radius) + L.T(" м — подойдите ближе или увеличьте дальность.", " m away — move closer or increase the display distance.", " м — підійдіть ближче або збільште дальність показу.");
                case PeerState.Limit: return L.T("Показано максимум камер (", "Showing the maximum number of cameras (", "Показано максимум камер (") + maxRemote.ToString(CultureInfo.InvariantCulture) + ").";
                default: return "";
            }
        }

        public static string Explain(PeerView p, WebcamSettings s) =>
            Explain(p.State, p.StateSeconds, p.FreezesPerMinute, p.Protocol, s.MaxDisplayDistance.Value, s.MaxRemote.Value);

        // Players tab order: you, live video, problems, neutral reasons, then no/old mod.
        public static int Rank(PeerState state)
        {
            switch (state)
            {
                case PeerState.Self: return 0;
                case PeerState.Live: return 1;
                case PeerState.Freezing: case PeerState.Stalled: case PeerState.Connecting: case PeerState.Loading: return 2;
                case PeerState.NoMod: case PeerState.OldVersion: return 4;
                default: return 3;
            }
        }

        // True when the player is shown (or about to be) above their head.
        public static bool Receiving(PeerState state) => state == PeerState.Live || state == PeerState.Freezing;

        static string Whole(double v) => Math.Max(0, Math.Round(v)).ToString("0", CultureInfo.InvariantCulture);
    }
}
