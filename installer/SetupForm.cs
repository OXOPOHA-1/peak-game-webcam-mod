using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PeakWebcamSetup
{
    internal class SetupForm : Form
    {
        internal static string DirectorWarning {get{return Lang.T("Найден PEAK Director. Его установщик может снова заменить вебкамеры своей сборкой — после него сверьте код сборки в игре: F4 → Связь.","PEAK Director found. Its installer may replace the webcams with its own build again — afterwards, check the build code in the game: F4 → Connection.","Знайдено PEAK Director. Його інсталятор може знову замінити вебкамери своєю збіркою — після нього звірте код збірки в грі: F4 → Зв'язок.");}}
        private static readonly Color Back=Color.FromArgb(18,25,34),CardBack=Color.FromArgb(25,38,50),FieldBack=Color.FromArgb(31,43,55),
            Muted=Color.FromArgb(164,180,195),Soft=Color.FromArgb(196,214,225),Accent=Color.FromArgb(63,187,239),
            Ok=Color.FromArgb(94,224,158),Warn=Color.FromArgb(245,184,65),Bad=Color.FromArgb(245,132,132);
        private readonly IPackageSource package;
        private readonly SetupLog log;
        private readonly bool automated;
        private readonly float scale;
        private readonly Rectangle workArea;
        internal readonly ComboBox GameFolder=new ComboBox();
        internal readonly Button BrowseButton=new Button(),InstallButton=new Button(),FindButton=new Button(),UninstallButton=new Button(),CopyCodeButton=new Button();
        internal readonly Label StatusLabel=new Label(),StateLabel=new Label(),DirectorLabel=new Label(),CodeLabel=new Label();
        internal readonly LinkLabel DetailsToggle=new LinkLabel();
        internal readonly FlowLayoutPanel InfoCard=new FlowLayoutPanel(),ResultCard=new FlowLayoutPanel();
        private readonly Button cancelButton=new Button(),folderButton=new Button(),adminButton=new Button();
        private readonly SetupProgressBar progressBar=new SetupProgressBar();
        private readonly TextBox details=new TextBox();
        private readonly TableLayoutPanel root=new TableLayoutPanel();
        private readonly List<KeyValuePair<Label,int>> wrapped=new List<KeyValuePair<Label,int>>();
        private readonly System.Windows.Forms.Timer inspectTimer=new System.Windows.Forms.Timer();
        private CancellationTokenSource operation;
        private bool closeAfterWork,wrapping;
        private int inspectGeneration;
        // Replaceable by tests: the confirmation dialog and the clipboard.
        internal Func<string,bool> Confirm;
        internal Action<string> CopyText;
        internal bool Busy {get;private set;}
        internal bool LastSucceeded {get;private set;}
        internal Exception LastError {get;private set;}
        internal InstallResult Result {get;private set;}
        internal InstallResult Removal {get;private set;}
        internal InstalledState State {get;private set;}
        internal Task CurrentInstall {get;private set;}
        internal string LogPath {get{return log.FilePath;}}
        internal int ProgressValue {get{return progressBar.Value;}}
        internal string DetailsText {get{return details.Text;}}
        internal bool DetailsVisible {get{return details.Visible;}}
        internal Button CancelAction {get{return cancelButton;}}
        internal TableLayoutPanel Root {get{return root;}}
        internal SetupForm(IPackageSource package,SetupLog log,string initialPath,bool automated):this(package,log,initialPath,automated,0f,Rectangle.Empty){}
        // dpiScale/workArea let tests render the 125-200 % layouts on any machine; 0/Empty = this screen.
        internal SetupForm(IPackageSource package,SetupLog log,string initialPath,bool automated,float dpiScale,Rectangle workArea)
        {
            this.package=package;this.log=log;this.automated=automated;
            scale=dpiScale>0?dpiScale:SystemScale();
            this.workArea=workArea.IsEmpty?Screen.PrimaryScreen.WorkingArea:workArea;
            CurrentInstall=Task.FromResult(0);State=new InstalledState();
            Confirm=text=>MessageBox.Show(this,text,"PEAK Webcam",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)==DialogResult.Yes;
            CopyText=text=>Clipboard.SetText(text);
            Text=Lang.T("Установка PEAK Webcam ","PEAK Webcam Setup ","Встановлення PEAK Webcam ")+ReleaseInfo.Version;
            // Layout is scaled by hand (pixel fonts, S()), so WinForms must not scale it a second time.
            AutoScaleMode=AutoScaleMode.None;
            Font=UiFont(14f,FontStyle.Regular);BackColor=Back;ForeColor=Color.White;
            StartPosition=FormStartPosition.CenterScreen;
            try{Icon=Icon.ExtractAssociatedIcon(typeof(SetupForm).Assembly.Location);}catch{}
            BuildLayout();
            int width=Math.Min(S(780),this.workArea.Width-S(16)),height=Math.Min(S(600),this.workArea.Height-S(16));
            MinimumSize=new Size(Math.Min(S(620),width),Math.Min(S(470),height));
            ClientSize=new Size(width,height);
            if(automated){ShowInTaskbar=false;StartPosition=FormStartPosition.Manual;Location=new Point(-20000,-20000);}
            inspectTimer.Interval=250;
            inspectTimer.Tick+=async delegate {inspectTimer.Stop();await RefreshStateAsync();};
            GameFolder.TextChanged+=delegate {inspectTimer.Stop();inspectTimer.Start();};
            if(!String.IsNullOrEmpty(initialPath))GameFolder.Text=initialPath;
            Shown+=async delegate {UpdateWrap();if(!automated)await FindGamesAsync();};
            FormClosing+=OnClosing;
            InstallButton.Click+=async delegate {await BeginInstallAsync();};
            UninstallButton.Click+=async delegate {await BeginUninstallAsync();};
            BrowseButton.Click+=delegate {Browse();};
            FindButton.Click+=async delegate {await FindGamesAsync();};
            cancelButton.Click+=delegate {if(Busy)RequestCancel();else Close();};
            folderButton.Click+=delegate {if(Result!=null)OpenPath(Result.PluginPath);};
            adminButton.Click+=delegate {Elevate();};
            CopyCodeButton.Click+=delegate {CopyCode();};
            DetailsToggle.LinkClicked+=delegate {ToggleDetails();};
            AcceptButton=InstallButton;CancelButton=cancelButton;
        }
        protected override bool ShowWithoutActivation {get{return automated;}}
        protected override void Dispose(bool disposing){if(disposing)inspectTimer.Dispose();base.Dispose(disposing);}

        private static float SystemScale()
        {
            try{using(var g=Graphics.FromHwnd(IntPtr.Zero))return Math.Max(1f,g.DpiX/96f);}
            catch(Exception){return 1f;}
        }
        private int S(int pixels){return (int)Math.Round(pixels*scale);}
        private Font UiFont(float pixels,FontStyle style){return new Font("Segoe UI",pixels*scale,style,GraphicsUnit.Pixel);}

        private void BuildLayout()
        {
            root.Dock=DockStyle.Fill;root.Padding=new Padding(S(24),S(16),S(24),S(14));root.ColumnCount=1;root.BackColor=Back;root.AutoScroll=true;
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            Controls.Add(root);
            var header=Stack(Padding.Empty,Padding.Empty);
            header.Controls.Add(new Label{Text="PEAK WEBCAM",Font=UiFont(30f,FontStyle.Bold),ForeColor=Accent,AutoSize=true,Margin=Padding.Empty});
            header.Controls.Add(Wrap(new Label{Text=Lang.T("Версия ","Version ","Версія ")+ReleaseInfo.Version+Lang.T(" · сборка "," · build "," · збірка ")+ReleaseInfo.Build+Lang.T(" · установка мода для PEAK"," · mod setup for PEAK"," · встановлення мода для PEAK"),ForeColor=Muted,Margin=new Padding(S(2),0,0,0)},0));
            AddRow(header);
            AddRow(Wrap(new Label{Text=Lang.T("Папка игры — там, где лежит PEAK.exe","Game folder — the one with PEAK.exe","Тека гри — там, де лежить PEAK.exe"),Margin=new Padding(0,S(12),0,S(4))},0));

            var pathRow=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=3,RowCount=1,AutoSize=true,Margin=Padding.Empty};
            pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            GameFolder.Name="GameFolder";GameFolder.Anchor=AnchorStyles.Left|AnchorStyles.Right;GameFolder.Margin=new Padding(0,0,S(8),0);
            GameFolder.DropDownStyle=ComboBoxStyle.DropDown;GameFolder.BackColor=FieldBack;GameFolder.ForeColor=Color.White;
            Style(BrowseButton,Lang.T("Обзор…","Browse…","Огляд…"),false);BrowseButton.Name="BrowseGame";Style(FindButton,Lang.T("Найти игру","Find game","Знайти гру"),false);
            pathRow.Controls.Add(GameFolder,0,0);pathRow.Controls.Add(BrowseButton,1,0);pathRow.Controls.Add(FindButton,2,0);
            AddRow(pathRow);

            InfoCard.FlowDirection=FlowDirection.TopDown;InfoCard.WrapContents=false;InfoCard.AutoSize=true;InfoCard.Dock=DockStyle.Fill;
            InfoCard.BackColor=CardBack;InfoCard.Padding=new Padding(S(12),S(10),S(12),S(10));InfoCard.Margin=new Padding(0,S(12),0,0);
            int inset=InfoCard.Padding.Horizontal;
            InfoCard.Controls.Add(Wrap(new Label{Text=Lang.T("В комплекте: мод, BepInEx 5 и ffmpeg. Другие моды и настройки не трогаем.","Included: the mod, BepInEx 5 and ffmpeg. Other mods and settings stay untouched.","У комплекті: мод, BepInEx 5 і ffmpeg. Інші моди й налаштування не чіпаємо."),ForeColor=Soft,Margin=Padding.Empty},inset));
            StateLabel.Name="InstalledState";StateLabel.ForeColor=Soft;StateLabel.Margin=new Padding(0,S(6),0,0);StateLabel.Visible=false;
            InfoCard.Controls.Add(Wrap(StateLabel,inset));
            DirectorLabel.Name="DirectorWarning";DirectorLabel.Text=DirectorWarning;DirectorLabel.ForeColor=Warn;DirectorLabel.Margin=new Padding(0,S(6),0,0);DirectorLabel.Visible=false;
            InfoCard.Controls.Add(Wrap(DirectorLabel,inset));
            AddRow(InfoCard);

            StatusLabel.Name="InstallStatus";StatusLabel.Text=Lang.T("Выберите папку игры и нажмите «Установить».","Choose the game folder and click \"Install\".","Виберіть теку гри й натисніть «Встановити».");StatusLabel.Font=UiFont(15f,FontStyle.Bold);StatusLabel.Margin=new Padding(0,S(12),0,S(6));
            AddRow(Wrap(StatusLabel,0));
            progressBar.Height=S(8);progressBar.Anchor=AnchorStyles.Left|AnchorStyles.Right;progressBar.Margin=new Padding(0,0,0,S(4));
            AddRow(progressBar);

            ResultCard.FlowDirection=FlowDirection.TopDown;ResultCard.WrapContents=false;ResultCard.AutoSize=true;ResultCard.Dock=DockStyle.Fill;ResultCard.Visible=false;
            ResultCard.BackColor=CardBack;ResultCard.Padding=new Padding(S(12),S(10),S(12),S(10));ResultCard.Margin=new Padding(0,S(10),0,0);
            inset=ResultCard.Padding.Horizontal;
            ResultCard.Controls.Add(Wrap(new Label{Text=Lang.T("Что дальше:\r\n1. Запустите PEAK через Steam.\r\n2. Нажмите F4 — откроется меню вебкамер.\r\n3. Включите «Моя камера».","What's next:\r\n1. Start PEAK from Steam.\r\n2. Press F4 to open the webcam menu.\r\n3. Turn on \"My camera\".","Що далі:\r\n1. Запустіть PEAK через Steam.\r\n2. Натисніть F4 — відкриється меню вебкамер.\r\n3. Увімкніть «Моя камера»."),Margin=Padding.Empty},inset));
            CodeLabel.Name="BuildCode";CodeLabel.ForeColor=Soft;CodeLabel.Margin=new Padding(0,S(8),0,S(6));
            ResultCard.Controls.Add(Wrap(CodeLabel,inset));
            Style(CopyCodeButton,Lang.T("Скопировать код","Copy code","Скопіювати код"),false);CopyCodeButton.Margin=Padding.Empty;
            ResultCard.Controls.Add(CopyCodeButton);
            AddRow(ResultCard);

            details.Name="InstallDetails";details.Dock=DockStyle.Fill;details.Multiline=true;details.ReadOnly=true;details.ScrollBars=ScrollBars.Vertical;
            details.BackColor=Color.FromArgb(12,18,25);details.ForeColor=Color.FromArgb(182,201,217);details.BorderStyle=BorderStyle.FixedSingle;
            details.Font=new Font("Consolas",12f*scale,GraphicsUnit.Pixel);details.TabStop=false;details.Visible=false;details.Margin=new Padding(0,S(8),0,0);
            root.RowStyles.Add(new RowStyle(SizeType.Percent,100));root.Controls.Add(details,0,root.RowStyles.Count-1);

            var links=new FlowLayoutPanel{AutoSize=true,WrapContents=true,Dock=DockStyle.Fill,Margin=new Padding(0,S(6),0,0)};
            Link(DetailsToggle,Lang.T("Подробности ▸","Details ▸","Подробиці ▸"));
            var logLink=new LinkLabel();Link(logLink,Lang.T("Журнал установки","Setup log","Журнал встановлення"));
            logLink.LinkClicked+=delegate {OpenPath(log.FilePath);};
            links.Controls.Add(DetailsToggle);links.Controls.Add(logLink);
            AddRow(links);

            var buttons=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=2,RowCount=1,AutoSize=true,Margin=new Padding(0,S(6),0,0)};
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            Style(UninstallButton,Lang.T("Удалить мод","Remove mod","Видалити мод"),false);UninstallButton.Name="UninstallWebcam";UninstallButton.Enabled=false;UninstallButton.Margin=Padding.Empty;
            buttons.Controls.Add(UninstallButton,0,0);
            var right=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft,WrapContents=false,AutoSize=true,Margin=Padding.Empty};
            Style(cancelButton,Lang.T("Закрыть","Close","Закрити"),false);
            Style(InstallButton,Lang.T("Установить","Install","Встановити"),true);InstallButton.Name="InstallWebcam";
            Style(folderButton,Lang.T("Папка мода","Mod folder","Тека мода"),false);folderButton.Enabled=false;
            Style(adminButton,Lang.T("От администратора","Run as admin","Як адміністратор"),false);adminButton.Visible=false;
            right.Controls.Add(cancelButton);right.Controls.Add(InstallButton);right.Controls.Add(folderButton);right.Controls.Add(adminButton);
            buttons.Controls.Add(right,1,0);
            AddRow(buttons);
            AddRow(Wrap(new Label{Text=Lang.T("F4 — меню вебкамер     F3 — камера вкл/выкл     F5 — вид со стороны","F4 — webcam menu     F3 — camera on/off     F5 — third-person view","F4 — меню вебкамер     F3 — камера увімк./вимк.     F5 — вигляд збоку"),ForeColor=Muted,Font=UiFont(12f,FontStyle.Regular),Margin=new Padding(0,S(8),0,0)},0));
            root.Resize+=delegate {UpdateWrap();};
        }
        private void AddRow(Control control)
        {
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.Controls.Add(control,0,root.RowStyles.Count-1);
        }
        private static FlowLayoutPanel Stack(Padding padding,Padding margin)
        {return new FlowLayoutPanel{FlowDirection=FlowDirection.TopDown,WrapContents=false,AutoSize=true,Dock=DockStyle.Fill,Padding=padding,Margin=margin};}
        // Wrapped labels get a maximum width from the window, so long Russian text breaks into lines instead of
        // being cut off; inset is the horizontal space taken by the card around the label.
        private Label Wrap(Label label,int inset){label.AutoSize=true;wrapped.Add(new KeyValuePair<Label,int>(label,inset));return label;}
        private void UpdateWrap()
        {
            if(wrapping)return;wrapping=true;
            try
            {
                int width=root.ClientSize.Width-root.Padding.Horizontal;
                foreach(var pair in wrapped)pair.Key.MaximumSize=new Size(Math.Max(S(120),width-pair.Value-pair.Key.Margin.Horizontal),0);
            }
            finally{wrapping=false;}
        }
        private void Link(LinkLabel link,string text)
        {
            link.Text=text;link.AutoSize=true;link.LinkColor=Color.FromArgb(87,195,237);link.ActiveLinkColor=Color.White;link.VisitedLinkColor=link.LinkColor;
            link.Margin=new Padding(0,0,S(18),0);
        }
        private void Style(Button button,string text,bool primary)
        {
            button.Text=text;button.AutoSize=true;button.AutoSizeMode=AutoSizeMode.GrowAndShrink;
            button.MinimumSize=new Size(S(104),S(34));button.Padding=new Padding(S(10),0,S(10),0);button.Margin=new Padding(S(6),0,0,0);
            button.FlatStyle=FlatStyle.Flat;button.FlatAppearance.BorderSize=1;
            button.FlatAppearance.BorderColor=primary?Color.FromArgb(69,182,226):Color.FromArgb(65,81,97);
            button.BackColor=primary?Color.FromArgb(49,174,224):Color.FromArgb(35,48,61);button.ForeColor=primary?Color.FromArgb(10,23,32):Color.White;
            if(primary)button.Font=UiFont(14f,FontStyle.Bold);
            button.UseVisualStyleBackColor=false;button.Cursor=Cursors.Hand;
        }

        private async Task FindGamesAsync()
        {
            FindButton.Enabled=false;
            try
            {
                string[] found=await Task.Run(()=>GameDiscovery.Find());
                if(IsDisposed || Disposing)return;
                string typed=GameFolder.Text;
                GameFolder.Items.Clear();GameFolder.Items.AddRange(found);
                if(String.IsNullOrWhiteSpace(typed)&&found.Length>0)GameFolder.Text=found[0];else GameFolder.Text=typed;
                if(!Busy && Result==null && LastError==null)StatusLabel.Text=found.Length>0?Lang.T("PEAK найдена. Нажмите «Установить» или выберите другую папку.","PEAK found. Click \"Install\" or choose another folder.","PEAK знайдено. Натисніть «Встановити» або виберіть іншу теку."):Lang.T("PEAK не найдена автоматически. Нажмите «Обзор…» или вставьте путь к папке игры.","PEAK was not found automatically. Click \"Browse…\" or paste the game folder path.","PEAK не знайдено автоматично. Натисніть «Огляд…» або вставте шлях до теки гри.");
            }
            catch(Exception ex){if(!IsDisposed){log.Write("Discovery: "+ex);if(!Busy)StatusLabel.Text=Lang.T("Не удалось найти игру автоматически. Выберите папку вручную.","Could not find the game automatically. Choose the folder yourself.","Не вдалося знайти гру автоматично. Виберіть теку вручну.");}}
            finally{if(!IsDisposed)FindButton.Enabled=!Busy;}
        }
        // Fills "Installed now: … → Will install: …" and the warning about PEAK Director (another mod by the same author) for the chosen folder.
        internal async Task RefreshStateAsync()
        {
            int generation=++inspectGeneration;string folder=GameFolder.Text;
            InstalledState state;
            try{state=await Task.Run(()=>GameDiscovery.Inspect(folder,ReleaseInfo.Build));}
            catch(Exception ex){log.Write("Inspect: "+ex.Message);state=new InstalledState();}
            if(IsDisposed || generation!=inspectGeneration)return;
            State=state;
            StateLabel.Text=state.Valid?Breakable(state.Summary(ReleaseInfo.Version,ReleaseInfo.Build)):"";StateLabel.Visible=state.Valid;
            DirectorLabel.Visible=state.Director;
            UninstallButton.Enabled=!Busy && state.Present;
        }
        private void Browse()
        {
            using(var dialog=new FolderBrowserDialog())
            {
                dialog.Description=Lang.T("Выберите папку PEAK, в которой лежит PEAK.exe","Choose the PEAK folder that contains PEAK.exe","Виберіть теку PEAK, у якій лежить PEAK.exe");dialog.ShowNewFolderButton=false;
                if(Directory.Exists(GameFolder.Text))dialog.SelectedPath=GameFolder.Text;
                if(dialog.ShowDialog(this)==DialogResult.OK)GameFolder.Text=dialog.SelectedPath;
            }
        }
        internal Task BeginInstallAsync()
        {
            if(Busy)return CurrentInstall;
            CurrentInstall=RunAsync(false);return CurrentInstall;
        }
        internal Task BeginUninstallAsync()
        {
            if(Busy)return CurrentInstall;
            if(!Confirm(Lang.T("Удалить PEAK Webcam из этой папки игры?\r\n\r\nНастройки, BepInEx и другие моды останутся. Удалённые файлы сохранятся в резервной копии.","Remove PEAK Webcam from this game folder?\r\n\r\nSettings, BepInEx and other mods will stay. Removed files are kept in a backup.","Видалити PEAK Webcam із цієї теки гри?\r\n\r\nНалаштування, BepInEx та інші моди залишаться. Видалені файли збережуться в резервній копії.")))return CurrentInstall;
            CurrentInstall=RunAsync(true);return CurrentInstall;
        }
        private async Task RunAsync(bool uninstall)
        {
            LastError=null;LastSucceeded=false;Result=null;Removal=null;progressBar.Value=0;adminButton.Visible=false;
            operation=new CancellationTokenSource();SetBusy(true);details.Clear();StatusLabel.ForeColor=Color.White;ResultCard.Visible=false;InfoCard.Visible=true;
            string selected=GameFolder.Text;CancellationToken token=operation.Token;
            var progress=new Progress<InstallProgress>(step=>{
                if(IsDisposed || Disposing || !Busy)return;
                progressBar.Value=Math.Max(0,Math.Min(100,step.Percent));
                StatusLabel.Text=Breakable(step.Message);
                Append(step.Message);log.Write(step.Message);
            });
            Action<InstallProgress> report=step=>((IProgress<InstallProgress>)progress).Report(step);
            string action=uninstall?Lang.T("Удаление","Removal","Видалення"):Lang.T("Установка","Installation","Встановлення");
            try
            {
                var engine=new InstallEngine(package,log);
                if(uninstall)
                {
                    Removal=await Task.Run(()=>engine.Uninstall(selected,report,token));
                    LastSucceeded=true;progressBar.Value=100;StatusLabel.ForeColor=Ok;
                    StatusLabel.Text=Lang.T("PEAK Webcam удалён. Настройки, BepInEx и другие моды остались на месте.","PEAK Webcam removed. Settings, BepInEx and other mods were left in place.","PEAK Webcam видалено. Налаштування, BepInEx та інші моди залишилися на місці.");
                    Append(Lang.T("Удалено файлов: ","Files removed: ","Видалено файлів: ")+Removal.Removed);Append(Lang.T("Резервные копии: ","Backups: ","Резервні копії: ")+Removal.BackupPath);
                }
                else
                {
                    Result=await Task.Run(()=>engine.Install(selected,report,token));
                    LastSucceeded=true;progressBar.Value=100;StatusLabel.ForeColor=Ok;
                    StatusLabel.Text=Lang.T("Готово! PEAK Webcam ","Done! PEAK Webcam ","Готово! PEAK Webcam ")+Result.Version+Lang.T(" установлен."," is installed."," встановлено.");
                    Append(Result.SettingsPreserved?Lang.T("Ваши настройки сохранены.","Your settings were kept.","Ваші налаштування збережено."):Lang.T("Камера выключена, пока вы её не включите (F3 или «Моя камера» в меню F4).","The camera stays off until you turn it on (F3 or \"My camera\" in the F4 menu).","Камера вимкнена, доки ви її не ввімкнете (F3 або «Моя камера» в меню F4)."));
                    Append(Lang.T("Резервные копии: ","Backups: ","Резервні копії: ")+Result.BackupPath);
                    CodeLabel.Text=Lang.T("Код сборки: ","Build code: ","Код збірки: ")+Result.Build+Lang.T(" — у всех друзей должен быть такой же (в игре он виден вверху меню F4)."," — your friends need the same one (in the game, see the top of the F4 menu)."," — у всіх друзів має бути такий самий (у грі його видно вгорі меню F4).");
                    CopyCodeButton.Text=Lang.T("Скопировать код","Copy code","Скопіювати код");
                    InfoCard.Visible=false;ResultCard.Visible=true;
                }
            }
            catch(OperationCanceledException ex)
            {
                LastError=ex;StatusLabel.ForeColor=Warn;StatusLabel.Text=action+Lang.T(" отменена, изменения возвращены."," cancelled, changes undone."," скасовано, зміни повернено.");Append(StatusLabel.Text);log.Write("Cancelled");
            }
            catch(Exception ex)
            {
                LastError=ex;
                string message=ex is UnauthorizedAccessException?Lang.T("Нет прав на запись в папку игры. Нажмите «От администратора».","No permission to write to the game folder. Click \"Run as admin\".","Немає прав на запис у теку гри. Натисніть «Як адміністратор»."):ex is InstallException?ex.Message
                    :action+Lang.T(" не завершена. Закройте PEAK, проверьте папку и свободное место. Подробности — в журнале."," did not finish. Close PEAK, check the folder and free space. Details are in the log."," не завершено. Закрийте PEAK, перевірте теку й вільне місце. Подробиці — в журналі.");
                adminButton.Visible=ex is UnauthorizedAccessException;
                StatusLabel.ForeColor=Bad;StatusLabel.Text=Breakable(message);
                Append(message);
                if(ex.Message!=message)Append(ex.Message);
                log.Write(ex.ToString());
            }
            finally
            {
                operation.Dispose();operation=null;SetBusy(false);
                if(closeAfterWork)BeginInvoke((Action)Close);
            }
            if(!closeAfterWork)await RefreshStateAsync();
        }
        // Long paths have no spaces; a zero-width space after each separator lets the label wrap them.
        private static string Breakable(string text){return (text??"").Replace("\\","\\\u200B").Replace("/","/\u200B");}
        private void SetBusy(bool value)
        {
            Busy=value;GameFolder.Enabled=!value;BrowseButton.Enabled=!value;FindButton.Enabled=!value;InstallButton.Enabled=!value;adminButton.Enabled=!value;
            UninstallButton.Enabled=!value && State.Present;
            folderButton.Enabled=!value && Result!=null;cancelButton.Text=value?Lang.T("Отменить","Cancel","Скасувати"):Lang.T("Закрыть","Close","Закрити");
            cancelButton.Enabled=true;
            InstallButton.Text=Result!=null?Lang.T("Переустановить","Reinstall","Перевстановити"):Lang.T("Установить","Install","Встановити");
        }
        internal void ToggleDetails()
        {
            details.Visible=!details.Visible;
            DetailsToggle.Text=details.Visible?Lang.T("Скрыть подробности ▾","Hide details ▾","Сховати подробиці ▾"):Lang.T("Подробности ▸","Details ▸","Подробиці ▸");
        }
        private void CopyCode()
        {
            try{CopyText(Result!=null?Result.Build:ReleaseInfo.Build);CopyCodeButton.Text=Lang.T("Код скопирован","Code copied","Код скопійовано");}
            catch(Exception ex){log.Write("Clipboard: "+ex.Message);}
        }
        private void Append(string text)
        {
            if(details.TextLength>30000)details.Clear();details.AppendText(text+Environment.NewLine);details.SelectionStart=details.TextLength;details.ScrollToCaret();
        }
        internal void RequestCancel(){if(operation!=null){operation.Cancel();StatusLabel.Text=Lang.T("Отмена…","Cancelling…","Скасування…");cancelButton.Enabled=false;}}
        private void OnClosing(object sender,FormClosingEventArgs e)
        {if(Busy){e.Cancel=true;closeAfterWork=true;RequestCancel();}}
        private void OpenPath(string path)
        {
            try{Process.Start(new ProcessStartInfo(path){UseShellExecute=true});}
            catch(Exception ex){Append(Lang.T("Не удалось открыть: ","Could not open: ","Не вдалося відкрити: ")+path);log.Write(ex.ToString());}
        }
        private void Elevate()
        {
            try
            {
                Process.Start(new ProcessStartInfo(typeof(SetupForm).Assembly.Location,"--game "+Quote(GameFolder.Text)+" --lang="+Lang.Current){UseShellExecute=true,Verb="runas"});Close();
            }
            catch(System.ComponentModel.Win32Exception ex){log.Write(ex.ToString());StatusLabel.Text=Lang.T("Запуск от администратора отменён или недоступен.","Running as administrator was cancelled or is unavailable.","Запуск від імені адміністратора скасовано або він недоступний.");}
        }
        internal static string Quote(string value)
        {
            var result=new System.Text.StringBuilder("\"");int slashes=0;
            foreach(char c in value??""){
                if(c=='\\'){slashes++;continue;}
                if(c=='"'){result.Append('\\',slashes*2+1).Append(c);slashes=0;continue;}
                result.Append('\\',slashes).Append(c);slashes=0;
            }
            return result.Append('\\',slashes*2).Append('"').ToString();
        }
        internal void UnexpectedError(Exception error)
        {
            log.Write("UI error: "+error);RequestCancel();
            StatusLabel.Text=Lang.T("Ошибка интерфейса. Подробности сохранены в журнале.","Interface error. Details are saved in the log.","Помилка інтерфейсу. Подробиці збережено в журналі.");StatusLabel.ForeColor=Bad;
        }
    }

    internal sealed class SetupProgressBar : Control
    {
        private int value;
        internal int Value {get{return value;}set{this.value=Math.Max(0,Math.Min(100,value));Invalidate();}}
        internal SetupProgressBar(){SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer,true);}
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Color.FromArgb(35,48,61));
            using(var fill=new SolidBrush(value==100?Color.FromArgb(58,187,122):Color.FromArgb(49,174,224)))
                e.Graphics.FillRectangle(fill,0,0,Width*value/100f,Height);
            using(var border=new Pen(Color.FromArgb(65,81,97)))e.Graphics.DrawRectangle(border,0,0,Math.Max(0,Width-1),Math.Max(0,Height-1));
        }
    }
}
