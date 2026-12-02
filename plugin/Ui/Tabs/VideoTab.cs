using PeakWebcam.Ui;

namespace PeakWebcam
{
    // "Video" tab (fine tuning): a draft applied by the Apply bar. The draft survives
    // closing the menu; the bar appears only while the draft differs from the live values.
    public sealed partial class SettingsDrawer
    {
        static readonly string[] VideoSizeLabels = { "160", "240", "320", "360", "480" };
        static readonly string[] VideoRateLabels = { "5", "10", "15", "20" };
        static readonly string[] VideoBitrateLabelsRu = { "Экономно 120", "Ниже 150", "Обычно 300", "Выше 450", "Максимум 600" };
        static readonly string[] VideoBitrateLabelsEn = { "Saver 120", "Lower 150", "Normal 300", "Higher 450", "Max 600" };
        static readonly string[] VideoBitrateLabelsUk = { "Економно 120", "Нижче 150", "Звичайно 300", "Вище 450", "Максимум 600" };
        static string[] VideoBitrateLabels => L.A(VideoBitrateLabelsRu, VideoBitrateLabelsEn, VideoBitrateLabelsUk);
        static readonly string[] VideoBitrateTipsRu = { "120 кбит/с", "150 кбит/с", "300 кбит/с", "450 кбит/с", "600 кбит/с" };
        static readonly string[] VideoBitrateTipsEn = { "120 kbps", "150 kbps", "300 kbps", "450 kbps", "600 kbps" };
        static readonly string[] VideoBitrateTipsUk = { "120 кбіт/с", "150 кбіт/с", "300 кбіт/с", "450 кбіт/с", "600 кбіт/с" };
        static string[] VideoBitrateTips => L.A(VideoBitrateTipsRu, VideoBitrateTipsEn, VideoBitrateTipsUk);
        static readonly string[] VideoModeLabelsRu = { "Авто", "320×240", "640×480", "1280×720" };
        static readonly string[] VideoModeLabelsEn = { "Auto", "320×240", "640×480", "1280×720" };
        static readonly string[] VideoModeLabelsUk = { "Авто", "320×240", "640×480", "1280×720" };
        static string[] VideoModeLabels => L.A(VideoModeLabelsRu, VideoModeLabelsEn, VideoModeLabelsUk);
        static readonly string[] VideoModeTipsRu = { "Камера сама выбирает режим", "Просить у камеры 320 × 240", "Просить у камеры 640 × 480", "Просить у камеры 1280 × 720" };
        static readonly string[] VideoModeTipsEn = { "The camera picks the mode itself", "Ask the camera for 320 × 240", "Ask the camera for 640 × 480", "Ask the camera for 1280 × 720" };
        static readonly string[] VideoModeTipsUk = { "Камера сама обирає режим", "Просити в камери 320 × 240", "Просити в камери 640 × 480", "Просити в камери 1280 × 720" };
        static string[] VideoModeTips => L.A(VideoModeTipsRu, VideoModeTipsEn, VideoModeTipsUk);
        static string Edited => L.T("изменено", "changed", "змінено");
        string estimateText = "";
        // estimateLanguage: the text is rebuilt when the menu language changes too.
        int estimateKbps = -1, estimateMax = -1, estimateLanguage = -1;

