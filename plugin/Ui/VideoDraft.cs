namespace PeakWebcam.Ui
{
    // Effective Video tab values. Mode: 0 = Auto, 1..3 = VideoDraft.Mode* tables, -1 = other requested size.
    public struct VideoValues
    {
        public int Size, Fps, Kbps, Mode;
        public bool Mirror, Flip, Fallback;
        public bool SameAs(VideoValues o) => Size == o.Size && Fps == o.Fps && Kbps == o.Kbps && Mode == o.Mode && Mirror == o.Mirror && Flip == o.Flip && Fallback == o.Fallback;
    }

    // The Video tab (fine tuning) draft. Only fields the player edited are stored;
    // everything else tracks the live settings, so the draft cannot go stale, survives closing
    // the menu, and an edit back to the current value simply disappears.
    public sealed class VideoDraft
    {
        public static readonly int[] Sizes = { 160, 240, 320, 360, 480 }, Rates = { 5, 10, 15, 20 }, Bitrates = { 120, 150, 300, 450, 600 };
        public static readonly int[] ModeWidths = { 0, 320, 640, 1280 }, ModeHeights = { 0, 240, 480, 720 };
        int? size, fps, kbps, mode;
        bool? mirror, flip, fallback;

        // Auto shows the tier the runtime is sending; fixed presets their table values.
        public static VideoValues Current(WebcamSettings s, QualityValues active)
        {
            QualityValues q;
            if (s.Preset.Value == QualityPreset.Auto && active.Size > 0) q = active;
            else if (!Presets.TryGet(s.Preset.Value, out q)) q = new QualityValues(s.Size.Value, s.SendFps.Value, s.BitrateKbps.Value);
            return new VideoValues
            {
                Size = q.Size,
                Fps = q.Fps,
                Kbps = q.Kbps,
                Mode = ModeOf(s),
                Mirror = s.Mirror.Value,
                Flip = s.FlipVertical.Value,
                Fallback = s.AutoFallback.Value
            };
        }

        static int ModeOf(WebcamSettings s)
        {
            if (s.CaptureMode.Value == CaptureModeSetting.Auto) return 0;
            for (int i = 1; i < ModeWidths.Length; i++)
                if (s.CaptureWidth.Value == ModeWidths[i] && s.CaptureHeight.Value == ModeHeights[i]) return i;
            return -1;
        }

        public VideoValues Value(VideoValues current)
        {
            return new VideoValues
            {
                Size = size ?? current.Size,
                Fps = fps ?? current.Fps,
                Kbps = kbps ?? current.Kbps,
                Mode = mode ?? current.Mode,
                Mirror = mirror ?? current.Mirror,
                Flip = flip ?? current.Flip,
                Fallback = fallback ?? current.Fallback
            };
        }

        public bool Dirty(VideoValues current) => !Value(current).SameAs(current);

        public void SetSize(int v, VideoValues c) => size = v == c.Size ? (int?)null : v;
        public void SetFps(int v, VideoValues c) => fps = v == c.Fps ? (int?)null : v;
        public void SetKbps(int v, VideoValues c) => kbps = v == c.Kbps ? (int?)null : v;
        public void SetMode(int v, VideoValues c) => mode = v == c.Mode ? (int?)null : v;
        public void SetMirror(bool v, VideoValues c) => mirror = v == c.Mirror ? (bool?)null : v;
        public void SetFlip(bool v, VideoValues c) => flip = v == c.Flip ? (bool?)null : v;
        public void SetFallback(bool v, VideoValues c) => fallback = v == c.Fallback ? (bool?)null : v;
        // A preset choice on the Main tab replaces any pending size/fps/bitrate edit.
        public void ClearQuality() { size = null; fps = null; kbps = null; }
        public void Clear() { ClearQuality(); mode = null; mirror = null; flip = null; fallback = null; }

        // Writes the draft into settings. A changed size/fps/bitrate makes the preset the exact
        // matching fixed preset, otherwise Custom. Returns true when settings changed;
        // the caller then saves and asks the runtime for one soft switch.
        public bool Apply(WebcamSettings s, VideoValues current)
        {
            var v = Value(current);
            bool changed = false;
            if (v.Size != current.Size || v.Fps != current.Fps || v.Kbps != current.Kbps)
            {
                s.Size.Value = v.Size; s.SendFps.Value = v.Fps; s.BitrateKbps.Value = v.Kbps;
                s.Preset.Value = PresetFor(v.Size, v.Fps, v.Kbps);
                s.RecommendAuto.Value = false;
                changed = true;
            }
            if (v.Mode != current.Mode && v.Mode >= 0)
            {
                if (v.Mode == 0) s.CaptureMode.Value = CaptureModeSetting.Auto;
                else { s.CaptureMode.Value = CaptureModeSetting.Requested; s.CaptureWidth.Value = ModeWidths[v.Mode]; s.CaptureHeight.Value = ModeHeights[v.Mode]; }
                changed = true;
            }
            if (v.Mirror != current.Mirror) { s.Mirror.Value = v.Mirror; changed = true; }
            if (v.Flip != current.Flip) { s.FlipVertical.Value = v.Flip; changed = true; }
            if (v.Fallback != current.Fallback) { s.AutoFallback.Value = v.Fallback; changed = true; }
            Clear();
            return changed;
        }

        public static QualityPreset PresetFor(int size, int fps, int kbps)
        {
            foreach (var p in new[] { QualityPreset.Quality, QualityPreset.Standard, QualityPreset.Group, QualityPreset.LowBandwidth })
                if (Presets.TryGet(p, out QualityValues q) && q.Size == size && q.Fps == fps && q.Kbps == kbps) return p;
            return QualityPreset.Custom;
        }

        public static int IndexOf(int[] values, int v) { for (int i = 0; i < values.Length; i++) if (values[i] == v) return i; return -1; }
    }
}
