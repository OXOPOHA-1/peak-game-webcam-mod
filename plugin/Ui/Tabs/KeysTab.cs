using System;
using UnityEngine;
using PeakWebcam.Ui;

namespace PeakWebcam
{
    // "Keys" tab: rebinding with validation and the reset section.
    public sealed partial class SettingsDrawer
    {
        enum KeyPrompt { None, Swap, Confirm }
        static readonly HotkeyAction[] KeyActions = { HotkeyAction.Menu, HotkeyAction.Camera, HotkeyAction.Inspect };
        static readonly string[] DefaultKeyTipsRu = { "Вернуть F4", "Вернуть F3", "Вернуть F5" };
        static readonly string[] DefaultKeyTipsEn = { "Set back to F4", "Set back to F3", "Set back to F5" };
        static readonly string[] DefaultKeyTipsUk = { "Повернути F4", "Повернути F3", "Повернути F5" };
        static string[] DefaultKeyTips => L.A(DefaultKeyTipsRu, DefaultKeyTipsEn, DefaultKeyTipsUk);
        static string CaptureText => L.T("Нажмите клавишу… (Esc — отмена)", "Press a key… (Esc to cancel)", "Натисніть клавішу… (Esc — скасувати)");
        static string ResetQuestion => L.T("Сбросить все настройки вебкамер? Выбранная камера, её включение и настройки игроков сохранятся.",
            "Reset all webcam settings? Your chosen camera, whether it's on, and your per-player settings will be kept.",
            "Скинути всі налаштування вебкамер? Вибрана камера, її ввімкнення та налаштування гравців збережуться.");
        KeyPrompt keyPrompt;
        HotkeyAction promptAction, swapWith;
        string promptKey = "", promptText = "", keyMessage = "";
        double keyMessageUntil;
        bool confirmReset;

        string KeyLabel(HotkeyAction action) => action == HotkeyAction.Menu ? keyMenu : action == HotkeyAction.Camera ? keyCamera : keyInspect;

        void KeyMessage(string text, double now) { keyMessage = text; keyMessageUntil = now + 4; }

        void OnKeyCaptured(HotkeyAction action, string key, double now)
        {
            keyPrompt = KeyPrompt.None;
            var verdict = KeyNames.Check(key);
            if (verdict == KeyVerdict.Refused || verdict == KeyVerdict.Invalid) { KeyMessage(Strings.Verdict(verdict), now); return; }
            if (KeyNames.Normalize(s.HotkeyEntry(action).Value) == key) { KeyMessage(L.T("Эта клавиша уже назначена этому действию.", "This key is already assigned to this action.", "Цю клавішу вже призначено цій дії."), now); return; }
            promptAction = action; promptKey = key;
            foreach (var other in KeyActions)
                if (other != action && KeyNames.Normalize(s.HotkeyEntry(other).Value) == key)
                {
                    swapWith = other; keyPrompt = KeyPrompt.Swap;
                    promptText = L.T("Эта клавиша уже назначена: «", "This key is already used for “", "Цю клавішу вже призначено: «") + Strings.ActionName(other) + L.T("». Поменять местами?", "”. Swap them?", "». Поміняти місцями?");
                    return;
                }
            string warning = verdict == KeyVerdict.Steam || verdict == KeyVerdict.Director ? Strings.Verdict(verdict) : null;
            if (warning == null)
            {
                string game = Hotkeys.GameBindingFor(key);
                if (game != null) warning = L.T("Клавиша используется в PEAK: «", "PEAK already uses this key: “", "Клавіша використовується в PEAK: «") + Strings.GameActionName(game) + L.T("».", "”.", "».");
            }
            if (warning != null) { keyPrompt = KeyPrompt.Confirm; promptText = warning + L.T(" Всё равно назначить?", " Assign it anyway?", " Усе одно призначити?"); return; }
            AssignKey(action, key);
        }

        void AssignKey(HotkeyAction action, string key)
        {
            keyPrompt = KeyPrompt.None;
            if (!s.SetHotkey(action, key)) return;
            s.Flush();
            Toasts.Show(Strings.ToastKeyAssigned(action, Hotkeys.Display(key)), ToastKind.Ok);
        }

