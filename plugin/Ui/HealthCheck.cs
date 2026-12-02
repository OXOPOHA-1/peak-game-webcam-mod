using System;
using System.Collections.Generic;
using System.Text;

namespace PeakWebcam.Ui
{
    public enum CheckAction { None, RestartCamera, LowBandwidth, OpenPlayers, FewerCameras }

    public sealed class CheckRow
    {
        readonly string titleRu, titleEn, titleUk;
        // Read on every draw, so the title follows the menu language.
        public string Title => L.T(titleRu, titleEn, titleUk);
        public Tone Tone;
        public string Text = "";
        public CheckAction Action;
        public CheckRow(string title) : this(title, title, title) { }
        public CheckRow(string ru, string en, string uk) { titleRu = ru; titleEn = en; titleUk = uk; }
        public void Set(Tone tone, string text, CheckAction action = CheckAction.None) { Tone = tone; Text = text; Action = action; }
    }

    // The Connection tab checklist. Pure; Update runs at
    // most 4 times a second and is the only place that allocates its strings.
    public sealed class HealthCheck
    {
        public readonly CheckRow Camera = new CheckRow("Камера", "Camera", "Камера"), Encode = new CheckRow("Сжатие", "Encoding", "Стиснення"), Send = new CheckRow("Отправка", "Sending", "Надсилання"),
            Receive = new CheckRow("Приём", "Receiving", "Приймання"), Overload = new CheckRow("Перегрузка", "Overload", "Перевантаження"), Server = new CheckRow("Сервер игры", "Game server", "Сервер гри"),
            Versions = new CheckRow("Версии", "Versions", "Версії"), ModLoad = new CheckRow("Нагрузка мода", "Mod load", "Навантаження мода");
        public readonly CheckRow[] Rows;
        public Tone Overall { get; private set; }
        public string Summary { get; private set; } = "";
        public string OverallPill { get; private set; } = "";
        public readonly List<string> PeerLines = new List<string>();
        public int RejectedPerMinute { get; private set; }
        public int Viewers { get; private set; }
        public int Watching { get; private set; }

        double lowCaptureSince = -1, lowEncodeSince = -1, lastSample = -10;
        readonly double[] sampleTime = new double[32];
        readonly long[] sampleCount = new long[32];
        int sampleHead, samples;

        public HealthCheck() { Rows = new[] { Camera, Encode, Send, Receive, Overload, Server, Versions, ModLoad }; }

