using System;
using System.Collections.Generic;
using UnityEngine;

namespace PeakWebcam.Ui
{
    // Dark theme tokens, fonts scaled by k (never GUI.matrix, so glyphs are rasterised at their
    // real size) and generated anti-aliased textures. Everything is built lazily inside OnGUI,
    // rebuilt when k changes and destroyed in Dispose.
    // Palette rules:
    //   - surfaces are neutral greys with no hue, so colour is free to carry meaning;
    //   - one colour for "on / working / go": green (switches, sliders, the main button of a block);
    //   - amber = needs attention, red = error; nothing else is coloured;
    //   - the chosen tab or option is a lighter plate (Select), not a colour.
    internal sealed class Theme : IDisposable
    {
        public static readonly Color Panel = Hex(0x121416, .96f), Surface = Hex(0x1B1E21), Surface2 = Hex(0x25292D), HoverFill = Hex(0x30353A),
            Border = Hex(0x353B41), Text = Hex(0xF3F5F6), Muted = Hex(0xA7AFB6), Dim = Hex(0x79828B), Accent = Hex(0x4ADB8B),
            OnAccent = Hex(0x06210F), Ok = Hex(0x4ADB8B), Warn = Hex(0xF5BB45), Bad = Hex(0xF2646F), Info = Hex(0xC3CBD2), SwitchOff = Hex(0x444B52),
            Select = Hex(0x454C54), Soft = Hex(0xC6CDD3);
        static readonly string[] FontNames = { "Segoe UI", "Arial", "Tahoma", "Verdana", "DejaVu Sans", "Liberation Sans", "Noto Sans" };

        public float K { get; private set; }
        public bool Ready => Body != null;
        public GUIStyle Title, Section, Body, BodyBold, BodyRight, BodyWrap, Helper, HelperCenter, Button, Pill, Hud, Small, SmallBold, SmallRight, Caption, Field, Chip;
        readonly GUIContent scratch = new GUIContent();
        readonly Dictionary<int, GUIStyle> slices = new Dictionary<int, GUIStyle>();
        readonly Dictionary<int, Texture2D> circles = new Dictionary<int, Texture2D>();
        readonly List<Texture2D> owned = new List<Texture2D>();
        Texture2D circleMask, cornerMask;
        int maskSize = -1;
        Font font;
        bool fontTried;

        public static Color Hex(int rgb, float a = 1f) => new Color(((rgb >> 16) & 255) / 255f, ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f, a);
        public static Color Alpha(Color c, float a) { c.a *= a; return c; }
        public static Color Lighten(Color c, float t) { var l = Color.Lerp(c, Color.white, t); l.a = c.a; return l; }
        public static Color Tint(Color c, float t) { var l = Color.Lerp(Surface, c, t); l.a = 1f; return l; }

        public static Color ToneColor(Tone tone)
        {
            switch (tone)
            {
                case Tone.Ok: return Ok;
                case Tone.Warn: return Warn;
                case Tone.Bad: return Bad;
                case Tone.Info: return Info;
                default: return Dim;
            }
        }

        public float Px(float design) => Mathf.Round(design * K);
        int FontPx(int design) => Math.Max(12, Mathf.RoundToInt(design * K));

