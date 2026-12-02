using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using PeakWebcamSetup;

// Usage: PeakWebcamSetup.Tests.exe <report folder> <setup exe> <old plugin fixture> <expected version>
internal static class Tests
{
    private static string root,exe,oldPlugin,version;
    private static readonly List<string> passed=new List<string>();
    private static int assertions;
    private static Exception uiFailure;
    private static void Check(bool condition,string message){assertions++;if(!condition)throw new Exception(message);}
    private static void Case(string name,Action action){action();passed.Add(name);Console.WriteLine("PASS "+name);}
    [STAThread]
    private static int Main(string[] args)
    {
        // The cases assert the Russian texts whatever language this Windows uses; the last case checks the others.
        Lang.Force("ru");
        AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling",false);
        AppContext.SetSwitch("Switch.System.IO.BlockLongPaths",false);
        root=Path.GetFullPath(args[0]);exe=Path.GetFullPath(args[1]);oldPlugin=Path.GetFullPath(args[2]);version=args[3];Directory.CreateDirectory(root);
        Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException+=delegate(object sender,ThreadExceptionEventArgs e){uiFailure=e.Exception;foreach(Form open in Application.OpenForms.Cast<Form>().ToArray())open.Close();};
        try
        {
            Case("one EXE starts alone and verifies its embedded payload",VerifyEntryPoint);
            Case("Steam libraries and quoted Cyrillic paths",Paths);
            string game=FakeGame("Игры с пробелами\\PEAK");
            using(var log=new SetupLog(Path.Combine(root,"logs")))
            {
                var engine=new InstallEngine(new EmbeddedPackage(),log);
                Case("two installers cannot modify the same game concurrently",()=>{
                    using(var held=InstallLock.Acquire(game)){
                        bool rejected=Task.Run(()=>{try{engine.Install(game,p=>{},CancellationToken.None);return false;}catch(InstallException){return true;}}).Result;
                        Check(rejected,"Concurrent install was not blocked");
                    }
                });
                Case("invalid target rejected without creating a game folder",()=>{
                    string invalid=Path.Combine(root,"absent-game");bool rejected=false;
                    try{engine.Install(invalid,p=>{},CancellationToken.None);}catch(InstallException){rejected=true;}
                    Check(rejected&&!Directory.Exists(invalid),"Invalid target changed the filesystem");
                    Check(!GameDiscovery.Inspect(invalid,ReleaseInfo.Build).Valid,"Invalid folder reported as a game");
                });
                Case("before install: nothing installed is reported",()=>{
                    var state=GameDiscovery.Inspect(game,ReleaseInfo.Build);
                    Check(state.Valid&&!state.Present&&!state.Director,"Fresh game state");
                    Check(state.Summary(version,ReleaseInfo.Build)=="Сейчас установлено: мода нет → Будет: "+version+" · "+ReleaseInfo.Build,"Fresh summary: "+state.Summary(version,ReleaseInfo.Build));
                });
                Case("fresh install includes loader and all dependencies",()=>{
                    var result=engine.Install(game,p=>{},CancellationToken.None);
                    Check(result.LoaderInstalled&&!result.SettingsPreserved,"Fresh-install flags");
                    foreach(string file in new[]{"winhttp.dll","doorstop_config.ini","BepInEx/core/BepInEx.dll","BepInEx/plugins/PeakWebcam/PeakWebcam.dll","BepInEx/plugins/PeakWebcam/ffmpeg.exe","BepInEx/plugins/PeakWebcam/README.md","BepInEx/config/black.peak.webcam.cfg"})
                        Check(File.Exists(SafePaths.Under(game,file)),"Missing "+file);
                    Check(File.ReadAllText(SafePaths.Under(game,"BepInEx/plugins/OtherMod/keep.txt"))=="user mod","Other mod overwritten");
                    string dll=SafePaths.Under(game,"BepInEx/plugins/PeakWebcam/PeakWebcam.dll");
                    Check(result.Version==version&&result.Build==Hashes.File(dll,CancellationToken.None).Substring(0,8),"Result build code is not the installed DLL's");
                    var state=GameDiscovery.Inspect(game,ReleaseInfo.Build);
                    Check(state.Present&&state.Build==result.Build&&state.Version==version&&state.Label=="эта же сборка","Installed state after install");
                });
                string cfg=SafePaths.Under(game,"BepInEx/config/black.peak.webcam.cfg");File.AppendAllText(cfg,"\r\n## PERSONAL SETTINGS KEEP\r\n");
                string configHash=Hashes.File(cfg,CancellationToken.None);
                Case("upgrade preserves preferences and retires duplicate DLL",()=>{
                    string duplicate=SafePaths.Under(game,"BepInEx/plugins/OldWebcam/PeakWebcam.dll");Directory.CreateDirectory(Path.GetDirectoryName(duplicate));File.Copy(oldPlugin,duplicate);
                    var result=engine.Install(game,p=>{},CancellationToken.None);
                    Check(!result.LoaderInstalled&&result.SettingsPreserved,"Upgrade flags");
                    Check(Hashes.File(cfg,CancellationToken.None)==configHash,"Preferences changed");
                    Check(!File.Exists(duplicate),"Duplicate still loaded");
                    Check(Directory.GetFiles(result.BackupPath,"PeakWebcam.dll",SearchOption.AllDirectories).Length>=1,"Missing backup");
                });
                Case("replaced build, PeakDirector and parked DLL are named before install",()=>{
                    PutOld(game);
                    var state=GameDiscovery.Inspect(game,ReleaseInfo.Build);
                    Check(state.Present&&state.Version=="0.1.0"&&state.Build==Hashes.File(oldPlugin,CancellationToken.None).Substring(0,8)&&state.Label=="","Old build state");
                    Check(state.Summary(version,ReleaseInfo.Build).StartsWith("Сейчас установлено: 0.1.0 · "+state.Build+" → Будет: "+version),"Old build summary");
                    string director=Path.Combine(game,"PeakDirector");Directory.CreateDirectory(director);
                    try
                    {
                        state=GameDiscovery.Inspect(game,ReleaseInfo.Build);
                        Check(state.Director&&state.Label=="возможно, из PEAK Director","PeakDirector not detected");
                    }
                    finally{Directory.Delete(director);}
                    string dll=SafePaths.Under(game,"BepInEx/plugins/PeakWebcam/PeakWebcam.dll");
                    File.Move(dll,dll+".disabled");
                    try{state=GameDiscovery.Inspect(game,ReleaseInfo.Build);Check(!state.Present&&state.Disabled&&state.Summary(version,"x").Contains("мод отключён PEAK Director"),"Parked DLL state");}
                    finally{File.Move(dll+".disabled",dll);}
                });
                Case("damaged embedded package rejected before modification",()=>{
                    var before=Snapshot(game);bool rejected=false;
                    try{new InstallEngine(new CorruptPackage(),log).Install(game,p=>{},CancellationToken.None);}catch(InstallException){rejected=true;}
                    Check(rejected,"Corrupt package accepted");Same(before,Snapshot(game));
                });
                Case("cancel during update restores replaced files",()=>{
                    PutOld(game);var before=Snapshot(game);bool cancelled=false;
                    using(var token=new CancellationTokenSource()){
                        try{engine.Install(game,p=>{if(p.Phase=="commit"&&p.Relative.EndsWith("ffmpeg.exe"))token.Cancel();},token.Token);}
                        catch(OperationCanceledException){cancelled=true;}
                    }
                    Check(cancelled,"Cancellation ignored");Same(before,Snapshot(game));
                    Check(Directory.GetFiles(game,"*.pwc-*.tmp",SearchOption.AllDirectories).Length==0,"Temporary file remained");
                });
                Case("locked target triggers rollback without losing old version",()=>{
                    PutOld(game);var before=Snapshot(game);FileStream held=null;bool rejected=false;
                    try{
                        engine.Install(game,p=>{
                            if(p.Phase=="commit"&&p.Relative.EndsWith("ffmpeg.exe"))held=new FileStream(SafePaths.Under(game,p.Relative),FileMode.Open,FileAccess.Read,FileShare.None);
                        },CancellationToken.None);
                    }catch(IOException){rejected=true;}
                    finally{if(held!=null)held.Dispose();}
                    Check(rejected,"Locked target accepted");Same(before,Snapshot(game));
                });
                Case("uninstall removes the mod and keeps settings, loader, logs and other mods",()=>{
                    engine.Install(game,p=>{},CancellationToken.None);
                    string logs=SafePaths.Under(game,"BepInEx/plugins/PeakWebcam/logs/session-1.log");Directory.CreateDirectory(Path.GetDirectoryName(logs));File.WriteAllText(logs,"session");
                    string cfgBefore=Hashes.File(cfg,CancellationToken.None);
                    var result=engine.Uninstall(game,p=>{},CancellationToken.None);
                    Check(result.Removed==InstallEngine.PluginFiles.Length,"Removed "+result.Removed+" files");
                    foreach(string name in InstallEngine.PluginFiles)Check(!File.Exists(SafePaths.Under(game,"BepInEx/plugins/PeakWebcam/"+name)),"Still installed: "+name);
                    Check(Hashes.File(cfg,CancellationToken.None)==cfgBefore&&result.SettingsPreserved,"Settings touched by uninstall");
                    Check(File.Exists(SafePaths.Under(game,"BepInEx/core/BepInEx.dll"))&&File.Exists(SafePaths.Under(game,"winhttp.dll")),"Loader removed");
                    Check(File.ReadAllText(SafePaths.Under(game,"BepInEx/plugins/OtherMod/keep.txt"))=="user mod","Other mod touched");
                    Check(File.ReadAllText(logs)=="session","Logs removed");
                    Check(File.Exists(Path.Combine(result.BackupPath,"BepInEx","plugins","PeakWebcam","PeakWebcam.dll")),"Removed DLL not backed up");
                    Check(!GameDiscovery.Inspect(game,ReleaseInfo.Build).Present,"Still reported as installed");
                });
                Case("uninstall with nothing installed changes nothing",()=>{
                    var before=Snapshot(game);bool rejected=false;
                    try{engine.Uninstall(game,p=>{},CancellationToken.None);}catch(InstallException){rejected=true;}
                    Check(rejected,"Empty uninstall accepted");Same(before,Snapshot(game));
                });
                Case("locked file during uninstall rolls everything back",()=>{
                    engine.Install(game,p=>{},CancellationToken.None);
                    var before=Snapshot(game);FileStream held=null;bool rejected=false;
                    try{
                        engine.Uninstall(game,p=>{
                            if(p.Phase=="commit"&&p.Relative.EndsWith("ffmpeg.exe"))held=new FileStream(SafePaths.Under(game,p.Relative),FileMode.Open,FileAccess.Read,FileShare.None);
                        },CancellationToken.None);
                    }catch(IOException){rejected=true;}catch(UnauthorizedAccessException){rejected=true;}
                    finally{if(held!=null)held.Dispose();}
                    Check(rejected,"Locked file did not stop the uninstall");Same(before,Snapshot(game));
                });
                Case("ZIP paths cannot escape destination",()=>{
                    foreach(string value in new[]{"../escape","/absolute","C:/bad","a/../../bad","a//b","a/./b"}){
                        bool rejected=false;try{SafePaths.Under(game,value);}catch(InstallException){rejected=true;}Check(rejected,"Accepted path "+value);
                    }
                });
            }
            Case("real WinForms flow: status, details, install, build code and uninstall",()=>Ui(game));
            string scaled=FakeGame("Масштаб\\PEAK");
            Directory.CreateDirectory(Path.Combine(scaled,"PeakDirector"));
            Directory.CreateDirectory(SafePaths.Under(scaled,"BepInEx/plugins/PeakWebcam"));PutOld(scaled);
            Case("no clipped text or scrollbar at 100, 125, 150, 175 and 200 % DPI",()=>{
                Dpi(scaled,1f,new Rectangle(0,0,1366,728),"100");
                Dpi(scaled,1.25f,new Rectangle(0,0,1920,1040),"125");
                Dpi(scaled,1.5f,new Rectangle(0,0,1920,1040),"150");
                Dpi(scaled,1.75f,new Rectangle(0,0,2560,1400),"175");
                Dpi(scaled,2f,new Rectangle(0,0,3840,2120),"200");
            });
            Case("English and Ukrainian: no Russian text is left and the window still fits",()=>{
                string russian=MainButton();
                try
                {
                    Lang.Force("en");
                    foreach(string text in Texts(scaled,"en-100"))Check(!Has(text,'\u0400','\u04FF'),"Cyrillic left in the English text: "+text);
                    Lang.Force("uk");
                    foreach(string text in Texts(scaled,"uk-100"))Check(text.IndexOfAny(new[]{'ы','э','ъ','ё','Ы','Э','Ъ','Ё'})<0,"Russian left in the Ukrainian text: "+text);
                    Check(MainButton()!=russian,"Ukrainian main button is the Russian one: "+russian);
                }
                finally{Lang.Force("ru");}
                Check(MainButton()==russian,"Russian was not restored");
            });
            File.WriteAllText(Path.Combine(root,"PASS.txt"),"PASS "+assertions+" assertions\r\n"+String.Join("\r\n",passed));
            Console.WriteLine("ALL PASS; cases="+passed.Count+"; assertions="+assertions+"; reports="+root);
            return 0;
        }
        catch(Exception error){Console.Error.WriteLine(error);File.WriteAllText(Path.Combine(root,"FAIL.txt"),error.ToString());return 1;}
    }
    private static void VerifyEntryPoint()
    {
        string isolated=Path.Combine(root,"only-one-exe");Directory.CreateDirectory(isolated);string copy=Path.Combine(isolated,"Setup.exe");File.Copy(exe,copy);
        string report=Path.Combine(root,"entrypoint.txt");
        using(var p=Process.Start(new ProcessStartInfo(copy,"--verify-package "+SetupForm.Quote(report)){UseShellExecute=false,CreateNoWindow=true}))
        {
            Check(p.WaitForExit(60000),"Actual EXE hung");Check(p.ExitCode==0,"Actual EXE failed");
        }
        string[] parts=File.ReadAllText(report).Trim().Split(' ');
        Check(parts.Length==3&&parts[0]=="PASS"&&parts[1]==version,"Incorrect embedded version: "+String.Join(" ",parts));
        Check(parts[2]==ReleaseInfo.Build&&System.Text.RegularExpressions.Regex.IsMatch(parts[2],"^[0-9a-f]{8}$"),"Incorrect embedded build code");
        Check(ReleaseInfo.Version==version,"Installer compiled for "+ReleaseInfo.Version);
        Check(Directory.GetFiles(isolated).Length==1,"Installer needs sidecar files");
    }
    private static void Paths()
    {
        string[] libraries=GameDiscovery.Libraries("\"libraryfolders\" { \"0\" { \"path\" \"X:\\\\Игры Steam\" } \"1\" { \"path\" \"G:\\\\Gone library\" } }");
        Check(libraries.Length==2&&libraries[0]==@"X:\Игры Steam","Steam VDF parsing");
        Check(SetupForm.Quote(@"X:\Игры\PEAK\").EndsWith("\\\\\""),"Trailing-slash quoting");
    }
    private static string FakeGame(string suffix)
    {
        string game=Path.Combine(root,suffix);Directory.CreateDirectory(Path.Combine(game,"PEAK_Data","Managed"));
        File.WriteAllText(Path.Combine(game,"PEAK.exe"),"Inert fixture. Never execute.");File.WriteAllText(Path.Combine(game,"PEAK_Data","Managed","Assembly-CSharp.dll"),"Inert fixture. Never load.");
        string other=Path.Combine(game,"BepInEx","plugins","OtherMod");Directory.CreateDirectory(other);File.WriteAllText(Path.Combine(other,"keep.txt"),"user mod");return game;
    }
    private static void PutOld(string game){File.Copy(oldPlugin,SafePaths.Under(game,"BepInEx/plugins/PeakWebcam/PeakWebcam.dll"),true);}
    private static Dictionary<string,string> Snapshot(string game)
    {
        return Directory.GetFiles(game,"*",SearchOption.AllDirectories).Where(f=>f.IndexOf("\\webcam-backups\\",StringComparison.OrdinalIgnoreCase)<0)
            .ToDictionary(f=>f.Substring(game.Length),f=>Hashes.File(f,CancellationToken.None),StringComparer.OrdinalIgnoreCase);
    }
    private static void Same(Dictionary<string,string> before,Dictionary<string,string> after)
    {Check(before.Count==after.Count,"File count changed");foreach(var pair in before){string hash;Check(after.TryGetValue(pair.Key,out hash)&&hash==pair.Value,"Changed file "+pair.Key);}}
    private sealed class CorruptPackage : IPackageSource
    {
        public string ExpectedHash{get{return new EmbeddedPackage().ExpectedHash;}}
        public Stream Open(){using(var source=new EmbeddedPackage().Open())using(var copy=new MemoryStream()){source.CopyTo(copy);byte[] bytes=copy.ToArray();bytes[bytes.Length/2]^=1;return new MemoryStream(bytes);}}
    }
    private static void Run(SetupForm form,Func<Task> body)
    {
        Exception failure=null;uiFailure=null;
        form.Shown+=async delegate
        {
            try{form.PerformLayout();await Task.Delay(100);await body();}
            catch(Exception error){failure=error;}
            finally{form.Close();}
        };
        Application.Run(form);
        if(failure!=null)throw failure;
        if(uiFailure!=null)throw uiFailure;
    }
    private static int Count(string text,string part)
    {int count=0;for(int at=text.IndexOf(part,StringComparison.Ordinal);at>=0;at=text.IndexOf(part,at+part.Length,StringComparison.Ordinal))count++;return count;}
    private static void Ui(string game)
    {
        Directory.CreateDirectory(Path.Combine(game,"PeakDirector"));
        using(var log=new SetupLog(Path.Combine(root,"ui-logs")))
        using(var form=new SetupForm(new EmbeddedPackage(),log,game,true))
        {
            string copied=null;bool asked=false;
            form.CopyText=text=>copied=text;
            Run(form,async()=>{
                await form.RefreshStateAsync();
                Check(form.FindButton.Text=="Найти игру","Find button still searches for Steam");
                Check(form.StateLabel.Visible&&form.StateLabel.Text.Replace("\u200B","").Contains("→ Будет: "+version+" · "+ReleaseInfo.Build),"Installed/new build line missing");
                Check(form.DirectorLabel.Visible&&form.DirectorLabel.Text==SetupForm.DirectorWarning,"PeakDirector warning missing");
                Check(form.UninstallButton.Enabled,"Uninstall unavailable although the mod is installed");
                Check(!form.DetailsVisible,"Technical log shown by default");
                Screenshot(form,"installer-window.png");
                form.GameFolder.Text=Path.Combine(root,"invalid-ui-folder");
                await form.RefreshStateAsync();
                Check(!form.StateLabel.Visible&&!form.UninstallButton.Enabled,"State shown for an invalid folder");
                form.InstallButton.PerformClick();await form.CurrentInstall;
                Check(form.LastError is InstallException && !form.Busy && form.InstallButton.Enabled && form.BrowseButton.Enabled,"Invalid path did not recover controls");
                Check(form.DetailsText.Length>0,"Error details missing");
                Check(Count(form.DetailsText,form.LastError.Message)==1,"Error text repeated in details");
                Screenshot(form,"installer-error.png");
                form.ToggleDetails();Check(form.DetailsVisible,"Details do not expand");
                Screenshot(form,"installer-details.png");
                form.ToggleDetails();Check(!form.DetailsVisible,"Details do not collapse");
                form.GameFolder.Text=game;
                form.InstallButton.PerformClick();
                Check(form.Busy,"Install did not enter busy state");
                form.CancelAction.PerformClick();await form.CurrentInstall;
                Check(form.LastError is OperationCanceledException&&!form.Busy&&form.InstallButton.Enabled&&form.CancelAction.Enabled,"Cancel did not restore responsive UI");
                form.InstallButton.PerformClick();await form.CurrentInstall;
                Check(form.LastSucceeded&&form.Result!=null&&!form.Busy,"UI installation failed: "+(form.LastError==null?"no result":form.LastError.ToString()));
                Check(form.ProgressValue==100,"UI did not finish at 100 percent");
                Check(form.DetailsText.Contains("Резервные копии"),"Result details missing");
                Check(form.ResultCard.Visible&&form.CodeLabel.Text.Contains(form.Result.Build)&&form.CodeLabel.Text.Contains("такой же"),"Build code card missing");
                form.CopyCodeButton.PerformClick();Check(copied==form.Result.Build,"Copy code copied "+copied);
                Check(form.StateLabel.Text.Contains("эта же сборка"),"State not refreshed after install");
                Screenshot(form,"installer-complete.png");
                form.Confirm=text=>{asked=true;return false;};
                form.UninstallButton.PerformClick();await form.CurrentInstall;
                Check(asked&&File.Exists(SafePaths.Under(game,"BepInEx/plugins/PeakWebcam/PeakWebcam.dll")),"Declined uninstall removed files");
                form.Confirm=text=>true;
                form.UninstallButton.PerformClick();await form.CurrentInstall;
                Check(form.LastSucceeded&&form.Removal!=null&&!File.Exists(SafePaths.Under(game,"BepInEx/plugins/PeakWebcam/PeakWebcam.dll")),"UI uninstall failed: "+(form.LastError==null?"no result":form.LastError.ToString()));
                Check(form.StateLabel.Text.Contains("мода нет")&&!form.UninstallButton.Enabled,"State not refreshed after uninstall");
                Screenshot(form,"installer-uninstalled.png");
            });
        }
        Directory.Delete(Path.Combine(game,"PeakDirector"));
    }
    // Renders the window as on a high-DPI screen and fails on any label or button whose text does not fit.
    // With texts, every label and button text of the three window states is added to it as well.
    private static void Dpi(string game,float scale,Rectangle area,string name,List<string> texts=null)
    {
        using(var log=new SetupLog(Path.Combine(root,"dpi-logs")))
        using(var form=new SetupForm(new EmbeddedPackage(),log,game,true,scale,area))
        {
            Run(form,async()=>{
                await form.RefreshStateAsync();
                Check(form.Width<=area.Width&&form.Height<=area.Height,name+"%: window larger than the screen");
                Fits(form,name+"% start");Collect(form,texts);Screenshot(form,"installer-"+name+".png");
                form.GameFolder.Text=Path.Combine(root,"нет такой папки","очень длинное имя папки без пробелов","ЕщёОднаОченьДлиннаяПапкаБезПробеловЧтобыПроверитьПереносПути");
                form.InstallButton.PerformClick();await form.CurrentInstall;
                Fits(form,name+"% error");Collect(form,texts);
                form.GameFolder.Text=game;await form.RefreshStateAsync();
                form.InstallButton.PerformClick();await form.CurrentInstall;
                Check(form.LastSucceeded,name+"%: install failed");
                Fits(form,name+"% done");Collect(form,texts);Screenshot(form,"installer-"+name+"-done.png");
                PutOld(game);
            });
        }
    }
    private static void Fits(SetupForm form,string state)
    {
        form.PerformLayout();Application.DoEvents();
        Check(!form.Root.VerticalScroll.Visible&&!form.Root.HorizontalScroll.Visible,state+": layout needs a scrollbar");
        foreach(Control c in All(form))
        {
            if(!c.Visible||String.IsNullOrEmpty(c.Text)||!(c is Label||c is ButtonBase))continue;
            Rectangle bounds=form.RectangleToClient(c.RectangleToScreen(c.ClientRectangle));
            Check(form.ClientRectangle.Contains(bounds),state+": '"+c.Text+"' is outside the window");
            for(Control parent=c.Parent;parent!=null&&parent!=form;parent=parent.Parent)
                Check(form.RectangleToClient(parent.RectangleToScreen(parent.ClientRectangle)).Contains(bounds),state+": '"+c.Text+"' is cut by "+parent.GetType().Name);
            Size room=new Size(c.ClientSize.Width-c.Padding.Horizontal,c.ClientSize.Height-c.Padding.Vertical);
            Size need=c is ButtonBase?TextRenderer.MeasureText(c.Text,c.Font):TextRenderer.MeasureText(c.Text,c.Font,new Size(room.Width,int.MaxValue),TextFormatFlags.WordBreak|TextFormatFlags.TextBoxControl);
            int slack=(int)Math.Ceiling(c.Font.Size/4);
            Check(need.Width<=room.Width+slack&&need.Height<=room.Height+slack,state+": text clipped in '"+c.Text+"' (needs "+need+", has "+room+")");
        }
    }
    private static void Collect(SetupForm form,List<string> texts)
    {
        if(texts==null)return;
        foreach(Control c in All(form))if(c.Visible&&(c is Label||c is ButtonBase)&&!String.IsNullOrEmpty(c.Text))texts.Add(c.Text);
    }
    // What the cases above check - the installed-state line, the PEAK Director warning, an engine error and every
    // label and button of the start, error and done windows - in the current language; Dpi proves that it fits.
    private static List<string> Texts(string game,string name)
    {
        var texts=new List<string>();
        texts.Add(GameDiscovery.Inspect(game,ReleaseInfo.Build).Summary(version,ReleaseInfo.Build));
        texts.Add(SetupForm.DirectorWarning);
        try{InstallEngine.ValidateTarget("");}catch(InstallException error){texts.Add(error.Message);}
        Dpi(game,1f,new Rectangle(0,0,1366,728),name,texts);
        Check(texts.Count>=30,name+": the window texts were not collected");
        return texts;
    }
    private static string MainButton()
    {
        using(var log=new SetupLog(Path.Combine(root,"dpi-logs")))
        using(var form=new SetupForm(new EmbeddedPackage(),log,"",true,1f,new Rectangle(0,0,1366,728)))return form.InstallButton.Text;
    }
    private static bool Has(string text,char first,char last){foreach(char c in text)if(c>=first&&c<=last)return true;return false;}
    private static IEnumerable<Control> All(Control parent)
    {
        foreach(Control child in parent.Controls){yield return child;foreach(Control inner in All(child))yield return inner;}
    }
    private static void Screenshot(Form form,string name)
    {using(var bitmap=new Bitmap(form.Width,form.Height)){form.DrawToBitmap(bitmap,new Rectangle(Point.Empty,bitmap.Size));bitmap.Save(Path.Combine(root,name),System.Drawing.Imaging.ImageFormat.Png);}}
}
