using System;
using System.Collections.Generic;
using UnityEngine;
using PeakWebcam.Media;
using PeakWebcam.Ui;

namespace PeakWebcam
{
    // The menu: a drawer with header, camera card, six tabs, Apply bar and
    // footer; outside the menu the HUD pill, the inspect countdown, toasts and tooltips.
    // Reads only IWebcamUi, WebcamSettings and static helpers. Main thread only; OnGui is
    // called from MenuHost.OnGUI, everything else from Plugin.Update.
    public sealed partial class SettingsDrawer : IDisposable
    {
        const int TabMain = 0, TabPlayers = 1, TabView = 2, TabVideo = 3, TabNetwork = 4, TabKeys = 5;
        static readonly string[] TabLabelsRu = { "Главное", "Игроки", "Вид", "Видео", "Связь", "Клавиши" };
        static readonly string[] TabLabelsEn = { "Main", "Players", "View", "Video", "Connection", "Keys" };
        static readonly string[] TabLabelsUk = { "Головне", "Гравці", "Вигляд", "Відео", "Зв'язок", "Клавіші" };
        static string[] TabLabels => L.A(TabLabelsRu, TabLabelsEn, TabLabelsUk);
        static readonly string[] TabTipsRu =
        {
            "Камера, качество и что показывать", "Кто вас видит и почему у кого-то нет камеры", "Размер, форма и дальность камер, значок на экране",
            "Тонкая настройка видео (применяется кнопкой)", "Проверка связи и отчёт для чата", "Клавиши и сброс настроек"
        };
        static readonly string[] TabTipsEn =
        {
            "Camera, quality and what to show", "Who sees you, and why someone has no camera", "Size, shape and range of cameras, on-screen icon",
            "Fine-tune the video (applied with a button)", "Connection check and a report for chat", "Keys and settings reset"
        };
        static readonly string[] TabTipsUk =
        {
            "Камера, якість і що показувати", "Хто вас бачить і чому в когось немає камери", "Розмір, форма й дальність камер, значок на екрані",
            "Тонке налаштування відео (застосовується кнопкою)", "Перевірка зв'язку та звіт для чату", "Клавіші та скидання налаштувань"
        };
        static string[] TabTips => L.A(TabTipsRu, TabTipsEn, TabTipsUk);
        static bool open;
        static int closedFrame = -10;

        readonly IWebcamUi model;
        readonly WebcamSettings s;
        readonly Action<string> log;
        readonly Theme t = new Theme();
        readonly Widgets ui;
        readonly ClickBlocker blocker = new ClickBlocker();
        readonly HudModel hud = new HudModel();
        readonly HealthCheck health = new HealthCheck();
        readonly VideoDraft draft = new VideoDraft();
        readonly float[] scroll = new float[6], contentHeight = new float[6];
        readonly List<string> viewerNames = new List<string>();
        bool visible, closeWarn, devicesRequested, disposed, draggingScroll;
        int tab, failures;
        double nextRefresh, nextHud, failLogAt, lastDeviceRefresh = -100;
        float scrollGrab;
        Rect drawer;
        // Content cursor, in scroll-group coordinates.
        float cx, cy, cw;

        // Cached dynamic text (rebuilt at most 4 times a second or when its inputs change).
        readonly string subtitle;
        string cardPill = "", cardLine = "", cardHint = "", footerHint = "", hudText = "", inspectText = "", rawError = "";
        string keyMenu = "F4", keyCamera = "F3", keyInspect = "F5", switchTip = "", closeTip = "";
        string keyMenuFrom, keyCameraFrom, keyInspectFrom;
        CardKind cardKind = CardKind.Off;
        Tone cardTone = Tone.Neutral;
        HudKind hudKind = HudKind.Hidden;
        int hudViewers = -1, inspectSeconds = -1, viewers, modPeers;
        bool lastEnabled, playersProblem;

        int languageVersion;

        // Called when the menu language changes: every cached string is rebuilt on next use.
        void ResetTextCaches()
        {
            nextRefresh = 0; nextHud = 0;
            keyMenuFrom = keyCameraFrom = keyInspectFrom = null;
            hudKeyVersion = -1; inspectKeyVersion = -1; inspectSeconds = -1; hudViewers = -1;
            Array.Clear(sliderText, 0, sliderText.Length);
            // Texts cached against their inputs: device names (Main), the traffic estimate (Video), the "now N" note (View).
            deviceSource = null; estimateKbps = -1; estimateMax = -1; maxRemoteNoteFor = -1;
            // One-off messages that were written in the previous language.
            keyMessage = "";
            keyVersion++;
        }

