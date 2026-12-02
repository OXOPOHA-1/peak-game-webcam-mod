using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace PeakWebcam.Media
{
    public static class CameraCatalog
    {
        public static CameraDevice[] Enumerate(string executable, CancellationToken token)
        {
            using (var p = new OwnedProcess(executable, "-hide_banner -list_devices true -f dshow -i dummy"))
            using (token.Register(p.SignalStop))
            {
                if (!p.Wait(8000)) throw new TimeoutException("Camera enumeration timed out");
                token.ThrowIfCancellationRequested();
                // stderr reader can finish just after the process handle is signalled.
                p.Dispose();
                return Parse(p.Error);
            }
        }
        public static CameraDevice[] Parse(string text)
        {
            var devices = new List<CameraDevice>(); CameraDevice current = null;
            foreach (string line in (text ?? "").Split('\n'))
            {
                var match = Regex.Match(line, "\"([^\"]+)\" \\(video\\)");
                if (match.Success)
                {
                    var name = match.Groups[1].Value;
                    current = new CameraDevice { Name = name, Id = name, Virtual = IsVirtual(name) };
                    devices.Add(current); continue;
                }
                match = Regex.Match(line, "Alternative name \"([^\"]+)\"");
                if (match.Success && current != null) { current.Id = match.Groups[1].Value; current = null; }
                else if (line.Contains("(audio)")) current = null;
            }
            return devices.ToArray();
        }
        public static bool IsVirtual(string name)
        {
            foreach (string word in new[] { "obs", "virtual", "manycam", "droidcam", "iriun", "epoccam", "snap camera" })
                if (name.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }
        // label: the saved friendly name (DeviceLabel). Used only when the saved id matches nothing,
        // e.g. a replugged USB camera that got a new instance path.
        public static List<CameraDevice> Order(CameraDevice[] devices, string preferred, bool fallback, string label = null)
        {
            var result = new List<CameraDevice>();
            foreach (var d in devices) if (Matches(d, preferred)) result.Add(d);
            if (result.Count == 0 && !string.IsNullOrEmpty(preferred) && !string.IsNullOrEmpty(label))
                foreach (var d in devices) if (d.Name == label) result.Add(d);
            if (!string.IsNullOrEmpty(preferred) && !fallback) return result;
            for (int phase = 0; phase < 2; phase++) foreach (var d in devices)
                if (d.Virtual == (phase == 1) && !result.Contains(d)) result.Add(d);
            return result;
        }
        // Whether a saved DeviceName value selects this device. Besides the exact id or name it accepts
        // the id as BepInEx hands it back after a save and load: BepInEx writes strings raw but unescapes
        // them on load, so a PnP id "@device_pnp_" + two backslashes + "?\usb#..." came back with one
        // backslash (configs written before WebcamSettings.Device stored ids escape-safe).
        public static bool Matches(CameraDevice d, string saved)
        {
            if (d == null || string.IsNullOrEmpty(saved)) return false;
            if (d.Id == saved || d.Name == saved) return true;
            if (string.IsNullOrEmpty(d.Id)) return false;
            return ConfigRoundTrip(d.Id) == saved || SameId(d.Id, saved);
        }
        // Ids compared with every run of backslashes collapsed to one, ignoring case.
        public static bool SameId(string a, string b) => a != null && b != null && string.Equals(Canonical(a), Canonical(b), StringComparison.Ordinal);
        public static string Canonical(string id)
        {
            if (string.IsNullOrEmpty(id)) return id ?? "";
            var b = new StringBuilder(id.Length);
            foreach (char c in id) { if (c == '\\' && b.Length > 0 && b[b.Length - 1] == '\\') continue; b.Append(char.ToLowerInvariant(c)); }
            return b.ToString();
        }
        // Exactly what BepInEx 5's TomlTypeConverter does to a raw string value on load (Unescape).
        public static string ConfigRoundTrip(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            var b = new StringBuilder(text.Length); int i = 0;
            while (i < text.Length)
            {
                int at = text.IndexOf('\\', i);
                if (at < 0 || at == text.Length - 1) at = text.Length;
                b.Append(text, i, at - i);
                if (at >= text.Length) break;
                char c = text[at + 1];
                switch (c)
                {
                    case '0': b.Append('\0'); break;
                    case 'a': b.Append('\a'); break;
                    case 'b': b.Append('\b'); break;
                    case 't': b.Append('\t'); break;
                    case 'n': b.Append('\n'); break;
                    case 'v': b.Append('\v'); break;
                    case 'f': b.Append('\f'); break;
                    case 'r': b.Append('\r'); break;
                    case '\'': b.Append('\''); break;
                    case '"': b.Append('"'); break;
                    case '\\': b.Append('\\'); break;
                    default: b.Append('\\').Append(c); break;
                }
                i = at + 2;
            }
            return b.ToString();
        }
        // The only device a retry may open: the pinned one by id, else by name (a replugged USB camera
        // can get a new instance id), else the pinned entry itself so the attempt reports the real error.
        public static List<CameraDevice> Reopen(CameraDevice[] devices, CameraDevice pinned)
        {
            foreach (var d in devices) if (d.Id == pinned.Id) return new List<CameraDevice> { d };
            foreach (var d in devices) if (d.Name == pinned.Name) return new List<CameraDevice> { d };
            return new List<CameraDevice> { pinned };
        }
    }
}
