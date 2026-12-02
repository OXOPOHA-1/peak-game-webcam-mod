using System;
using System.Text;
using UnityEngine;
using PeakWebcam.Ui;

namespace PeakWebcam
{
    // "Connection" tab (connection check): summary, checklist with actions, per-player lines, report
    // to clipboard, log folder, camera restart and a collapsed developer section.
    public sealed partial class SettingsDrawer
    {
        static readonly string[] NetworkButtonsRu = { "Скопировать отчёт", "Открыть папку логов", "Перезапустить камеру" };
        static readonly string[] NetworkButtonsEn = { "Copy report", "Open log folder", "Restart camera" };
        static readonly string[] NetworkButtonsUk = { "Скопіювати звіт", "Відкрити теку логів", "Перезапустити камеру" };
        static string[] NetworkButtons => L.A(NetworkButtonsRu, NetworkButtonsEn, NetworkButtonsUk);
        bool showDeveloper;
        string developerText = "";

        static string ActionLabel(CheckAction action)
        {
            switch (action)
            {
                case CheckAction.RestartCamera: return L.T("Перезапустить", "Restart", "Перезапустити");
                case CheckAction.LowBandwidth: return L.T("Слабый интернет", "Slow internet", "Слабкий інтернет");
                case CheckAction.OpenPlayers: return L.T("Открыть «Игроки»", "Open “Players”", "Відкрити «Гравці»");
                case CheckAction.FewerCameras: return L.T("Меньше камер", "Fewer cameras", "Менше камер");
                default: return null;
            }
        }