        public event Action<bool> Changed;
        public bool Visible => visible;
        // Drawer rectangle in screen pixels (top-left origin) while visible.
        public Rect ScreenRect => drawer;
        // True while the menu is visible and for one frame after it closes.
        public static bool MenuOpen => open || Time.frameCount <= closedFrame + 1;
        // Set by the render side once billboards draw the speaking ring; hides a dead switch until then.
        public static bool SpeakingRingAvailable { get; set; }

        public SettingsDrawer(IWebcamUi model, Action<string> log)
        {
            this.model = model ?? throw new ArgumentNullException(nameof(model));
            this.log = log;
            s = model.Settings;
            ui = new Widgets(t);
            tab = Mathf.Clamp(s.LastTab.Value, 0, 5);
            subtitle = "PEAK Webcam " + BuildInfo.Version + " · " + BuildInfo.Build;
            Toasts.Enabled = s.Toasts.Value;
            lastEnabled = s.Enabled.Value;
        }

        public void Toggle() { if (visible) RequestClose(); else SetVisible(true); }

        // Unconditional open/close (RuntimeAudit and Dispose rely on it). Closing keeps the Video draft.
        public void SetVisible(bool value)
        {
            if (visible == value || disposed) return;
            visible = value; open = value;
            if (value)
            {
                nextRefresh = 0;
                if (!devicesRequested) { devicesRequested = true; RefreshDevices(); }
            }
            else
            {
                closedFrame = Time.frameCount;
                closeWarn = false; dropdownOpen = false; keyPrompt = KeyPrompt.None; confirmReset = false; draggingScroll = false; draggingWindow = false;
                Hotkeys.CancelCapture(); Hotkeys.TypingInMenu = false;
                try { if (model.PreviewOnly) model.PreviewOnly = false; } catch (Exception ex) { Fail("preview", ex); }
                s.Flush();
                blocker.Hide();
            }
            try { Changed?.Invoke(value); } catch (Exception ex) { Fail("changed", ex); }
            log?.Invoke("menu=" + value);
        }

        // Close button, menu key and ESC: the first request with unapplied video edits only
        // shows the warning bar; the next one closes (the draft is kept either way).
        bool RequestClose()
        {
            if (!closeWarn && VideoDraftDirty) { closeWarn = true; return false; }
            SetVisible(false);
            return true;
        }

        // ESC priority: key capture, then dropdown/prompt/confirm/text focus, then the dirty Video tab, then close.
        public bool HandleEscape()
        {
            if (!visible) return false;
            if (Hotkeys.Capturing) { Hotkeys.CancelCapture(); return true; }
            if (searchFocused) { blurRequested = true; return true; }
            if (dropdownOpen) { dropdownOpen = false; return true; }
            if (keyPrompt != KeyPrompt.None) { keyPrompt = KeyPrompt.None; return true; }
            if (confirmReset) { confirmReset = false; return true; }
            RequestClose();
            return true;
        }

        public bool VideoDraftDirty => draft.Dirty(CurrentVideo());

        VideoValues CurrentVideo()
        {
            QualityValues active = default;
            try { active = model.ActiveValues; } catch { }
            return VideoDraft.Current(s, active);
        }

        // Called every frame from Plugin.Update; decides whether MenuHost must run OnGUI.
        public bool NeedsGui
        {
            get
            {
                if (disposed) return false;
                LanguageSource.Apply(s);
                if (languageVersion != L.Version) { languageVersion = L.Version; ResetTextCaches(); }
                s.FlushIfDue();
                Toasts.Enabled = s.Toasts.Value;
                if (visible) return true;
                double now = MediaClock.Now;
                if (s.Enabled.Value != lastEnabled) { lastEnabled = s.Enabled.Value; nextHud = 0; }
                if (now >= nextHud) { nextHud = now + .25; hudKind = EvaluateHud(now); }
                return hudKind != HudKind.Hidden || Toasts.Active || InspectView.Enabled;
            }
        }

        // ---------------------------------------------------------------- OnGUI

