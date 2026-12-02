using UnityEngine;
using PeakWebcam.Media;
using PeakWebcam.Ui;

namespace PeakWebcam
{
    public enum ToastKind { Info, Ok, Warn, Bad }

    // Short notices at the top centre: at most 2 at once, 2.5 s each, newest on top.
    // Show is safe from any thread; drawing happens in MenuHost.OnGUI via the drawer.
    public static class Toasts
    {
        public const double Lifetime = 2.5, FadeIn = .15, FadeOut = .3;
        sealed class Entry { public string Text; public ToastKind Kind; public double Born; }
        static readonly object gate = new object();
        static readonly Entry[] entries = { new Entry(), new Entry() };
        // Mirrors [UI] Toasts (kept in sync by the drawer). Errors are shown even when off.
        public static bool Enabled = true;

        public static void Show(string text, ToastKind kind = ToastKind.Info)
        {
            if (string.IsNullOrEmpty(text) || !Enabled && kind != ToastKind.Bad) return;
            double now = MediaClock.Now;
            lock (gate)
            {
                // The same text again just restarts its timer instead of stacking a duplicate.
                foreach (var e in entries)
                    if (e.Text == text && now - e.Born < Lifetime) { e.Kind = kind; e.Born = now; return; }
                // Expired or never-used slots have the smallest birth time, so this also reuses them first.
                var slot = entries[0].Born <= entries[1].Born ? entries[0] : entries[1];
                slot.Text = text; slot.Kind = kind; slot.Born = now;
            }
        }

        public static bool Active
        {
            get
            {
                double now = MediaClock.Now;
                lock (gate) return entries[0].Text != null && now - entries[0].Born < Lifetime || entries[1].Text != null && now - entries[1].Born < Lifetime;
            }
        }

        public static void Clear() { lock (gate) foreach (var e in entries) { e.Text = null; e.Born = 0; } }

        // Bottom edge of the drawn stack (screen px), so other overlays can sit below it.
        internal static float Draw(Theme t, double now)
        {
            if (Event.current.type != EventType.Repaint) return 0;
            Entry first, second;
            lock (gate)
            {
                bool a = entries[0].Text != null && now - entries[0].Born < Lifetime, b = entries[1].Text != null && now - entries[1].Born < Lifetime;
                if (a && b) { first = entries[0].Born >= entries[1].Born ? entries[0] : entries[1]; second = first == entries[0] ? entries[1] : entries[0]; }
                else { first = a ? entries[0] : b ? entries[1] : null; second = null; }
            }
            float y = t.Px(24);
            if (first != null) y = DrawOne(t, first, now, y) + t.Px(8);
            if (second != null) y = DrawOne(t, second, now, y) + t.Px(8);
            return y;
        }

        static float DrawOne(Theme t, Entry e, double now, float y)
        {
            double age = now - e.Born;
            float alpha = (float)System.Math.Min(System.Math.Min(1, age / FadeIn), System.Math.Min(1, (Lifetime - age) / FadeOut));
            if (alpha <= 0) return y;
            float h = Mathf.Max(t.Px(40), t.Body.fontSize + t.Px(18)), pad = t.Px(16), bar = Mathf.Max(2, t.Px(4));
            float w = Mathf.Clamp(t.Width(e.Text, t.Body) + pad * 2 + bar, t.Px(240), Mathf.Min(t.Px(760), Screen.width - t.Px(32)));
            var r = new Rect(Mathf.Round((Screen.width - w) * .5f), Mathf.Round(y), Mathf.Round(w), Mathf.Round(h));
            Color c = Theme.ToneColor(e.Kind == ToastKind.Ok ? Tone.Ok : e.Kind == ToastKind.Warn ? Tone.Warn : e.Kind == ToastKind.Bad ? Tone.Bad : Tone.Info);
            t.Fill(r, t.Px(10), Theme.Alpha(Theme.Surface, .96f * alpha));
            t.Stroke(r, t.Px(10), Theme.Alpha(Theme.Border, alpha));
            t.Fill(new Rect(r.x + t.Px(6), r.y + t.Px(8), bar, r.height - t.Px(16)), bar * .5f, Theme.Alpha(c, alpha));
            t.Label(new Rect(r.x + pad + bar, r.y, r.width - pad * 2 - bar, r.height), e.Text, t.Body, Theme.Alpha(Theme.Text, alpha));
            return r.yMax;
        }
    }
}
