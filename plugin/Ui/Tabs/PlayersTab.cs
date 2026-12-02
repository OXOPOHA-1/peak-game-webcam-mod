using System;
using System.Collections.Generic;
using UnityEngine;
using PeakWebcam.Ui;

namespace PeakWebcam
{
    // "Players" tab (like the Minecraft players screen): who sees me, why someone's camera is missing,
    // per-player hide and size, All/Hidden filter and live search.
    public sealed partial class SettingsDrawer
    {
        const string SearchControl = "pwc-player-search";
        static readonly string[] PlayerFiltersRu = { "Все", "Скрытые" };
        static readonly string[] PlayerFiltersEn = { "All", "Hidden" };
        static readonly string[] PlayerFiltersUk = { "Усі", "Приховані" };
        static string[] PlayerFilters => L.A(PlayerFiltersRu, PlayerFiltersEn, PlayerFiltersUk);
        static readonly string[] PlayerSizeLabelsRu = { "Мелко", "Обычно", "Крупно" };
        static readonly string[] PlayerSizeLabelsEn = { "Small", "Normal", "Large" };
        static readonly string[] PlayerSizeLabelsUk = { "Менше", "Норма", "Більше" };
        static string[] PlayerSizeLabels => L.A(PlayerSizeLabelsRu, PlayerSizeLabelsEn, PlayerSizeLabelsUk);
        static readonly string[] PlayerSizeTipsRu = { "Камера этого игрока ×0,7", "Обычный размер", "Камера этого игрока ×1,4" };
        static readonly string[] PlayerSizeTipsEn = { "This player's camera ×0.7", "Normal size", "This player's camera ×1.4" };
        static readonly string[] PlayerSizeTipsUk = { "Камера цього гравця ×0,7", "Звичайний розмір", "Камера цього гравця ×1,4" };
        static string[] PlayerSizeTips => L.A(PlayerSizeTipsRu, PlayerSizeTipsEn, PlayerSizeTipsUk);
        static readonly float[] PlayerSizes = { .7f, 1f, 1.4f };
        static readonly string[] PlayerBulkRu = { "Показать всех", "Скрыть всех" };
        static readonly string[] PlayerBulkEn = { "Show all", "Hide all" };
        static readonly string[] PlayerBulkUk = { "Показати всіх", "Приховати всіх" };
        static string[] PlayerBulk => L.A(PlayerBulkRu, PlayerBulkEn, PlayerBulkUk);

        sealed class PeerRow
        {
            public PeerView Peer;
            public string Name = "", Pill = "", Explain = "", ExplainFull = "", Chip = "";
            public Tone Tone;
            public Color Dot;
            public bool Controls;
        }

        readonly List<PeerRow> rows = new List<PeerRow>();
        readonly List<PeerRow> rowPool = new List<PeerRow>();
        readonly RowOrder rowOrder = new RowOrder();
        string search = "", playersSummary = "", playersEmpty = "";
        int playerFilter;
        bool searchFocused, blurRequested;
        float rowsWidth = -1;

        sealed class RowOrder : IComparer<PeerRow>
        {
            public int Compare(PeerRow a, PeerRow b)
            {
                int ra = PeerStates.Rank(a.Peer.State), rb = PeerStates.Rank(b.Peer.State);
                if (ra != rb) return ra.CompareTo(rb);
                return string.Compare(a.Peer.Name, b.Peer.Name, StringComparison.CurrentCultureIgnoreCase);
            }
        }

