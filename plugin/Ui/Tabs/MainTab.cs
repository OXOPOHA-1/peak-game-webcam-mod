using System;
using UnityEngine;
using PeakWebcam.Media;
using PeakWebcam.Ui;

namespace PeakWebcam
{
    // "Main" tab: camera source, quality preset, the two sharing switches and billboard size.
    public sealed partial class SettingsDrawer
    {
        static string AutoDevice => L.T("Авто — сначала обычная камера, потом виртуальная", "Auto — a regular camera first, then a virtual one", "Авто — спершу звичайна камера, потім віртуальна");
        static string ObsHelper => L.T("OBS: нажмите в OBS «Запустить виртуальную камеру», иначе будет чёрный экран.",
            "OBS: click “Start Virtual Camera” in OBS, or you'll get a black screen.",
            "OBS: натисніть в OBS «Запустити віртуальну камеру», інакше буде чорний екран.");
        static string VirtualTag => L.T("виртуальная", "virtual", "віртуальна");
        static readonly string[] QualityLabelsRu = { "Авто", "Качество", "Группа", "Слабый интернет" };
        static readonly string[] QualityLabelsEn = { "Auto", "Quality", "Group", "Slow internet" };
        static readonly string[] QualityLabelsUk = { "Авто", "Якість", "Група", "Слабкий інтернет" };
        static string[] QualityLabels => L.A(QualityLabelsRu, QualityLabelsEn, QualityLabelsUk);
        static readonly QualityPreset[] QualityOrder = { QualityPreset.Auto, QualityPreset.Quality, QualityPreset.Group, QualityPreset.LowBandwidth };
        static readonly string[] QualityTipsRu =
        {
            "Подбирается само по числу зрителей. Меняется не чаще раза в 2 минуты.",
            "360 × 360, 15 кадров/с, 450 кбит/с",
            "240 × 240, 10 кадров/с, 150 кбит/с",
            "160 × 160, 10 кадров/с, 120 кбит/с"
        };
        static readonly string[] QualityTipsEn =
        {
            "Picked automatically based on how many people are watching you. Changes no more than once every 2 minutes.",
            "360 × 360, 15 fps, 450 kbps",
            "240 × 240, 10 fps, 150 kbps",
            "160 × 160, 10 fps, 120 kbps"
        };
        static readonly string[] QualityTipsUk =
        {
            "Підбирається автоматично за кількістю глядачів. Змінюється не частіше ніж раз на 2 хвилини.",
            "360 × 360, 15 кадрів/с, 450 кбіт/с",
            "240 × 240, 10 кадрів/с, 150 кбіт/с",
            "160 × 160, 10 кадрів/с, 120 кбіт/с"
        };
        static string[] QualityTips => L.A(QualityTipsRu, QualityTipsEn, QualityTipsUk);
        static readonly string[] SizeLabelsRu = { "Маленький 0,7", "Обычный 0,95", "Крупный 1,3", "Огромный 1,8" };
        static readonly string[] SizeLabelsEn = { "Small 0.7", "Normal 0.95", "Large 1.3", "Huge 1.8" };
        static readonly string[] SizeLabelsUk = { "Малий 0,7", "Звичайний 0,95", "Великий 1,3", "Величезний 1,8" };
        static string[] SizeLabels => L.A(SizeLabelsRu, SizeLabelsEn, SizeLabelsUk);
        static readonly float[] SizeValues = { .7f, .95f, 1.3f, 1.8f };
        static readonly string[] PreviewButtonsRu = { "Проверить камеру (без эфира)", "Остановить проверку" };
        static readonly string[] PreviewButtonsEn = { "Test camera (not live)", "Stop test" };
        static readonly string[] PreviewButtonsUk = { "Перевірити камеру (без етеру)", "Зупинити перевірку" };
        static string[] PreviewButtons => L.A(PreviewButtonsRu, PreviewButtonsEn, PreviewButtonsUk);