        public void OnGui()
        {
            if (disposed) return;
            var e = Event.current;
            if (e == null) return;
            var color = GUI.color; var background = GUI.backgroundColor; bool enabled = GUI.enabled;
            try
            {
                t.Ensure(Scale());
                ui.BeginFrame();
                double now = MediaClock.Now;
                if (blurRequested) { blurRequested = false; GUI.FocusControl(null); searchFocused = false; }
                if (Hotkeys.Capturing && e.type == EventType.MouseDown) Hotkeys.CancelCapture();
                if (Hotkeys.TryTakeCaptured(out HotkeyAction action, out string key)) OnKeyCaptured(action, key, now);
                if (ui.ReleaseStaleSlider()) s.Flush();
                RefreshKeyNames();
                if (visible)
                {
                    if (now >= nextRefresh) { nextRefresh = now + .25; Refresh(now); }
                    DrawDrawer(now);
                }
                else
                {
                    blocker.Hide();
                    if (e.type == EventType.Repaint) DrawHud();
                }
                if (e.type == EventType.Repaint)
                {
                    float below = Toasts.Draw(t, now);
                    DrawInspect(below);
                    ui.DrawTooltip(now);
                    Hotkeys.TypingInMenu = visible && tab == TabPlayers && searchFocused;
                    failures = 0;
                }
            }
            catch (ExitGUIException) { throw; }
            catch (Exception ex)
            {
                // A drawer that cannot draw at all would still block game input; close it.
                Fail("gui", ex);
                if (++failures > 30 && visible) { failures = 0; SetVisible(false); }
            }
            finally { GUI.color = color; GUI.backgroundColor = background; GUI.enabled = enabled; }
        }

        float Scale()
        {
            float k = Mathf.Clamp(Screen.height / 1080f, .85f, 3f) * Mathf.Clamp(s.MenuScale.Value, .9f, 1.3f);
            return Mathf.Round(k * 40f) / 40f;
        }

        // The menu is a window: it opens in the centre and can be dragged by its header. A dragged
        // position is kept as a fraction of the free screen space, so it survives a resolution change.
        Rect DrawerRect()
        {
            float w = Screen.width, h = Screen.height;
            bool placed = s.MenuX.Value >= 0f && s.MenuY.Value >= 0f;
            float cw0 = Mathf.Min(t.Px(760), w - 32), ch0 = Mathf.Min(t.Px(780), h - t.Px(64));
            float fx = placed ? Mathf.Clamp01(s.MenuX.Value) : .5f, fy = placed ? Mathf.Clamp01(s.MenuY.Value) : .5f;
            return new Rect(Mathf.Round((w - cw0) * fx), Mathf.Round((h - ch0) * fy), Mathf.Round(cw0), Mathf.Round(ch0));
        }

        bool draggingWindow;
        Vector2 dragGrab;

        // Drag by the header (anywhere on it except the close button).
        void DragWindow(Rect header, Rect close)
        {
            var e = Event.current;
            if (e.type == EventType.MouseDown && e.button == 0 && header.Contains(e.mousePosition) && !close.Contains(e.mousePosition))
            {
                draggingWindow = true; dragGrab = e.mousePosition - new Vector2(drawer.x, drawer.y);
                dropdownOpen = false; e.Use();
            }
            else if (draggingWindow && e.type == EventType.MouseDrag)
            {
                float cw0 = Mathf.Min(t.Px(760), Screen.width - 32), ch0 = Mathf.Min(t.Px(780), Screen.height - t.Px(64));
                float freeX = Mathf.Max(1f, Screen.width - cw0), freeY = Mathf.Max(1f, Screen.height - ch0);
                s.MenuX.Value = Mathf.Clamp01((e.mousePosition.x - Mathf.Min(dragGrab.x, cw0 - t.Px(60))) / freeX);
                s.MenuY.Value = Mathf.Clamp01((e.mousePosition.y - dragGrab.y) / freeY);
                e.Use();
            }
            else if (draggingWindow && e.rawType == EventType.MouseUp) { draggingWindow = false; s.RequestSave(); }
        }