        void RefreshPlayers(IReadOnlyList<PeerView> peers)
        {
            foreach (var row in rows) rowPool.Add(row);
            rows.Clear();
            int inRoom = 0, withMod = 0, watching = 0, seen = 0, hidden = 0;
            float explainW = Mathf.Max(t.Px(120), cw - t.Px(28) - t.Px(206));
            float fullW = Mathf.Max(t.Px(120), cw - t.Px(28));
            if (peers != null)
                for (int i = 0; i < peers.Count; i++)
                {
                    var p = peers[i];
                    if (p == null) continue;
                    bool online = p.Actor > 0 || p.IsSelf;
                    if (online) { inRoom++; if (p.IsSelf || p.Protocol == PeerStates.CurrentProtocol) withMod++; }
                    if (!p.IsSelf && online && PeerStates.Receiving(p.State)) watching++;
                    if (!p.IsSelf && p.SeesMe) seen++;
                    if (p.Hidden) hidden++;
                    if (playerFilter == 1 && !p.Hidden) continue;
                    if (search.Length > 0 && (p.Name ?? "").IndexOf(search, StringComparison.CurrentCultureIgnoreCase) < 0) continue;
                    var row = rowPool.Count > 0 ? rowPool[rowPool.Count - 1] : new PeerRow();
                    if (rowPool.Count > 0) rowPool.RemoveAt(rowPool.Count - 1);
                    row.Peer = p;
                    row.Controls = !p.IsSelf && p.Protocol == PeerStates.CurrentProtocol;
                    string name = p.IsSelf ? L.T("Вы", "You", "Ви") + (string.IsNullOrEmpty(p.Name) ? "" : " (" + p.Name + ")") : string.IsNullOrEmpty(p.Name) ? L.T("Игрок", "Player", "Гравець") : p.Name;
                    row.Name = Fit(name, t.BodyBold, cw * .34f);
                    if (p.IsSelf) { row.Pill = cardPill; row.Tone = cardTone; row.ExplainFull = cardLine; }
                    else
                    {
                        row.Pill = PeerStates.Pill(p.State, p.Protocol); row.Tone = PeerStates.ToneOf(p.State);
                        row.ExplainFull = !online ? L.T("Сейчас не в комнате. Камера скрыта вами.", "Not in the room right now. You hid this camera.", "Зараз не в кімнаті. Ви приховали цю камеру.") : PeerStates.Explain(p, s);
                    }
                    row.Explain = Fit(row.ExplainFull, t.Small, row.Controls ? explainW : fullW);
                    row.Chip = p.IsSelf || !online || p.Protocol != PeerStates.CurrentProtocol ? "" : p.SeesMe ? L.T("видит вас", "sees you", "бачить вас") : L.T("не видит вас", "doesn't see you", "не бачить вас");
                    row.Dot = DotColor(p);
                    rows.Add(row);
                }
            rows.Sort(rowOrder);
            rowsWidth = cw;
            // English puts the number first ("4 in the room"), so each language is a full variant.
            playersSummary = L.Current == L.En
                ? Strings.Int(inRoom) + " in the room · " + Strings.Int(withMod) + " with the mod · you see " + Strings.Int(watching) + " · " + Strings.Int(seen) + (seen == 1 ? " sees you" : " see you")
                : L.Current == L.Uk
                ? "У кімнаті " + Strings.Int(inRoom) + " · з модом " + Strings.Int(withMod) + " · ви бачите " + Strings.Int(watching) + " · вас бачать " + Strings.Int(seen)
                : "В комнате " + Strings.Int(inRoom) + " · с модом " + Strings.Int(withMod) + " · вы видите " + Strings.Int(watching) + " · вас видят " + Strings.Int(seen);
            playersEmpty = inRoom == 0 && playerFilter == 0 ? L.T("Вы не в комнате. Игроки появятся здесь, когда вы зайдёте в игру с друзьями.", "You're not in a room. Players will show up here once you join a game with friends.", "Ви не в кімнаті. Гравці з'являться тут, коли ви зайдете в гру з друзями.")
                : playerFilter == 1 && hidden == 0 ? L.T("Скрытых игроков нет.", "No hidden players.", "Прихованих гравців немає.") : search.Length > 0 ? L.T("Никого не нашли.", "No one found.", "Нікого не знайшли.") : "";
        }

        static Color DotColor(PeerView p)
        {
            string key = string.IsNullOrEmpty(p.UserId) ? p.Name ?? "" : p.UserId;
            uint hash = 2166136261;
            foreach (char c in key) { hash ^= c; hash *= 16777619; }
            return Color.HSVToRGB((hash % 360) / 360f, .55f, .95f);
        }

        void DrawPlayers(double now)
        {
            if (Math.Abs(rowsWidth - cw) > .5f) nextRefresh = 0;
            TextBlock(playersSummary, t.Body, Theme.Muted);
            Gap(12);
            var line = Row(t.Px(36));
            float filterW = Mathf.Min(t.Px(220), cw * .45f);
            int filter = ui.Segmented(new Rect(line.x, line.y, filterW, line.height), PlayerFilters, 2, playerFilter);
            if (filter >= 0) { playerFilter = filter; nextRefresh = 0; }
            var field = new Rect(line.x + filterW + t.Px(10), line.y, line.width - filterW - t.Px(10), line.height);
            if (Event.current.rawType == EventType.MouseDown && searchFocused && !field.Contains(Event.current.mousePosition)) blurRequested = true;
            string next = ui.TextField(field, SearchControl, search, L.T("Поиск", "Search", "Пошук"), 32, out bool focused);
            searchFocused = focused;
            if (next != search) { search = next; nextRefresh = 0; }
            Gap(10);
            int bulk = ButtonFlow(PlayerBulk, ButtonKind.Secondary);
            if (bulk >= 0)
            {
                try { model.SetAllHidden(bulk == 1); } catch (Exception ex) { Fail("hide all", ex); }
                nextRefresh = 0;
            }
            Gap(12);
            if (rows.Count == 0 && playersEmpty.Length > 0) { TextBlock(playersEmpty, t.Helper, Theme.Muted); Gap(8); }
            for (int i = 0; i < rows.Count; i++) { DrawPeerRow(rows[i], i); Gap(8); }
            Gap(4);
            TextBlock(L.T("Настройки игроков запоминаются и действуют только у вас.", "Player settings are remembered and only apply on your side.", "Налаштування гравців запам'ятовуються й діють лише у вас."), t.Helper, Theme.Dim);
        }