        void RefreshNetwork(CameraStatus cam, NetworkHealth h)
        {
            if (!showDeveloper) return;
            h = h ?? new NetworkHealth();
            QualityPreset tier = QualityPreset.Standard; QualityValues values = default;
            try { tier = model.ActiveTier; values = model.ActiveValues; } catch { }
            var text = new StringBuilder(512);
            text.Append(L.T("Сборка: ", "Build: ", "Збірка: ")).Append(BuildInfo.Full).Append('\n');
            text.Append(L.T("Камера: ", "Camera: ", "Камера: ")).Append(cam.Phase.ToString()).Append(string.IsNullOrEmpty(cam.Device) ? "" : " · " + cam.Device)
                .Append(L.T(" · захват ", " · capture ", " · захоплення ")).Append(Strings.Decimal(cam.CaptureFps, 1)).Append(L.T(" · сжатие ", " · encoding ", " · стиснення ")).Append(Strings.Decimal(cam.EncodeFps, 1)).Append(L.T(" кадров/с\n", " fps\n", " кадрів/с\n"));
            if (!string.IsNullOrEmpty(cam.RawError)) text.Append(L.T("Ошибка: ", "Error: ", "Помилка: ")).Append(cam.RawError).Append('\n');
            text.Append(L.T("Качество: ", "Quality: ", "Якість: ")).Append(Strings.TierName(s.Preset.Value)).Append(" → ").Append(Strings.TierName(tier)).Append(" (").Append(values.ToString()).Append(")\n");
            text.Append("Photon: ").Append(h.InRoom ? L.T("в комнате", "in a room", "у кімнаті") : L.T("не в комнате", "not in a room", "не в кімнаті")).Append(L.T(", регион ", ", region ", ", регіон ")).Append(string.IsNullOrEmpty(h.Region) ? "—" : h.Region)
                .Append(L.T(", пинг ", ", ping ", ", пінг ")).Append(Strings.Int(h.PingMs)).Append(L.T(" мс, отдельный канал: ", " ms, dedicated channel: ", " мс, окремий канал: ")).Append(h.DedicatedChannel ? L.T("да", "yes", "так") : L.T("нет", "no", "ні")).Append('\n');
            text.Append(L.T("Пакеты: отправлено ", "Packets: sent ", "Пакети: надіслано ")).Append(Strings.Int(h.SentChunks)).Append(L.T(", принято ", ", received ", ", прийнято ")).Append(Strings.Int(h.ReceivedChunks))
                .Append(L.T(", отклонено ", ", rejected ", ", відхилено ")).Append(Strings.Int(h.RejectedChunks)).Append(L.T(", пропущено кадров ", ", dropped frames ", ", пропущено кадрів ")).Append(Strings.Int(h.DroppedFrames))
                .Append(" (").Append(Strings.Int(h.DropsPerMinute)).Append(L.T("/мин)\n", "/min)\n", "/хв)\n"));
            text.Append(L.T("Отправка ", "Sending ", "Надсилання ")).Append(Strings.Decimal(h.SendKbps, 0)).Append(L.T(" кбит/с, приём ", " kbps, receiving ", " кбіт/с, приймання ")).Append(Strings.Decimal(h.ReceiveKbps, 0)).Append(L.T(" кбит/с\n", " kbps\n", " кбіт/с\n"));
            text.Append(L.T("Очереди Photon: исходящая ", "Photon queues: outgoing ", "Черги Photon: вихідна ")).Append(Strings.Int(h.QueuedOutgoing)).Append(L.T(", входящая ", ", incoming ", ", вхідна ")).Append(Strings.Int(h.QueuedIncoming))
                .Append(L.T(", повторов ", ", resends ", ", повторів ")).Append(Strings.Int(h.ResentReliable)).Append('\n');
            text.Append(L.T("Сообщений в комнате ≈ ", "Messages in the room ≈ ", "Повідомлень у кімнаті ≈ ")).Append(Strings.Decimal(h.EstimatedRoomMessagesPerSecond, 0)).Append(L.T("/с\n", "/s\n", "/с\n"));
            text.Append(L.T("Игроки: в комнате ", "Players: in the room ", "Гравці: у кімнаті ")).Append(Strings.Int(h.PeersInRoom)).Append(L.T(", с модом ", ", with the mod ", ", з модом ")).Append(Strings.Int(h.PeersWithMod))
                .Append(L.T(", старая версия ", ", old version ", ", стара версія ")).Append(Strings.Int(h.OldVersionPeers)).Append(L.T(", другая сборка ", ", other build ", ", інша збірка ")).Append(Strings.Int(h.OtherBuildPeers))
                .Append(L.T("; зрителей ", "; viewers ", "; глядачів ")).Append(Strings.Int(h.Viewers)).Append(L.T(", смотрю ", ", watching ", ", дивлюся ")).Append(Strings.Int(h.Watching)).Append('\n');
            text.Append(L.T("Мод: среднее ", "Mod: average ", "Мод: середнє ")).Append(Strings.Decimal(h.ModAverageMs, 2)).Append(L.T(" мс, пик ", " ms, peak ", " мс, пік ")).Append(Strings.Decimal(h.ModPeakMs, 1))
                .Append(L.T(" мс; худший кадр ", " ms; worst frame ", " мс; найгірший кадр ")).Append(Strings.Decimal(h.WorstFrameMs, 0)).Append(L.T(" мс; рывков ", " ms; hitches ", " мс; ривків ")).Append(Strings.Int(h.HitchesPerMinute))
                .Append(L.T("/мин; сборок мусора ", "/min; garbage collections ", "/хв; збирань сміття ")).Append(Strings.Int(h.GcPerMinute)).Append(L.T("/мин", "/min", "/хв"));
            developerText = text.ToString();
        }