        void DrawDrawer(double now)
        {
            var e = Event.current;
            drawer = DrawerRect();
            if (e.type == EventType.Repaint) blocker.Show(drawer);
            t.Fill(drawer, t.Px(14), Theme.Panel);
            t.Stroke(drawer, t.Px(14), Theme.Border);
            float pad = t.Px(20), x = drawer.x + pad, w = drawer.width - pad * 2, y = drawer.y + t.Px(12);

            try
            {
                var close = new Rect(x + w - t.Px(32), y + t.Px(6), t.Px(32), t.Px(32));
                DragWindow(new Rect(drawer.x, drawer.y, drawer.width, t.Px(64)), close);
                DrawHeader(new Rect(x, y, w, t.Px(48)));
            }
            catch (ExitGUIException) { throw; }
            catch (Exception ex) { Fail("header", ex); }
            y += t.Px(48) + t.Px(8);
            try { DrawCard(new Rect(x, y, w, t.Px(144))); } catch (ExitGUIException) { throw; } catch (Exception ex) { Fail("card", ex); }
            y += t.Px(144) + t.Px(12);
            try { DrawTabs(new Rect(x, y, w, t.Px(36))); } catch (ExitGUIException) { throw; } catch (Exception ex) { Fail("tabs", ex); }
            y += t.Px(36) + t.Px(12);

            float footerH = t.Px(36), footerY = drawer.yMax - t.Px(8) - footerH;
            bool dirty = VideoDraftDirty;
            if (!dirty) closeWarn = false;
            bool bar = closeWarn || tab == TabVideo && dirty;
            float barH = closeWarn ? t.Px(88) : t.Px(52);
            float contentBottom = footerY - t.Px(8) - (bar ? barH + t.Px(8) : 0);
            try { DrawContent(new Rect(x, y, w, Mathf.Max(t.Px(40), contentBottom - y)), now); } catch (ExitGUIException) { throw; } catch (Exception ex) { Fail("tab " + tab, ex); }
            if (bar) try { DrawApplyBar(new Rect(x, contentBottom + t.Px(8), w, barH)); } catch (ExitGUIException) { throw; } catch (Exception ex) { Fail("apply", ex); }
            try { DrawFooter(new Rect(x, footerY, w, footerH)); } catch (ExitGUIException) { throw; } catch (Exception ex) { Fail("footer", ex); }

            // Nothing below the drawer may react to a click on it.
            if (e.type == EventType.MouseDown && drawer.Contains(e.mousePosition)) e.Use();
            if (e.type == EventType.ScrollWheel && drawer.Contains(e.mousePosition)) e.Use();
        }

        void DrawHeader(Rect r)
        {
            t.Label(new Rect(r.x, r.y + t.Px(2), r.width - t.Px(44), t.Px(28)), L.T("Вебкамеры", "Webcams", "Вебкамери"), t.Title, Theme.Text);
            t.Label(new Rect(r.x, r.y + t.Px(30), r.width - t.Px(44), t.Px(16)), subtitle, t.Small, Theme.Muted);
            var close = new Rect(r.xMax - t.Px(32), r.y + t.Px(6), t.Px(32), t.Px(32));
            ui.Tip(close, closeTip);
            if (Event.current.type == EventType.Repaint)
            {
                bool hover = ui.Hover(close);
                if (hover) t.Fill(close, t.Px(8), Theme.Tint(Theme.Bad, .3f));
                float cross = t.Width("×", t.Title);
                t.Label(new Rect(close.x + (close.width - cross) * .5f, close.y - t.Px(1), cross + 2, close.height), "×", t.Title, hover ? Theme.Bad : Theme.Muted);
            }
            if (ui.Clicked(close)) RequestClose();
        }

        void DrawTabs(Rect r)
        {
            int clicked = ui.Segmented(r, TabLabels, TabLabels.Length, tab, TabTips);
            if (clicked >= 0) SetTab(clicked);
            if (Event.current.type != EventType.Repaint) return;
            float step = r.width / TabLabels.Length, dot = t.Px(7);
            Badge(r, step, TabVideo, VideoDraftDirty ? Theme.Warn : Color.clear, dot);
            Badge(r, step, TabNetwork, health.Overall == Tone.Bad ? Theme.Bad : health.Overall == Tone.Warn ? Theme.Warn : Color.clear, dot);
            Badge(r, step, TabPlayers, playersProblem ? Theme.Warn : Color.clear, dot);
        }

        void Badge(Rect r, float step, int index, Color color, float size)
        {
            if (color.a <= 0 || index == tab) return;
            t.Circle(new Rect(Mathf.Round(r.x + (index + 1) * step - size - t.Px(7)), r.y + t.Px(6), size, size), color);
        }

        // For the in-game audit: show a tab, optionally scrolled to its end.
        internal void ShowTab(int index, bool end)
        {
            SetTab(Mathf.Clamp(index, 0, 5));
            scroll[tab] = end ? 1e6f : 0f;
        }
        internal bool TabOverflows => contentHeight[tab] > 0 && scroll[tab] >= 0 && contentHeight[tab] > lastViewHeight + 1f;
        float lastViewHeight;

        void SetTab(int index)
        {
            if (index == tab) return;
            tab = index;
            dropdownOpen = false; keyPrompt = KeyPrompt.None; confirmReset = false;
            if (Hotkeys.Capturing) Hotkeys.CancelCapture();
            if (searchFocused) blurRequested = true;
            s.LastTab.Value = index; s.RequestSave();
            nextRefresh = 0;
        }

