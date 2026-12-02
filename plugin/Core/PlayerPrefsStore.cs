using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PeakWebcam
{
    // Per-player choices (hide, size) keyed by a persistent identity (Photon UserId, then the
    // "UserID" custom property, then the nickname - chosen by the caller), so they survive
    // rejoins and new actor numbers. File: {"<id>":{"hidden":true,"scale":1.4,"name":"..."}}.
    // Entries of players who are offline are kept. A damaged file is renamed aside and replaced,
    // never fatal. Main thread only; Save() is a small synchronous write - call it on a change,
    // not per frame.
    public sealed class PlayerPrefsStore
    {
        public const float MinScale = .25f, MaxScale = 4f;
        public sealed class Entry
        {
            public bool Hidden;
            public float Scale = 1f;
            public string Name = "";
            internal bool IsDefault => !Hidden && Math.Abs(Scale - 1f) < .0001f;
        }

        readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        readonly Action<string> log;
        public readonly string Path;
        public bool Dirty { get; private set; }
        public string LastBackup { get; private set; }   // where the last damaged file was moved, null if none
        public int Count => entries.Count;
        public IEnumerable<KeyValuePair<string, Entry>> Entries => entries;

        public PlayerPrefsStore(string path, Action<string> log = null) { Path = path; this.log = log; }

        public void Load()
        {
            entries.Clear(); Dirty = false;
            string text;
            try
            {
                if (!File.Exists(Path)) return;
                text = File.ReadAllText(Path, Encoding.UTF8);
            }
            catch (Exception ex) { log?.Invoke("player prefs unreadable: " + ex.Message); return; }
            if (string.IsNullOrWhiteSpace(text)) return;
            JObject root;
            try
            {
                var token = JToken.Parse(text);
                root = token as JObject;
                if (root == null) throw new JsonException("root is " + token.Type);
            }
            catch (Exception ex)
            {
                log?.Invoke("player prefs damaged (" + ex.Message + "); starting fresh");
                Backup();
                Dirty = true; Save();
                return;
            }
            int skipped = 0;
            foreach (var property in root.Properties())
            {
                if (string.IsNullOrEmpty(property.Name)) { skipped++; continue; }
                if (!(property.Value is JObject item)) { skipped++; continue; }
                try
                {
                    var entry = new Entry
                    {
                        Hidden = item.Value<bool?>("hidden") ?? false,
                        Scale = ClampScale(item.Value<float?>("scale") ?? 1f),
                        Name = item.Value<string>("name") ?? ""
                    };
                    if (!entry.IsDefault) entries[property.Name] = entry;
                }
                catch { skipped++; }
            }
            if (skipped > 0) { log?.Invoke("player prefs: skipped " + skipped.ToString(CultureInfo.InvariantCulture) + " bad entries"); Dirty = true; }
        }

        public bool IsHidden(string id) { Entry e; return id != null && entries.TryGetValue(id, out e) && e.Hidden; }
        public float ScaleOf(string id) { Entry e; return id != null && entries.TryGetValue(id, out e) ? e.Scale : 1f; }
        public bool TryGet(string id, out Entry entry) { entry = null; return id != null && entries.TryGetValue(id, out entry); }

        public void SetHidden(string id, bool hidden, string name = null) { Change(id, name, e => e.Hidden = hidden); }
        public void SetScale(string id, float scale, string name = null) { float s = ClampScale(scale); Change(id, name, e => e.Scale = s); }

        // Refresh the display name of a known entry (e.g. a hidden player who renamed).
        public void Remember(string id, string name)
        {
            Entry e;
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name) || !entries.TryGetValue(id, out e) || e.Name == name) return;
            e.Name = name; Dirty = true;
        }

        public void Forget(string id) { if (id != null && entries.Remove(id)) Dirty = true; }

        void Change(string id, string name, Action<Entry> apply)
        {
            if (string.IsNullOrEmpty(id)) return;
            Entry e;
            if (!entries.TryGetValue(id, out e)) e = new Entry();
            bool hidden = e.Hidden; float scale = e.Scale; string oldName = e.Name;
            apply(e);
            if (!string.IsNullOrEmpty(name)) e.Name = name;
            if (e.IsDefault) { if (entries.Remove(id)) Dirty = true; return; }
            if (!entries.ContainsKey(id)) { entries[id] = e; Dirty = true; return; }
            if (hidden != e.Hidden || scale != e.Scale || oldName != e.Name) Dirty = true;
        }

        public bool Save()
        {
            if (!Dirty) return true;
            try
            {
                var root = new JObject();
                var keys = new List<string>(entries.Keys); keys.Sort(StringComparer.Ordinal);
                foreach (string key in keys)
                {
                    var e = entries[key];
                    root[key] = new JObject { ["hidden"] = e.Hidden, ["scale"] = Math.Round(e.Scale, 3), ["name"] = e.Name ?? "" };
                }
                string directory = System.IO.Path.GetDirectoryName(Path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                string temp = Path + ".tmp";
                File.WriteAllText(temp, root.ToString(Formatting.Indented), new UTF8Encoding(false));
                if (!File.Exists(Path)) File.Move(temp, Path);
                else
                {
                    try { File.Replace(temp, Path, null); }
                    catch (Exception) { File.Copy(temp, Path, true); File.Delete(temp); }
                }
                Dirty = false;
                return true;
            }
            catch (Exception ex) { log?.Invoke("player prefs not saved: " + ex.Message); return false; }
        }

        void Backup()
        {
            try
            {
                string target = Path + ".bad-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                for (int i = 2; File.Exists(target); i++) target = Path + ".bad-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + i.ToString(CultureInfo.InvariantCulture);
                File.Move(Path, target);
                LastBackup = target;
                log?.Invoke("player prefs backed up to " + target);
            }
            catch (Exception ex) { log?.Invoke("player prefs backup failed: " + ex.Message); }
        }

        static float ClampScale(float s) => float.IsNaN(s) || float.IsInfinity(s) ? 1f : Math.Max(MinScale, Math.Min(MaxScale, s));
    }
}
