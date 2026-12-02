using System;

namespace PeakWebcam
{
    // Auto quality. The tier follows the sender's actual recipients R so that its
    // fan-out (chunks/s x R, parity included: P-frames carry FEC by default) stays near or below
    // ~280 delivered messages per second:
    // R<=2 Quality, 3-4 Standard, 5-8 Group, >=9 LowBandwidth. Every change is a soft switch
    // that freezes this player for everyone for 1-2 s, so R must stay across a tier boundary
    // for StableSeconds and changes are at least MinInterval apart. Pure; main thread only.
    public sealed class QualityTiers
    {
        public const double StableSeconds = 30, MinInterval = 120;
        QualityPreset tier;
        int side;                 // +1: R wants a lower tier than the current one, -1: a higher one, 0: in range
        double sideSince, lastChange = double.NegativeInfinity;
        QualityPreset nearest;    // the tier closest to the current one that R asked for during this excursion

        public QualityTiers(QualityPreset initial = QualityPreset.Standard) { tier = Fixed(initial) ? initial : QualityPreset.Standard; }

        public QualityPreset Tier => tier;              // never Auto or Custom
        public QualityValues Values => ValuesOf(tier);
        public double LastChange => lastChange;
        public bool Pending => side != 0;
        public QualityPreset PendingTier => side != 0 ? nearest : tier;
        public double PendingSince => side != 0 ? sideSince : double.NaN;

        public static QualityPreset TierFor(int recipients)
        {
            if (recipients <= 2) return QualityPreset.Quality;
            if (recipients <= 4) return QualityPreset.Standard;
            if (recipients <= 8) return QualityPreset.Group;
            return QualityPreset.LowBandwidth;
        }

        // The preset the encoder should use: Auto resolves to the current tier, fixed presets are
        // themselves, Custom stays Custom (the caller uses its own Size/fps/kbps).
        public QualityPreset Resolve(QualityPreset setting) => setting == QualityPreset.Auto ? tier : setting;

        public bool TryResolve(QualityPreset setting, out QualityValues values) => Presets.TryGet(Resolve(setting), out values);

        // Pick the tier immediately, without the stability wait. Use it only when no stream is live
        // (camera starting from OFF), where a change costs nobody a freeze.
        public void Reset(int recipients) { tier = TierFor(recipients); side = 0; }

        // Call regularly (e.g. every scan). Returns true when the Auto tier changed on this call; the
        // caller then applies the new values as a soft switch. Never changes the tier unless the
        // preset is Auto and the UI has no unapplied video draft.
        public bool Update(double now, QualityPreset setting, int recipients, bool draftDirty)
        {
            if (setting != QualityPreset.Auto) { side = 0; return false; }
            QualityPreset target = TierFor(Math.Max(0, recipients));
            int direction = Math.Sign((int)target - (int)tier);
            if (direction == 0) { side = 0; return false; }
            if (direction != side) { side = direction; sideSince = now; nearest = target; }
            else nearest = direction > 0 ? Min(nearest, target) : Max(nearest, target);
            if (draftDirty || now - sideSince < StableSeconds || now - lastChange < MinInterval) return false;
            tier = nearest; side = 0; lastChange = now;
            return true;
        }

        public static QualityValues ValuesOf(QualityPreset preset)
        {
            QualityValues values;
            return Presets.TryGet(preset, out values) ? values : Presets.Standard;
        }

        // Rough chunks per second for one stream: a 1 s GOP whose IDR is about 4 P-frames, 1000-byte
        // payloads, plus one parity chunk per Fec.KeyframeSpan data chunks on the IDR and, with
        // fecAll ([Network] Fec=All, the default), on every P-frame. An estimate for the UI, the send
        // budget floor and the fan-out checks, not a measurement.
        public static double EstimateChunksPerSecond(QualityValues v, bool fecAll = true)
        {
            Shape(v, out int fps, out double p, out double k);
            return (fps - 1) * (p + (fecAll ? Parity(p) : 0)) + k + Parity(k);
        }

        // Data chunks only (no parity).
        public static double EstimateDataChunksPerSecond(QualityValues v)
        {
            Shape(v, out int fps, out double p, out double k);
            return (fps - 1) * p + k;
        }

        static void Shape(QualityValues v, out int fps, out double pChunks, out double keyChunks)
        {
            fps = Math.Max(1, v.Fps);
            double bytes = Math.Max(0, v.Kbps) * 1000.0 / 8, pFrame = bytes / (fps + 3);
            pChunks = Math.Ceiling(pFrame / 1000); keyChunks = Math.Ceiling(pFrame * 4 / 1000);
        }

        static double Parity(double chunks) => Math.Ceiling(chunks / Fec.KeyframeSpan);

        public static double EstimateFanOut(QualityValues v, int recipients) => EstimateChunksPerSecond(v) * Math.Max(0, recipients);

        static bool Fixed(QualityPreset p) => p == QualityPreset.Quality || p == QualityPreset.Standard || p == QualityPreset.Group || p == QualityPreset.LowBandwidth;
        static QualityPreset Min(QualityPreset a, QualityPreset b) => (int)a <= (int)b ? a : b;
        static QualityPreset Max(QualityPreset a, QualityPreset b) => (int)a >= (int)b ? a : b;
    }
}