        void DrawNetwork()
        {
            // Summary card.
            float pad = t.Px(14);
            float textH = t.Height(health.Summary, t.BodyWrap, cw - pad * 2);
            var card = Row(pad * 2 + ui.PillHeight + t.Px(8) + textH);
            t.Fill(card, t.Px(12), Theme.Surface);
            ui.Pill(new Rect(card.x + pad, card.y + pad, ui.PillWidth(health.OverallPill), ui.PillHeight), health.OverallPill, health.Overall);
            t.Label(new Rect(card.x + pad, card.y + pad + ui.PillHeight + t.Px(8), cw - pad * 2, textH), health.Summary, t.BodyWrap, Theme.Text);

            Section(L.T("ПРОВЕРКА", "CHECKS", "ПЕРЕВІРКА"));
            for (int i = 0; i < health.Rows.Length; i++) { DrawCheckRow(health.Rows[i]); Gap(6); }

            Section(L.T("ИГРОКИ", "PLAYERS", "ГРАВЦІ"));
            if (health.PeerLines.Count == 0) TextBlock(L.T("Других игроков нет.", "No other players.", "Інших гравців немає."), t.Helper, Theme.Muted);
            for (int i = 0; i < health.PeerLines.Count; i++) { TextBlock(health.PeerLines[i], t.Helper, Theme.Text); Gap(4); }

            Section(L.T("ИНСТРУМЕНТЫ", "TOOLS", "ІНСТРУМЕНТИ"));
            int clicked = ButtonFlow(NetworkButtons, ButtonKind.Primary);
            if (clicked == 0) CopyReport();
            else if (clicked == 1) { try { model.OpenLogFolder(); } catch (Exception ex) { Fail("logs", ex); } }
            else if (clicked == 2) { try { model.RetryCamera(); } catch (Exception ex) { Fail("retry", ex); } }

            Gap(16);
            var toggle = Row(t.Px(32));
            bool hover = ui.Hover(toggle);
            if (hover) t.Fill(toggle, t.Px(8), Theme.HoverFill);
            t.Label(new Rect(toggle.x + t.Px(8), toggle.y, toggle.width, toggle.height), showDeveloper ? L.T("▼  Подробно для разработчика", "▼  Details for the developer", "▼  Докладно для розробника") : L.T("►  Подробно для разработчика", "►  Details for the developer", "►  Докладно для розробника"), t.Body, Theme.Muted);
            if (ui.Clicked(toggle)) { showDeveloper = !showDeveloper; nextRefresh = 0; }
            if (showDeveloper && developerText.Length > 0) { Gap(6); TextBlock(developerText, t.Helper, Theme.Dim, t.Px(8)); }
        }

        void DrawCheckRow(CheckRow row)
        {
            string action = ActionLabel(row.Action);
            float actionW = action != null ? ui.ButtonWidth(action) : 0;
            float dot = t.Px(10), titleW = t.Px(130), x = cx + dot + t.Px(10);
            float textX = x + titleW, textW = cw - (textX - cx) - (action != null ? actionW + t.Px(10) : 0);
            float textH = Mathf.Max(t.Px(24), t.Height(row.Text, t.Helper, textW));
            var r = Row(Mathf.Max(t.Px(36), textH + t.Px(8)));
            t.Circle(new Rect(r.x + t.Px(2), r.y + t.Px(11), dot, dot), Theme.ToneColor(row.Tone));
            t.Label(new Rect(x, r.y + t.Px(4), titleW - t.Px(8), t.Px(24)), row.Title, t.BodyBold, Theme.Text);
            t.Label(new Rect(textX, r.y + t.Px(7), textW, textH), row.Text, t.Helper, row.Tone == Tone.Neutral ? Theme.Muted : Theme.Text);
            if (action != null && ui.Button(new Rect(r.xMax - actionW, r.y + t.Px(2), actionW, t.Px(30)), action, ButtonKind.Secondary))
                RunCheckAction(row.Action);
        }

        void RunCheckAction(CheckAction action)
        {
            switch (action)
            {
                case CheckAction.RestartCamera: try { model.RetryCamera(); } catch (Exception ex) { Fail("retry", ex); } break;
                case CheckAction.LowBandwidth: ChoosePreset(QualityPreset.LowBandwidth); Toasts.Show(L.T("Качество: «Слабый интернет»", "Quality: “Slow internet”", "Якість: «Слабкий інтернет»"), ToastKind.Ok); break;
                case CheckAction.OpenPlayers: SetTab(TabPlayers); break;
                case CheckAction.FewerCameras:
                    int next = s.MaxRemote.Value > 8 ? 8 : Math.Max(4, s.MaxRemote.Value - 2);
                    s.MaxRemote.Value = next; s.RequestSave();
                    Toasts.Show(L.T("Показываем не больше ", "Showing at most ", "Показуємо не більше ніж ") + Strings.Int(next) + " "
                        + L.Plural(next, "камеры", "камер", "камер", "camera", "cameras", "камери", "камер", "камер"), ToastKind.Ok);
                    break;
            }
        }

        void CopyReport()
        {
            try
            {
                string report = health.Report() + "\n" + model.BuildReport();
                GUIUtility.systemCopyBuffer = report;
                Toasts.Show(Strings.ToastReportCopied, ToastKind.Ok);
            }
            catch (Exception ex) { Fail("report", ex); Toasts.Show(L.T("Не удалось скопировать отчёт", "Couldn't copy the report", "Не вдалося скопіювати звіт"), ToastKind.Warn); }
        }
    }
}