        void DrawContent(Rect view, double now)
        {
            var e = Event.current;
            float max = Mathf.Max(0, contentHeight[tab] - view.height);
            lastViewHeight = view.height;
            if (e.type == EventType.ScrollWheel && view.Contains(e.mousePosition)) { scroll[tab] += e.delta.y * t.Px(14); e.Use(); }
            scroll[tab] = Mathf.Clamp(scroll[tab], 0, max);
            bool bar = max > 0;
            float barW = bar ? t.Px(12) : 0;
            // The clip starts a little left of the text, so a hovered row can show a plate that
            // reaches past labels which stay aligned with everything else.
            float margin = t.Px(8);
            GUI.BeginGroup(new Rect(view.x - margin, view.y, view.width + margin, view.height));
            try
            {
                ui.HitArea = new Rect(0, 0, view.width + margin - barW, view.height);
                cx = margin; cw = view.width - barW; cy = -Mathf.Round(scroll[tab]);
                float start = cy;
                switch (tab)
                {
                    case TabMain: DrawMain(now); break;
                    case TabPlayers: DrawPlayers(now); break;
                    case TabView: DrawView(); break;
                    case TabVideo: DrawVideo(); break;
                    case TabNetwork: DrawNetwork(); break;
                    default: DrawKeys(now); break;
                }
                contentHeight[tab] = cy - start + t.Px(8);
            }
            finally
            {
                GUI.EndGroup();
                ui.HitArea = new Rect(0, 0, Screen.width, Screen.height);
            }
            if (bar) DrawScrollbar(view, max);
            else draggingScroll = false;
        }

        void DrawScrollbar(Rect view, float max)
        {
            var e = Event.current;
            float w = t.Px(6);
            var track = new Rect(view.xMax - w, view.y, w, view.height);
            float h = Mathf.Max(t.Px(32), view.height * view.height / (view.height + max));
            var thumb = new Rect(track.x, Mathf.Round(view.y + (view.height - h) * (scroll[tab] / max)), w, Mathf.Round(h));
            var hit = new Rect(track.x - t.Px(6), track.y, w + t.Px(6), track.height);
            if (e.type == EventType.MouseDown && e.button == 0 && hit.Contains(e.mousePosition))
            {
                draggingScroll = true;
                scrollGrab = thumb.Contains(new Vector2(thumb.x + 1, e.mousePosition.y)) ? e.mousePosition.y - thumb.y : h * .5f;
                e.Use();
            }
            if (draggingScroll)
            {
                if (e.type == EventType.MouseDrag || e.type == EventType.MouseDown)
                {
                    scroll[tab] = Mathf.Clamp((e.mousePosition.y - scrollGrab - view.y) / Mathf.Max(1f, view.height - h) * max, 0, max);
                    if (e.type == EventType.MouseDrag) e.Use();
                }
                else if (e.rawType == EventType.MouseUp) draggingScroll = false;
            }
            if (e.type == EventType.Repaint)
            {
                t.Fill(track, w * .5f, Theme.Alpha(Theme.Surface2, .7f));
                t.Fill(thumb, w * .5f, draggingScroll || hit.Contains(e.mousePosition) ? Theme.Muted : Theme.Dim);
            }
        }

        void DrawApplyBar(Rect r)
        {
            Color c = closeWarn ? Theme.Warn : Theme.Accent;
            t.Fill(r, t.Px(12), Theme.Tint(c, .16f));
            t.Stroke(r, t.Px(12), Theme.Alpha(c, .6f));
            float pad = t.Px(14), bh = t.Px(36), gap = t.Px(8);
            if (closeWarn)
            {
                t.Label(new Rect(r.x + pad, r.y + t.Px(10), r.width - pad * 2, t.Px(24)), L.T("Изменения видео не применены", "Video changes not applied", "Зміни відео не застосовано"), t.BodyBold, Theme.Warn);
                string applyClose = L.T("Применить и закрыть", "Apply and close", "Застосувати й закрити"), closeAsIs = L.T("Закрыть без изменений", "Close without applying", "Закрити без змін");
                float wApply = ui.ButtonWidth(applyClose), wClose = ui.ButtonWidth(closeAsIs);
                var apply = new Rect(r.xMax - pad - wApply, r.yMax - t.Px(10) - bh, wApply, bh);
                var close = new Rect(apply.x - gap - wClose, apply.y, wClose, bh);
                if (ui.Button(close, closeAsIs, ButtonKind.Secondary, true,
                    L.T("Изменения останутся в черновике до «Применить» или «Отменить»", "Your changes stay as a draft until you click “Apply” or “Cancel”", "Зміни залишаться в чернетці до «Застосувати» або «Скасувати»"))) SetVisible(false);
                if (ui.Button(apply, applyClose, ButtonKind.Warn)) { ApplyVideoDraft(); SetVisible(false); }
                return;
            }
            string applyText = L.T("Применить", "Apply", "Застосувати"), cancelText = L.T("Отменить", "Cancel", "Скасувати");
            float wOk = ui.ButtonWidth(applyText), wCancel = ui.ButtonWidth(cancelText);
            var ok = new Rect(r.xMax - pad - wOk, r.y + (r.height - bh) * .5f, wOk, bh);
            var cancel = new Rect(ok.x - gap - wCancel, ok.y, wCancel, bh);
            t.Label(new Rect(r.x + pad, r.y, cancel.x - r.x - pad * 2, r.height), L.T("Есть неприменённые изменения", "You have unapplied changes", "Є незастосовані зміни"), t.Body, Theme.Text);
            if (ui.Button(cancel, cancelText, ButtonKind.Secondary)) { draft.Clear(); closeWarn = false; }
            if (ui.Button(ok, applyText, ButtonKind.Primary, true, L.T("У других ваша камера замрёт на 1–2 секунды", "Others will see your camera freeze for 1–2 seconds", "В інших ваша камера завмре на 1–2 секунди"))) ApplyVideoDraft();
        }

