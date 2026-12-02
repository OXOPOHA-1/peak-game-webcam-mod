using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BepInEx.Configuration;

// Usage:
//   ReleaseCheck identity --dll <PeakWebcam.dll> --version <x.y.z> --protocol <n> --variant windows|linux
//   ReleaseCheck config   --dll <PeakWebcam.dll> --cfg <default.cfg> [--schema 7]
// Prints one JSON object on success; prints FAIL lines and exits 1 otherwise.
// Runs outside Unity: it only reflects over the plugin and constructs WebcamSettings, which therefore
// must stay free of Unity engine calls.
static class ReleaseCheck
{
    static readonly string GameDir = System.Linq.Enumerable.First(System.Reflection.CustomAttributeExtensions.GetCustomAttributes<System.Reflection.AssemblyMetadataAttribute>(typeof(ReleaseCheck).Assembly), a => a.Key == "PeakGameDir").Value;
    static readonly string GameManaged = System.IO.Path.Combine(GameDir, @"PEAK_Data\Managed");
    static readonly string LoaderCore = System.IO.Path.Combine(GameDir, @"BepInEx\core");
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    static readonly List<string> problems = new List<string>();

    // The product default. null = the key must be shipped, any value.
    static readonly Dictionary<string, string> Product = new Dictionary<string, string>
    {
        {"Webcam.Enabled","false"},{"Webcam.ShowSelf",null},{"Webcam.Broadcast",null},{"Webcam.DeviceName",""},
        {"Webcam.CaptureWidth",null},{"Webcam.CaptureHeight",null},{"Webcam.CaptureFps",null},
        {"Webcam.SendFps","15"},{"Webcam.BitrateKbps","300"},{"Webcam.DisplaySize",null},{"Webcam.MaxDisplayDistance","250"},
        {"Webcam.Shape",null},{"Webcam.Mirror",null},{"Webcam.FlipVertical",null},{"Webcam.ThirdPersonTest","false"},
        {"Webcam.FfmpegPath",""},{"Webcam.MenuKey","F4"},{"Webcam.ToggleKey","F3"},{"Webcam.InspectKey","F5"},
        {"Camera.AutoFallback","true"},{"Camera.CaptureMode","Auto"},
        {"Network.Receive",null},{"Network.MaxRemote","16"},{"Network.VideoChannel","Auto"},{"Network.Fec","All"},
        {"Video.Size","320"},{"Video.Preset","Auto"},
        {"Display.HeadGap",null},{"Display.SpeakingRing","false"},
        {"UI.HudMode","Problems"},{"UI.HudCorner","TopRight"},{"UI.Toasts","true"},{"UI.Dock","Center"},{"UI.Language","Auto"},{"UI.MenuScale","1"},
        {"Hotkeys.Menu","F4"},{"Hotkeys.Camera","F3"},{"Hotkeys.Inspect","F5"},
    };
    // Config values that must be spelled exactly like the C# enums of plugin\Core\Contracts.cs.
    static readonly Dictionary<string, string> Enums = new Dictionary<string, string>
    {
        {"Video.Preset","PeakWebcam.QualityPreset"},{"Camera.CaptureMode","PeakWebcam.CaptureModeSetting"},
        {"Network.VideoChannel","PeakWebcam.VideoChannelMode"},{"Network.Fec","PeakWebcam.FecMode"},
        {"UI.HudMode","PeakWebcam.HudMode"},{"UI.HudCorner","PeakWebcam.HudCorner"},{"UI.Dock","PeakWebcam.MenuDock"},{"UI.Language","PeakWebcam.UiLanguage"},
    };
    // The installers of PEAK Director (another mod by the same author) reject a shipped default.cfg without these lines.
    static readonly string[] DirectorLines =
    {
        @"(?m)^Enabled[ \t]*=[ \t]*false[ \t]*\r?$", @"(?m)^AutoFallback[ \t]*=[ \t]*(true|false)[ \t]*\r?$",
        @"(?m)^DeviceName[ \t]*=[ \t]*\r?$", @"(?m)^FfmpegPath[ \t]*=[ \t]*\r?$",
    };

