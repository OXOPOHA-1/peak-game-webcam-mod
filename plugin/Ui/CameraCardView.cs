using System;
using UnityEngine;
using PeakWebcam.Ui;

namespace PeakWebcam
{
    // Camera card, always visible under the header: preview, state pill, the
    // "My camera" switch, who sees me, and the device / key hint or error actions.
    public sealed partial class SettingsDrawer
    {
        static string CameraSwitchLabel => L.T("Моя камера", "My camera", "Моя камера");

        void DrawCard(Rect card)
        {
            t.Fill(card, t.Px(12), Theme.Surface);
            float size = t.Px(112);
            var preview = new Rect(card.x + t.Px(10), card.y + t.Px(10), size, size);
            DrawPreview(preview);
            t.Label(new Rect(preview.x - t.Px(6), preview.yMax + t.Px(2), size + t.Px(12), t.Px(18)), L.T("Так вас видят другие", "How others see you", "Так вас бачать інші"), t.Caption, Theme.Muted);

            float x = preview.xMax + t.Px(16), right = card.xMax - t.Px(14), w = right - x;
            float pillH = ui.PillHeight, y1 = card.y + t.Px(14);
            var track = ui.SwitchTrack(right, y1 + pillH * .5f);
            float labelW = t.Width(CameraSwitchLabel, t.BodyBold);
            float labelX = track.x - t.Px(10) - labelW;
            var switchRow = new Rect(labelX - t.Px(8), y1 - t.Px(5), track.xMax - labelX + t.Px(12), pillH + t.Px(10));
            ui.Pill(new Rect(x, y1, Mathf.Min(ui.PillWidth(cardPill), switchRow.x - x - t.Px(8)), pillH), cardPill, cardTone);
            if (ui.Hover(switchRow)) t.Fill(switchRow, t.Px(8), Theme.Alpha(Theme.HoverFill, .5f));
            t.Label(new Rect(labelX, y1, labelW + 2, pillH), CameraSwitchLabel, t.BodyBold, Theme.Text);
            if (ui.Switch(switchRow, track, s.Enabled.Value, 1, Theme.Ok, true, switchTip))
            {
                try { model.SetCamera(!s.Enabled.Value); } catch (Exception ex) { Fail("camera switch", ex); }
                nextRefresh = 0;
            }

            float y2 = card.y + t.Px(46), lineH = t.Px(50);
            // Long error texts drop to the helper size instead of overflowing the card.
            var style = t.Height(cardLine, t.BodyWrap, w) <= lineH ? t.BodyWrap : t.Helper;
            t.Label(new Rect(x, y2, w, lineH), cardLine, style, cardKind == CardKind.Error ? Theme.Bad : Theme.Text);

            float y3 = card.y + t.Px(104), bh = t.Px(30), gap = t.Px(8);
            if (cardKind == CardKind.Error)
            {
                float bx = x;
                string retry = L.T("Повторить", "Retry", "Повторити"), another = L.T("Другая камера", "Other camera", "Інша камера"), details = L.T("Подробнее", "Details", "Докладніше");
                float w1 = ui.ButtonWidth(retry), w2 = ui.ButtonWidth(another), w3 = ui.ButtonWidth(details);
                if (ui.Button(new Rect(bx, y3, w1, bh), retry, ButtonKind.Primary, true, L.T("Попробовать включить камеру ещё раз", "Try turning the camera on again", "Спробувати ввімкнути камеру ще раз")))
                {
                    try { model.RetryCamera(); } catch (Exception ex) { Fail("retry", ex); }
                }
                bx += w1 + gap;
                if (ui.Button(new Rect(bx, y3, w2, bh), another, ButtonKind.Secondary, true, L.T("Выбрать другую камеру", "Pick a different camera", "Вибрати іншу камеру")))
                {
                    SetTab(TabMain); scroll[TabMain] = 0; OpenDeviceList();
                }
                bx += w2 + gap;
                if (!Strings.IsKnownError(rawError) && bx + w3 <= right
                    && ui.Button(new Rect(bx, y3, w3, bh), details, ButtonKind.Ghost, true, L.T("Показать исходный текст ошибки", "Show the original error text", "Показати початковий текст помилки")))
                {
                    SetTab(TabMain); scroll[TabMain] = 0; showRawError = true;
                }
            }
            else t.Label(new Rect(x, y3, w, bh), cardHint, t.Small, Theme.Muted);
        }

        void DrawPreview(Rect r)
        {
            if (Event.current.type != EventType.Repaint) return;
            Texture texture = null;
            try { texture = model.SelfPreview; } catch (Exception ex) { Fail("preview", ex); }
            if (texture != null) GUI.DrawTexture(r, texture, ScaleMode.ScaleAndCrop, false);
            else
            {
                t.Fill(r, 0, Theme.Surface2);
                string text = cardKind == CardKind.Off || cardKind == CardKind.Stopping ? L.T("Камера выключена", "Camera is off", "Камеру вимкнено")
                    : cardKind == CardKind.Error ? L.T("Нет изображения", "No picture", "Немає зображення") : L.T("Подключаемся…", "Connecting…", "Підключаємося…");
                t.Label(new Rect(r.x + t.Px(8), r.y, r.width - t.Px(16), r.height), text, t.HelperCenter, Theme.Dim);
            }
            // Same shape as the billboard others see (circle mask or rounded corners).
            GUI.DrawTexture(r, t.PreviewMask(Mathf.RoundToInt(r.width), s.Shape.Value == DisplayShape.Circle, Theme.Surface));
        }
    }
}
