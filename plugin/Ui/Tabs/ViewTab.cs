using System;
using UnityEngine;
using PeakWebcam.Ui;

namespace PeakWebcam
{
    // "View" tab: billboard look and range, HUD pill and toasts, menu placement, inspect view.
    // Everything here applies instantly; sliders save on release.
    public sealed partial class SettingsDrawer
    {
        static readonly string[] ShapeLabelsRu = { "Круг", "Квадрат" };
        static readonly string[] ShapeLabelsEn = { "Circle", "Square" };
        static readonly string[] ShapeLabelsUk = { "Коло", "Квадрат" };
        static string[] ShapeLabels => L.A(ShapeLabelsRu, ShapeLabelsEn, ShapeLabelsUk);
        static readonly int[] MaxRemoteValues = { 4, 8, 12, 16, 24, 32 };
        static readonly string[] MaxRemoteLabels = { "4", "8", "12", "16", "24", "32" };
        static readonly string[] HudModeLabelsRu = { "Всегда", "При проблемах", "Никогда" };
        static readonly string[] HudModeLabelsEn = { "Always", "On problems", "Never" };
        static readonly string[] HudModeLabelsUk = { "Завжди", "За проблем", "Ніколи" };
        static string[] HudModeLabels => L.A(HudModeLabelsRu, HudModeLabelsEn, HudModeLabelsUk);
        static readonly HudMode[] HudModes = { HudMode.Always, HudMode.Problems, HudMode.Off };
        static readonly string[] HudModeTipsRu =
        {
            "Значок виден всегда", "Только если камера выключена при игроках с модом, ошибка или камеры замирают", "Значок не показывается"
        };
        static readonly string[] HudModeTipsEn =
        {
            "The status icon is always visible", "Only when your camera is off with mod players around, there's an error, or cameras are freezing", "The status icon is never shown"
        };
        static readonly string[] HudModeTipsUk =
        {
            "Значок видно завжди", "Лише якщо камеру вимкнено, коли поруч гравці з модом, сталася помилка або камери завмирають", "Значок не показується"
        };
        static string[] HudModeTips => L.A(HudModeTipsRu, HudModeTipsEn, HudModeTipsUk);
        static readonly string[] CornerLabelsRu = { "Справа сверху", "Слева сверху", "Справа снизу", "Слева снизу" };
        static readonly string[] CornerLabelsEn = { "Top right", "Top left", "Bottom right", "Bottom left" };
        static readonly string[] CornerLabelsUk = { "Справа вгорі", "Зліва вгорі", "Справа внизу", "Зліва внизу" };
        static string[] CornerLabels => L.A(CornerLabelsRu, CornerLabelsEn, CornerLabelsUk);
        // Order of the UiLanguage enum: Auto, English, Russian, Ukrainian.
        static readonly string[] LanguageLabelsRu = { "Авто", "English", "Русский", "Українська" };
        static readonly string[] LanguageLabelsEn = { "Auto", "English", "Русский", "Українська" };
        static readonly string[] LanguageLabelsUk = { "Авто", "English", "Русский", "Українська" };
        static readonly string[] ScaleLabels = { "90 %", "100 %", "115 %", "130 %" };
        string maxRemoteNote, inspectHelper = "";
        int maxRemoteNoteFor = -1, maxRemoteNoteLanguage = -1;