        void DrawKeys(double now)
        {
            Section(L.T("КЛАВИШИ", "KEYS", "КЛАВІШІ"), true);
            float chipW = t.Px(96), gap = t.Px(8);
            string changeText = L.T("Изменить", "Change", "Змінити"), defaultText = L.T("По умолчанию", "Default", "Типово"), cancelText = L.T("Отмена", "Cancel", "Скасувати");
            float wChange = ui.ButtonWidth(changeText), wDefault = ui.ButtonWidth(defaultText);
            float nameW = Mathf.Max(t.Px(120), cw - chipW - wChange - wDefault - gap * 2 - t.Px(20));
            for (int i = 0; i < KeyActions.Length; i++)
            {
                var action = KeyActions[i];
                string name = Strings.ActionName(action);
                float nameH = t.Height(name, t.BodyWrap, nameW);
                var r = Row(Mathf.Max(t.Px(52), nameH + t.Px(16)));
                t.Fill(r, t.Px(10), Theme.Surface);
                t.Label(new Rect(r.x + t.Px(12), r.y + (r.height - nameH) * .5f, nameW, nameH), name, t.BodyWrap, Theme.Text);
                float right = r.xMax - t.Px(10), bh = t.Px(34), y = r.y + (r.height - bh) * .5f;
                var defaults = new Rect(right - wDefault, y, wDefault, bh);
                var change = new Rect(defaults.x - gap - wChange, y, wChange, bh);
                var chip = new Rect(change.x - gap - chipW, y, chipW, bh);
                if (Hotkeys.Capturing && Hotkeys.CaptureAction == action)
                {
                    var area = new Rect(chip.x, y, right - chip.x, bh);
                    float pulse = .75f + .25f * Mathf.Sin((float)(now * Math.PI * 3));
                    t.Fill(area, t.Px(8), Theme.Alpha(Theme.Accent, pulse));
                    t.Label(area, CaptureText, t.SmallBold, Theme.OnAccent);
                }
                else
                {
                    t.Fill(chip, t.Px(8), Theme.Surface2);
                    t.Stroke(chip, t.Px(8), Theme.Border);
                    t.Label(chip, KeyLabel(action), t.Chip, Theme.Text);
                    if (ui.Button(change, changeText, ButtonKind.Secondary, true, L.T("Нажмите, затем нажмите новую клавишу", "Click, then press the new key", "Натисніть, а потім натисніть нову клавішу")))
                    { keyPrompt = KeyPrompt.None; Hotkeys.BeginCapture(action); }
                    if (ui.Button(defaults, defaultText, ButtonKind.Ghost, KeyNames.Normalize(s.HotkeyEntry(action).Value) != KeyNames.Default(action), DefaultKeyTips[i]))
                        OnKeyCaptured(action, KeyNames.Default(action), now);
                }
                Gap(8);
            }
            var esc = Row(t.Px(52));
            t.Fill(esc, t.Px(10), Theme.Alpha(Theme.Surface, .6f));
            t.Label(new Rect(esc.x + t.Px(12), esc.y, nameW, esc.height), L.T("Закрыть меню", "Close the menu", "Закрити меню"), t.Body, Theme.Muted);
            var escChip = new Rect(esc.xMax - t.Px(10) - wDefault - gap - wChange - gap - chipW, esc.y + (esc.height - t.Px(34)) * .5f, chipW, t.Px(34));
            t.Fill(escChip, t.Px(8), Theme.Surface2);
            t.Label(escChip, "Esc", t.Chip, Theme.Dim);
            t.Label(new Rect(escChip.xMax + gap, esc.y, esc.xMax - escChip.xMax - gap - t.Px(10), esc.height), L.T("не меняется", "can't be changed", "не змінюється"), t.Small, Theme.Dim);

            if (keyMessage.Length > 0 && now < keyMessageUntil) { Gap(10); Notice(keyMessage, Tone.Warn); }
            if (keyPrompt != KeyPrompt.None)
            {
                Gap(10);
                var note = Notice(promptText, Tone.Warn, t.Px(44));
                string yes = keyPrompt == KeyPrompt.Swap ? L.T("Поменять", "Swap", "Поміняти") : L.T("Назначить", "Assign", "Призначити");
                float wYes = ui.ButtonWidth(yes), wNo = ui.ButtonWidth(cancelText);
                var b1 = new Rect(note.x + t.Px(16), note.yMax - t.Px(42), wYes, t.Px(32));
                if (ui.Button(b1, yes, ButtonKind.Warn))
                {
                    if (keyPrompt == KeyPrompt.Swap)
                    {
                        string mine = KeyNames.Normalize(s.HotkeyEntry(promptAction).Value) ?? KeyNames.Default(promptAction);
                        s.SetHotkey(swapWith, mine);
                    }
                    AssignKey(promptAction, promptKey);
                }
                if (ui.Button(new Rect(b1.xMax + gap, b1.y, wNo, b1.height), cancelText, ButtonKind.Secondary)) keyPrompt = KeyPrompt.None;
            }
            Gap(12);
            TextBlock(L.T("Для Stream Deck удобны F13–F24 — их нет на обычной клавиатуре, конфликтов не будет. F6–F10 занимает PEAK Director, F12 — скриншоты Steam.",
                "F13–F24 are handy for a Stream Deck: a regular keyboard doesn't have them, so nothing will clash. F6–F10 are taken by PEAK Director, F12 by Steam screenshots.",
                "Для Stream Deck зручні F13–F24 — їх немає на звичайній клавіатурі, тож конфліктів не буде. F6–F10 займає PEAK Director, F12 — знімки екрана Steam."), t.Helper, Theme.Muted);

            Section(L.T("СБРОС", "RESET", "СКИДАННЯ"));
            var line = Row(t.Px(36));
            string resetKeys = L.T("Сбросить клавиши", "Reset keys", "Скинути клавіші"), resetAll = L.T("Сбросить все настройки…", "Reset all settings…", "Скинути всі налаштування…");
            float w1 = ui.ButtonWidth(resetKeys), w2 = ui.ButtonWidth(resetAll);
            if (ui.Button(new Rect(line.x, line.y, w1, line.height), resetKeys, ButtonKind.Secondary, true, L.T("F4 — меню, F3 — камера, F5 — вид со стороны", "F4 — menu, F3 — camera, F5 — third-person view", "F4 — меню, F3 — камера, F5 — вигляд збоку")))
            {
                s.ResetHotkeys(); s.Flush(); keyPrompt = KeyPrompt.None;
                Toasts.Show(Strings.ToastResetKeys, ToastKind.Ok);
            }
            if (w1 + gap + w2 > cw) { Gap(8); line = Row(t.Px(36)); w1 = -gap; }
            if (ui.Button(new Rect(line.x + w1 + gap, line.y, w2, line.height), resetAll, ButtonKind.Danger)) confirmReset = true;
            if (confirmReset)
            {
                Gap(10);
                var note = Notice(ResetQuestion, Tone.Bad, t.Px(44));
                string resetText = L.T("Сбросить", "Reset", "Скинути");
                float wYes = ui.ButtonWidth(resetText), wNo = ui.ButtonWidth(cancelText);
                var b1 = new Rect(note.x + t.Px(16), note.yMax - t.Px(42), wYes, t.Px(32));
                if (ui.Button(b1, resetText, ButtonKind.Danger)) ResetAll();
                if (ui.Button(new Rect(b1.xMax + gap, b1.y, wNo, b1.height), cancelText, ButtonKind.Secondary)) confirmReset = false;
            }
        }

        void ResetAll()
        {
            confirmReset = false;
            string before = s.Snapshot("", 0).Key;
            var presetBefore = s.Preset.Value;
            s.ResetToDefaults();
            draft.Clear();
            Toasts.Enabled = s.Toasts.Value;
            s.LastTab.Value = tab; s.RequestSave();
            if (s.Snapshot("", 0).Key != before || s.Preset.Value != presetBefore) SafeApplyVideo();
            nextRefresh = 0; nextHud = 0;
            Toasts.Show(Strings.ToastResetAll, ToastKind.Ok);
        }
    }
}