        void DrawFooter(Rect r)
        {
            t.Fill(new Rect(r.x, r.y, r.width, Mathf.Max(1, Mathf.Round(t.K))), 0, Theme.Border);
            string reset = L.T("Сбросить настройки…", "Reset settings…", "Скинути налаштування…");
            float w = t.Width(reset, t.Small) + t.Px(16);
            var button = new Rect(r.xMax - w, r.y + t.Px(6), w, r.height - t.Px(8));
            t.Label(new Rect(r.x, r.y + t.Px(2), button.x - r.x - t.Px(8), r.height), footerHint, t.Small, Theme.Muted);
            bool hover = ui.Hover(button);
            if (hover) t.Fill(button, t.Px(6), Theme.HoverFill);
            t.Label(new Rect(button.x + t.Px(8), button.y, w, button.height), reset, t.Small, hover ? Theme.Text : Theme.Muted);
            if (ui.Clicked(button)) { SetTab(TabKeys); confirmReset = true; scroll[TabKeys] = 1e6f; }
        }

        // ---------------------------------------------------------------- cached text

        int keyVersion, hudKeyVersion = -1, inspectKeyVersion = -1;
        void RefreshKeyNames()
        {
            if (ReferenceEquals(keyMenuFrom, s.MenuHotkey.Value) && ReferenceEquals(keyCameraFrom, s.CameraHotkey.Value) && ReferenceEquals(keyInspectFrom, s.InspectHotkey.Value)) return;
            keyMenuFrom = s.MenuHotkey.Value; keyCameraFrom = s.CameraHotkey.Value; keyInspectFrom = s.InspectHotkey.Value;
            keyMenu = Hotkeys.Display(keyMenuFrom); keyCamera = Hotkeys.Display(keyCameraFrom); keyInspect = Hotkeys.Display(keyInspectFrom);
            footerHint = keyMenu + L.T(" — меню · ", " — menu · ", " — меню · ") + keyCamera + L.T(" — камера · Esc — закрыть", " — camera · Esc — close", " — камера · Esc — закрити");
            switchTip = L.T("Включить или выключить вашу камеру (", "Turn your camera on or off (", "Увімкнути або вимкнути вашу камеру (") + keyCamera
                + L.T("). Выключенная камера свободна для других программ.", "). While it's off, other apps can use the camera.", "). Вимкнена камера вільна для інших програм.");
            closeTip = L.T("Закрыть (", "Close (", "Закрити (") + keyMenu + L.T(" или Esc)", " or Esc)", " або Esc)");
            keyVersion++;
        }

