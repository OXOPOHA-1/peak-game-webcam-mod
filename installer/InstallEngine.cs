using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;

namespace PeakWebcamSetup
{
    internal sealed class InstallException : Exception
    {
        internal InstallException(string message):base(message) { }
        internal InstallException(string message,Exception inner):base(message,inner) { }
    }
    internal sealed class InstallProgress
    {
        internal readonly int Percent;
        internal readonly string Message;
        internal readonly string Phase,Relative;
        internal InstallProgress(int percent,string message,string phase="",string relative="")
        {Percent=percent;Message=message;Phase=phase;Relative=relative;}
    }
    internal sealed class InstallResult
    {
        internal string GamePath,PluginPath,BackupPath,Version,Build;
        internal bool LoaderInstalled,SettingsPreserved;
        internal int Removed;
    }
    internal sealed class SetupLog : IDisposable
    {
        private readonly object gate=new object();
        private readonly StreamWriter writer;
        internal readonly string FilePath;
        internal SetupLog(string folder)
        {
            Directory.CreateDirectory(folder);
            FilePath=Path.Combine(folder,"setup-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N").Substring(0,8)+".log");
            writer=new StreamWriter(FilePath,false,new UTF8Encoding(false));writer.AutoFlush=true;
        }
        internal void Write(string text) { lock(gate) writer.WriteLine(DateTime.Now.ToString("O")+" "+text); }
        public void Dispose() { lock(gate) writer.Dispose(); }
    }

    internal sealed class InstallEngine
    {
        private const string PluginFolder="BepInEx/plugins/PeakWebcam/",SettingsFile="BepInEx/config/black.peak.webcam.cfg";
        // Everything the installer puts into the mod folder; uninstall removes exactly these (logs stay).
        internal static readonly string[] PluginFiles={"PeakWebcam.dll","ffmpeg.exe","ffmpeg.LICENSE","README.md","VALIDATION.md","THIRD-PARTY.md"};
        private readonly IPackageSource source;
        private readonly SetupLog log;
        internal InstallEngine(IPackageSource source,SetupLog log) {this.source=source;this.log=log;}
        internal static string ValidateTarget(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) throw new InstallException(Lang.T("Выберите папку PEAK кнопкой «Обзор» или вставьте путь к ней.","Choose the PEAK folder with \"Browse\" or paste its path.","Виберіть теку PEAK кнопкою «Огляд» або вставте шлях до неї."));
            string game;
            try
            {
                game=Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')));
                if (String.Equals(Path.GetFileName(game),"PEAK.exe",StringComparison.OrdinalIgnoreCase)) game=Path.GetDirectoryName(game);
            }
            catch(Exception ex) { throw new InstallException(Lang.T("Некорректный путь к папке игры.","Invalid game folder path.","Некоректний шлях до теки гри."),ex); }
            if (!File.Exists(Path.Combine(game,"PEAK.exe")) || !File.Exists(Path.Combine(game,"PEAK_Data","Managed","Assembly-CSharp.dll")))
                throw new InstallException(Lang.T("PEAK не найдена в этой папке. Выберите папку, в которой лежат PEAK.exe и PEAK_Data.","PEAK was not found in this folder. Choose the folder with PEAK.exe and PEAK_Data.","PEAK не знайдено в цій теці. Виберіть теку, де лежать PEAK.exe і PEAK_Data."));
            return game.Length>Path.GetPathRoot(game).Length?game.TrimEnd('\\'):game;
        }

        internal InstallResult Install(string selected,Action<InstallProgress> progress,CancellationToken token)
        {
            string game=ValidateTarget(selected);
            using(var installLock=InstallLock.Acquire(game))return InstallLocked(game,progress,token);
        }
        internal InstallResult Uninstall(string selected,Action<InstallProgress> progress,CancellationToken token)
        {
            string game=ValidateTarget(selected);
            using(var installLock=InstallLock.Acquire(game))return UninstallLocked(game,progress,token);
        }
        private InstallResult InstallLocked(string game,Action<InstallProgress> progress,CancellationToken token)
        {
            CheckProcesses(game);
            token.ThrowIfCancellationRequested();
            progress(new InstallProgress(0,Lang.T("Папка игры: ","Game folder: ","Тека гри: ")+game));log.Write("Target: "+game);
            string workspace=Path.Combine(Path.GetTempPath(),"PEAK-Webcam-Setup","work-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workspace);
            try
            {
                using (var package=PackageContents.Extract(source,workspace,progress,token))
                {
                    CheckSpace(game);
                    progress(new InstallProgress(34,Lang.T("Подготовка BepInEx и мода…","Preparing BepInEx and the mod…","Підготовка BepInEx і мода…")));
                    var operations=new List<Operation>();
                    bool loaderInstalled=PlanLoader(game,package,workspace,operations,token);
                    foreach (string name in new[]{"PeakWebcam.dll","ffmpeg.exe","ffmpeg.LICENSE"})
                        operations.Add(new Operation(PluginFolder+name,package.FilePath("payload/"+name)));
                    foreach (string name in new[]{"README.md","VALIDATION.md","THIRD-PARTY.md"})
                        operations.Add(new Operation(PluginFolder+name,package.FilePath(name)));
                    bool settingsPreserved=File.Exists(SafePaths.Under(game,SettingsFile));
                    if (!settingsPreserved) operations.Add(new Operation(SettingsFile,package.FilePath("payload/black.peak.webcam.cfg")));
                    else log.Write("Preserving existing camera settings.");
                    foreach (string file in Duplicates(game,true)) operations.Add(new Operation(Relative(game,file),null));
                    string backup=NewBackup(game,"setup");
                    Commit(game,operations,backup,settingsPreserved?SettingsFile:null,progress,token);
                    log.Write("SUCCESS version="+package.Manifest.Version+" build="+package.Manifest.Build+" backup="+backup);
                    progress(new InstallProgress(100,Lang.T("Готово! PEAK Webcam ","Done! PEAK Webcam ","Готово! PEAK Webcam ")+package.Manifest.Version+Lang.T(" установлен."," is installed."," встановлено.")));
                    return new InstallResult{GamePath=game,PluginPath=SafePaths.Under(game,"BepInEx/plugins/PeakWebcam"),BackupPath=backup,Version=package.Manifest.Version,Build=package.Manifest.Build,LoaderInstalled=loaderInstalled,SettingsPreserved=settingsPreserved};
                }
            }
            finally
            {
                try { Directory.Delete(workspace,true); } catch(Exception ex) {log.Write("Temporary cleanup: "+ex.Message);}
            }
        }
        // Removes the mod files only. Settings, BepInEx, logs, backups and other mods stay; removed files go to a backup.
        private InstallResult UninstallLocked(string game,Action<InstallProgress> progress,CancellationToken token)
        {
            CheckProcesses(game);
            token.ThrowIfCancellationRequested();
            progress(new InstallProgress(0,Lang.T("Папка игры: ","Game folder: ","Тека гри: ")+game));log.Write("Uninstall target: "+game);
            var operations=new List<Operation>();
            foreach (string name in PluginFiles)
                if (File.Exists(SafePaths.Under(game,PluginFolder+name))) operations.Add(new Operation(PluginFolder+name,null));
            foreach (string file in Duplicates(game,false)) operations.Add(new Operation(Relative(game,file),null));
            if (operations.Count==0) throw new InstallException(Lang.T("PEAK Webcam в этой папке не найден — удалять нечего.","PEAK Webcam was not found in this folder — nothing to remove.","PEAK Webcam у цій теці не знайдено — видаляти нічого."));
            string backup=NewBackup(game,"uninstall");
            Commit(game,operations,backup,null,progress,token);
            string folder=SafePaths.Under(game,"BepInEx/plugins/PeakWebcam");
            try { if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder); }
            catch(IOException ex) {log.Write("Folder cleanup: "+ex.Message);} catch(UnauthorizedAccessException ex) {log.Write("Folder cleanup: "+ex.Message);}
            log.Write("UNINSTALLED files="+operations.Count+" backup="+backup);
            progress(new InstallProgress(100,Lang.T("PEAK Webcam удалён.","PEAK Webcam removed.","PEAK Webcam видалено.")));
            return new InstallResult{GamePath=game,PluginPath=folder,BackupPath=backup,Removed=operations.Count,SettingsPreserved=File.Exists(SafePaths.Under(game,SettingsFile))};
        }

        // Backs up every target, applies the operations and verifies them; any failure rolls back what was applied.
        private void Commit(string game,List<Operation> operations,string backup,string preserved,Action<InstallProgress> progress,CancellationToken token)
        {
            var createdDirectories=new List<string>();
            var applied=new List<Operation>();
            try
            {
                for (int index=0;index<operations.Count;index++)
                {
                    token.ThrowIfCancellationRequested();var operation=operations[index];
                    operation.Target=SafePaths.Under(game,operation.Relative);
                    RejectReparseChildren(game,Path.GetDirectoryName(operation.Target));
                    if (File.Exists(operation.Target))
                    {
                        operation.OriginalHash=Hashes.File(operation.Target,token);
                        operation.Backup=SafePaths.Under(backup,operation.Relative);
                        EnsureDirectory(Path.GetDirectoryName(operation.Backup),createdDirectories);
                        CopyFile(operation.Target,operation.Backup,token);
                    }
                    if (operation.Source!=null) operation.NewHash=Hashes.File(operation.Source,token);
                    progress(new InstallProgress(35+index*15/Math.Max(1,operations.Count),Lang.T("Резервная копия: ","Backup: ","Резервна копія: ")+Path.GetFileName(operation.Relative),"backup",operation.Relative));
                }
                if (preserved!=null)
                {
                    string copy=SafePaths.Under(backup,preserved);EnsureDirectory(Path.GetDirectoryName(copy),createdDirectories);
                    CopyFile(SafePaths.Under(game,preserved),copy,token);
                }
                CheckProcesses(game);
                for (int index=0;index<operations.Count;index++)
                {
                    token.ThrowIfCancellationRequested();var operation=operations[index];
                    progress(new InstallProgress(50+index*40/Math.Max(1,operations.Count),(operation.Source==null?Lang.T("Удаление: ","Removing: ","Видалення: "):Lang.T("Установка: ","Installing: ","Встановлення: "))+Path.GetFileName(operation.Relative),"commit",operation.Relative));
                    if (operation.OriginalHash!=null && (!File.Exists(operation.Target) || Hashes.File(operation.Target,token)!=operation.OriginalHash))
                        throw new InstallException(Lang.T("Файл изменился во время установки: ","A file changed during installation: ","Файл змінився під час встановлення: ")+operation.Relative);
                    if (operation.OriginalHash==null && File.Exists(operation.Target)) throw new InstallException(Lang.T("Файл появился во время установки: ","A file appeared during installation: ","Файл з'явився під час встановлення: ")+operation.Relative);
                    if (operation.Source==null) File.Delete(operation.Target);
                    else
                    {
                        EnsureDirectory(Path.GetDirectoryName(operation.Target),createdDirectories);
                        ReplaceFile(operation.Source,operation.Target,token);
                    }
                    applied.Add(operation);
                }
                progress(new InstallProgress(93,Lang.T("Проверка файлов…","Checking files…","Перевірка файлів…"),"verify"));
                foreach (var operation in applied)
                {
                    token.ThrowIfCancellationRequested();
                    if (operation.Source==null) { if(File.Exists(operation.Target))throw new InstallException(Lang.T("Файл не удалился: ","A file was not removed: ","Файл не видалився: ")+operation.Relative); }
                    else if(Hashes.File(operation.Target,token)!=operation.NewHash)throw new InstallException(Lang.T("Ошибка проверки установленного файла: ","An installed file failed the check: ","Помилка перевірки встановленого файлу: ")+operation.Relative);
                }
                token.ThrowIfCancellationRequested();
            }
            catch(Exception original)
            {
                log.Write("FAILED: "+original);
                progress(new InstallProgress(0,Lang.T("Отмена изменений…","Undoing changes…","Скасування змін…"),"rollback"));
                var failures=Rollback(applied,createdDirectories);
                if(failures.Count>0)throw new InstallException(Lang.T("Изменения отменены не полностью; часть файлов нужно восстановить из ","Changes were not fully undone; some files must be restored from ","Зміни скасовано не повністю; частину файлів треба відновити з ")+backup+Lang.T(". Подробности в журнале.",". See the log for details.",". Подробиці в журналі."),new AggregateException(new[]{original}.Concat(failures)));
                throw;
            }
        }
        private static string NewBackup(string game,string kind)
        {return SafePaths.Under(game,"BepInEx/webcam-backups/"+kind+"-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N").Substring(0,8));}
        private static string Relative(string game,string file){return file.Substring(game.TrimEnd('\\').Length+1).Replace('\\','/');}
        // Copies of PeakWebcam.dll outside the mod folder would load twice. Install refuses unknown files of that
        // name; uninstall leaves them alone.
        private static List<string> Duplicates(string game,bool strict)
        {
            var result=new List<string>();
            string plugins=Path.Combine(game,"BepInEx","plugins"),canonical=SafePaths.Under(game,PluginFolder+"PeakWebcam.dll");
            if (!Directory.Exists(plugins)) return result;
            foreach (string file in FindOldPlugins(plugins))
            {
                if (String.Equals(file,canonical,StringComparison.OrdinalIgnoreCase)) continue;
                bool ours;
                try { ours=AssemblyName.GetAssemblyName(file).Name=="PeakWebcam"; } catch(BadImageFormatException) { ours=false; }
                if (ours) result.Add(file);
                else if (strict) throw new InstallException(Lang.T("Обнаружен неизвестный файл с именем PeakWebcam.dll: ","Found an unknown file named PeakWebcam.dll: ","Знайдено невідомий файл з назвою PeakWebcam.dll: ")+file);
            }
            return result;
        }

        private static bool PlanLoader(string game,PackageContents package,string workspace,List<Operation> operations,CancellationToken token)
        {
            string core=SafePaths.Under(game,"BepInEx/core/BepInEx.dll");bool exists=File.Exists(core);
            if(exists && AssemblyName.GetAssemblyName(core).Version.Major!=5)
                throw new InstallException(Lang.T("В игре установлен другой загрузчик BepInEx. Для этой сборки нужен BepInEx 5.","The game has a different BepInEx loader. This build needs BepInEx 5.","У грі встановлено інший завантажувач BepInEx. Для цієї збірки потрібен BepInEx 5."));
            string loader=Path.Combine(workspace,"loader");Directory.CreateDirectory(loader);
            using(var zip=ZipFile.OpenRead(package.FilePath("BepInExPack_PEAK.zip")))
            {
                var anchors=zip.Entries.Where(e=>e.FullName.Replace('\\','/').EndsWith("BepInEx/core/BepInEx.dll",StringComparison.OrdinalIgnoreCase)).ToArray();
                if(anchors.Length!=1)throw new InstallException(Lang.T("Некорректный архив BepInEx.","Invalid BepInEx archive.","Некоректний архів BepInEx."));
                string full=anchors[0].FullName.Replace('\\','/');string prefix=full.Substring(0,full.Length-"BepInEx/core/BepInEx.dll".Length);
                var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach(var entry in zip.Entries)
                {
                    token.ThrowIfCancellationRequested();string name=entry.FullName.Replace('\\','/');
                    if(entry.Name.Length==0 || !name.StartsWith(prefix,StringComparison.Ordinal))continue;
                    string relative=SafePaths.Relative(name.Substring(prefix.Length));
                    if(!seen.Add(relative)||entry.Length>32L*1024*1024)throw new InstallException(Lang.T("Некорректный файл BepInEx.","Invalid BepInEx file.","Некоректний файл BepInEx."));
                    string target=SafePaths.Under(game,relative);
                    if(File.Exists(target) && (exists || (relative!="winhttp.dll" && relative!="doorstop_config.ini")))continue;
                    string staged=SafePaths.Under(loader,relative);Directory.CreateDirectory(Path.GetDirectoryName(staged));
                    using(var input=entry.Open())using(var output=new FileStream(staged,FileMode.CreateNew,FileAccess.Write))PackageContents.Copy(input,output,token);
                    if(File.Exists(target))
                    {
                        if(Hashes.File(target,token)!=Hashes.File(staged,token))
                            throw new InstallException(Lang.T("В папке игры уже есть другой ","The game folder already has a different ","У теці гри вже є інший ")+relative+Lang.T(". Автоматическая замена остановлена; укажите чистую установку PEAK.",". Automatic replacement stopped; choose a clean PEAK install.",". Автоматичну заміну зупинено; виберіть чисту інсталяцію PEAK."));
                        continue;
                    }
                    operations.Add(new Operation(relative,staged));
                }
                if(!seen.Contains("winhttp.dll")||!seen.Contains("doorstop_config.ini"))throw new InstallException(Lang.T("В комплекте BepInEx отсутствуют файлы запуска.","The BepInEx package is missing its startup files.","У комплекті BepInEx немає файлів запуску."));
            }
            return !exists;
        }
        private List<Exception> Rollback(List<Operation> applied,List<string> directories)
        {
            var errors=new List<Exception>();
            for(int i=applied.Count-1;i>=0;i--)
            {
                var op=applied[i];
                try
                {
                    if(op.Source!=null && File.Exists(op.Target) && Hashes.File(op.Target,CancellationToken.None)!=op.NewHash)
                        throw new IOException("A concurrent change prevents rollback of "+op.Relative);
                    if(op.Backup!=null)ReplaceFile(op.Backup,op.Target,CancellationToken.None);
                    else if(File.Exists(op.Target))File.Delete(op.Target);
                }
                catch(Exception ex){errors.Add(ex);log.Write("ROLLBACK ERROR: "+ex);}
            }
            // Keep backups; remove only newly created empty directories.
            for(int i=directories.Count-1;i>=0;i--)try{if(Directory.Exists(directories[i])&&!Directory.EnumerateFileSystemEntries(directories[i]).Any())Directory.Delete(directories[i]);}catch{}
            return errors;
        }
        private static void ReplaceFile(string source,string target,CancellationToken token)
        {
            string temp=target+".pwc-"+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                CopyFile(source,temp,token);token.ThrowIfCancellationRequested();
                if(File.Exists(target))File.Replace(temp,target,null);else File.Move(temp,target);
            }
            finally{if(File.Exists(temp))File.Delete(temp);}
        }
        private static void CopyFile(string source,string target,CancellationToken token)
        {using(var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read))using(var output=new FileStream(target,FileMode.Create,FileAccess.Write))PackageContents.Copy(input,output,token);}
        private static void EnsureDirectory(string path,List<string> created)
        {
            if(Directory.Exists(path))return;
            string parent=Path.GetDirectoryName(path);if(!String.IsNullOrEmpty(parent)&&!Directory.Exists(parent))EnsureDirectory(parent,created);
            Directory.CreateDirectory(path);created.Add(path);
        }
        private static void RejectReparseChildren(string game,string directory)
        {
            string current=directory;
            while(current.Length>game.Length)
            {
                if(Directory.Exists(current)&&(File.GetAttributes(current)&FileAttributes.ReparsePoint)!=0)
                    throw new InstallException(Lang.T("Папка мода является ссылкой на другую папку: ","The mod folder is a link to another folder: ","Тека мода є посиланням на іншу теку: ")+current+Lang.T(". Выберите обычную установку игры.",". Choose a regular game install.",". Виберіть звичайну інсталяцію гри."));
                current=Path.GetDirectoryName(current);if(current==null)break;
            }
        }
        internal static IEnumerable<string> FindOldPlugins(string root)
        {
            var queue=new Queue<string>();queue.Enqueue(root);int walked=0;
            while(queue.Count>0)
            {
                if(++walked>10000)throw new InstallException(Lang.T("Слишком много вложенных папок плагинов.","Too many nested plugin folders.","Забагато вкладених тек плагінів."));
                string dir=queue.Dequeue();
                foreach(string file in Directory.EnumerateFiles(dir,"PeakWebcam.dll"))yield return file;
                foreach(string child in Directory.EnumerateDirectories(dir))
                    if((File.GetAttributes(child)&FileAttributes.ReparsePoint)==0)queue.Enqueue(child);
            }
        }
        private static void CheckProcesses(string game)
        {
            string exe=Path.Combine(game,"PEAK.exe");string ffmpeg=SafePaths.Under(game,"BepInEx/plugins/PeakWebcam/ffmpeg.exe");
            foreach(string name in new[]{"PEAK","ffmpeg"})foreach(var process in Process.GetProcessesByName(name))
            {
                using(process)
                {
                    string path;
                    try{path=process.MainModule.FileName;}catch{if(name=="PEAK")throw new InstallException(Lang.T("Закройте PEAK и попробуйте снова.","Close PEAK and try again.","Закрийте PEAK і спробуйте ще раз."));else continue;}
                    if(String.Equals(path,exe,StringComparison.OrdinalIgnoreCase)||String.Equals(path,ffmpeg,StringComparison.OrdinalIgnoreCase))
                        throw new InstallException(Lang.T("PEAK или её видеопроцесс ещё работает. Закройте игру и попробуйте снова.","PEAK or its video process is still running. Close the game and try again.","PEAK або її відеопроцес ще працює. Закрийте гру і спробуйте ще раз."));
                }
            }
        }
        private static void CheckSpace(string game)
        {
            string root=Path.GetPathRoot(game);if(root.StartsWith("\\\\"))return;
            var drive=new DriveInfo(root);if(drive.IsReady && drive.AvailableFreeSpace<300L*1024*1024)
                throw new InstallException(Lang.T("Для установки и резервной копии требуется не менее 300 МБ свободного места.","Installation and the backup need at least 300 MB of free space.","Для встановлення й резервної копії потрібно щонайменше 300 МБ вільного місця."));
        }
        private sealed class Operation
        {
            internal readonly string Relative,Source;
            internal string Target,Backup,OriginalHash,NewHash;
            internal Operation(string relative,string source){Relative=relative;Source=source;}
        }
    }

    internal sealed class InstallLock : IDisposable
    {
        private readonly Mutex mutex;
        private InstallLock(Mutex mutex){this.mutex=mutex;}
        internal static InstallLock Acquire(string game)
        {
            string hash;
            using(var bytes=new MemoryStream(Encoding.UTF8.GetBytes(Path.GetFullPath(game).ToUpperInvariant())))hash=Hashes.Stream(bytes,CancellationToken.None);
            var mutex=new Mutex(false,"Local\\PeakWebcamSetup-"+hash.Substring(0,32));
            bool owned=false;
            try
            {
                try{owned=mutex.WaitOne(0);}catch(AbandonedMutexException){owned=true;}
                if(!owned)throw new InstallException(Lang.T("Другой установщик PEAK Webcam уже работает с этой папкой. Дождитесь его завершения.","Another PEAK Webcam installer is already working with this folder. Wait until it finishes.","Інший інсталятор PEAK Webcam уже працює з цією текою. Дочекайтеся його завершення."));
                return new InstallLock(mutex);
            }
            catch{mutex.Dispose();throw;}
        }
        public void Dispose(){mutex.ReleaseMutex();mutex.Dispose();}
    }
}
