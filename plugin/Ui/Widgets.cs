using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

namespace PeakWebcam.Ui
{
    internal enum ButtonKind { Primary, Secondary, Ghost, Danger, Warn }

    // Hand-drawn IMGUI controls (GUI only, no GUILayout, so MenuHost runs with useGUILayout=false).
    // Visuals are drawn on Repaint; input reacts to MouseDown and is consumed with Event.Use().
    // HitArea limits input to the visible scroll viewport so clipped controls never react.
    internal sealed class Widgets
    {
        readonly Theme t;
        readonly Dictionary<int, float> animValue = new Dictionary<int, float>();
        readonly Dictionary<int, int> animFrame = new Dictionary<int, int>();
        public Rect HitArea;
        public bool Interactive = true;
        Vector2 screenMouse;
        string tip, shownTip;
        double tipSince;
        int activeSlider;

        public Widgets(Theme theme) { t = theme; }

        public int ActiveSlider => activeSlider;
        static bool Repaint => Event.current.type == EventType.Repaint;

        public void BeginFrame()
        {
            screenMouse = Event.current.mousePosition;
            HitArea = new Rect(0, 0, Screen.width, Screen.height);
            Interactive = true;
            if (Repaint) tip = null;
        }

        public bool Hit(Rect r) { var m = Event.current.mousePosition; return Interactive && r.Contains(m) && HitArea.Contains(m); }
        public bool Hover(Rect r) => (activeSlider == 0) && Hit(r);
        public bool Clicked(Rect r)
        {
            var e = Event.current;
            if (e.type == EventType.MouseDown && e.button == 0 && Hit(r)) { e.Use(); return true; }
            return false;
        }

        public void Tip(Rect r, string text) { if (text != null && Repaint && Hit(r)) tip = text; }

        public void DrawTooltip(double now)
        {
            if (!Repaint) return;
            if (tip == null || activeSlider != 0) { shownTip = null; return; }
            if (tip != shownTip) { shownTip = tip; tipSince = now; return; }
            if (now - tipSince < .45) return;
            float pad = t.Px(10), maxW = t.Px(340);
            float w = Mathf.Min(maxW, t.Width(tip, t.Helper) + pad * 2 + 2);
            float h = t.Height(tip, t.Helper, w - pad * 2) + pad * 2;
            float x = screenMouse.x + t.Px(16), y = screenMouse.y + t.Px(18);
            if (x + w > Screen.width - 4) x = screenMouse.x - w - t.Px(8);
            if (y + h > Screen.height - 4) y = screenMouse.y - h - t.Px(8);
            var r = new Rect(Mathf.Round(Mathf.Max(4, x)), Mathf.Round(Mathf.Max(4, y)), Mathf.Round(w), Mathf.Round(h));
            t.Fill(r, t.Px(8), Theme.Surface2);
            t.Stroke(r, t.Px(8), Theme.Border);
            t.Label(new Rect(r.x + pad, r.y + pad, r.width - pad * 2, r.height - pad * 2), tip, t.Helper, Theme.Text);
        }

        // Eased 0..1 value per control id, stepped once per rendered frame.
        public float Anim(int id, float target)
        {
            animValue.TryGetValue(id, out float v);
            if (!Repaint) return animFrame.ContainsKey(id) ? v : target;
            int frame = Time.frameCount;
            if (!animFrame.TryGetValue(id, out int last) || frame - last > 2) v = target;
            else if (last != frame) v = Mathf.MoveTowards(v, target, Time.unscaledDeltaTime * 8f);
            animValue[id] = v; animFrame[id] = frame;
            return v;
        }

