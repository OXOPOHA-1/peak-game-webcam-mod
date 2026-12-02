using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Threading;

namespace PeakWebcamSetup
{
    internal interface IPackageSource
    {
        Stream Open();
        string ExpectedHash { get; }
    }

    internal sealed class EmbeddedPackage : IPackageSource
    {
        public Stream Open()
        {
            Stream stream = typeof(EmbeddedPackage).Assembly.GetManifestResourceStream("PeakWebcam.Package.zip");
            if (stream == null) throw new InstallException(Lang.T("В установщике отсутствует комплект файлов. Скопируйте EXE заново.","The installer's package is missing. Copy the EXE again.","В інсталяторі немає комплекту файлів. Скопіюйте EXE ще раз."));
            return stream;
        }

        public string ExpectedHash
        {
            get
            {
                using (Stream stream = typeof(EmbeddedPackage).Assembly.GetManifestResourceStream("PeakWebcam.Package.sha256"))
                {
                    if (stream == null) throw new InstallException(Lang.T("Не найдена контрольная сумма комплекта.","The package checksum is missing.","Не знайдено контрольну суму комплекту."));
                    using (var reader = new StreamReader(stream)) return reader.ReadToEnd().Trim().Split(' ', '\r', '\n')[0];
                }
            }
        }
    }

    [DataContract]
    internal sealed class PackageManifest
    {
        [DataMember(Name="version")] public string Version;
        [DataMember(Name="protocol")] public int Protocol;
        [DataMember(Name="build")] public string Build;
        [DataMember(Name="files")] public PackageFile[] Files;
    }
    [DataContract]
    internal sealed class PackageFile
    {
        [DataMember(Name="path")] public string Path;
        [DataMember(Name="sha256")] public string Hash;
        [DataMember(Name="bytes")] public long Bytes;
    }

    internal sealed class PackageContents : IDisposable
    {
        internal readonly string Root;
        internal readonly PackageManifest Manifest;
        private PackageContents(string root, PackageManifest manifest) { Root=root; Manifest=manifest; }

        internal static PackageContents Extract(IPackageSource source, string workspace, Action<InstallProgress> progress, CancellationToken token)
        {
            progress(new InstallProgress(3, Lang.T("Проверка целостности установщика…","Checking the installer…","Перевірка цілісності інсталятора…")));
            using (Stream sourceStream = source.Open())
            {
                string hash = Hashes.Stream(sourceStream, token);
                if (!String.Equals(hash, source.ExpectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new InstallException(Lang.T("Установщик повреждён: контрольная сумма не совпала. Скопируйте EXE ещё раз.","The installer is damaged: the checksum does not match. Copy the EXE again.","Інсталятор пошкоджено: контрольна сума не збіглася. Скопіюйте EXE ще раз."));
                sourceStream.Position=0;
                using (var archive = new ZipArchive(sourceStream, ZipArchiveMode.Read, true))
                {
                    var entries = new Dictionary<string,ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
                    long total=0;
                    foreach (var entry in archive.Entries)
                    {
                        if (entry.Name.Length==0) continue;
                        string name=SafePaths.Relative(entry.FullName);
                        if (entries.ContainsKey(name)) throw new InstallException(Lang.T("Повторяющийся путь в комплекте: ","Duplicate path in the package: ","Повторюваний шлях у комплекті: ")+name);
                        if (entry.Length<0 || entry.Length>180L*1024*1024) throw new InstallException(Lang.T("Некорректный размер файла в комплекте.","Wrong file size in the package.","Некоректний розмір файлу в комплекті."));
                        total+=entry.Length;
                        if (total>256L*1024*1024 || entries.Count>2000) throw new InstallException(Lang.T("Комплект превышает допустимый размер.","The package is larger than allowed.","Комплект перевищує допустимий розмір."));
                        entries.Add(name,entry);
                    }
                    ZipArchiveEntry manifestEntry;
                    if (!entries.TryGetValue("manifest.json",out manifestEntry) || manifestEntry.Length>1024*1024)
                        throw new InstallException(Lang.T("Отсутствует список файлов комплекта.","The package file list is missing.","Немає списку файлів комплекту."));
                    PackageManifest manifest;
                    using (var input=manifestEntry.Open())
                        manifest=(PackageManifest)new DataContractJsonSerializer(typeof(PackageManifest)).ReadObject(input);
                    if (manifest==null || manifest.Version!=ReleaseInfo.Version || manifest.Protocol!=ReleaseInfo.Protocol || manifest.Build!=ReleaseInfo.Build || manifest.Files==null || manifest.Files.Length==0)
                        throw new InstallException(Lang.T("Комплект не совпадает с версией установщика ","The package does not match installer version ","Комплект не відповідає версії інсталятора ")+ReleaseInfo.Version+" · "+ReleaseInfo.Build+Lang.T(". Скачайте установщик заново.",". Download the installer again.",". Завантажте інсталятор ще раз."));
                    var declared=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    string folder=System.IO.Path.Combine(workspace,"package");Directory.CreateDirectory(folder);
                    long done=0;
                    foreach (var file in manifest.Files)
                    {
                        token.ThrowIfCancellationRequested();
                        string name=SafePaths.Relative(file.Path);
                        ZipArchiveEntry entry;
                        if (!declared.Add(name) || !entries.TryGetValue(name,out entry) || file.Bytes!=entry.Length)
                            throw new InstallException(Lang.T("Состав комплекта не совпадает со списком файлов: ","The package does not match its file list: ","Вміст комплекту не збігається зі списком файлів: ")+name);
                        string destination=SafePaths.Under(folder,name);
                        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destination));
                        progress(new InstallProgress(8+(int)(24*done/Math.Max(1,total)),Lang.T("Распаковка: ","Unpacking: ","Розпакування: ")+System.IO.Path.GetFileName(name)));
                        using (var input=entry.Open()) using (var output=new FileStream(destination,FileMode.CreateNew,FileAccess.Write))
                            Copy(input,output,token);
                        if (!String.Equals(Hashes.File(destination,token),file.Hash,StringComparison.OrdinalIgnoreCase))
                            throw new InstallException(Lang.T("Повреждён файл комплекта: ","Damaged file in the package: ","Пошкоджено файл комплекту: ")+name);
                        done+=entry.Length;
                    }
                    foreach (string name in entries.Keys)
                        if (name!="manifest.json" && !declared.Contains(name)) throw new InstallException(Lang.T("Лишний файл в комплекте: ","Unexpected file in the package: ","Зайвий файл у комплекті: ")+name);
                    foreach (string name in new[]{"payload/PeakWebcam.dll","payload/ffmpeg.exe","payload/black.peak.webcam.cfg","payload/ffmpeg.LICENSE","BepInExPack_PEAK.zip"})
                        if (!File.Exists(SafePaths.Under(folder,name))) throw new InstallException(Lang.T("В комплекте отсутствует ","The package is missing ","У комплекті немає ")+name);
                    if (Hashes.File(SafePaths.Under(folder,"payload/PeakWebcam.dll"),token).Substring(0,8)!=manifest.Build)
                        throw new InstallException(Lang.T("Код сборки комплекта не совпадает с файлом мода. Скачайте установщик заново.","The package build code does not match the mod file. Download the installer again.","Код збірки комплекту не збігається з файлом мода. Завантажте інсталятор ще раз."));
                    return new PackageContents(folder,manifest);
                }
            }
        }