        public void Update(double now, CameraStatus cam, bool enabled, bool receiveOn, int sendFps, NetworkHealth h, IReadOnlyList<PeerView> peers)
        {
            h = h ?? new NetworkHealth();
            Sample(now, h.RejectedChunks);
            int viewers = 0, watching = 0, totalFreezes = 0, others = 0;
            PeerView stalled = null, freezing = null;
            var noMod = new List<string>(); var oldMod = new List<string>(); var otherBuild = new List<string>();
            PeerLines.Clear();
            if (peers != null)
                for (int i = 0; i < peers.Count; i++)
                {
                    var p = peers[i];
                    if (p == null || p.IsSelf || p.Actor <= 0) continue;
                    others++;
                    if (p.SeesMe) viewers++;
                    if (PeerStates.Receiving(p.State)) { watching++; totalFreezes += Math.Max(0, p.FreezesPerMinute); }
                    if (p.State == PeerState.Stalled && stalled == null) stalled = p;
                    if ((p.State == PeerState.Freezing || p.FreezesPerMinute >= PeerStates.FreezingPerMinute) && freezing == null) freezing = p;
                    if (p.Protocol == 0) noMod.Add(p.Name);
                    else if (p.Protocol != PeerStates.CurrentProtocol) oldMod.Add(p.Name);
                    else if (p.OtherBuild) otherBuild.Add(p.Name);
                    PeerLines.Add(PeerLine(p));
                }
            Viewers = viewers; Watching = watching;
            bool running = cam.Phase == CameraPhase.Running;

            // Camera
            if (!enabled && !cam.PreviewOnly) { Camera.Set(Tone.Neutral, L.T("Выключена — включите «Моя камера», чтобы вас видели.", "Off — turn on “My camera” so others can see you.", "Вимкнена — увімкніть «Моя камера», щоб вас бачили.")); lowCaptureSince = -1; }
            else if (cam.Phase == CameraPhase.Error) Camera.Set(Tone.Bad, Strings.TranslateError(cam.RawError), CheckAction.RestartCamera);
            else if (cam.Phase == CameraPhase.Retrying) Camera.Set(Tone.Warn, L.T("Камера перестала отвечать — переподключаемся…", "The camera stopped responding — reconnecting…", "Камера перестала відповідати — підключаємося знову…"), CheckAction.RestartCamera);
            else if (!running) Camera.Set(Tone.Info, L.T("Включается…", "Starting…", "Вмикається…"));
            else if (Persisted(cam.CaptureFps < sendFps * .8, now, ref lowCaptureSince))
                Camera.Set(Tone.Warn, L.T("Камера даёт мало кадров (", "The camera is giving too few frames (", "Камера дає мало кадрів (") + Strings.FramesPerSecond(cam.CaptureFps) + L.T(") — проверьте освещение и USB.", ") — check the lighting and the USB cable.", ") — перевірте освітлення та USB."), CheckAction.RestartCamera);
            else Camera.Set(Tone.Ok, L.T("Работает, ", "Working, ", "Працює, ") + Strings.FramesPerSecond(cam.CaptureFps) + ".");

            // Encoding
            if (cam.RawError != null && cam.RawError.IndexOf("Encoder failed", StringComparison.OrdinalIgnoreCase) >= 0 && cam.Phase == CameraPhase.Error)
                Encode.Set(Tone.Bad, Strings.TranslateError(cam.RawError), CheckAction.LowBandwidth);
            else if (!running || !cam.Broadcasting) { Encode.Set(Tone.Neutral, L.T("Не используется — вы сейчас не отправляете камеру.", "Not in use — you aren't sending your camera right now.", "Не використовується — ви зараз не надсилаєте камеру.")); lowEncodeSince = -1; }
            else if (Persisted(cam.EncodeFps < sendFps * .7, now, ref lowEncodeSince))
                Encode.Set(Tone.Warn, L.T("Компьютер не успевает сжимать видео (", "Your PC can't keep up with encoding the video (", "Комп'ютер не встигає стискати відео (") + Strings.FramesPerSecond(cam.EncodeFps) + ").", CheckAction.LowBandwidth);
            else Encode.Set(Tone.Ok, L.T("Успевает: ", "Keeping up: ", "Встигає: ") + Strings.FramesPerSecond(cam.EncodeFps) + ".");

            // Sending
            if (!cam.Broadcasting) Send.Set(Tone.Neutral, L.T("Вы не отправляете камеру.", "You aren't sending your camera.", "Ви не надсилаєте камеру."));
            else if (h.DropsPerMinute > 120) Send.Set(Tone.Bad, L.T("Интернет не успевает — пропущено ", "Your internet can't keep up — skipped ", "Інтернет не встигає — пропущено ") + Strings.Int(h.DropsPerMinute) + " " + L.Plural(h.DropsPerMinute, "кадров", "кадров", "кадров", "frame", "frames", "кадр", "кадри", "кадрів") + L.T(" за минуту.", " in a minute.", " за хвилину."), CheckAction.LowBandwidth);
            else if (h.DropsPerMinute > 30) Send.Set(Tone.Warn, L.T("Интернет не успевает — часть кадров пропущена.", "Your internet can't keep up — some frames are being skipped.", "Інтернет не встигає — частину кадрів пропущено."), CheckAction.LowBandwidth);
            else if (viewers == 0) Send.Set(Tone.Ok, L.T("Камера готова, сейчас её никто не смотрит.", "The camera is ready, nobody is watching it right now.", "Камера готова, зараз її ніхто не дивиться."));
            else Send.Set(Tone.Ok, L.Current == L.Ru ? "Отправляем камеру " + Strings.PlayersDative(viewers) + "."
                : L.T("Отправляем камеру ", "Sending your camera to ", "Надсилаємо камеру ") + Strings.Int(viewers) + " " + L.Plural(viewers, "игроку", "игрокам", "игрокам", "player", "players", "гравцю", "гравцям", "гравцям") + ".");

            // Receiving
            if (!receiveOn) Receive.Set(Tone.Neutral, L.T("Показ чужих камер выключен.", "Showing other players' cameras is turned off.", "Показ чужих камер вимкнено."));
            else if (stalled != null) Receive.Set(Tone.Bad, L.T("Нет картинки от «", "No picture from “", "Немає картинки від «") + stalled.Name + L.T("».", "”.", "»."), CheckAction.OpenPlayers);
            else if (freezing != null) Receive.Set(Tone.Warn, L.T("Картинка от «", "The picture from “", "Картинка від «") + freezing.Name + L.T("» часто замирает (", "” freezes often (", "» часто завмирає (") + Strings.Int(freezing.FreezesPerMinute) + L.T("/мин).", "/min).", "/хв)."), CheckAction.OpenPlayers);
            else if (watching == 0) Receive.Set(Tone.Neutral, L.T("Сейчас вы не получаете ни одной камеры.", "You aren't receiving any cameras right now.", "Зараз ви не отримуєте жодної камери."));
            else Receive.Set(Tone.Ok, L.T("Получаем ", "Receiving ", "Отримуємо ") + Strings.Cameras(watching) + L.T(", замираний: ", ", freezes: ", ", завмирань: ") + Strings.Int(totalFreezes) + L.T("/мин.", "/min.", "/хв."));

            // Overload
            RejectedPerMinute = RejectRate(now);
            if (RejectedPerMinute > 0) Overload.Set(Tone.Warn, L.T("Часть данных отброшена — слишком много камер (", "Some data was dropped — too many cameras (", "Частину даних відкинуто — забагато камер (") + Strings.Int(RejectedPerMinute) + L.T("/мин).", "/min).", "/хв)."), CheckAction.FewerCameras);
            else Overload.Set(Tone.Ok, L.T("Нет.", "None.", "Немає."));

            // Game server
            if (!h.InRoom) Server.Set(Tone.Neutral, L.T("Вы не в комнате.", "You're not in a room.", "Ви не в кімнаті."));
            else
            {
                string channel = h.DedicatedChannel ? "" : L.T(" Видео идёт по общему каналу.", " Video is using the shared channel.", " Відео йде спільним каналом.");
                string region = string.IsNullOrEmpty(h.Region) ? "" : L.T(", регион ", ", region ", ", регіон ") + h.Region;
                string ping = L.T("Пинг ", "Ping ", "Пінг "), ms = L.T(" мс", " ms", " мс");
                if (h.PingMs < 0) Server.Set(Tone.Neutral, L.T("Пинг неизвестен.", "Ping unknown.", "Пінг невідомий.") + channel);
                else if (h.PingMs < 80) Server.Set(Tone.Ok, ping + Strings.Int(h.PingMs) + ms + region + "." + channel);
                else if (h.PingMs <= 160) Server.Set(Tone.Warn, ping + Strings.Int(h.PingMs) + ms + region + L.T(" — возможны задержки.", " — there may be delays.", " — можливі затримки.") + channel);
                else Server.Set(Tone.Bad, ping + Strings.Int(h.PingMs) + ms + region + L.T(" — сильные задержки.", " — heavy delays.", " — сильні затримки.") + channel);
            }

            // Versions
            if (noMod.Count > 0 || oldMod.Count > 0)
            {
                var text = new StringBuilder();
                if (noMod.Count > 0) text.Append(L.T("Нет мода: ", "No mod: ", "Немає мода: ")).Append(string.Join(", ", noMod)).Append(". ");
                if (oldMod.Count > 0) text.Append(L.T("Старая версия: ", "Old version: ", "Стара версія: ")).Append(string.Join(", ", oldMod)).Append(L.T(". Нужна ", ". Required: ", ". Потрібна ")).Append(BuildInfo.Version).Append('.');
                Versions.Set(Tone.Bad, text.ToString().TrimEnd());
            }
            else if (otherBuild.Count > 0) Versions.Set(Tone.Warn, L.T("Другая сборка у: ", "Different build: ", "Інша збірка у: ") + string.Join(", ", otherBuild) + L.T(". Работает, но лучше поставить одинаковую.", ". It works, but it's better if everyone installs the same one.", ". Працює, але краще встановити однакову."));
            else if (others == 0) Versions.Set(Tone.Neutral, L.T("В комнате нет других игроков.", "There are no other players in the room.", "У кімнаті немає інших гравців."));
            else Versions.Set(Tone.Ok, L.T("У всех одинаковая версия (", "Everyone has the same version (", "У всіх однакова версія (") + BuildInfo.Version + ").");

            // Mod load (+ game stutters measured by Diagnostics)
            string hitches = h.HitchesPerMinute > 0 ? L.T(" Рывки игры: ", " Game stutters: ", " Ривки гри: ") + Strings.Int(h.HitchesPerMinute) + L.T("/мин, худший кадр ", "/min, worst frame ", "/хв, найгірший кадр ") + Strings.Int((long)h.WorstFrameMs) + L.T(" мс.", " ms.", " мс.") : "";
            if (h.ModAverageMs > 3) ModLoad.Set(Tone.Bad, L.T("Мод нагружает игру: ", "The mod is slowing the game down: ", "Мод навантажує гру: ") + Strings.Decimal(h.ModAverageMs, 1) + L.T(" мс на кадр.", " ms per frame.", " мс на кадр.") + hitches, CheckAction.FewerCameras);
            else if (h.ModAverageMs >= 1 || h.ModPeakMs > 33) ModLoad.Set(Tone.Warn, L.T("Иногда подтормаживает (пик ", "Slows the game down now and then (peak ", "Іноді пригальмовує (пік ") + Strings.Int((long)h.ModPeakMs) + L.T(" мс).", " ms).", " мс).") + hitches, CheckAction.FewerCameras);
            // The game stutters but the mod costs next to nothing: say so, and do not raise a warning
            // about the mod (a slow PC would otherwise show one forever).
            else if (h.HitchesPerMinute >= 10) ModLoad.Set(Tone.Ok, L.T("Мод: ", "Mod: ", "Мод: ") + Strings.Decimal(h.ModAverageMs, 2) + L.T(" мс на кадр — игра подтормаживает не из-за мода.", " ms per frame — the game stutters, but not because of the mod.", " мс на кадр — гра пригальмовує не через мод.") + hitches);
            else ModLoad.Set(Tone.Ok, L.T("Мод: ", "Mod: ", "Мод: ") + Strings.Decimal(h.ModAverageMs, 2) + L.T(" мс на кадр.", " ms per frame.", " мс на кадр.") + hitches);

            CheckRow firstProblem = null; Tone worst = Tone.Neutral; bool anyOk = false;
            foreach (var row in Rows)
            {
                // Overload and mod load are fine even when nothing runs; they alone are not "all good".
                if (row.Tone == Tone.Ok && row != Overload && row != ModLoad) anyOk = true;
                if (row.Tone == Tone.Bad || row.Tone == Tone.Warn)
                {
                    if (firstProblem == null || row.Tone == Tone.Bad && worst != Tone.Bad) firstProblem = row;
                    if (row.Tone == Tone.Bad || worst != Tone.Bad) worst = row.Tone;
                }
            }
            if (worst == Tone.Bad || worst == Tone.Warn)
            {
                Overall = worst;
                OverallPill = worst == Tone.Bad ? L.T("ЕСТЬ ПРОБЛЕМЫ", "PROBLEMS", "Є ПРОБЛЕМИ") : L.T("ЕСТЬ ЗАМЕЧАНИЯ", "NEEDS ATTENTION", "Є ЗАУВАЖЕННЯ");
                Summary = L.T("Есть проблемы — см. ниже. ", "There are problems — see below. ", "Є проблеми — див. нижче. ") + firstProblem.Title + ": " + firstProblem.Text;
            }
            else if (anyOk)
            {
                Overall = Tone.Ok; OverallPill = L.T("ВСЁ ХОРОШО", "ALL GOOD", "УСЕ ДОБРЕ");
                // English and Ukrainian need their own word order / verb agreement («вас бачить 1 гравець»).
                Summary = L.Current == L.En ? "All good. " + Strings.Players(viewers) + " can see you, and you see " + Strings.Cameras(watching) + "."
                    : L.Current == L.Uk ? "Усе гаразд. Вас " + L.Plural(viewers, "видят", "видят", "видят", "see", "see", "бачить", "бачать", "бачать") + " " + Strings.Players(viewers) + ", ви бачите " + Strings.Cameras(watching) + "."
                    : "Всё в порядке. Вас видят " + Strings.Players(viewers) + ", вы видите " + Strings.Cameras(watching) + ".";
            }
            else
            {
                Overall = Tone.Neutral; OverallPill = L.T("НЕЧЕГО ПРОВЕРЯТЬ", "NOTHING TO CHECK", "НЕМА ЧОГО ПЕРЕВІРЯТИ");
                Summary = L.T("Включите камеру или зайдите в комнату с друзьями — тогда здесь появится проверка.", "Turn on your camera or join a room with friends — the check will show up here.", "Увімкніть камеру або зайдіть у кімнату з друзями — тоді тут з'явиться перевірка.");
            }
        }