        public bool Button(Rect r, string text, ButtonKind kind, bool enabled = true, string tooltip = null)
        {
            Tip(r, tooltip);
            if (Repaint)
            {
                bool hover = enabled && Hover(r);
                float a = enabled ? 1f : .45f, radius = t.Px(8);
                Color fill, fg, border = Color.clear;
                switch (kind)
                {
                    case ButtonKind.Primary: fill = hover ? Theme.Lighten(Theme.Accent, .08f) : Theme.Accent; fg = Theme.OnAccent; break;
                    case ButtonKind.Warn: fill = hover ? Theme.Lighten(Theme.Warn, .08f) : Theme.Warn; fg = Theme.OnAccent; break;
                    case ButtonKind.Danger: fill = Theme.Tint(Theme.Bad, hover ? .24f : .1f); fg = Theme.Bad; border = Theme.Alpha(Theme.Bad, .7f); break;
                    case ButtonKind.Ghost: fill = hover ? Theme.HoverFill : Color.clear; fg = hover ? Theme.Text : Theme.Muted; break;
                    default: fill = hover ? Theme.HoverFill : Theme.Surface2; fg = Theme.Text; border = Theme.Border; break;
                }
                t.Fill(r, radius, Theme.Alpha(fill, a));
                if (border.a > 0) t.Stroke(r, radius, Theme.Alpha(border, a));
                t.Label(r, text, t.Button, Theme.Alpha(fg, a));
            }
            return enabled && Clicked(r);
        }

        public float ButtonWidth(string text) => Mathf.Round(t.Width(text, t.Button) + t.Px(14) * 2);

        // 44x24 switch drawn at `track`; a click anywhere on `row` toggles it.
        public bool Switch(Rect row, Rect track, bool on, int id, Color onColor, bool enabled = true, string tooltip = null)
        {
            Tip(row, tooltip);
            if (Repaint)
            {
                float v = Anim(id, on ? 1f : 0f);
                Color c = Color.Lerp(Theme.SwitchOff, onColor, v);
                if (enabled && Hover(row)) c = Theme.Lighten(c, .06f);
                float a = enabled ? 1f : .45f;
                t.Fill(track, track.height * .5f, Theme.Alpha(c, a));
                float knob = track.height - t.Px(6), inset = (track.height - knob) * .5f;
                t.Circle(new Rect(track.x + inset + v * (track.width - knob - inset * 2), track.y + inset, knob, knob), Theme.Alpha(Color.white, a));
            }
            return enabled && Clicked(row);
        }

        public Rect SwitchTrack(float right, float centerY) { float w = t.Px(44), h = t.Px(24); return new Rect(right - w, Mathf.Round(centerY - h * .5f), w, h); }

        // Returns the clicked index or -1. selected < 0 shows no selection; indices >= clickable
        // are display-only (the read-only "Custom" segment).
        public int Segmented(Rect r, string[] labels, int count, int selected, string[] tips = null, bool enabled = true, int clickable = int.MaxValue, GUIStyle style = null)
        {
            style = style ?? t.Button;
            if (Repaint) t.Fill(r, t.Px(8), Theme.Surface2);
            float inset = t.Px(3), step = r.width / count;
            int clicked = -1;
            for (int i = 0; i < count; i++)
            {
                float x0 = Mathf.Round(r.x + i * step), x1 = Mathf.Round(r.x + (i + 1) * step);
                var seg = new Rect(x0, r.y, x1 - x0, r.height);
                bool selectedHere = i == selected, live = enabled && i < clickable;
                if (tips != null && i < tips.Length) Tip(seg, tips[i]);
                if (Repaint)
                {
                    var inner = new Rect(seg.x + inset, seg.y + inset, seg.width - inset * 2, seg.height - inset * 2);
                    // The choice is a lighter plate with white text; the rest is muted text.
                    bool over = live && !selectedHere && Hover(seg);
                    if (selectedHere) t.Fill(inner, t.Px(6), live || !enabled ? Theme.Select : Theme.Alpha(Theme.Select, .6f));
                    else if (over) t.Fill(inner, t.Px(6), Theme.Alpha(Theme.HoverFill, .7f));
                    Color fg = selectedHere || over ? Theme.Text : live ? Theme.Soft : Theme.Dim;
                    t.Label(seg, labels[i], style, enabled ? fg : Theme.Alpha(fg, .45f));
                }
                if (live && !selectedHere && Clicked(seg)) clicked = i;
            }
            return clicked;
        }

        public float PillWidth(string text) => Mathf.Round(t.Width(text, t.Pill) + t.Px(10) * 2 + t.Px(6) + t.Px(6));
        public float PillHeight => Mathf.Max(t.Px(22), t.Pill.fontSize + t.Px(8));