        bool dropdownOpen, showRawError, previewOnly;
        CameraDevice[] deviceSource;
        int deviceIndex = -1;
        string[] deviceLabels = new string[0];
        string selectedDevice = AutoDevice, missingDevice = "", enumError = "", qualityHelper = "", qualityChip = "", qualityChipText = "", sizeNote = "", rawErrorShown = "";
        bool hasObs, selectedVirtual, refreshingDevices;

        void RefreshMain(CameraStatus cam)
        {
            CameraDevice[] devices = null; string enumRaw = "";
            try { devices = model.Devices; refreshingDevices = model.RefreshingDevices; enumRaw = model.EnumerationError; previewOnly = model.PreviewOnly; }
            catch (Exception ex) { Fail("devices", ex); }
            devices = devices ?? new CameraDevice[0];
            if (!ReferenceEquals(devices, deviceSource))
            {
                deviceSource = devices;
                deviceLabels = new string[devices.Length];
                hasObs = false;
                for (int i = 0; i < devices.Length; i++)
                {
                    string name = string.IsNullOrEmpty(devices[i].Name) ? L.T("Камера", "Camera", "Камера") : devices[i].Name;
                    int same = 1;
                    for (int j = 0; j < i; j++) if (devices[j].Name == devices[i].Name) same++;
                    deviceLabels[i] = same > 1 ? name + " (" + Strings.Int(same) + ")" : name;
                    if (name.IndexOf("OBS", StringComparison.OrdinalIgnoreCase) >= 0) hasObs = true;
                }
            }
            string saved = s.Device;
            selectedDevice = AutoDevice; selectedVirtual = false; missingDevice = ""; deviceIndex = -1;
            if (!string.IsNullOrEmpty(saved))
            {
                int index = FindDevice(saved);
                if (index >= 0)
                {
                    var found = devices[index]; deviceIndex = index;
                    selectedDevice = deviceLabels[index]; selectedVirtual = found.Virtual;
                    // Backfill the friendly name for 0.4.x configs that stored only the DirectShow id.
                    if (s.DeviceLabel.Value != found.Name) { s.DeviceLabel.Value = found.Name ?? ""; s.RequestSave(); }
                    // Self-heal an id that an older build saved and BepInEx collapsed (or one found only
                    // by its label): store the real id escape-safe. MediaRequest.Key compares ids
                    // canonically, so this does not restart the camera.
                    if (saved != found.Id && saved != found.Name && !string.IsNullOrEmpty(found.Id)) { s.Device = found.Id; s.RequestSave(); }
                }
                else
                {
                    string label = s.DeviceLabel.Value;
                    selectedDevice = string.IsNullOrEmpty(label) ? L.T("Сохранённая камера (не найдена)", "Saved camera (not found)", "Збережена камера (не знайдено)") : label + L.T(" (не найдена)", " (not found)", " (не знайдено)");
                    if (devices.Length > 0 && !refreshingDevices)
                        missingDevice = string.IsNullOrEmpty(label)
                            ? L.T("Сохранённая камера не найдена. Подключите её или выберите другую.", "The saved camera wasn't found. Plug it in or pick another one.", "Збережену камеру не знайдено. Підключіть її або виберіть іншу.")
                            : L.T("Сохранённая камера «", "The saved camera “", "Збережену камеру «") + label
                                + L.T("» не найдена. Подключите её или выберите другую.", "” wasn't found. Plug it in or pick another one.", "» не знайдено. Підключіть її або виберіть іншу.");
                }
            }
            enumError = string.IsNullOrEmpty(enumRaw) ? "" : L.T("Список камер не получен: ", "Couldn't get the camera list: ", "Не вдалося отримати список камер: ") + Strings.TranslateError(enumRaw);
            rawErrorShown = rawError.Length == 0 ? "" : L.T("Текст ошибки: ", "Error text: ", "Текст помилки: ") + (rawError.Length > 600 ? rawError.Substring(0, 600) + "…" : rawError);

            var preset = s.Preset.Value;
            qualityChip = ""; qualityChipText = "";
            switch (preset)
            {
                case QualityPreset.Auto:
                    QualityPreset tier = QualityPreset.Standard;
                    try { tier = model.ActiveTier; } catch { }
                    qualityHelper = L.T("Подбирается само по числу зрителей. Сейчас: «", "Picked automatically based on how many people are watching you. Now: “", "Підбирається автоматично за кількістю глядачів. Зараз: «") + Strings.TierName(tier)
                        + L.T("», вас смотрят ", "”, viewers: ", "», вас бачать ") + Strings.Int(viewers) + ".";
                    break;
                case QualityPreset.Quality: qualityHelper = L.T("Чёткая картинка для компании до 3–4 человек.", "A sharp picture for a group of up to 3–4 people.", "Чітка картинка для компанії до 3–4 людей."); break;
                case QualityPreset.Group: qualityHelper = L.T("Для большой компании: меньше нагрузки на интернет и компьютер.", "For a big group: lighter on your internet and PC.", "Для великої компанії: менше навантаження на інтернет і комп'ютер."); break;
                case QualityPreset.LowBandwidth: qualityHelper = L.T("Если камеры часто замирают или интернет медленный.", "For when cameras often freeze or your internet is slow.", "Якщо камери часто завмирають або інтернет повільний."); break;
                default:
                    var v = CurrentVideo();
                    qualityChip = preset == QualityPreset.Standard ? L.T("СТАНДАРТ", "STANDARD", "СТАНДАРТ") : L.T("СВОЁ", "CUSTOM", "СВОЄ");
                    qualityChipText = Strings.Int(v.Size) + " × " + Strings.Int(v.Size) + " · " + Strings.FramesPerSecond(v.Fps) + " · " + Strings.Int(v.Kbps) + L.T(" кбит/с", " kbps", " кбіт/с");
                    qualityHelper = preset == QualityPreset.Standard
                        ? L.T("Обычное качество из прошлой версии мода.", "The usual quality from the previous version of the mod.", "Звичайна якість із попередньої версії мода.")
                        : L.T("Настроено вручную во вкладке «Видео».", "Set by hand on the “Video” tab.", "Налаштовано вручну на вкладці «Відео».");
                    break;
            }
            sizeNote = SizeIndex() < 0 ? L.T("Сейчас ", "Now ", "Зараз ") + Strings.Decimal(s.DisplaySize.Value, 2) + L.T(" м — точнее во вкладке «Вид».", " m — fine-tune it on the “View” tab.", " м — точніше на вкладці «Вигляд».") : "";
        }