        void DrawVideo()
        {
            var current = CurrentVideo();
            var v = draft.Value(current);
            Notice(L.T("Эти настройки применяются кнопкой «Применить». У других ваша камера замрёт на 1–2 секунды.", "These settings take effect when you press “Apply”. For others, your camera will freeze for 1–2 seconds.", "Ці налаштування застосовуються кнопкою «Застосувати». В інших ваша камера завмре на 1–2 секунди."), Tone.Info);
            if (s.Preset.Value == QualityPreset.Auto)
            {
                Gap(8);
                TextBlock(L.T("Сейчас качество «Авто»: размер, кадры и сжатие ниже подобраны автоматически. Если изменить их, качество станет «Своё».", "Quality is on “Auto” right now: the size, frame rate and compression below are picked automatically. If you change them, quality switches to “Custom”.", "Зараз якість «Авто»: розмір, кадри та стиснення нижче підібрано автоматично. Якщо їх змінити, якість стане «Своє»."), t.Helper, Theme.Muted);
            }
            Gap(16);

            int pick = SegmentRow(L.T("Размер картинки", "Picture size", "Розмір картинки"), v.Size != current.Size ? Edited : L.T("пикселей, квадрат", "pixels, square", "пікселів, квадрат"), VideoSizeLabels, VideoDraft.IndexOf(VideoDraft.Sizes, v.Size), null, null, v.Size != current.Size ? Tone.Info : Tone.Neutral);
            if (pick >= 0) draft.SetSize(VideoDraft.Sizes[pick], current);
            pick = SegmentRow(L.T("Кадров в секунду", "Frames per second", "Кадрів на секунду"), v.Fps != current.Fps ? Edited : null, VideoRateLabels, VideoDraft.IndexOf(VideoDraft.Rates, v.Fps), null, null, Tone.Info);
            if (pick >= 0) draft.SetFps(VideoDraft.Rates[pick], current);
            pick = SegmentRow(L.T("Качество сжатия", "Compression quality", "Якість стиснення"), v.Kbps != current.Kbps ? Edited : null, VideoBitrateLabels, VideoDraft.IndexOf(VideoDraft.Bitrates, v.Kbps), null, VideoBitrateTips, Tone.Info, t.SmallBold);
            if (pick >= 0) draft.SetKbps(VideoDraft.Bitrates[pick], current);

            int max = s.MaxRemote.Value;
            if (estimateKbps != v.Kbps || estimateMax != max || estimateLanguage != L.Version)
            {
                estimateKbps = v.Kbps; estimateMax = max; estimateLanguage = L.Version;
                estimateText = L.T("Отправка ≈ ", "Sending ≈ ", "Надсилання ≈ ") + Strings.Decimal(v.Kbps / 1000.0, 2)
                    + L.T(" Мбит/с. Если у всех так же, приём при ", " Mbps. If everyone uses the same, receiving with ", " Мбіт/с. Якщо в усіх так само, приймання на ")
                    + Strings.Int(max) + " " + L.Plural(max, "камере", "камерах", "камерах", "camera", "cameras", "камеру", "камери", "камер")
                    + L.T(" — до ", " takes up to ", " — до ") + Strings.Decimal(v.Kbps * max / 1000.0, 1) + L.T(" Мбит/с.", " Mbps.", " Мбіт/с.");
            }
            Gap(-6);
            TextBlock(estimateText, t.Helper, Theme.Muted);
            Gap(16);

            pick = SegmentRow(L.T("Режим камеры", "Camera mode", "Режим камери"), v.Mode != current.Mode ? Edited : null, VideoModeLabels, v.Mode,
                L.T("«Авто» — камера сама выбирает режим. Для виртуальных камер (OBS) оставьте «Авто».", "“Auto” lets the camera pick the mode itself. For virtual cameras (OBS), keep “Auto”.", "«Авто» — камера сама обирає режим. Для віртуальних камер (OBS) залиште «Авто»."), VideoModeTips, Tone.Info, t.SmallBold);
            if (pick >= 0) draft.SetMode(pick, current);

            if (SwitchRow(v.Mirror != current.Mirror ? L.T("Отражать как в зеркале (изменено)", "Mirror the picture (changed)", "Відображати як у дзеркалі (змінено)") : L.T("Отражать как в зеркале", "Mirror the picture", "Відображати як у дзеркалі"), L.T("Так вас увидят все: надписи на одежде будут зеркальными.", "This is how everyone sees you: text on your clothes will be mirrored.", "Так вас побачать усі: написи на одязі будуть дзеркальними."), v.Mirror, 301))
                draft.SetMirror(!v.Mirror, current);
            if (SwitchRow(v.Flip != current.Flip ? L.T("Перевернуть вверх ногами (изменено)", "Flip upside down (changed)", "Перевернути догори ногами (змінено)") : L.T("Перевернуть вверх ногами", "Flip upside down", "Перевернути догори ногами"), L.T("Только если картинка пришла перевёрнутой.", "Only if the picture arrives upside down.", "Лише якщо картинка надходить перевернутою."), v.Flip, 302))
                draft.SetFlip(!v.Flip, current);
            if (SwitchRow(v.Fallback != current.Fallback ? L.T("Если камера не работает — попробовать другую (изменено)", "If the camera doesn't work, try another one (changed)", "Якщо камера не працює — спробувати іншу (змінено)") : L.T("Если камера не работает — попробовать другую", "If the camera doesn't work, try another one", "Якщо камера не працює — спробувати іншу"),
                L.T("Может переключиться, например, с OBS на обычную веб-камеру.", "It may switch, for example, from OBS to a regular webcam.", "Може перемкнутися, наприклад, з OBS на звичайну вебкамеру."), v.Fallback, 303))
                draft.SetFallback(!v.Fallback, current);
        }
    }
}