        void DrawView()
        {
            Section(L.T("КАМЕРЫ НАД ГОЛОВАМИ", "CAMERAS ABOVE HEADS", "КАМЕРИ НАД ГОЛОВАМИ"), true);
            var head = Row(t.Px(34));
            t.Label(new Rect(head.x, head.y, head.width * .4f, head.height), L.T("Форма", "Shape", "Форма"), t.Body, Theme.Text);
            float segW = Mathf.Min(t.Px(260), head.width * .55f);
            int shape = ui.Segmented(new Rect(head.xMax - segW, head.y, segW, head.height), ShapeLabels, 2, s.Shape.Value == DisplayShape.Circle ? 0 : 1);
            if (shape >= 0) { s.Shape.Value = shape == 0 ? DisplayShape.Circle : DisplayShape.Square; s.RequestSave(); }
            Gap(16);
            SliderRow(0, L.T("Размер над головой", "Size above head", "Розмір над головою"), s.DisplaySize, .3f, 2.5f, .05f, 0);
            SliderRow(1, L.T("Высота над головой", "Height above head", "Висота над головою"), s.HeadGap, 0f, .6f, .02f, 1);
            SliderRow(2, L.T("Дальность показа", "View distance", "Дальність показу"), s.MaxDisplayDistance, 5f, 400f, 5f, 2,
                L.T("Камеры игроков дальше не загружаются. Уже показанная камера не исчезает сразу — ещё 10 секунд.", "Cameras of players farther away aren't loaded. A camera already on screen doesn't vanish right away — it stays for 10 more seconds.", "Камери гравців, які далі, не завантажуються. Камера, яку вже показано, зникає не одразу — ще 10 секунд залишається."));

            int max = s.MaxRemote.Value, maxIndex = Array.IndexOf(MaxRemoteValues, max);
            if (maxIndex < 0 && (maxRemoteNoteFor != max || maxRemoteNoteLanguage != L.Version))
            { maxRemoteNoteFor = max; maxRemoteNoteLanguage = L.Version; maxRemoteNote = L.T("сейчас ", "now ", "зараз ") + Strings.Int(max); }
            int pick = SegmentRow(L.T("Сколько камер показывать одновременно", "How many cameras to show at once", "Скільки камер показувати одночасно"), maxIndex < 0 ? maxRemoteNote : null, MaxRemoteLabels, maxIndex,
                L.T("Больше камер — больше нагрузка на интернет и компьютер.", "More cameras mean more load on your internet and PC.", "Більше камер — більше навантаження на інтернет і комп'ютер."));
            if (pick >= 0) { s.MaxRemote.Value = MaxRemoteValues[pick]; s.RequestSave(); }

            if (SwitchRow(L.T("Видеть себя в зеркалах и фотобудке", "See yourself in mirrors and the photo booth", "Бачити себе в дзеркалах і фотобудці"), L.T("От первого лица своя камера не видна. Не включает камеру.", "In first person you can't see your own camera. Doesn't turn the camera on.", "Від першої особи своєї камери не видно. Камеру це не вмикає."), s.ShowSelf.Value, 201))
            { s.ShowSelf.Value = !s.ShowSelf.Value; s.RequestSave(); }
            if (SpeakingRingAvailable && SwitchRow(L.T("Подсвечивать говорящего", "Highlight who's talking", "Підсвічувати того, хто говорить"), L.T("Вокруг камеры появится зелёный ободок, когда игрок говорит.", "A green ring appears around the camera while the player is talking.", "Навколо камери з'являється зелений обідок, коли гравець говорить."), s.SpeakingRing.Value, 202))
            { s.SpeakingRing.Value = !s.SpeakingRing.Value; s.RequestSave(); }

            Section(L.T("ЗНАЧОК И УВЕДОМЛЕНИЯ", "STATUS ICON AND NOTIFICATIONS", "ЗНАЧОК І СПОВІЩЕННЯ"));
            int hudPick = SegmentRow(L.T("Значок на экране", "Status icon on screen", "Значок на екрані"), null, HudModeLabels, HudModeIndex(s.HudMode.Value),
                L.T("Маленький значок в углу: включена ли ваша камера и видят ли вас.", "A small icon in the corner: shows whether your camera is on and whether others see you.", "Маленький значок у кутку: чи ввімкнена ваша камера і чи бачать вас."), HudModeTips);
            if (hudPick >= 0) { s.HudMode.Value = HudModes[hudPick]; s.RequestSave(); nextHud = 0; }
            int corner = SegmentRow(L.T("Угол значка", "Icon corner", "Кут значка"), null, CornerLabels, (int)s.HudCorner.Value, null, null, Tone.Neutral, t.SmallBold);
            if (corner >= 0) { s.HudCorner.Value = (HudCorner)corner; s.RequestSave(); }
            if (SwitchRow(L.T("Короткие уведомления", "Short notifications", "Короткі сповіщення"), L.T("Сообщения вверху экрана. Ошибки камеры показываются всегда.", "Messages at the top of the screen. Camera errors are always shown.", "Повідомлення вгорі екрана. Помилки камери показуються завжди."), s.Toasts.Value, 203))
            { s.Toasts.Value = !s.Toasts.Value; Toasts.Enabled = s.Toasts.Value; s.RequestSave(); }

            Section(L.T("МЕНЮ", "MENU", "МЕНЮ"));
            // Native names, so the row is readable whatever language is active.
            int language = SegmentRow(L.T("Язык", "Language", "Мова"), null, L.A(LanguageLabelsRu, LanguageLabelsEn, LanguageLabelsUk), (int)s.Language.Value,
                L.T("«Авто» — тот же язык, что выбран в игре.", "Auto follows the language chosen in the game.", "«Авто» — та сама мова, що вибрана у грі."));
            if (language >= 0) { s.Language.Value = (UiLanguage)language; s.RequestSave(); LanguageSource.Apply(s, true); }
            var place = Row(t.Px(36));
            string centre = L.T("Вернуть в центр", "Back to centre", "Повернути в центр");
            float centreW = ui.ButtonWidth(centre);
            t.Label(new Rect(place.x, place.y, place.width - centreW - t.Px(12), place.height), L.T("Положение меню", "Menu position", "Розташування меню"), t.Body, Theme.Text);
            if (ui.Button(new Rect(place.xMax - centreW, place.y + t.Px(2), centreW, place.height - t.Px(4)), centre, ButtonKind.Secondary, s.MenuX.Value >= 0f))
            { s.MenuX.Value = -1f; s.MenuY.Value = -1f; s.RequestSave(); }
            Gap(6);
            TextBlock(L.T("Окно меню можно перетащить за заголовок — оно запомнит место.", "Drag the menu by its title; it remembers where you leave it.", "Вікно меню можна перетягнути за заголовок — воно запам'ятає місце."), t.Helper, Theme.Muted);
            Gap(14);
            int scaleIndex = NearestScale(s.MenuScale.Value);
            int scale = SegmentRow(L.T("Масштаб меню", "Menu scale", "Масштаб меню"), null, ScaleLabels, scaleIndex);
            if (scale >= 0) { s.MenuScale.Value = WebcamSettings.MenuScales[scale]; s.RequestSave(); }

            Section(L.T("ПРОВЕРКА", "CHECK", "ПЕРЕВІРКА"));
            string inspect = L.T("Посмотреть на себя со стороны", "See yourself in third person", "Подивитися на себе збоку");
            var button = Row(t.Px(36));
            bool active = false;
            try { active = model.InspectActive; } catch { }
            if (ui.Button(new Rect(button.x, button.y, ui.ButtonWidth(inspect), button.height), inspect, ButtonKind.Secondary, !active))
            {
                // The bottom-centre countdown pill (Hud.cs) is the feedback; no toast on top of it.
                try { model.ShowInspect(InspectView.DefaultSeconds); }
                catch (Exception ex) { Fail("inspect", ex); }
            }
            Gap(6);
            if (inspectKeyHelperVersion != keyVersion)
            {
                inspectKeyHelperVersion = keyVersion;
                inspectHelper = L.T("Камера на 10 секунд покажет вас со стороны (", "The camera shows you in third person for 10 seconds (", "Камера на 10 секунд покаже вас збоку (") + keyInspect
                    + L.T(" — то же самое без меню). Не сохраняется между запусками.", " does the same without the menu). Not kept between launches.", " — те саме без меню). Не зберігається між запусками.");
            }
            TextBlock(inspectHelper, t.Helper, Theme.Muted);
        }

        int inspectKeyHelperVersion = -1;

        // Manual lookups: enum Array.IndexOf can box on Mono.
        static int HudModeIndex(HudMode mode) => mode == HudMode.Always ? 0 : mode == HudMode.Problems ? 1 : 2;

        static int NearestScale(float value)
        {
            int best = 0;
            for (int i = 1; i < WebcamSettings.MenuScales.Length; i++)
                if (Math.Abs(WebcamSettings.MenuScales[i] - value) < Math.Abs(WebcamSettings.MenuScales[best] - value)) best = i;
            return best;
        }
    }
}