        public void Pill(Rect r, string text, Tone tone)
        {
            if (!Repaint) return;
            Color c = Theme.ToneColor(tone);
            t.Fill(r, r.height * .5f, Theme.Tint(c, .18f));
            float dot = t.Px(6);
            t.Circle(new Rect(r.x + t.Px(10), Mathf.Round(r.y + (r.height - dot) * .5f), dot, dot), c);
            t.Label(new Rect(r.x + t.Px(10) + dot + t.Px(6), r.y, r.width, r.height), text, t.Pill, tone == Tone.Neutral ? Theme.Muted : c);
        }

        public float ChipWidth(string text) => Mathf.Round(t.Width(text, t.SmallBold) + t.Px(10) * 2);

        public void Chip(Rect r, string text, Color color, bool filled)
        {
            if (!Repaint) return;
            if (filled) t.Fill(r, r.height * .5f, Theme.Tint(color, .18f));
            else t.Stroke(r, r.height * .5f, Theme.Alpha(color, .8f));
            t.Label(r, text, t.SmallBold, color);
        }

        // Snapping slider; applies live, `released` marks the mouse-up that ends a drag.
        public bool Slider(Rect r, int id, ref float value, float min, float max, float step, out bool released)
        {
            released = false;
            var e = Event.current;
            float trackH = Mathf.Max(2, t.Px(4)), thumb = t.Px(16);
            var track = new Rect(r.x + thumb * .5f, Mathf.Round(r.y + (r.height - trackH) * .5f), r.width - thumb, trackH);
            if (Repaint)
            {
                float f = Mathf.InverseLerp(min, max, value);
                t.Fill(track, trackH * .5f, Theme.Surface2);
                t.Fill(new Rect(track.x, track.y, Mathf.Max(trackH, track.width * f), trackH), trackH * .5f, Theme.Accent);
                var knob = new Rect(Mathf.Round(track.x + track.width * f - thumb * .5f), Mathf.Round(r.y + (r.height - thumb) * .5f), thumb, thumb);
                if (activeSlider == id || Hover(r)) { float g = t.Px(5); t.Circle(new Rect(knob.x - g, knob.y - g, thumb + g * 2, thumb + g * 2), new Color(1f, 1f, 1f, .16f)); }
                t.Circle(knob, Color.white);
            }
            bool changed = false;
            if (e.type == EventType.MouseDown && e.button == 0 && Hit(r)) { activeSlider = id; changed = SetFromMouse(track, ref value, min, max, step); e.Use(); }
            else if (activeSlider == id)
            {
                if (e.type == EventType.MouseDrag) { changed = SetFromMouse(track, ref value, min, max, step); e.Use(); }
                else if (e.rawType == EventType.MouseUp) { activeSlider = 0; released = true; if (e.type == EventType.MouseUp) e.Use(); }
            }
            return changed;
        }

        static bool SetFromMouse(Rect track, ref float value, float min, float max, float step)
        {
            float f = Mathf.Clamp01((Event.current.mousePosition.x - track.x) / Mathf.Max(1f, track.width));
            float v = Mathf.Clamp(min + Mathf.Round(f * (max - min) / step) * step, min, max);
            if (Mathf.Abs(v - value) < step * .01f) return false;
            value = v; return true;
        }

        // A drag can end outside the game window; the Input System still knows the button state.
        public bool ReleaseStaleSlider()
        {
            if (activeSlider == 0) return false;
            try { var mouse = Mouse.current; if (mouse == null || mouse.leftButton.isPressed) return false; } catch { return false; }
            activeSlider = 0; return true;
        }

        public string TextField(Rect r, string controlName, string value, string hint, int maxLength, out bool focused)
        {
            var prev = GUI.backgroundColor;
            GUI.backgroundColor = Theme.Surface2;
            GUI.SetNextControlName(controlName);
            string next = GUI.TextField(r, value ?? "", maxLength, t.Field);
            GUI.backgroundColor = prev;
            focused = GUI.GetNameOfFocusedControl() == controlName;
            if (Repaint)
            {
                t.Stroke(r, t.Px(8), focused ? Theme.Muted : Theme.Border);
                if (string.IsNullOrEmpty(next) && !focused) t.Label(new Rect(r.x + t.Px(12), r.y, r.width - t.Px(24), r.height), hint, t.Body, Theme.Dim);
            }
            return next;
        }
    }
}
