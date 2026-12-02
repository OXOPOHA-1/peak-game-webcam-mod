using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace PeakWebcamSetup
{
    internal static class GameDiscovery
    {
        internal static string[] Find()
        {
            var roots=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ReadSteam(Registry.CurrentUser,@"Software\Valve\Steam",roots);
            ReadSteam(Registry.LocalMachine,@"SOFTWARE\WOW6432Node\Valve\Steam",roots);
            ReadSteam(Registry.LocalMachine,@"SOFTWARE\Valve\Steam",roots);
            foreach(string folder in new[]{Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)})
                if(!String.IsNullOrEmpty(folder))roots.Add(Path.Combine(folder,"Steam"));
            var candidates=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(string root in roots)
            {
                candidates.Add(Path.Combine(root,"steamapps","common","PEAK"));
                try
                {
                    string vdf=Path.Combine(root,"steamapps","libraryfolders.vdf");
                    if(File.Exists(vdf))foreach(string library in Libraries(File.ReadAllText(vdf)))candidates.Add(Path.Combine(library,"steamapps","common","PEAK"));
                }
                catch(IOException){}catch(UnauthorizedAccessException){}
            }
            return candidates.Where(p=>File.Exists(Path.Combine(p,"PEAK.exe"))).OrderBy(p=>p,StringComparer.OrdinalIgnoreCase).ToArray();
        }
        internal static string[] Libraries(string text)
        {
            return Regex.Matches(text,"\"path\"\\s+\"((?:\\\\.|[^\"])*)\"").Cast<Match>()
                .Select(m=>m.Groups[1].Value.Replace("\\\\","\\")).Where(p=>p.Length>0).ToArray();
        }
        // Builds that circulated before 0.5.0, so the installer can name what it replaces. After the
        // build code comes either one name for every language or the Russian, English and Ukrainian names.
        private static readonly string[][] Known={
            new[]{"9874fbaa","0.4.1"},new[]{"54140773","0.4.2 Linux"},
            new[]{"af2bb907","0.4.3 из PEAK Director","0.4.3 from PEAK Director","0.4.3 з PEAK Director"},
            new[]{"c009655b","0.4.3 Linux из PEAK Director","0.4.3 Linux from PEAK Director","0.4.3 Linux з PEAK Director"},
            new[]{"b6a0f9e1","0.4.3"},new[]{"8cd9bfa3","0.4.3 Linux"}};
        internal static InstalledState Inspect(string folder,string packageBuild)
        {
            var state=new InstalledState();
            string game;
            try{game=InstallEngine.ValidateTarget(folder);}catch(InstallException){return state;}
            state.Valid=true;
            state.Director=Directory.Exists(Path.Combine(game,"PeakDirector"))||Directory.Exists(Path.Combine(game,"PeakDirectorClient"))||Directory.Exists(Path.Combine(game,"BepInEx","plugins","PeakDirector"));
            string plugins=Path.Combine(game,"BepInEx","plugins"),canonical=Path.Combine(plugins,"PeakWebcam","PeakWebcam.dll");
            string dll=File.Exists(canonical)?canonical:null;
            try{if(dll==null&&Directory.Exists(plugins))dll=InstallEngine.FindOldPlugins(plugins).FirstOrDefault();}
            catch(IOException){}catch(UnauthorizedAccessException){}catch(InstallException){}
            state.Disabled=dll==null&&File.Exists(canonical+".disabled");
            if(dll==null)return state;
            state.Present=true;state.Path=dll;
            state.Build=Hashes.File(dll,CancellationToken.None).Substring(0,8);
            try{state.Version=AssemblyName.GetAssemblyName(dll).Version.ToString(3);}catch(Exception){state.Version="";}
            if(state.Build==packageBuild)state.Label=Lang.T("эта же сборка","same build","та сама збірка");
            else foreach(string[] known in Known)if(known[0]==state.Build)state.Label=known.Length==4?Lang.T(known[1],known[2],known[3]):known[1];
            if(state.Label.Length==0&&state.Director)state.Label=Lang.T("возможно, из PEAK Director","possibly from PEAK Director","можливо, з PEAK Director");
            return state;
        }
        private static void ReadSteam(RegistryKey hive,string name,HashSet<string> values)
        {
            try
            {
                using(var key=hive.OpenSubKey(name))
                {
                    if(key==null)return;
                    foreach(string value in new[]{"SteamPath","InstallPath"})
                    {string path=key.GetValue(value) as string;if(!String.IsNullOrWhiteSpace(path))values.Add(path);}
                }
            }
            catch(System.Security.SecurityException){}catch(UnauthorizedAccessException){}
        }
    }

    internal sealed class InstalledState
    {
        internal bool Valid,Present,Disabled,Director;
        internal string Version="",Build="",Label="",Path="";
        internal string Summary(string version,string build)
        {
            string now=Present?(Version.Length>0?Version+" · ":"")+Build+(Label.Length>0?" ("+Label+")":""):Disabled?Lang.T("мод отключён PEAK Director","mod disabled by PEAK Director","PEAK Director вимкнув мод"):Lang.T("мода нет","nothing","мода немає");
            return Lang.T("Сейчас установлено: ","Installed now: ","Зараз встановлено: ")+now+Lang.T(" → Будет: "," → Will install: "," → Буде: ")+version+" · "+build;
        }
    }
}