        internal string FilePath(string relative) { return SafePaths.Under(Root,relative); }
        internal static void Copy(Stream input,Stream output,CancellationToken token)
        {
            byte[] bytes=new byte[128*1024];int count;
            while ((count=input.Read(bytes,0,bytes.Length))>0) { token.ThrowIfCancellationRequested();output.Write(bytes,0,count); }
        }
        public void Dispose() { }
    }

    internal static class Hashes
    {
        internal static string File(string file,CancellationToken token)
        { using (var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read)) return Stream(stream,token); }
        internal static string Stream(Stream stream,CancellationToken token)
        {
            using (var sha=SHA256.Create())
            {
                byte[] buffer=new byte[128*1024];int count;
                while ((count=stream.Read(buffer,0,buffer.Length))>0) { token.ThrowIfCancellationRequested();sha.TransformBlock(buffer,0,count,buffer,0); }
                sha.TransformFinalBlock(new byte[0],0,0);
                return BitConverter.ToString(sha.Hash).Replace("-","").ToLowerInvariant();
            }
        }
    }

    internal static class SafePaths
    {
        internal static string Relative(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) throw new InstallException(Lang.T("Пустой путь в комплекте.","Empty path in the package.","Порожній шлях у комплекті."));
            string name=path.Replace('\\','/');
            if (name.StartsWith("/") || name.IndexOf(':')>=0 || name.IndexOf('\0')>=0 || name.Split('/').Any(p=>p==".."||p=="."||p.Length==0))
                throw new InstallException(Lang.T("Недопустимый путь в комплекте: ","Invalid path in the package: ","Неприпустимий шлях у комплекті: ")+name);
            return name;
        }
        internal static string Under(string root,string relative)
        {
            string prefix=System.IO.Path.GetFullPath(root).TrimEnd('\\')+"\\";
            string result=System.IO.Path.GetFullPath(System.IO.Path.Combine(root,Relative(relative).Replace('/','\\')));
            if (!result.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)) throw new InstallException(Lang.T("Путь вышел за пределы папки установки.","The path leads outside the install folder.","Шлях виходить за межі теки встановлення."));
            return result;
        }
    }
}