        static int QualityIndex(QualityPreset preset)
        {
            for (int i = 0; i < QualityOrder.Length; i++) if (QualityOrder[i] == preset) return i;
            return -1;
        }

        int FindDevice(string saved)
        {
            if (deviceSource == null) return -1;
            for (int i = 0; i < deviceSource.Length; i++) if (CameraCatalog.Matches(deviceSource[i], saved)) return i;
            // A replugged USB camera can get a new instance id: fall back to the saved friendly name.
            string label = s.DeviceLabel.Value;
            if (!string.IsNullOrEmpty(label)) for (int i = 0; i < deviceSource.Length; i++) if (deviceSource[i].Name == label) return i;
            return -1;
        }

        int SizeIndex()
        {
            for (int i = 0; i < SizeValues.Length; i++) if (Mathf.Abs(s.DisplaySize.Value - SizeValues[i]) < .005f) return i;
            return -1;
        }

        void OpenDeviceList()
        {
            dropdownOpen = true;
            if (MediaClock.Now - lastDeviceRefresh > 30) RefreshDevices();
        }

        void ChooseDevice(string id, string name)
        {
            dropdownOpen = false;
            if (s.Device == id) return;
            s.Device = id; s.DeviceLabel.Value = name ?? "";
            s.Flush();
            SafeApplyVideo();
            nextRefresh = 0;
        }