        // Low-rate warnings must persist 10 s so one slow second does not flash a warning.
        static bool Persisted(bool condition, double now, ref double since)
        {
            if (!condition) { since = -1; return false; }
            if (since < 0) since = now;
            return now - since >= 10;
        }

        void Sample(double now, long rejected)
        {
            if (now - lastSample < 2 && samples > 0) return;
            lastSample = now;
            sampleTime[sampleHead] = now; sampleCount[sampleHead] = rejected;
            sampleHead = (sampleHead + 1) % sampleTime.Length; if (samples < sampleTime.Length) samples++;
        }

        int RejectRate(double now)
        {
            if (samples < 2) return 0;
            int newest = (sampleHead - 1 + sampleTime.Length) % sampleTime.Length, oldest = newest;
            for (int i = 1; i < samples; i++)
            {
                int index = (newest - i + sampleTime.Length) % sampleTime.Length;
                if (now - sampleTime[index] > 60) break;
                oldest = index;
            }
            double span = sampleTime[newest] - sampleTime[oldest];
            long delta = sampleCount[newest] - sampleCount[oldest];
            if (span < 1 || delta <= 0) return 0;
            return (int)Math.Round(delta * 60 / Math.Max(span, 10));
        }

        public static string PeerLine(PeerView p)
        {
            string from;
            switch (p.State)
            {
                case PeerState.Live: from = p.FreezesPerMinute > 0 ? L.T("видео идёт, замирает ", "video is playing, freezes ", "відео йде, завмирає ") + Strings.Int(p.FreezesPerMinute) + L.T("/мин", "/min", "/хв") : L.T("видео идёт", "video is playing", "відео йде"); break;
                case PeerState.Freezing: from = L.T("замирает ", "freezes ", "завмирає ") + Strings.Int(p.FreezesPerMinute) + L.T("/мин", "/min", "/хв"); break;
                case PeerState.Stalled: from = L.T("нет картинки ", "no picture for ", "немає картинки ") + Strings.Int((long)Math.Round(p.StateSeconds)) + L.T(" с", " s", " с"); break;
                default: from = PeerStates.Pill(p.State, p.Protocol).ToLowerInvariant(); break;
            }
            return p.Name + " — " + (p.SeesMe ? L.T("видит вас", "sees you", "бачить вас") : L.T("не видит вас", "doesn't see you", "не бачить вас")) + L.T(" · от него: ", " · from them: ", " · від гравця: ") + from;
        }

        public string Report()
        {
            var text = new StringBuilder();
            text.Append("PEAK Webcam ").Append(BuildInfo.Full).Append(L.T(" — проверка связи: ", " — connection check: ", " — перевірка зв'язку: ")).Append(OverallPill.ToLowerInvariant()).Append('\n');
            text.Append(Summary).Append('\n');
            foreach (var row in Rows) text.Append(row.Tone == Tone.Ok ? "[ok] " : row.Tone == Tone.Warn ? "[!] " : row.Tone == Tone.Bad ? "[X] " : "[-] ").Append(row.Title).Append(": ").Append(row.Text).Append('\n');
            foreach (var line in PeerLines) text.Append("  ").Append(line).Append('\n');
            return text.ToString();
        }
    }
}
