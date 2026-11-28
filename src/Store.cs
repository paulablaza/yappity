using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace Yappity
{
    public sealed class Settings
    {
        public string ApiKeyProtected { get; set; }
        public int ShortcutVk { get; set; }
        public int ShortcutMods { get; set; }
        public string Mode { get; set; }          // "toggle" or "hold"
        public string Output { get; set; }        // "paste" (default), "type" or "history"
        public string SpeechModel { get; set; }
        public string CleanupModel { get; set; }  // empty means no cleanup
        public string Language { get; set; }      // empty = auto, "mixed-tl" = English + Tagalog, or a code
        public string Vocabulary { get; set; }    // old comma list, moved into dictionary.json (WordBook) on first run
        public string Bubble { get; set; }        // where the "Yap away" bubble shows up
        public string Style { get; set; }         // "clean" or "format" (lists and paragraphs)

        public string Theme { get; set; }         // "system", "light" or "dark"
        public int KeepAudioDays { get; set; }    // how long recordings stay in History, 0 = delete after it works
        public string LocalModel { get; set; }    // "", "tiny" or "small" (Moonshine local STT)
        public string LiveWords { get; set; }     // "off" (default) or "bubble"
        public bool LocalOnly { get; set; }       // true = keep everything on this PC, never call Groq
        public bool AutoFallback { get; set; }    // true = Groq <-> Parakeet fallback when one fails
        public bool Sounds { get; set; }          // soft start/stop chime
        public List<string> MicPriority { get; set; } // ordered preferred mic names (System default is always last)
        public Dictionary<string, string> BubbleSpots { get; set; } // monitor DeviceName -> "x,y" DIPs relative to WorkingArea
        public bool SetupCompleted { get; set; }  // true once the 2-step setup is finished or skipped
        public Dictionary<string, string> AppStyles { get; set; } // lowercase exe -> "raw", "clean", "format", "organize"
        public string LastUpdateCheckUtc { get; set; }
        public string LatestKnownVersion { get; set; }
        public string LatestKnownUrl { get; set; }
        public string DismissedUpdateVersion { get; set; }
        public string NotifiedUpdateVersion { get; set; }

        public Settings()
        {
            Theme = "system";
            KeepAudioDays = 7;
            Bubble = "top";
            Style = "clean";
            ShortcutVk = 0xA3; // Right Ctrl: tap to start and stop, or hold in Hold mode
            ShortcutMods = 0;
            Mode = "toggle";
            Output = "paste";
            SpeechModel = Groq.SpeechModels[0].Id;
            CleanupModel = Groq.CleanupModels[0].Id;
            Language = "";
            Vocabulary = "";
            LocalModel = "";
            LiveWords = "off";
            LocalOnly = false;
            AutoFallback = false;
            Sounds = true;
            MicPriority = new List<string>();
            BubbleSpots = new Dictionary<string, string>();
            SetupCompleted = false;
            AppStyles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            LastUpdateCheckUtc = "";
            LatestKnownVersion = "";
            LatestKnownUrl = "";
            DismissedUpdateVersion = "";
            NotifiedUpdateVersion = "";
        }

        [ScriptIgnore]
        public bool HoldMode { get { return Mode == "hold"; } }

        static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Yappity api key v1");

        // The key is encrypted with Windows DPAPI, so only this Windows user on this
        // PC can read it back.
        [ScriptIgnore]
        public string ApiKey
        {
            get
            {
                if (string.IsNullOrEmpty(ApiKeyProtected)) return "";
                try
                {
                    byte[] plain = ProtectedData.Unprotect(Convert.FromBase64String(ApiKeyProtected), Entropy, DataProtectionScope.CurrentUser);
                    return Encoding.UTF8.GetString(plain);
                }
                catch (Exception) { return ""; }
            }
            set
            {
                string v = (value ?? "").Trim();
                if (v.Length == 0) { ApiKeyProtected = ""; return; }
                byte[] enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(v), Entropy, DataProtectionScope.CurrentUser);
                ApiKeyProtected = Convert.ToBase64String(enc);
            }
        }
    }

    public sealed class HistoryEntry
    {
        public string Id { get; set; }
        public DateTime TimeUtc { get; set; }
        public string Raw { get; set; }
        public string Text { get; set; }
        public bool Failed { get; set; }
        public string Error { get; set; }
        public string AudioFile { get; set; }
        public double Seconds { get; set; }
    }

    internal static class Store
    {
        public const int MaxHistory = 200;

        // YAPPITY_HOME lets you keep data somewhere else (portable use, testing).
        // Where settings, history and recordings live:
        //   YAPPITY_HOME if it's set (testing),
        //   a YappityData folder next to the .exe if a "Yappity.portable" file sits beside it,
        //   otherwise %APPDATA%\Yappity.
        public static readonly string Dir = PickDir();

        static string PickDir()
        {
            string env = Environment.GetEnvironmentVariable("YAPPITY_HOME");
            if (!string.IsNullOrEmpty(env)) return env;
            try
            {
                string exeDir = Path.GetDirectoryName(System.Windows.Forms.Application.ExecutablePath);
                if (File.Exists(Path.Combine(exeDir, "Yappity.portable"))) return Path.Combine(exeDir, "YappityData");
            }
            catch (Exception) { }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Yappity");
        }

        public static bool IsPortable { get { return !Dir.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("YAPPITY_HOME")); } }
        public static readonly string AudioDir = Path.Combine(Dir, "recordings");
        public static readonly string ModelsDir = Path.Combine(Dir, "models");
        static readonly string SettingsFile = Path.Combine(Dir, "settings.json");
        static readonly string HistoryFile = Path.Combine(Dir, "history.json");
        static readonly string LogFile = Path.Combine(Dir, "log.txt");

        public static void EnsureDir() { Directory.CreateDirectory(Dir); }

        public static Settings LoadSettings()
        {
            try
            {
                if (File.Exists(SettingsFile))
                {
                    var s = Json.Deserialize<Settings>(File.ReadAllText(SettingsFile));
                    if (s == null)
                    {
                        BackupCorrupt(SettingsFile);
                        Log("Settings unreadable, using defaults: empty or null JSON");
                        return new Settings();
                    }
                    var defaults = new Settings();
                    if (s.MicPriority == null) s.MicPriority = new List<string>();
                    if (s.BubbleSpots == null) s.BubbleSpots = new Dictionary<string, string>();
                    if (!s.SetupCompleted && (!string.IsNullOrEmpty(s.ApiKeyProtected) || !string.IsNullOrEmpty(s.LocalModel) || s.LocalOnly || s.SpeechModel == ParakeetStt.ModelId))
                        s.SetupCompleted = true;
                    s.LiveWords = string.Equals(s.LiveWords, "bubble", StringComparison.OrdinalIgnoreCase) ? "bubble" : "off";
                    if (s.CleanupModel != null && s.CleanupModel.Length == 0)
                    {
                        s.Style = "raw";
                        s.CleanupModel = Groq.CleanupModels[0].Id;
                    }
                    else if (string.IsNullOrEmpty(s.CleanupModel))
                    {
                        s.CleanupModel = Groq.CleanupModels[0].Id;
                    }
                    if (s.Style == null) s.Style = defaults.Style;
                    if (s.Mode == null) s.Mode = defaults.Mode;
                    if (s.Output == null) s.Output = defaults.Output;
                    if (s.Bubble == null) s.Bubble = defaults.Bubble;
                    if (s.SpeechModel == null) s.SpeechModel = defaults.SpeechModel;
                    NormalizeAppStyles(s);
                    if (s.LastUpdateCheckUtc == null) s.LastUpdateCheckUtc = "";
                    if (s.LatestKnownVersion == null) s.LatestKnownVersion = "";
                    if (s.LatestKnownUrl == null) s.LatestKnownUrl = "";
                    if (s.DismissedUpdateVersion == null) s.DismissedUpdateVersion = "";
                    if (s.NotifiedUpdateVersion == null) s.NotifiedUpdateVersion = "";
                    return s;
                }
            }
            catch (Exception e)
            {
                BackupCorrupt(SettingsFile);
                Log("Settings unreadable, using defaults: " + e.Message);
            }
            return new Settings();
        }

        static void NormalizeAppStyles(Settings s)
        {
            var clean = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (s.AppStyles != null)
            {
                foreach (var kv in s.AppStyles)
                {
                    string exe = (kv.Key ?? "").Trim().ToLowerInvariant();
                    string st = (kv.Value ?? "").Trim().ToLowerInvariant();
                    if (exe.Length == 0) continue;
                    if (st == "raw" || st == "clean" || st == "format" || st == "organize")
                        clean[exe] = st;
                }
            }
            s.AppStyles = clean;
        }

        public static void SaveSettings(Settings s)
        {
            try { WriteAtomic(SettingsFile, Json.Serialize(s)); }
            catch (Exception e) { Log("Couldn't save settings: " + e.Message); }
        }

        public static List<HistoryEntry> LoadHistory()
        {
            try
            {
                if (File.Exists(HistoryFile))
                {
                    var list = Json.Deserialize<List<HistoryEntry>>(File.ReadAllText(HistoryFile));
                    if (list == null)
                    {
                        BackupCorrupt(HistoryFile);
                        Log("History unreadable, starting fresh: empty or null JSON");
                        return new List<HistoryEntry>();
                    }
                    list.RemoveAll(delegate(HistoryEntry e) { return e == null; });
                    return list;
                }
            }
            catch (Exception e)
            {
                BackupCorrupt(HistoryFile);
                Log("History unreadable, starting fresh: " + e.Message);
            }
            return new List<HistoryEntry>();
        }

        static void BackupCorrupt(string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                string bad = path + ".bad";
                if (File.Exists(bad))
                    bad = path + ".bad." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
                File.Copy(path, bad, false);
            }
            catch (Exception) { }
        }

        public static void SaveHistory(List<HistoryEntry> items)
        {
            while (items.Count > MaxHistory)
            {
                DeleteAudio(items[items.Count - 1]);
                items.RemoveAt(items.Count - 1);
            }
            try { WriteAtomic(HistoryFile, Json.Serialize(items)); }
            catch (Exception e) { Log("Couldn't save history: " + e.Message); }
        }

        public static string SaveAudio(string id, byte[] wav)
        {
            Directory.CreateDirectory(AudioDir);
            string path = Path.Combine(AudioDir, id + ".wav");
            File.WriteAllBytes(path, wav);
            return path;
        }

        public static void DeleteAudio(HistoryEntry e)
        {
            if (string.IsNullOrEmpty(e.AudioFile)) return;
            try { if (File.Exists(e.AudioFile)) File.Delete(e.AudioFile); } catch (Exception) { }
            e.AudioFile = null;
        }

        public static void Log(string message)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                if (File.Exists(LogFile) && new FileInfo(LogFile).Length > 512 * 1024) File.Delete(LogFile);
                File.AppendAllText(LogFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + message + Environment.NewLine);
            }
            catch (Exception) { }
        }

        internal static void WriteAtomic(string path, string content)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.WriteAllText(tmp, content, new UTF8Encoding(false));
                    if (File.Exists(path)) File.Replace(tmp, path, null);
                    else File.Move(tmp, path);
                    return;
                }
                catch (IOException)
                {
                    if (attempt >= 2) throw;
                    System.Threading.Thread.Sleep(40);
                }
            }
        }

        // ---- Start with Windows ----
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public static bool StartsWithWindows
        {
            get
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue("Yappity") != null;
            }
            set
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (value) k.SetValue("Yappity", "\"" + System.Windows.Forms.Application.ExecutablePath + "\"");
                    else if (k.GetValue("Yappity") != null) k.DeleteValue("Yappity");
                }
            }
        }

        public static void SetStartupPath(string exePath)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                k.SetValue("Yappity", "\"" + exePath + "\"");
        }
    }
}