        // Must run inside OnGUI. Returns true when styles were rebuilt for a new scale.
        public bool Ensure(float k)
        {
            if (Ready && Mathf.Approximately(k, K)) return false;
            ReleaseTextures();
            K = k;
            if (!fontTried)
            {
                fontTried = true;
                try { font = UnityEngine.Font.CreateDynamicFontFromOSFont(FontNames, 16); if (font != null) font.hideFlags = HideFlags.HideAndDontSave; }
                catch { font = null; }
            }
            Title = Make(20, true, TextAnchor.MiddleLeft, false);
            Section = Make(12, true, TextAnchor.MiddleLeft, false);
            Body = Make(15, false, TextAnchor.MiddleLeft, false);
            BodyBold = Make(15, true, TextAnchor.MiddleLeft, false);
            BodyRight = Make(15, false, TextAnchor.MiddleRight, false);
            BodyWrap = Make(15, false, TextAnchor.UpperLeft, true);
            Helper = Make(13, false, TextAnchor.UpperLeft, true);
            HelperCenter = Make(13, false, TextAnchor.MiddleCenter, true);
            Button = Make(14, true, TextAnchor.MiddleCenter, false);
            Pill = Make(12, true, TextAnchor.MiddleLeft, false);
            Hud = Make(13, true, TextAnchor.MiddleLeft, false);
            Small = Make(12, false, TextAnchor.MiddleLeft, false);
            SmallBold = Make(12, true, TextAnchor.MiddleCenter, false);
            SmallRight = Make(12, false, TextAnchor.MiddleRight, false);
            Caption = Make(11, false, TextAnchor.MiddleCenter, false);
            Chip = Make(14, true, TextAnchor.MiddleCenter, false);
            Field = Make(15, false, TextAnchor.MiddleLeft, false);
            int r = (int)Px(8);
            Field.padding = new RectOffset((int)Px(12), (int)Px(12), 0, 0);
            Field.border = new RectOffset(r, r, r, r);
            Field.normal.background = Field.hover.background = Field.focused.background = Field.active.background = Rounded(r, 0);
            Field.normal.textColor = Field.hover.textColor = Field.focused.textColor = Field.active.textColor = Text;
            return true;
        }

        GUIStyle Make(int size, bool bold, TextAnchor anchor, bool wrap)
        {
            var style = new GUIStyle
            {
                font = font,
                fontSize = FontPx(size),
                fontStyle = bold ? FontStyle.Bold : FontStyle.Normal,
                alignment = anchor,
                wordWrap = wrap,
                richText = false,
                clipping = TextClipping.Clip,
                padding = new RectOffset(0, 0, 0, 0),
                margin = new RectOffset(0, 0, 0, 0)
            };
            style.normal.textColor = Color.white;
            return style;
        }

        // ---------- drawing (Repaint only; colours applied through GUI.color on white textures) ----------

        public void Fill(Rect rect, float radius, Color color)
        {
            if (Event.current.type != EventType.Repaint || color.a <= 0f || rect.width <= 0f || rect.height <= 0f) return;
            int r = Mathf.Clamp(Mathf.RoundToInt(radius), 0, Mathf.Max(0, (int)(Mathf.Min(rect.width, rect.height) * .5f) - 1));
            var prev = GUI.color; GUI.color = color;
            if (r <= 0) GUI.DrawTexture(rect, Texture2D.whiteTexture);
            else Slice(r, 0).Draw(rect, false, false, false, false);
            GUI.color = prev;
        }

        public void Stroke(Rect rect, float radius, Color color, float width = 1f)
        {
            if (Event.current.type != EventType.Repaint || color.a <= 0f) return;
            int bw = Mathf.Max(1, Mathf.RoundToInt(width * Mathf.Max(1f, K)));
            int r = Mathf.Clamp(Mathf.RoundToInt(radius), bw + 1, Mathf.Max(bw + 1, (int)(Mathf.Min(rect.width, rect.height) * .5f) - 1));
            var prev = GUI.color; GUI.color = color;
            Slice(r, bw).Draw(rect, false, false, false, false);
            GUI.color = prev;
        }

        public void Circle(Rect rect, Color color)
        {
            if (Event.current.type != EventType.Repaint || color.a <= 0f) return;
            int d = Mathf.Max(2, Mathf.RoundToInt(Mathf.Min(rect.width, rect.height)));
            if (!circles.TryGetValue(d, out Texture2D tex)) circles[d] = tex = MakeCircle(d);
            var prev = GUI.color; GUI.color = color;
            GUI.DrawTexture(new Rect(rect.x, rect.y, d, d), tex);
            GUI.color = prev;
        }

        public void Label(Rect rect, string text, GUIStyle style, Color color)
        {
            if (Event.current.type != EventType.Repaint || string.IsNullOrEmpty(text)) return;
            var prev = GUI.color; GUI.color = color;
            scratch.text = text; style.Draw(rect, scratch, false, false, false, false);
            GUI.color = prev;
        }

        public float Width(string text, GUIStyle style) { scratch.text = text; return style.CalcSize(scratch).x; }
        public float Height(string text, GUIStyle style, float width) { scratch.text = text; return style.CalcHeight(scratch, width); }