        void DrawPeerRow(PeerRow row, int index)
        {
            var p = row.Peer;
            var r = Row(t.Px(72));
            // Rows far outside the viewport only advance the cursor.
            if (r.yMax < -t.Px(80) || r.y > ui.HitArea.height + t.Px(80)) return;
            t.Fill(r, t.Px(12), Theme.Surface);
            float pad = t.Px(14), y1 = r.y + t.Px(12), lineH = t.Px(24), dot = t.Px(10);
            t.Circle(new Rect(r.x + pad, Mathf.Round(y1 + (lineH - dot) * .5f), dot, dot), row.Dot);
            float x = r.x + pad + dot + t.Px(10);
            float nameW = t.Width(row.Name, t.BodyBold);
            t.Label(new Rect(x, y1, nameW + 2, lineH), row.Name, t.BodyBold, Theme.Text);
            x += nameW + t.Px(10);
            float right = r.xMax - pad - (p.IsSelf ? 0 : t.Px(44) + t.Px(10));
            if (row.Pill.Length > 0)
            {
                float pillW = Mathf.Min(ui.PillWidth(row.Pill), right - x);
                if (pillW > t.Px(40)) { ui.Pill(new Rect(x, y1 + (lineH - ui.PillHeight) * .5f, pillW, ui.PillHeight), row.Pill, row.Tone); x += pillW + t.Px(8); }
            }
            if (row.Chip.Length > 0)
            {
                float chipW = ui.ChipWidth(row.Chip);
                if (x + chipW <= right) { ui.Chip(new Rect(x, y1 + (lineH - t.Px(22)) * .5f, chipW, t.Px(22)), row.Chip, p.SeesMe ? Theme.Ok : Theme.Dim, false); x += chipW + t.Px(8); }
            }
            if (p.OtherBuild)
            {
                string other = L.T("другая сборка", "other build", "інша збірка");
                float chipW = ui.ChipWidth(other);
                var chip = new Rect(x, y1 + (lineH - t.Px(22)) * .5f, chipW, t.Px(22));
                if (x + chipW <= right) { ui.Chip(chip, other, Theme.Warn, true); ui.Tip(chip, L.T("Работает, но лучше поставить одинаковую сборку у всех.", "It works, but it's best if everyone installs the same build.", "Працює, але краще, щоб у всіх була однакова збірка.")); }
            }
            if (!p.IsSelf)
            {
                var track = ui.SwitchTrack(r.xMax - pad, y1 + lineH * .5f);
                var hit = new Rect(track.x - t.Px(6), track.y - t.Px(6), track.width + t.Px(12), track.height + t.Px(12));
                if (ui.Switch(hit, track, !p.Hidden, 20000 + index, Theme.Ok, true, p.Hidden ? L.T("Снова показывать камеру этого игрока", "Show this player's camera again", "Знову показувати камеру цього гравця") : L.T("Скрыть камеру этого игрока (запоминается)", "Hide this player's camera (remembered)", "Приховати камеру цього гравця (запам'ятовується)")))
                {
                    try { model.SetHidden(p, !p.Hidden); } catch (Exception ex) { Fail("hide", ex); }
                    nextRefresh = 0;
                }
            }
            float y2 = r.y + t.Px(40);
            var explain = new Rect(r.x + pad, y2, (row.Controls ? r.width - pad * 2 - t.Px(206) : r.width - pad * 2), t.Px(24));
            t.Label(explain, row.Explain, t.Small, Theme.Muted);
            if (!ReferenceEquals(row.Explain, row.ExplainFull)) ui.Tip(explain, row.ExplainFull);
            if (row.Controls)
            {
                int sel = p.Scale < .85f ? 0 : p.Scale > 1.2f ? 2 : 1;
                int clicked = ui.Segmented(new Rect(r.xMax - pad - t.Px(200), r.y + t.Px(38), t.Px(200), t.Px(26)), PlayerSizeLabels, 3, sel, PlayerSizeTips, true, int.MaxValue, t.SmallBold);
                if (clicked >= 0)
                {
                    try { model.SetPeerScale(p, PlayerSizes[clicked]); } catch (Exception ex) { Fail("peer scale", ex); }
                    nextRefresh = 0;
                }
            }
        }
    }
}