        void DrawMain(double now)
        {
            var e = Event.current;
            bool mouseDown = e.type == EventType.MouseDown;
            bool insideList = false;

            Section(L.T("КАМЕРА", "CAMERA", "КАМЕРА"), true);
            if (showRawError && rawErrorShown.Length > 0)
            {
                var note = Notice(rawErrorShown, Tone.Bad, t.Px(40));
                string hide = L.T("Скрыть", "Hide", "Сховати");
                if (ui.Button(new Rect(note.xMax - t.Px(12) - ui.ButtonWidth(hide), note.yMax - t.Px(40), ui.ButtonWidth(hide), t.Px(30)), hide, ButtonKind.Secondary)) showRawError = false;
                Gap(12);
            }
            t.Label(Row(t.Px(24)), L.T("Источник видео", "Video source", "Джерело відео"), t.Body, Theme.Text);
            Gap(6);
            var field = Row(t.Px(40));
            if (mouseDown && ui.Hit(field)) insideList = true;
            bool hover = ui.Hover(field);
            t.Fill(field, t.Px(8), hover ? Theme.HoverFill : Theme.Surface2);
            t.Stroke(field, t.Px(8), dropdownOpen ? Theme.Muted : Theme.Border);
            float tagW = selectedVirtual ? ui.ChipWidth(VirtualTag) : 0;
            t.Label(new Rect(field.x + t.Px(12), field.y, field.width - t.Px(48) - tagW, field.height), selectedDevice, t.Body, Theme.Text);
            if (selectedVirtual) ui.Chip(new Rect(field.xMax - t.Px(36) - tagW, field.y + (field.height - t.Px(22)) * .5f, tagW, t.Px(22)), VirtualTag, Theme.Info, true);
            t.Label(new Rect(field.xMax - t.Px(28), field.y, t.Px(20), field.height), dropdownOpen ? "▲" : "▼", t.Small, Theme.Muted);
            ui.Tip(field, L.T("Выберите камеру. «Авто» — сначала обычная веб-камера, потом виртуальная (OBS).",
                "Pick a camera. “Auto” tries a regular webcam first, then a virtual one (OBS).",
                "Виберіть камеру. «Авто» — спершу звичайна вебкамера, потім віртуальна (OBS)."));
            if (ui.Clicked(field)) { if (dropdownOpen) dropdownOpen = false; else OpenDeviceList(); }

            if (dropdownOpen)
            {
                Gap(4);
                float item = t.Px(40), inset = t.Px(4);
                int count = deviceLabels.Length + 1 + (deviceLabels.Length == 0 ? 1 : 0);
                var list = Row(item * count + inset * 2);
                if (mouseDown && ui.Hit(list)) insideList = true;
                t.Fill(list, t.Px(10), Theme.Surface);
                t.Stroke(list, t.Px(10), Theme.Border);
                float y = list.y + inset;
                if (DeviceItem(new Rect(list.x + inset, y, list.width - inset * 2, item), AutoDevice, false, string.IsNullOrEmpty(s.DeviceName.Value)))
                    ChooseDevice("", "");
                y += item;
                for (int i = 0; i < deviceLabels.Length && deviceSource != null && i < deviceSource.Length; i++, y += item)
                {
                    var d = deviceSource[i];
                    bool chosen = deviceIndex == i;
                    if (DeviceItem(new Rect(list.x + inset, y, list.width - inset * 2, item), deviceLabels[i], d.Virtual, chosen)) ChooseDevice(d.Id, d.Name);
                }
                if (deviceLabels.Length == 0)
                    t.Label(new Rect(list.x + t.Px(16), y, list.width - t.Px(32), item), refreshingDevices ? L.T("Ищем камеры…", "Looking for cameras…", "Шукаємо камери…")
                        : L.T("Камеры не найдены — нажмите «Обновить список».", "No cameras found — click “Refresh list”.", "Камер не знайдено — натисніть «Оновити список»."), t.Body, Theme.Dim);
            }
            if (dropdownOpen && mouseDown && !insideList) dropdownOpen = false;

            Gap(10);
            if (missingDevice.Length > 0) { Notice(missingDevice, Tone.Warn); Gap(8); }
            if (enumError.Length > 0) { Notice(enumError, Tone.Warn); Gap(8); }
            if (hasObs) { TextBlock(ObsHelper, t.Helper, Theme.Muted); Gap(10); }

            var buttons = Row(t.Px(36));
            string refresh = refreshingDevices ? L.T("Ищем камеры…", "Looking for cameras…", "Шукаємо камери…") : L.T("Обновить список", "Refresh list", "Оновити список");
            float w1 = ui.ButtonWidth(refresh), w2 = ui.ButtonWidth(PreviewButtons[previewOnly ? 1 : 0]);
            if (ui.Button(new Rect(buttons.x, buttons.y, w1, buttons.height), refresh, ButtonKind.Secondary, !refreshingDevices,
                L.T("Найти камеры заново (например, после запуска OBS)", "Look for cameras again (for example, after starting OBS)", "Знайти камери ще раз (наприклад, після запуску OBS)")))
                RefreshDevices();
            if (w1 + t.Px(8) + w2 > cw) { Gap(8); buttons = Row(t.Px(36)); w1 = -t.Px(8); }
            if (ui.Button(new Rect(buttons.x + w1 + t.Px(8), buttons.y, w2, buttons.height), PreviewButtons[previewOnly ? 1 : 0], ButtonKind.Secondary, true,
                L.T("Камера включится только для вас — проверить свет и ракурс перед эфиром. Проверка закончится, когда вы закроете меню.",
                    "The camera turns on just for you, so you can check the lighting and angle before going live. The test ends when you close the menu.",
                    "Камера ввімкнеться лише для вас — щоб перевірити світло й ракурс перед етером. Перевірка завершиться, коли ви закриєте меню.")))
            {
                try { model.PreviewOnly = !previewOnly; previewOnly = !previewOnly; } catch (Exception ex) { Fail("preview only", ex); }
                nextRefresh = 0;
            }

            Section(L.T("КАЧЕСТВО", "QUALITY", "ЯКІСТЬ"));
            if (s.RecommendAuto.Value && s.Preset.Value != QualityPreset.Auto)
            {
                var note = Notice(L.T("Рекомендуем «Авто»: качество само подстроится под число зрителей.", "We recommend “Auto”: quality adjusts itself to the number of viewers.", "Радимо «Авто»: якість сама підлаштується під кількість глядачів."), Tone.Info, t.Px(42));
                string autoOn = L.T("Включить «Авто»", "Turn on “Auto”", "Увімкнути «Авто»"), notNow = L.T("Не сейчас", "Not now", "Не зараз");
                float bw1 = ui.ButtonWidth(autoOn), bw2 = ui.ButtonWidth(notNow);
                var b1 = new Rect(note.x + t.Px(16), note.yMax - t.Px(42), bw1, t.Px(30));
                if (ui.Button(b1, autoOn, ButtonKind.Primary)) ChoosePreset(QualityPreset.Auto);
                if (ui.Button(new Rect(b1.xMax + t.Px(8), b1.y, bw2, b1.height), notNow, ButtonKind.Ghost)) { s.RecommendAuto.Value = false; s.RequestSave(); }
                Gap(10);
            }
            int selected = QualityIndex(s.Preset.Value);
            int clicked = ui.Segmented(Row(t.Px(34)), QualityLabels, QualityLabels.Length, selected, QualityTips);
            if (clicked >= 0) ChoosePreset(QualityOrder[clicked]);
            if (qualityChip.Length > 0)
            {
                Gap(8);
                var line = Row(t.Px(24));
                float chipW = ui.ChipWidth(qualityChip);
                ui.Chip(new Rect(line.x, line.y + t.Px(1), chipW, t.Px(22)), qualityChip, Theme.Muted, true);
                t.Label(new Rect(line.x + chipW + t.Px(8), line.y, line.width - chipW - t.Px(8), line.height), qualityChipText, t.Small, Theme.Muted);
            }
            Gap(6);
            TextBlock(qualityHelper, t.Helper, Theme.Muted);
            Gap(2);
            TextBlock(L.T("Смена качества — у других ваша камера замрёт на 1–2 с.", "Changing the quality freezes your camera for others for 1–2 s.", "Зміна якості — в інших ваша камера завмре на 1–2 с."), t.Helper, Theme.Dim);
            if (s.Preset.Value == QualityPreset.LowBandwidth && s.MaxRemote.Value > 8)
            {
                Gap(8);
                string fewer = L.T("Также показывать не больше 8 камер", "Also show no more than 8 cameras", "Також показувати не більше 8 камер");
                if (ui.Button(new Rect(cx, Row(t.Px(32)).y, ui.ButtonWidth(fewer), t.Px(32)), fewer, ButtonKind.Secondary, true,
                    L.T("Меньше камер одновременно — меньше нагрузка на интернет", "Fewer cameras at once means less load on your internet", "Менше камер одночасно — менше навантаження на інтернет")))
                {
                    s.MaxRemote.Value = 8; s.RequestSave();
                    Toasts.Show(L.T("Показываем не больше 8 камер", "Showing no more than 8 cameras", "Показуємо не більше 8 камер"), ToastKind.Ok);
                }
            }

            Section(L.T("ПОКАЗ", "SHOW & SHARE", "ПОКАЗ"));
            if (SwitchRow(L.T("Показывать камеры других игроков", "Show other players' cameras", "Показувати камери інших гравців"),
                L.T("Можно выключить, чтобы разгрузить интернет.", "Turn this off to ease the load on your internet.", "Можна вимкнути, щоб розвантажити інтернет."), s.Receive.Value, 101))
            { s.Receive.Value = !s.Receive.Value; s.RequestSave(); nextRefresh = 0; }
            if (SwitchRow(L.T("Делиться своей камерой", "Share my camera", "Ділитися своєю камерою"),
                L.T("Выключите, если хотите видеть других, но не показывать себя.", "Turn this off to see others without showing yourself.", "Вимкніть, якщо хочете бачити інших, але не показувати себе."), s.Broadcast.Value, 102))
            { s.Broadcast.Value = !s.Broadcast.Value; s.RequestSave(); nextRefresh = 0; }

            Section(L.T("РАЗМЕР КАМЕР НАД ГОЛОВАМИ", "CAMERA SIZE ABOVE HEADS", "РОЗМІР КАМЕР НАД ГОЛОВАМИ"));
            int size = ui.Segmented(Row(t.Px(34)), SizeLabels, SizeLabels.Length, SizeIndex());
            if (size >= 0) { s.DisplaySize.Value = SizeValues[size]; s.RequestSave(); nextRefresh = 0; }
            Gap(6);
            TextBlock(L.T("Зрители стрима видят камеры так же, как вы. Для стрима обычно лучше «Крупный».",
                "Your stream viewers see the cameras the same way you do. “Large” usually works best for streaming.",
                "Глядачі стриму бачать камери так само, як ви. Для стриму зазвичай краще «Великий»."), t.Helper, Theme.Muted);
            if (sizeNote.Length > 0) TextBlock(sizeNote, t.Helper, Theme.Dim);
        }

        bool DeviceItem(Rect r, string label, bool isVirtual, bool selected)
        {
            bool hover = ui.Hover(r);
            if (hover) t.Fill(r, t.Px(8), Theme.HoverFill);
            if (selected) t.Fill(new Rect(r.x + t.Px(4), r.y + t.Px(10), Mathf.Max(2, t.Px(3)), r.height - t.Px(20)), t.Px(2), Theme.Accent);
            float tagW = isVirtual ? ui.ChipWidth(VirtualTag) : 0;
            t.Label(new Rect(r.x + t.Px(16), r.y, r.width - t.Px(28) - tagW, r.height), label, selected ? t.BodyBold : t.Body, Theme.Text);
            if (isVirtual) ui.Chip(new Rect(r.xMax - t.Px(10) - tagW, r.y + (r.height - t.Px(22)) * .5f, tagW, t.Px(22)), VirtualTag, Theme.Info, true);
            return ui.Clicked(r);
        }
    }
}