        // Panel-coloured overlay that masks a square preview to a circle (or rounded corners).
        public Texture2D PreviewMask(int size, bool circle, Color outside)
        {
            if (size != maskSize) { DestroyMasks(); maskSize = size; }
            if (circle) return circleMask ?? (circleMask = MakeMask(size, size * .5f, outside));
            return cornerMask ?? (cornerMask = MakeMask(size, Px(12), outside));
        }

        // ---------- textures ----------

        GUIStyle Slice(int r, int bw)
        {
            int key = r * 64 + bw;
            if (slices.TryGetValue(key, out GUIStyle style)) return style;
            style = new GUIStyle { border = new RectOffset(r, r, r, r) };
            style.normal.background = Rounded(r, bw);
            slices[key] = style;
            return style;
        }

        Texture2D NewTexture(int w, int h)
        {
            var t = new Texture2D(w, h, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
            owned.Add(t);
            return t;
        }

        // White rounded rectangle (bw = 0) or ring of width bw; coverage-based anti-aliasing.
        Texture2D Rounded(int r, int bw)
        {
            int s = r * 2 + 2;
            var px = new Color32[s * s];
            for (int y = 0; y < s; y++)
                for (int x = 0; x < s; x++)
                {
                    float px0 = x + .5f, py0 = y + .5f;
                    float cx = Mathf.Clamp(px0, r, s - r), cy = Mathf.Clamp(py0, r, s - r);
                    float d = Mathf.Sqrt((px0 - cx) * (px0 - cx) + (py0 - cy) * (py0 - cy));
                    float outer = Mathf.Clamp01(r - d + .5f);
                    float a = bw <= 0 ? outer : outer * (1f - Mathf.Clamp01(r - bw - d + .5f));
                    px[y * s + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(a * 255));
                }
            var t = NewTexture(s, s);
            t.SetPixels32(px); t.Apply(false, true);
            return t;
        }

        Texture2D MakeCircle(int d)
        {
            var px = new Color32[d * d];
            float c = d * .5f;
            for (int y = 0; y < d; y++)
                for (int x = 0; x < d; x++)
                {
                    float dx = x + .5f - c, dy = y + .5f - c;
                    float a = Mathf.Clamp01(c - Mathf.Sqrt(dx * dx + dy * dy) + .5f);
                    px[y * d + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(a * 255));
                }
            var t = NewTexture(d, d);
            t.SetPixels32(px); t.Apply(false, true);
            return t;
        }

        // Opaque `outside` beyond a rounded square of radius r (r = size/2 gives a circle).
        Texture2D MakeMask(int size, float r, Color outside)
        {
            var px = new Color32[size * size];
            Color32 o = outside;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float fx = x + .5f, fy = y + .5f;
                    float cx = Mathf.Clamp(fx, r, size - r), cy = Mathf.Clamp(fy, r, size - r);
                    float d = Mathf.Sqrt((fx - cx) * (fx - cx) + (fy - cy) * (fy - cy));
                    float inside = Mathf.Clamp01(r - d + .5f);
                    px[y * size + x] = new Color32(o.r, o.g, o.b, (byte)Mathf.RoundToInt((1f - inside) * 255));
                }
            var t = NewTexture(size, size);
            t.SetPixels32(px); t.Apply(false, true);
            return t;
        }

        void DestroyMasks()
        {
            if (circleMask != null) { owned.Remove(circleMask); UnityEngine.Object.Destroy(circleMask); circleMask = null; }
            if (cornerMask != null) { owned.Remove(cornerMask); UnityEngine.Object.Destroy(cornerMask); cornerMask = null; }
        }

        void ReleaseTextures()
        {
            foreach (var t in owned) if (t != null) UnityEngine.Object.Destroy(t);
            owned.Clear(); slices.Clear(); circles.Clear();
            circleMask = null; cornerMask = null; maskSize = -1;
            Body = null;
        }

        public void Dispose()
        {
            ReleaseTextures();
            if (font != null) { UnityEngine.Object.Destroy(font); font = null; }
        }
    }
}