        void Refresh(double now)
        {
            CameraStatus cam = default;
            IReadOnlyList<PeerView> peers = null;
            NetworkHealth net = null;
            try { cam = model.Camera; peers = model.Peers; net = model.Health; } catch (Exception ex) { Fail("model", ex); }
            viewerNames.Clear(); viewers = 0; modPeers = 0; playersProblem = false;
            if (peers != null)
                for (int i = 0; i < peers.Count; i++)
                {
                    var p = peers[i];
                    if (p == null || p.IsSelf || p.Actor <= 0) continue;
                    if (p.Protocol == PeerStates.CurrentProtocol) modPeers++;
                    if (p.SeesMe) { viewers++; viewerNames.Add(p.Name); }
                    if (p.State == PeerState.Stalled || p.State == PeerState.Freezing || p.State == PeerState.OldVersion) playersProblem = true;
                }
            cardKind = CameraCard.Derive(cam, s.Enabled.Value, viewers, modPeers);
            cardTone = CameraCard.ToneOf(cardKind);
            cardPill = CameraCard.Pill(cardKind);
            cardLine = CameraCard.MainLine(cardKind, cam, Strings.Viewers(viewerNames, viewers));
            rawError = cam.Phase == CameraPhase.Error ? cam.RawError ?? "" : "";
            string device = !string.IsNullOrEmpty(cam.Device) ? cam.Device : s.DeviceLabel.Value;
            cardHint = keyCamera + L.T(" — включить/выключить", " — turn on/off", " — увімкнути/вимкнути") + (string.IsNullOrEmpty(device) ? "" : L.T(" · Источник: ", " · Source: ", " · Джерело: ") + device);
            int fps = CurrentVideo().Fps;
            try { health.Update(now, cam, s.Enabled.Value, s.Receive.Value, fps, net, peers); } catch (Exception ex) { Fail("health", ex); }
            RefreshMain(cam);
            if (tab == TabPlayers) RefreshPlayers(peers);
            if (tab == TabNetwork) RefreshNetwork(cam, net);
        }

        // ---------------------------------------------------------------- layout helpers

        Rect Row(float h) { var r = new Rect(cx, Mathf.Round(cy), cw, Mathf.Round(h)); cy += Mathf.Round(h); return r; }
        void Gap(float design) { cy += t.Px(design); }
        void Section(string title, bool first = false)
        {
            if (!first) Gap(20);
            t.Label(Row(t.Px(18)), title, t.Section, Theme.Muted);
            Gap(8);
        }

        Rect TextBlock(string text, GUIStyle style, Color color, float indent = 0)
        {
            if (string.IsNullOrEmpty(text)) return new Rect(cx, cy, 0, 0);
            float w = cw - indent;
            var r = Row(t.Height(text, style, w));
            r.x += indent; r.width = w;
            t.Label(r, text, style, color);
            return r;
        }

        // Card with a coloured left bar for notes, warnings and confirmations.
        Rect Notice(string text, Tone tone, float extraBottom = 0)
        {
            float pad = t.Px(12), bar = Mathf.Max(2, t.Px(4));
            float textW = cw - pad * 2 - bar;
            float h = t.Height(text, t.Helper, textW) + pad * 2 + extraBottom;
            var r = Row(h);
            Color c = Theme.ToneColor(tone == Tone.Neutral ? Tone.Info : tone);
            t.Fill(r, t.Px(10), Theme.Tint(c, .1f));
            t.Fill(new Rect(r.x + t.Px(5), r.y + t.Px(8), bar, r.height - t.Px(16)), bar * .5f, c);
            t.Label(new Rect(r.x + pad + bar, r.y + pad, textW, r.height - pad * 2 - extraBottom), text, t.Helper, Theme.Text);
            return r;
        }

        bool SwitchRow(string label, string helper, bool value, int id, string tip = null, bool enabled = true)
        {
            float lineH = t.Px(24), textW = cw - t.Px(64);
            float helperH = helper == null ? 0 : t.Height(helper, t.Helper, textW);
            float h = Mathf.Max(t.Px(40), lineH + (helper == null ? 0 : t.Px(2) + helperH) + t.Px(12));
            var row = Row(h);
            // The whole row is the switch; the plate under it says so on hover.
            if (enabled && ui.Hover(row)) t.Fill(new Rect(row.x - t.Px(8), row.y, row.width + t.Px(8), row.height), t.Px(8), Theme.Alpha(Theme.HoverFill, .45f));
            float top = row.y + (helper == null ? (h - lineH) * .5f : t.Px(6));
            t.Label(new Rect(row.x, top, textW, lineH), label, t.Body, enabled ? Theme.Text : Theme.Dim);
            if (helper != null) t.Label(new Rect(row.x, top + lineH + t.Px(2), textW, helperH), helper, t.Helper, Theme.Muted);
            var track = ui.SwitchTrack(row.xMax - t.Px(8), top + lineH * .5f);
            // On is green everywhere; the accent is kept for the chosen option and sliders.
            return ui.Switch(row, track, value, id, Theme.Ok, enabled, tip);
        }

        // Label line (with an optional right-aligned note), full-width segmented control, optional helper.
        int SegmentRow(string label, string note, string[] labels, int selected, string helper = null, string[] tips = null, Tone noteTone = Tone.Neutral, GUIStyle style = null)
        {
            var head = Row(t.Px(24));
            t.Label(head, label, t.Body, Theme.Text);
            if (note != null) t.Label(head, note, t.SmallRight, noteTone == Tone.Neutral ? Theme.Muted : Theme.ToneColor(noteTone));
            Gap(6);
            int clicked = ui.Segmented(Row(t.Px(34)), labels, labels.Length, selected, tips, true, int.MaxValue, style);
            if (helper != null) { Gap(6); TextBlock(helper, t.Helper, Theme.Muted); }
            Gap(14);
            return clicked;
        }

