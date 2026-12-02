using System;
using UnityEngine;
using PeakWebcam.Ui;

namespace PeakWebcam
{
    // HUD pill and the inspect countdown. GUI on Repaint only, no input.
    public sealed partial class SettingsDrawer
    {
        HudKind EvaluateHud(double now)
        {
            try
            {
                RefreshKeyNames();
                var cam = model.Camera;
                var peers = model.Peers;
                int seen = 0, mods = 0, freezes = 0;
                if (peers != null)
                    for (int i = 0; i < peers.Count; i++)
                    {
                        var p = peers[i];
                        if (p == null || p.IsSelf || p.Actor <= 0) continue;
                        if (p.Protocol == PeerStates.CurrentProtocol) mods++;
                        if (p.SeesMe) seen++;
                        if (p.FreezesPerMinute > freezes) freezes = p.FreezesPerMinute;
                    }
                var health0 = model.Health;
                var card = CameraCard.Derive(cam, s.Enabled.Value, seen, mods);
                var kind = hud.Evaluate(now, s.HudMode.Value, card, mods, freezes, health0 != null ? health0.DropsPerMinute : 0);
                if (kind != hudKind || seen != hudViewers || hudText.Length == 0 || hudKeyVersion != keyVersion)
                {
                    hudViewers = seen; hudKeyVersion = keyVersion;
                    hudText = HudModel.Text(kind, seen, keyMenu);
                }
                return kind;
            }
            catch (Exception ex) { Fail("hud", ex); return HudKind.Hidden; }
        }

        void DrawHud()
        {
            if (hudKind == HudKind.Hidden || string.IsNullOrEmpty(hudText)) return;
            string icon = HudModel.Icon(hudKind);
            Color c = Theme.ToneColor(HudModel.ToneOf(hudKind));
            float h = Mathf.Max(t.Px(28), t.Hud.fontSize + t.Px(12)), iconW = t.Width(icon, t.Hud), textW = t.Width(hudText, t.Hud);
            float w = Mathf.Round(t.Px(12) + iconW + t.Px(6) + textW + t.Px(14)), m = t.Px(16);
            var corner = s.HudCorner.Value;
            float x = corner == HudCorner.TopLeft || corner == HudCorner.BottomLeft ? m : Screen.width - m - w;
            float y = corner == HudCorner.TopLeft || corner == HudCorner.TopRight ? m : Screen.height - m - h;
            var r = new Rect(Mathf.Round(x), Mathf.Round(y), w, Mathf.Round(h));
            t.Fill(r, h * .5f, Theme.Alpha(Theme.Surface, .85f));
            t.Stroke(r, h * .5f, hudKind == HudKind.Off ? Theme.Alpha(Theme.Warn, .85f) : Theme.Alpha(Theme.Border, .85f));
            t.Label(new Rect(r.x + t.Px(12), r.y, iconW + 2, r.height), icon, t.Hud, Theme.Alpha(c, .95f));
            t.Label(new Rect(r.x + t.Px(12) + iconW + t.Px(6), r.y, textW + 2, r.height), hudText, t.Hud, Theme.Alpha(Theme.Text, .9f));
        }

        // Countdown for the timed "See yourself in third person" view (bottom centre).
        void DrawInspect(float belowToasts)
        {
            if (!InspectView.Enabled) { inspectSeconds = -1; return; }
            int left = (int)Math.Ceiling(InspectView.SecondsLeft);
            if (left != inspectSeconds || inspectKeyVersion != keyVersion)
            {
                inspectSeconds = left; inspectKeyVersion = keyVersion;
                inspectText = left > 0
                    ? L.T("Вид со стороны · ", "Third-person view · ", "Вигляд збоку · ") + Strings.Int(left) + L.T(" с · ", " s · ", " с · ") + keyInspect + L.T(" — выйти", " — exit", " — вийти")
                    : L.T("Вид со стороны · ", "Third-person view · ", "Вигляд збоку · ") + keyInspect + L.T(" — выйти", " — exit", " — вийти");
            }
            float h = Mathf.Max(t.Px(32), t.Hud.fontSize + t.Px(14)), w = Mathf.Round(t.Width(inspectText, t.Hud) + t.Px(32));
            var r = new Rect(Mathf.Round((Screen.width - w) * .5f), Mathf.Round(Screen.height - t.Px(72) - h), w, Mathf.Round(h));
            t.Fill(r, h * .5f, Theme.Alpha(Theme.Surface, .9f));
            t.Stroke(r, h * .5f, Theme.Alpha(Theme.Accent, .8f));
            t.Label(new Rect(r.x + t.Px(16), r.y, w, r.height), inspectText, t.Hud, Theme.Text);
        }
    }
}