    static int Main(string[] args)
    {
        try
        {
            var o = Options(args);
            string managed = o.GetValueOrDefault("managed", GameManaged), core = o.GetValueOrDefault("core", LoaderCore);
            AssemblyLoadContext.Default.Resolving += (context, name) =>
            {
                foreach (string folder in new[] { managed, core })
                {
                    string path = Path.Combine(folder, name.Name + ".dll");
                    if (File.Exists(path)) return context.LoadFromAssemblyPath(path);
                }
                return null;
            };
            object result = args.Length == 0 ? null : args[0] == "identity" ? Identity(o) : args[0] == "config" ? Config(o) : null;
            if (result == null) { Console.Error.WriteLine("usage: ReleaseCheck identity|config --dll <path> ..."); return 2; }
            if (problems.Count > 0) { foreach (string p in problems) Console.Error.WriteLine("FAIL " + p); return 1; }
            Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine("FAIL " + (e is TargetInvocationException && e.InnerException != null ? e.InnerException : e)); return 1; }
    }

    static void Expect(bool ok, string message) { if (!ok) problems.Add(message); }
    static Dictionary<string, string> Options(string[] args)
    {
        var o = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 1; i + 1 < args.Length; i += 2)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException("unexpected argument " + args[i]);
            o[args[i].Substring(2)] = args[i + 1];
        }
        return o;
    }
    static string Need(Dictionary<string, string> o, string name)
    {
        string value;
        if (!o.TryGetValue(name, out value) || value.Length == 0) throw new ArgumentException("--" + name + " is required");
        return value;
    }

    static object Identity(Dictionary<string, string> o)
    {
        string dll = Path.GetFullPath(Need(o, "dll")), version = Need(o, "version"), variant = Need(o, "variant");
        int protocol = int.Parse(Need(o, "protocol"), CultureInfo.InvariantCulture);
        byte[] bytes = File.ReadAllBytes(dll);
        string sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var asm = Assembly.LoadFrom(dll);
        var name = asm.GetName();
        Expect(name.Name == "PeakWebcam", "assembly name is " + name.Name + ", PeakDirector resolves PeakWebcam");
        Expect(name.Version != null && name.Version.ToString(3) == version, "assembly version " + name.Version + " differs from the project version " + version);
        var plugin = asm.GetType("PeakWebcam.Plugin");
        Expect(plugin != null, "type PeakWebcam.Plugin is missing");
        string guid = null, pluginVersion = null;
        if (plugin != null)
            foreach (var a in plugin.CustomAttributes)
                if (a.AttributeType.FullName == "BepInEx.BepInPlugin" && a.ConstructorArguments.Count == 3)
                { guid = a.ConstructorArguments[0].Value as string; pluginVersion = a.ConstructorArguments[2].Value as string; }
        Expect(guid == "black.peak.webcam", "BepInPlugin GUID is " + guid + "; the config file name and PeakDirector need black.peak.webcam");
        Expect(pluginVersion == version, "BepInPlugin version " + pluginVersion + " differs from the project version " + version);
        // BuildInfo.Version is what peers advertise in pwcv ("0.5.0+abcd1234").
        var advertised = asm.GetType("PeakWebcam.BuildInfo")?.GetField("Version", BindingFlags.Public | BindingFlags.Static);
        if (advertised != null && advertised.IsLiteral)
            Expect((advertised.GetRawConstantValue() as string) == version, "BuildInfo.Version " + advertised.GetRawConstantValue() + " differs from the project version " + version);
        int? actual = null;
        var field = asm.GetType("PeakWebcam.WebcamProtocol")?.GetField("Version", BindingFlags.Public | BindingFlags.Static);
        if (field != null && field.IsLiteral) actual = Convert.ToInt32(field.GetRawConstantValue(), CultureInfo.InvariantCulture);
        Expect(actual == protocol, "WebcamProtocol.Version is " + (actual.HasValue ? actual.Value.ToString(CultureInfo.InvariantCulture) : "missing") + ", expected " + protocol);
        DirectorContract(plugin);
        Expect(Contains(bytes, Encoding.ASCII.GetBytes("black.peak.webcam")), "byte string black.peak.webcam is missing (Linux combined_backend.py checks it)");
        foreach (string flag in new[] { "-peakWebcamAudit", "-peakWebcamRenderAudit" })
            Expect(Contains(bytes, Encoding.Unicode.GetBytes(flag)), "command-line flag " + flag + " is missing (PeakDirector audit scripts pass it)");
        string detected = Variant(asm);
        Expect(detected == variant, "build variant is " + detected + ", expected " + variant);
        return new { assembly = name.Name, version = name.Version?.ToString(3), pluginVersion, guid, protocol = actual, variant = detected, build = sha.Substring(0, 8), sha256 = sha, bytes = bytes.Length };
    }

    // PEAK Director binds these names by reflection: they must keep resolving.
    static void DirectorContract(Type plugin)
    {
        if (plugin == null) return;
        var instance = plugin.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Expect(instance != null && instance.PropertyType == plugin, "PeakDirector contract: static property Plugin.Instance");
        var runtime = plugin.GetProperty("Runtime", Any)?.PropertyType;
        Expect(runtime != null, "PeakDirector contract: property Plugin.Runtime");
        if (runtime == null) return;
        var remote = runtime.GetNestedType("Remote", BindingFlags.Public | BindingFlags.NonPublic);
        var remotes = runtime.GetField("remotes", Any)?.FieldType;
        Expect(remotes != null && typeof(IDictionary).IsAssignableFrom(remotes) && remotes.IsGenericType
            && remotes.GetGenericArguments()[0] == typeof(int) && remotes.GetGenericArguments()[1] == remote,
            "PeakDirector contract: field " + runtime.Name + ".remotes must stay Dictionary<int,Remote>");
        var preview = runtime.GetProperty("SelfPreview", Any);
        Expect(preview != null && IsTexture(preview.PropertyType), "PeakDirector contract: " + runtime.Name + ".SelfPreview must return a Texture");
        var video = remote?.GetField("Texture", Any)?.FieldType.GetProperty("Texture", Any);
        Expect(video != null && IsTexture(video.PropertyType), "PeakDirector contract: field Remote.Texture whose type has a Texture property");
    }
    static bool IsTexture(Type type)
    {
        for (; type != null; type = type.BaseType) if (type.FullName == "UnityEngine.Texture") return true;
        return false;
    }
    // The Linux/Proton build routes every ffmpeg launch through the bridge prefix.
    static string Variant(Assembly asm)
    {
        var resolve = asm.GetType("PeakWebcam.FfmpegLocator")?.GetMethod("Resolve", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string), typeof(string) }, null);
        if (resolve == null) return "unknown (FfmpegLocator.Resolve missing)";
        string folder = Path.Combine(Path.GetTempPath(), "pwc-variant-" + Guid.NewGuid().ToString("N"));
        var result = resolve.Invoke(null, new object[] { "", folder }) as string;
        return result != null && result.StartsWith("pwc-linux:", StringComparison.Ordinal) ? "linux" : "windows";
    }
    static bool Contains(byte[] haystack, byte[] needle)
    {
        for (int i = 0; i + needle.Length <= haystack.Length; i++)
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle)) return true;
        return false;
    }

    static object Config(Dictionary<string, string> o)
    {
        string dll = Path.GetFullPath(Need(o, "dll")), path = Path.GetFullPath(Need(o, "cfg"));
        string schema = o.GetValueOrDefault("schema", "7");
        string text = File.ReadAllText(path);
        foreach (string pattern in DirectorLines) Expect(Regex.IsMatch(text, pattern), "default.cfg has no line matching " + pattern + " (PeakDirector installers require it)");
        var shipped = Parse(text);
        string value;
        foreach (var pair in Product)
        {
            if (!shipped.TryGetValue(pair.Key, out value)) { problems.Add("default.cfg lacks [" + pair.Key.Replace(".", "] ")); continue; }
            Expect(pair.Value == null || pair.Value == value, "default.cfg " + pair.Key + " = " + value + ", the product default is " + pair.Value);
        }
        Expect(shipped.TryGetValue("Internal.Schema", out value) && value == schema, "default.cfg must declare [Internal] Schema = " + schema);

        var asm = Assembly.LoadFrom(dll);
        foreach (var pair in Enums)
        {
            var type = asm.GetType(pair.Value);
            Expect(type != null && type.IsEnum, "enum " + pair.Value + " is missing from the plugin");
            if (type != null && type.IsEnum && shipped.TryGetValue(pair.Key, out value))
                Expect(Enum.GetNames(type).Contains(value, StringComparer.Ordinal), pair.Key + " = " + value + " is not a " + pair.Value + " name (" + string.Join("/", Enum.GetNames(type)) + ")");
        }
        var key = Assembly.Load(new AssemblyName("Unity.InputSystem")).GetType("UnityEngine.InputSystem.Key");
        foreach (string hotkey in new[] { "Hotkeys.Menu", "Hotkeys.Camera", "Hotkeys.Inspect" })
            if (shipped.TryGetValue(hotkey, out value)) Expect(key != null && Enum.GetNames(key).Contains(value, StringComparer.Ordinal), hotkey + " = " + value + " is not an InputSystem Key name");

        string temp = Path.Combine(Path.GetTempPath(), "pwc-config-check-" + Guid.NewGuid().ToString("N") + ".cfg");
        File.Copy(path, temp);
        try
        {
            var settings = asm.GetType("PeakWebcam.WebcamSettings");
            Expect(settings != null, "type PeakWebcam.WebcamSettings is missing");
            if (settings == null) return null;
            var config = new ConfigFile(temp, false);
            Activator.CreateInstance(settings, config);
            var bound = new Dictionary<string, ConfigEntryBase>(StringComparer.Ordinal);
            foreach (var definition in config.Keys) bound[definition.Section + "." + definition.Key] = config[definition];
            foreach (var pair in shipped)
            {
                ConfigEntryBase entry;
                if (!bound.TryGetValue(pair.Key, out entry)) { problems.Add("[" + pair.Key.Replace(".", "] ") + " is shipped but the plugin does not bind it (name mismatch?)"); continue; }
                string loaded = entry.GetSerializedValue();
                Expect(loaded == pair.Value, pair.Key + ": the plugin turned the shipped '" + pair.Value + "' into '" + loaded + "' on load (parse failure, clamp or migration)");
                if (pair.Key == "Internal.Schema") continue;
                string coded = TomlTypeConverter.ConvertToString(entry.DefaultValue, entry.SettingType);
                Expect(coded == pair.Value, pair.Key + ": code default '" + coded + "' differs from the shipped '" + pair.Value + "' (there is one product default)");
            }
            var notShipped = bound.Keys.Where(k => !shipped.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal).ToArray();
            return new { cfg = path, sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant(), shipped = shipped.Count, bound = bound.Count, notShipped };
        }
        finally { try { File.Delete(temp); } catch (IOException) { } }
    }

    // Same reading rules as BepInEx ConfigFile: '#' comments, [Section], first '=' splits, both sides trimmed.
    static Dictionary<string, string> Parse(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        string section = null;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
            if (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal)) { section = line.Substring(1, line.Length - 2).Trim(); continue; }
            int eq = line.IndexOf('=');
            if (section == null || eq <= 0) { problems.Add("unparsable default.cfg line: " + line); continue; }
            string name = section + "." + line.Substring(0, eq).Trim();
            Expect(!result.ContainsKey(name), "default.cfg repeats " + name);
            result[name] = line.Substring(eq + 1).Trim();
        }
        return result;
    }
}