        // Slider row; value text is cached per slot so dragging does not allocate per frame.
        readonly string[] sliderText = new string[8];
        readonly float[] sliderValue = new float[8];
        bool SliderRow(int slot, string label, BepInEx.Configuration.ConfigEntry<float> entry, float min, float max, float step, int format, string helper = null)
        {
            float v = entry.Value;
            if (sliderText[slot] == null || sliderValue[slot] != v) { sliderValue[slot] = v; sliderText[slot] = FormatSlider(v, format); }
            var head = Row(t.Px(24));
            t.Label(head, label, t.Body, Theme.Text);
            t.Label(head, sliderText[slot], t.BodyRight, Theme.Text);
            Gap(2);
            bool changed = ui.Slider(Row(t.Px(28)), 9000 + slot, ref v, min, max, step, out bool released);
            if (changed) { entry.Value = v; s.RequestSave(); }
            if (released) s.Flush();
            if (helper != null) { Gap(4); TextBlock(helper, t.Helper, Theme.Muted); }
            Gap(14);
            return changed;
        }

        // 0 = metres with 2 decimals, 1 = centimetres, 2 = whole metres.
        static string FormatSlider(float v, int format)
        {
            switch (format)
            {
                case 1: return Strings.Int((long)Math.Round(v * 100)) + L.T(" см", " cm", " см");
                case 2: return Strings.Int((long)Math.Round(v)) + L.T(" м", " m", " м");
                default: return Strings.Decimal(v, 2) + L.T(" м", " m", " м");
            }
        }

        // Left-to-right buttons that wrap onto new lines; returns the clicked index or -1.
        int ButtonFlow(string[] labels, ButtonKind kind, int count = -1)
        {
            if (count < 0) count = labels.Length;
            float h = t.Px(36), gap = t.Px(8), x = 0;
            int clicked = -1;
            var line = Row(h);
            for (int i = 0; i < count; i++)
            {
                float w = Mathf.Min(ui.ButtonWidth(labels[i]), cw);
                if (x > 0 && x + w > cw) { Gap(8); line = Row(h); x = 0; }
                if (ui.Button(new Rect(line.x + x, line.y, w, h), labels[i], i == 0 ? kind : ButtonKind.Secondary)) clicked = i;
                x += w + gap;
            }
            return clicked;
        }

        // Ellipsised copy of text that fits width (allocates; call from Refresh only).
        string Fit(string text, GUIStyle style, float width)
        {
            if (string.IsNullOrEmpty(text) || width <= 0 || t.Width(text, style) <= width) return text ?? "";
            int lo = 0, hi = text.Length;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (t.Width(text.Substring(0, mid) + "…", style) <= width) lo = mid; else hi = mid - 1;
            }
            return text.Substring(0, lo).TrimEnd() + "…";
        }

        // ---------------------------------------------------------------- actions

        void ChoosePreset(QualityPreset preset)
        {
            if (s.Preset.Value == preset) return;
            draft.ClearQuality();
            bool changed = s.ApplyPreset(preset);
            s.RecommendAuto.Value = false;
            s.Flush();
            if (changed) SafeApplyVideo();
            nextRefresh = 0;
        }

        void ApplyVideoDraft()
        {
            if (draft.Apply(s, CurrentVideo()))
            {
                s.Flush();
                SafeApplyVideo();
                Toasts.Show(Strings.ToastVideoApplied, ToastKind.Ok);
            }
            closeWarn = false;
        }

        void SafeApplyVideo() { try { model.ApplyVideo(); } catch (Exception ex) { Fail("apply video", ex); } }

        void RefreshDevices()
        {
            lastDeviceRefresh = MediaClock.Now;
            try { model.RefreshDevices(); } catch (Exception ex) { Fail("devices", ex); }
        }

        void Fail(string where, Exception ex)
        {
            // Rate-limited; a failing section is skipped, the camera is never touched.
            double now = MediaClock.Now;
            if (now >= failLogAt) { failLogAt = now + 5; log?.Invoke("menu error (" + where + "): " + ex); }
        }

        public void Dispose()
        {
            if (disposed) return;
            SetVisible(false);
            disposed = true;
            s.Flush();
            blocker.Dispose();
            t.Dispose();
        }
    }
}
