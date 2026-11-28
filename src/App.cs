using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Threading;

namespace Yappity
{
    // Lives in the system tray and runs the whole flow:
    // hold key -> record -> Whisper -> optional cleanup -> paste -> history.
    internal sealed class App
    {
        public const string Version = "0.2.2";
        public const string SUPPORT_URL = "https://ko-fi.com/paulmartinablaza";
        const double MinSeconds = 0.35;
        const int MaxSeconds = 30 * 60;
        const int ChunkSeconds = 10 * 60; // Groq takes up to 25 MB per file, about 13 minutes of WAV
        const int SilencePeak = 250;

        public readonly Settings Settings;
        public readonly List<HistoryEntry> History;
        public readonly WordBook Words;
        public Action<string, string> TestYapCompleted;
        public Action<string> TestYapState;
        public Action<float> TestYapLevel;
        public event Action StateChanged;
        public Updater.UpdateInfo AvailableUpdate { get; private set; }

        readonly NotifyIcon tray = new NotifyIcon();
        readonly KeyboardHook hook = new KeyboardHook();
        readonly Recorder recorder = new Recorder();
        readonly Bubble overlay = new Bubble();
        readonly DispatcherTimer maxTimer = new DispatcherTimer();
        readonly DispatcherTimer trimTimer = new DispatcherTimer();
        readonly Dispatcher uiDispatcher;
        readonly HashSet<string> retrying = new HashSet<string>();
        readonly Icon idleIcon, recordingIcon, workingIcon;
        readonly List<string> recentApps = new List<string>();
        Native.WinEventDelegate winEventProc;
        IntPtr winEventHook;
        MainWindow window;
        DateTime startedAt;
        // Why a yap used a mic the user may not expect.
        // 'a' = the picked mic didn't answer, 'b' = Windows switched its default,
        // 'c' = the picked mic is not the Windows default.
        internal sealed class MicAlertInfo
        {
            public readonly char Kind;
            public readonly string Actual;
            public readonly string Other;
            public MicAlertInfo(char kind, string actual, string other)
            {
                Kind = kind;
                Actual = actual;
                Other = other;
            }
        }

        sealed class LiveState
        {
            public readonly int Session;
            public readonly string TargetExe;
            public MicAlertInfo MicAlert;
            public LiveState(int session, string targetExe)
            {
                Session = session;
                TargetExe = targetExe;
            }
        }

        LocalStt.StreamSession liveStream;
        LiveState live;
        readonly HashSet<string> alertedMicPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool lastBalloonWasMic;
        public MicAlertInfo LastMicAlert { get; private set; }
        readonly object micGate = new object();
        List<string> micNames;
        int micIndex;
        int micChunkCount;
        int micMaxPeak;
        bool micSpeechSeen;
        bool micWindowDone;
        bool micSwitching;
        bool starting;
        Task micSwitchTask = Task.CompletedTask;
        MemoryStream carriedPcm;
        int busy;      // transcriptions in flight
        int session;   // bumps on each key press so a stale release is ignored

        public App()
        {
            uiDispatcher = Dispatcher.CurrentDispatcher;
            Settings = Store.LoadSettings();
            LocalStt.CleanupUnusedRuntimeOnStartup();
            History = Store.LoadHistory();
            Words = WordBook.Load(Settings);

            int iconSize = Math.Max(16, SystemInformation.SmallIconSize.Width);
            idleIcon = Icons.Tray(iconSize * 2, Color.Empty);
            recordingIcon = Icons.Tray(iconSize * 2, Color.FromArgb(255, 69, 58));
            workingIcon = Icons.Tray(iconSize * 2, Color.FromArgb(251, 191, 36));

            Theme.Refresh(Settings.Theme);
            if (!StoreApp.IsPackaged)
            {
                AvailableUpdate = Updater.CachedUpdate(Settings);
                if (AvailableUpdate == null && (!string.IsNullOrEmpty(Settings.LatestKnownVersion) || !string.IsNullOrEmpty(Settings.LatestKnownUrl)))
                {
                    Settings.LatestKnownVersion = "";
                    Settings.LatestKnownUrl = "";
                    Store.SaveSettings(Settings);
                }
            }
            BuildTrayMenu();
            tray.Icon = idleIcon;
            tray.Visible = true;
            tray.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) ShowWindow(false); };
            tray.BalloonTipClicked += delegate
            {
                if (!lastBalloonWasMic) return;
                lastBalloonWasMic = false;
                ShowMicSettings();
            };
            UpdateTrayText();

            winEventProc = OnForegroundEvent;
            winEventHook = Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero, winEventProc, 0, 0, Native.WINEVENT_OUTOFCONTEXT);

            recorder.LevelChanged = delegate(float level)
            {
                overlay.PushLevel(level);
                var cb = TestYapLevel;
                if (cb != null) cb(level);
            };
            recorder.PcmChunk = OnPcmChunk;
            recorder.Error = OnRecorderError;
            overlay.Spots = Settings.BubbleSpots;
            overlay.SpotSaved = delegate { Store.SaveSettings(Settings); };
            maxTimer.Interval = TimeSpan.FromSeconds(MaxSeconds);
            maxTimer.Tick += delegate { maxTimer.Stop(); Finish(); };

            hook.Set(Settings.ShortcutVk, Settings.ShortcutMods, Settings.HoldMode);
            overlay.Position = Settings.Bubble ?? "top";
            overlay.UseGlass = !string.Equals(Settings.LiveWords, "off", StringComparison.OrdinalIgnoreCase);
            hook.Pressed += Begin;
            hook.Released += Finish;
            hook.Toggled += delegate { if (IsRecordingOrSwitching()) Finish(); else Begin(); };
            hook.Interrupted += Discard;
            hook.Cancelled += delegate
            {
                if (!IsRecordingOrSwitching()) return;
                Discard();
                overlay.ShowMessage("Cancelled", Bubble.Grey, 900);
            };
            hook.Install();

            PruneAudio();
            LocalStt.BusyChanged += delegate { uiDispatcher.BeginInvoke((Action)NotifyStateChanged); };
            ParakeetStt.BusyChanged += delegate { uiDispatcher.BeginInvoke((Action)NotifyStateChanged); };
            trimTimer.Interval = TimeSpan.FromSeconds(4);
            trimTimer.Tick += delegate
            {
                // Hand unused memory back to Windows a few seconds after each yap, then
                // every two minutes while Yappity just sits in the tray.
                trimTimer.Stop();
                hook.EnsureHealthy(false);
                if (!IsRecordingOrSwitching() && busy == 0 && !LocalStt.IsBusy && !ParakeetStt.IsBusy && window == null)
                {
                    System.Threading.Tasks.Task.Run(delegate
                    {
                        LocalStt.Unload();
                        ParakeetStt.Unload();
                        Native.TrimMemory();
                    });
                }
                trimTimer.Interval = TimeSpan.FromMinutes(2);
                trimTimer.Start();
            };

            bool hasKeyInit = !string.IsNullOrEmpty(Settings.ApiKey);
            bool hasLocalInit = LocalStt.IsDownloaded(Settings.LocalModel) || ParakeetStt.IsDownloaded();
            bool hasReadyPath = hasKeyInit || Settings.SpeechModel == ParakeetStt.ModelId ||
                ((Settings.LocalOnly || Settings.AutoFallback) && hasLocalInit);
            if (!Settings.SetupCompleted && !hasReadyPath)
            {
                ShowSetup();
            }
            else if (!hasReadyPath)
            {
                ShowWindow(true);
            }
            else
            {
                tray.ShowBalloonTip(3000, "Yappity is on", HowTo() + " It types wherever your cursor is. Search for Yappity in the Start menu to open it again.", ToolTipIcon.None);
                ScheduleTrim();
            }
            if (!StoreApp.IsPackaged) CheckForUpdateLater();
        }

        async void CheckForUpdateLater()
        {
            await Task.Delay(5000);
            await RefreshUpdateAsync();
        }

        public async Task RefreshUpdateAsync()
        {
            if (StoreApp.IsPackaged) return;
            if (!Updater.ShouldCheck(Settings))
            {
                AvailableUpdate = Updater.CachedUpdate(Settings);
                BuildTrayMenu();
                if (window != null) window.RefreshUpdateNotice();
                return;
            }
            Settings.LastUpdateCheckUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
            var cached = Updater.CachedUpdate(Settings);
            Store.SaveSettings(Settings);

            var result = await Updater.FetchLatestAsync(cached).ConfigureAwait(false);
            var ignored = uiDispatcher.BeginInvoke((Action)delegate
            {
                if (result.Responded)
                {
                    if (result.Update != null)
                    {
                        Settings.LatestKnownVersion = result.Update.Version;
                        Settings.LatestKnownUrl = result.Update.Url;
                    }
                    else
                    {
                        Settings.LatestKnownVersion = "";
                        Settings.LatestKnownUrl = "";
                    }
                    Store.SaveSettings(Settings);
                    AvailableUpdate = result.Update;
                }
                else
                {
                    AvailableUpdate = Updater.CachedUpdate(Settings);
                }
                BuildTrayMenu();
                if (window != null) window.RefreshUpdateNotice();
            });
        }

        static readonly HashSet<string> ShellExes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "yappity.exe", "shellexperiencehost.exe", "searchhost.exe", "startmenuexperiencehost.exe",
            "lockapp.exe", "applicationframehost.exe"
        };

        void OnForegroundEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            string exe = Native.GetWindowExeName(hwnd);
            if (exe.Length == 0 || ShellExes.Contains(exe)) return;
            recentApps.RemoveAll(delegate(string s) { return string.Equals(s, exe, StringComparison.OrdinalIgnoreCase); });
            recentApps.Insert(0, exe);
            if (recentApps.Count > 15) recentApps.RemoveAt(recentApps.Count - 1);
        }

        public List<string> RecentApps()
        {
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string e in recentApps)
                if (!ShellExes.Contains(e) && seen.Add(e)) list.Add(e);
            foreach (string e in Native.GetVisibleWindowExes())
                if (!ShellExes.Contains(e) && seen.Add(e)) list.Add(e);
            return list;
        }

        public string StyleForApp(string exeName)
        {
            string mapped;
            if (!string.IsNullOrEmpty(exeName) && Settings.AppStyles != null &&
                Settings.AppStyles.TryGetValue(exeName, out mapped) && !string.IsNullOrEmpty(mapped))
                return mapped;
            return Settings.Style;
        }

        void ScheduleTrim()
        {
            trimTimer.Stop();
            trimTimer.Interval = TimeSpan.FromSeconds(4);
            trimTimer.Start();
        }

        void BuildTrayMenu()
        {
            var old = tray.ContextMenuStrip;
            var menu = Theme.Menu();
            menu.Items.Add(Theme.Item("History", delegate { ShowWindow(false); }));
            menu.Items.Add(Theme.Item("Settings", delegate { ShowWindow(true); }));
            var micMenu = Theme.Submenu("Microphone");
            PopulateMicMenu(micMenu);
            micMenu.DropDownOpening += delegate { PopulateMicMenu(micMenu); };
            menu.Items.Add(micMenu);
            if (!StoreApp.IsPackaged && AvailableUpdate != null)
            {
                string url = AvailableUpdate.Url;
                menu.Items.Add(Theme.Item("Update available (v" + AvailableUpdate.Version + ")", delegate { OpenUrl(url); }));
            }
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(Theme.Item("Quit Yappity", delegate { Quit(); }));
            tray.ContextMenuStrip = menu;
            if (old != null) old.Dispose();
        }

        void PopulateMicMenu(ToolStripMenuItem micMenu)
        {
            micMenu.DropDownItems.Clear();
            string defName = Recorder.DefaultDeviceName();
            string defLabel = !string.IsNullOrEmpty(defName) ? "System default (" + PrettyMic(defName) + ")" : "System default";
            string current = Settings.MicPriority != null && Settings.MicPriority.Count > 0
                ? (Settings.MicPriority[0] ?? "").Trim() : "";

            var defItem = Theme.Item(defLabel, delegate { UseMic(""); });
            defItem.Checked = current.Length == 0;
            micMenu.DropDownItems.Add(defItem);

            bool foundCurrent = current.Length == 0;
            foreach (var d in Recorder.ListDevices())
            {
                string micName = d.Name;
                var item = Theme.Item(PrettyMic(micName), delegate { UseMic(micName); });
                bool isCurrent = current.Length > 0 && string.Equals(micName, current, StringComparison.OrdinalIgnoreCase);
                if (isCurrent) foundCurrent = true;
                item.Checked = isCurrent;
                micMenu.DropDownItems.Add(item);
            }
            if (!foundCurrent && current.Length > 0)
            {
                var missing = Theme.Item(PrettyMic(current) + " (not connected)", null);
                missing.Enabled = false;
                missing.Checked = true;
                micMenu.DropDownItems.Add(missing);
            }
        }

        public static void OpenUrl(string url)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception) { }
        }

        public void ApplySettings() { ApplySettings(true); }

        public void ApplySettings(bool unloadIfOff)
        {
            Store.SaveSettings(Settings);
            hook.Set(Settings.ShortcutVk, Settings.ShortcutMods, Settings.HoldMode);
            overlay.Position = Settings.Bubble ?? "top";
            bool liveOn = !string.Equals(Settings.LiveWords, "off", StringComparison.OrdinalIgnoreCase);
            overlay.UseGlass = liveOn;
            bool needLocalIdle = liveOn || (Settings.LocalOnly && Settings.SpeechModel != ParakeetStt.ModelId && !ParakeetStt.IsDownloaded());
            if (unloadIfOff && (!LocalStt.IsSupported(Settings.LocalModel) || !needLocalIdle) && !LocalStt.IsBusy)
                System.Threading.Tasks.Task.Run(delegate { LocalStt.Unload(); });
            if (unloadIfOff && Settings.SpeechModel != ParakeetStt.ModelId && !ParakeetStt.IsBusy)
                System.Threading.Tasks.Task.Run(delegate { ParakeetStt.Unload(); });
            UpdateTrayText();
        }

        public void ResetBubbleSpots()
        {
            if (Settings.BubbleSpots != null) Settings.BubbleSpots.Clear();
            Store.SaveSettings(Settings);
        }

        // Light, dark or follow Windows. The window is rebuilt so every color updates.
        public void ApplyTheme() { ApplyTheme(true); }

        public void ApplyTheme(bool settingsTab)
        {
            Theme.Refresh(Settings.Theme);
            BuildTrayMenu();
            if (window != null)
            {
                var old = window;
                int setupStep = old.SetupStep;
                window = null;
                if (setupStep > 0) ShowSetup(setupStep);
                else ShowWindow(settingsTab);
                window.WindowStartupLocation = System.Windows.WindowStartupLocation.Manual;
                window.Left = old.Left;
                window.Top = old.Top;
                window.Width = old.Width;
                window.Height = old.Height;
                old.Close();
            }
        }

        // Settings > Install: copy to %LOCALAPPDATA%\Programs\Yappity and restart from there.
        public void InstallAndRestart()
        {
            Installer.Install();
            Installer.RelaunchInstalled();
            Quit();
        }

        public string ShortcutName { get { return KeyboardHook.Describe(Settings.ShortcutVk, Settings.ShortcutMods); } }

        // One sentence on how to start a yap with the current settings.
        public string HowTo()
        {
            return Settings.HoldMode
                ? "Hold " + ShortcutName + " while you talk, then let go."
                : (KeyboardHook.IsModifier(Settings.ShortcutVk) && Settings.ShortcutMods == 0 ? "Tap " : "Press ") + ShortcutName + " to start talking and again when you're done.";
        }

        void UpdateTrayText()
        {
            string t = "Yappity \u00B7 " + (Settings.HoldMode ? "hold " : "press ") + ShortcutName;
            tray.Text = t.Length > 63 ? t.Substring(0, 63) : t;
        }

        // While the user records a new shortcut in Settings.
        public void CaptureShortcut(Action<int, int> done) { hook.Capture(done); }
        public void CancelCapture() { hook.CancelCapture(); }
        public void EnsureHookHealthy() { hook.EnsureHealthy(false); }
        public void OnWindowKeySeen() { hook.OnExternalKeySeen(); }

        void SetTray(Icon icon) { tray.Icon = icon; }

        // ---- Recording ----

        List<string> BuildMicNames()
        {
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Settings.MicPriority != null)
            {
                foreach (string name in Settings.MicPriority)
                {
                    string n = (name ?? "").Trim();
                    if (n.Length > 0 && seen.Add(n)) list.Add(n);
                }
            }
            list.Add(null); // System default fallback
            return list;
        }

        static string MicDisplayName(string name)
        {
            return string.IsNullOrEmpty(name) ? "System default" : name;
        }

        static string ActualMicName(string listName)
        {
            return !string.IsNullOrEmpty(listName) ? listName : Recorder.DefaultDeviceName();
        }

        string RecordOpenedMic(string listName, LiveState ls)
        {
            string actual = ActualMicName(listName);
            if (string.IsNullOrEmpty(actual)) return null;

            string picked = (Settings.MicPriority != null && Settings.MicPriority.Count > 0)
                ? (Settings.MicPriority[0] ?? "").Trim() : "";
            string last = (Settings.LastMicName ?? "").Trim();
            string def = Recorder.DefaultDeviceName();
            MicAlertInfo alert = null;
            if (picked.Length > 0 && !SameMic(actual, picked))
                alert = new MicAlertInfo('a', actual, picked);
            else if (picked.Length == 0 && last.Length > 0 && !SameMic(actual, last))
                alert = new MicAlertInfo('b', actual, last);
            else if (picked.Length > 0 && !string.IsNullOrEmpty(def) && !SameMic(actual, def) && !SameMic(actual, Settings.MicKeep))
                alert = new MicAlertInfo('c', actual, def);

            if (ls != null) ls.MicAlert = alert;
            LastMicAlert = alert;

            if (!string.Equals(Settings.LastMicName, actual, StringComparison.Ordinal))
            {
                Settings.LastMicName = actual;
                Store.SaveSettings(Settings);
            }
            if (window != null) window.RefreshMicNotice();
            return actual;
        }

        static bool SameMic(string x, string y)
        {
            return string.Equals((x ?? "").Trim(), (y ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
        }

        // waveIn cuts names at 31 characters, so "Microphone (High Definition Aud" gets its bracket back.
        public static string PrettyMic(string name)
        {
            string n = (name ?? "").Trim();
            if (n.IndexOf('(') >= 0 && n.IndexOf(')') < 0) n += "...)";
            return n;
        }

        internal void SetMicAlertForTest(MicAlertInfo alert) { LastMicAlert = alert; }

        public void ClearMicNotice()
        {
            LastMicAlert = null;
        }

        // The user is fine with this mic even though it is not the Windows default.
        public void KeepMic(string name)
        {
            Settings.MicKeep = (name ?? "").Trim();
            ClearMicNotice();
            Store.SaveSettings(Settings);
            if (window != null) window.RefreshMicNotice();
        }

        public void UseMic(string name)
        {
            string picked = (name ?? "").Trim();
            if (Settings.MicPriority == null) Settings.MicPriority = new List<string>();
            if (picked.Length == 0)
            {
                Settings.MicPriority.Clear();
            }
            else
            {
                Settings.MicPriority.RemoveAll(delegate(string m) { return string.Equals(m, picked, StringComparison.OrdinalIgnoreCase); });
                Settings.MicPriority.Insert(0, picked);
            }
            ClearMicNotice();
            Store.SaveSettings(Settings);
            if (window != null) window.RefreshMicUi();
        }

        void MaybeShowMicAlert(MicAlertInfo alert)
        {
            if (alert == null || IsRecordingOrSwitching()) return;
            if (TestYapCompleted != null) return;
            string pairKey = alert.Kind + "|" + alert.Other + "|" + alert.Actual;
            if (!alertedMicPairs.Add(pairKey)) return;
            string actual = PrettyMic(alert.Actual), other = PrettyMic(alert.Other);
            string msg;
            if (alert.Kind == 'a') msg = "Your mic " + other + " didn't answer, so this yap used " + actual + ".";
            else if (alert.Kind == 'b') msg = "Windows switched your mic. This yap used " + actual + ".";
            else msg = "This yap used " + actual + ", but your Windows default mic is " + other + ".";
            lastBalloonWasMic = true;
            tray.ShowBalloonTip(5000, "Yappity used a different mic", msg + " Click to pick your mic.", ToolTipIcon.None);
        }

        static bool TryResolveMicId(string name, List<MicDevice> connected, out uint id)
        {
            if (string.IsNullOrEmpty(name)) { id = Native.WAVE_MAPPER; return true; }
            foreach (var d in connected)
            {
                if (string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    id = d.Id;
                    return true;
                }
            }
            id = 0;
            return false;
        }

        void OnPcmChunk(byte[] pcm)
        {
            var st = liveStream;
            if (st != null) st.PushPcm(pcm);
            int peak = Recorder.Peak(pcm);
            bool triggerFallback = false;
            int mySession = 0;
            lock (micGate)
            {
                if (micNames != null && micIndex + 1 < micNames.Count && !micSwitching && !micWindowDone)
                {
                    if (peak > micMaxPeak) micMaxPeak = peak;
                    if (peak > 10)
                    {
                        micSpeechSeen = true;
                        micWindowDone = true;
                    }
                    else
                    {
                        micChunkCount++;
                        // After ~1.1s of truly zero/muted signal before speech starts, switch to backup mic.
                        if (micChunkCount >= 11 && !micSpeechSeen && micMaxPeak <= 10)
                        {
                            micSwitching = true;
                            micWindowDone = true;
                            mySession = session;
                            triggerFallback = true;
                        }
                    }
                }
            }
            if (triggerFallback)
                uiDispatcher.BeginInvoke((Action)delegate { FallbackMic(mySession); });
        }

        void OnRecorderError(string msg)
        {
            int mySession = session;
            uiDispatcher.BeginInvoke((Action)delegate
            {
                if (mySession != session) return;
                bool canFallback = false;
                lock (micGate)
                {
                    if (micNames != null && micIndex + 1 < micNames.Count && !micSwitching)
                    {
                        micSwitching = true;
                        canFallback = true;
                    }
                }
                if (canFallback)
                {
                    FallbackMic(mySession);
                    return;
                }
                var ignored = AbortOrSalvageRecording(null, msg, Bubble.Amber);
            });
        }

        void FallbackMic(int mySession)
        {
            if (mySession != session)
            {
                lock (micGate) { micSwitching = false; }
                return;
            }
            List<string> candidates;
            int startAfter;
            lock (micGate)
            {
                candidates = micNames;
                startAfter = micIndex;
                micSwitching = true;
            }
            if (candidates == null)
            {
                lock (micGate) { micSwitching = false; }
                return;
            }
            Task t = FallbackMicAsync(mySession, candidates, startAfter);
            lock (micGate) { micSwitchTask = t; }
        }

        async Task FallbackMicAsync(int mySession, List<string> candidates, int startAfter)
        {
            byte[] prev = null;
            int chosenIndex = startAfter;
            bool chosen = false;
            string chosenCandidate = null;
            bool aborted = false;

            await Task.Run(delegate
            {
                if (recorder.IsRecording) prev = recorder.Stop();
                if (mySession != Thread.VolatileRead(ref session)) { aborted = true; return; }

                // Re-enumerate live waveIn devices so indices reflect USB hotplug/unplug shifts.
                var connected = Recorder.ListDevices();
                for (int i = startAfter + 1; i < candidates.Count; i++)
                {
                    if (mySession != Thread.VolatileRead(ref session)) { aborted = true; return; }
                    uint devId;
                    string candidate = candidates[i];
                    if (!TryResolveMicId(candidate, connected, out devId)) continue;
                    try
                    {
                        recorder.Start(devId);
                        chosenIndex = i;
                        chosen = true;
                        chosenCandidate = candidate;
                        break;
                    }
                    catch (Exception e)
                    {
                        Store.Log("Mic fallback failed for " + MicDisplayName(candidate) + ": " + e.Message);
                    }
                }
            });

            if (aborted || mySession != session)
            {
                if (recorder.IsRecording)
                {
                    byte[] tail = await Task.Run(delegate { return recorder.Stop(); });
                    AppendCarriedPcm(prev);
                    AppendCarriedPcm(tail);
                }
                else
                {
                    AppendCarriedPcm(prev);
                }
                lock (micGate)
                {
                    micSwitching = false;
                    micSwitchTask = Task.CompletedTask;
                }
                return;
            }

            AppendCarriedPcm(prev);

            if (!chosen)
            {
                lock (micGate)
                {
                    micSwitching = false;
                    micSwitchTask = Task.CompletedTask;
                }
                await AbortOrSalvageRecording(null, "Couldn't switch to a backup microphone.", Bubble.Amber);
                return;
            }

            lock (micGate)
            {
                micIndex = chosenIndex;
                micChunkCount = 0;
                micMaxPeak = 0;
                micWindowDone = micSpeechSeen;
                micSwitching = false;
            }
            var ls = (live != null && live.Session == mySession) ? live : null;
            string actualMic = RecordOpenedMic(chosenCandidate, ls);
            overlay.ShowNote("Using " + (!string.IsNullOrEmpty(actualMic) ? PrettyMic(actualMic) : MicDisplayName(chosenCandidate)));
        }

        void AppendCarriedPcm(byte[] chunk)
        {
            if (chunk == null || chunk.Length == 0) return;
            if (carriedPcm == null) carriedPcm = new MemoryStream();
            carriedPcm.Write(chunk, 0, chunk.Length);
        }

        public bool IsBusyOrRecording
        {
            get { return IsRecordingOrSwitching() || busy > 0 || LocalStt.IsBusy || ParakeetStt.IsBusy; }
        }

        void NotifyStateChanged()
        {
            if (StateChanged != null) StateChanged();
        }

        public void ScheduleTrimPublic() { ScheduleTrim(); }

        bool IsRecordingOrSwitching()
        {
            if (recorder.IsRecording || starting) return true;
            lock (micGate) { return micSwitching; }
        }

        async void Begin()
        {
            if (recorder.IsRecording || starting) return;
            lock (micGate) { if (micSwitching) return; }

            int mySession = Interlocked.Increment(ref session);
            bool hasKey = !string.IsNullOrEmpty(Settings.ApiKey);
            bool hasMoonshine = LocalStt.IsDownloaded(Settings.LocalModel);
            bool hasParakeet = ParakeetStt.IsDownloaded();
            bool parakeetSelected = Settings.SpeechModel == ParakeetStt.ModelId;
            if (Settings.LocalOnly && ((parakeetSelected && !hasParakeet) || (!hasMoonshine && !hasParakeet)))
            {
                overlay.ShowMessage("Download Parakeet in Settings to use Offline mode.", Bubble.Amber, 3000);
                ShowWindow(true);
                return;
            }
            bool canUseLocal = parakeetSelected || ((Settings.LocalOnly || Settings.AutoFallback) && (hasMoonshine || hasParakeet));
            if (!hasKey && !canUseLocal)
            {
                overlay.ShowMessage("Add a Groq key or download Parakeet in Settings first.", Bubble.Amber, 2800);
                ShowWindow(true);
                return;
            }

            IntPtr target = Native.GetForegroundWindow();
            string targetExe = Native.GetWindowExeName(target);
            starting = true;
            hook.Recording = true;
            SetTray(recordingIcon);
            overlay.ShowListening();
            if (TestYapState != null) TestYapState("listening");

            List<string> names = null;
            int idx = 0;
            Exception lastOpenErr = null;
            bool opened = false;
            try
            {
                if (Settings.Sounds)
                {
                    Sounds.PlayStart();
                    await Task.Delay(140);
                    if (mySession != session) return;
                }

                names = BuildMicNames();
                var connected = Recorder.ListDevices();
                while (idx < names.Count)
                {
                    uint devId;
                    if (!TryResolveMicId(names[idx], connected, out devId))
                    {
                        idx++;
                        continue;
                    }
                    try
                    {
                        recorder.Start(devId);
                        opened = true;
                        break;
                    }
                    catch (Exception e)
                    {
                        lastOpenErr = e;
                        Store.Log("Mic " + MicDisplayName(names[idx]) + " failed: " + e.Message);
                        idx++;
                    }
                }
            }
            catch (Exception e)
            {
                lastOpenErr = e;
                Store.Log("Recording startup failed: " + e.Message);
            }
            finally
            {
                starting = false;
            }
            if (mySession != session)
            {
                if (opened && recorder.IsRecording) recorder.Stop();
                return;
            }
            if (!opened)
            {
                hook.Recording = false;
                SetTray(busy > 0 ? workingIcon : idleIcon);
                string err = lastOpenErr != null ? lastOpenErr.Message : "Could not open any microphone.";
                overlay.ShowMessage(err, Bubble.Amber, 5000);
                if (TestYapCompleted != null) TestYapCompleted(null, err);
                return;
            }

            lock (micGate)
            {
                micNames = names;
                micIndex = idx;
                micChunkCount = 0;
                micMaxPeak = 0;
                micSpeechSeen = false;
                micWindowDone = false;
                micSwitching = false;
                micSwitchTask = Task.CompletedTask;
            }
            if (carriedPcm != null) { carriedPcm.Dispose(); carriedPcm = null; }

            startedAt = DateTime.UtcNow;
            var ls = new LiveState(mySession, targetExe);
            live = ls;
            bool liveEnabled = !string.Equals(Settings.LiveWords, "off", StringComparison.OrdinalIgnoreCase);
            bool needStream = hasMoonshine && (liveEnabled || Settings.LocalOnly || !hasKey);
            if (needStream)
            {
                liveStream = LocalStt.StartSession(Settings.LocalModel,
                    delegate(string committed, string tentative) { OnLivePartial(ls, committed, tentative); },
                    delegate(string status) { OnLiveStatus(ls, status); },
                    delegate(string err) { OnLiveError(ls, err); });
            }
            else
            {
                liveStream = null;
            }
            maxTimer.Start();
            string actualMic = RecordOpenedMic(names[idx], ls);
            if (ls.MicAlert != null)
                overlay.ShowNote("Using " + PrettyMic(actualMic));
            else if (idx > 0)
                overlay.ShowNote("Using " + (!string.IsNullOrEmpty(actualMic) ? PrettyMic(actualMic) : MicDisplayName(names[idx])));
            NotifyStateChanged();
        }

        void OnLiveError(LiveState ls, string err)
        {
            var ignored = uiDispatcher.BeginInvoke((Action)delegate
            {
                if (ls.Session != session || !recorder.IsRecording) return;
                bool hasKey = !string.IsNullOrEmpty(Settings.ApiKey);
                if (!Settings.LocalOnly && hasKey)
                    overlay.ShowLiveHint("Live preview failed (" + err + "); Groq will transcribe when you finish.");
                else
                    overlay.ShowLiveHint(err);
            });
        }

        void OnLiveStatus(LiveState ls, string status)
        {
            var ignored = uiDispatcher.BeginInvoke((Action)delegate
            {
                if (ls.Session != session || !recorder.IsRecording) return;
                overlay.ShowLiveHint(status);
            });
        }

        void OnLivePartial(LiveState ls, string committed, string tentative)
        {
            var ignored = uiDispatcher.BeginInvoke((Action)delegate
            {
                if (ls.Session != session || !recorder.IsRecording) return;
                overlay.ShowLiveText(committed, tentative);
            });
        }

        async Task AbortOrSalvageRecording(byte[] extraPcm, string failureMsg, System.Windows.Media.Color bubbleColor)
        {
            Task switchWait;
            lock (micGate) { switchWait = micSwitchTask; }
            Interlocked.Increment(ref session);
            starting = false;
            maxTimer.Stop();
            hook.Recording = false;
            if (switchWait != null && !switchWait.IsCompleted)
            {
                try { await switchWait; } catch (Exception) { }
            }
            AppendCarriedPcm(extraPcm);
            if (recorder.IsRecording)
            {
                byte[] rem = await Task.Run(delegate { return recorder.Stop(); });
                AppendCarriedPcm(rem);
            }
            lock (micGate)
            {
                micSwitching = false;
                micNames = null;
            }

            byte[] totalPcm = carriedPcm != null ? carriedPcm.ToArray() : new byte[0];
            if (carriedPcm != null) { carriedPcm.Dispose(); carriedPcm = null; }

            var st = liveStream;
            liveStream = null;
            var ls = live;
            live = null;
            MicAlertInfo micAlert = ls != null ? ls.MicAlert : null;
            string targetExe = ls != null ? ls.TargetExe : "";
            double seconds = totalPcm.Length / (double)Recorder.BytesPerSecond;

            if (seconds >= MinSeconds && Recorder.Peak(totalPcm) >= SilencePeak)
            {
                if (Settings.Sounds) Sounds.PlayStop();
                await Process(Recorder.ToWav(totalPcm), seconds, null, TestYapCompleted == null, st, targetExe, micAlert);
                return;
            }

            if (st != null)
            {
                try { await st.FinishAsync(true); } catch (Exception) { }
            }
            SetTray(busy > 0 ? workingIcon : idleIcon);
            overlay.ShowMessage(failureMsg, bubbleColor, 4000);
            MaybeShowMicAlert(micAlert);
            if (TestYapCompleted != null) TestYapCompleted(null, failureMsg);
            else if (TestYapState != null) TestYapState("cancelled");
            NotifyStateChanged();
        }

        // Throws the recording away (Esc, or the key was part of a normal shortcut).
        async void Discard()
        {
            bool switching;
            Task switchWait;
            lock (micGate) { switching = micSwitching; switchWait = micSwitchTask; }
            if (!recorder.IsRecording && !starting && !switching && !hook.Recording && live == null) return;

            Interlocked.Increment(ref session);
            starting = false;
            maxTimer.Stop();
            hook.Recording = false;
            overlay.HideNow();
            SetTray(busy > 0 ? workingIcon : idleIcon);
            if (TestYapState != null) TestYapState("cancelled");

            var st = liveStream;
            liveStream = null;
            var ls = live;
            live = null;
            MicAlertInfo micAlert = ls != null ? ls.MicAlert : null;
            if (st != null) { var ignored = st.FinishAsync(true); }

            if (switchWait != null && !switchWait.IsCompleted)
            {
                try { await switchWait; } catch (Exception) { }
            }
            if (recorder.IsRecording) recorder.Stop();
            if (carriedPcm != null) { carriedPcm.Dispose(); carriedPcm = null; }
            lock (micGate)
            {
                micSwitching = false;
                micNames = null;
            }
            MaybeShowMicAlert(micAlert);
            NotifyStateChanged();
        }

        async void Finish()
        {
            if (starting && !recorder.IsRecording)
            {
                Interlocked.Increment(ref session);
                starting = false;
                maxTimer.Stop();
                hook.Recording = false;
                if (Settings.Sounds) Sounds.PlayStop();
                overlay.HideNow();
                SetTray(busy > 0 ? workingIcon : idleIcon);
                if (TestYapState != null) TestYapState("silence");
                return;
            }

            bool switching;
            Task switchWait;
            lock (micGate) { switching = micSwitching; switchWait = micSwitchTask; }
            if (!recorder.IsRecording && !switching) return;

            int mine = session;
            // Keep recording a moment so the last word is not cut off.
            await Task.Delay(180);
            lock (micGate) { switchWait = micSwitchTask; }
            if (switchWait != null && !switchWait.IsCompleted)
            {
                try { await switchWait; } catch (Exception) { }
            }
            if (mine != session) return;

            maxTimer.Stop();
            hook.Recording = false;
            byte[] pcm = recorder.IsRecording ? recorder.Stop() : new byte[0];
            if (Settings.Sounds) Sounds.PlayStop();
            if (carriedPcm != null)
            {
                if (pcm.Length > 0) carriedPcm.Write(pcm, 0, pcm.Length);
                pcm = carriedPcm.ToArray();
                carriedPcm.Dispose();
                carriedPcm = null;
            }
            lock (micGate) { micNames = null; }
            var st = liveStream;
            liveStream = null;
            var ls = live;
            live = null;
            MicAlertInfo micAlert = ls != null ? ls.MicAlert : null;
            string targetExe = ls != null ? ls.TargetExe : "";
            double seconds = pcm.Length / (double)Recorder.BytesPerSecond;

            if (seconds < MinSeconds + 0.18)
            {
                if (st != null) await st.FinishAsync(true);
                overlay.HideNow();
                SetTray(busy > 0 ? workingIcon : idleIcon);
                MaybeShowMicAlert(micAlert);
                if (TestYapState != null) TestYapState("silence");
                NotifyStateChanged();
                return;
            }
            if (Recorder.Peak(pcm) < SilencePeak)
            {
                if (st != null) await st.FinishAsync(true);
                overlay.ShowMessage("Didn't hear anything. Is your mic on?", Bubble.Grey, 2200);
                SetTray(busy > 0 ? workingIcon : idleIcon);
                MaybeShowMicAlert(micAlert);
                if (TestYapState != null) TestYapState("silence");
                NotifyStateChanged();
                return;
            }

            await Process(Recorder.ToWav(pcm), seconds, null, TestYapCompleted == null, st, targetExe, micAlert);
        }

        // Runs transcription (Groq or local Moonshine fallback) and cleanup.
        // `existing` is set when retrying an entry from History.
        // The recording is saved to disk first, so it survives even if Groq fails.
        async Task Process(byte[] wav, double seconds, HistoryEntry existing, bool pasteIntoActiveWindow,
            LocalStt.StreamSession liveSession, string targetExe, MicAlertInfo micAlert)
        {
            busy++;
            SetTray(workingIcon);
            overlay.ShowWorking("Writing it down");
            if (TestYapState != null) TestYapState("working");
            string key = Settings.ApiKey;
            HistoryEntry entry = existing;
            string id = existing != null ? existing.Id : Guid.NewGuid().ToString("N");
            string audio = existing != null && !string.IsNullOrEmpty(existing.AudioFile) && File.Exists(existing.AudioFile)
                ? existing.AudioFile : null;
            try { if (audio == null) audio = Store.SaveAudio(id, wav); }
            catch (Exception e) { Store.Log("Couldn't save the recording: " + e.Message); }
            try
            {
                string localFinal = liveSession != null ? await liveSession.FinishAsync(false) : "";
                bool hasMoonshine = LocalStt.IsDownloaded(Settings.LocalModel);
                bool hasParakeet = ParakeetStt.IsDownloaded();
                bool parakeetSelected = Settings.SpeechModel == ParakeetStt.ModelId;
                bool canFallback = Settings.AutoFallback && !Settings.LocalOnly;
                bool usedLocalFinal = false;
                string fallbackNote = null;
                string raw;

                if (Settings.LocalOnly)
                {
                    if (parakeetSelected || (hasParakeet && !hasMoonshine))
                    {
                        if (!hasParakeet)
                            throw new GroqException("Download Parakeet in Settings to use it offline.", false);
                        raw = await Task.Run(delegate { return ParakeetStt.TranscribeWav(wav); });
                    }
                    else if (hasMoonshine)
                    {
                        raw = !string.IsNullOrWhiteSpace(localFinal)
                            ? localFinal
                            : await Task.Run(delegate { return LocalStt.TranscribeWav(Settings.LocalModel, wav); });
                    }
                    else
                    {
                        throw new GroqException("Download Parakeet in Settings to use Offline mode.", false);
                    }
                    usedLocalFinal = true;
                }
                else if (parakeetSelected)
                {
                    string pkText = null;
                    Exception pkErr = null;
                    try
                    {
                        if (!hasParakeet)
                        {
                            string dlSize = LocalStt.FormatSize(ParakeetStt.DownloadBytes());
                            bool downloadDone = false;
                            int lastShownPct = -1;
                            overlay.ShowWorking("Downloading Parakeet (" + dlSize + ")...");
                            try
                            {
                                await ParakeetStt.EnsureDownloaded(delegate(string msg, int pct)
                                {
                                    if (pct == lastShownPct) return;
                                    lastShownPct = pct;
                                    uiDispatcher.BeginInvoke((Action)delegate
                                    {
                                        if (!downloadDone)
                                            overlay.ShowWorking("Downloading Parakeet (" + dlSize + ")... " + pct + "%");
                                    });
                                }, CancellationToken.None);
                            }
                            finally { downloadDone = true; }
                            overlay.ShowWorking("Writing it down");
                        }
                        pkText = await Task.Run(delegate { return ParakeetStt.TranscribeWav(wav); });
                    }
                    catch (Exception e) { pkErr = e; }

                    if (pkErr == null)
                    {
                        raw = pkText;
                        usedLocalFinal = true;
                    }
                    else
                    {
                        Store.Log("Parakeet failed: " + pkErr.Message);
                        if (canFallback && !string.IsNullOrEmpty(key))
                        {
                            overlay.ShowWorking("Local model failed, using Groq");
                            raw = await TranscribeAll(key, wav);
                            usedLocalFinal = false;
                            fallbackNote = "local failed, used Groq";
                        }
                        else
                        {
                            string hint = string.IsNullOrEmpty(key) ? " Add a Groq key for cloud fallback." : "";
                            throw new GroqException("Local model failed: " + pkErr.Message + hint, false);
                        }
                    }
                }
                else if (string.IsNullOrEmpty(key))
                {
                    if (canFallback && (hasParakeet || hasMoonshine))
                    {
                        raw = await TranscribeLocalFallback(wav, localFinal, hasParakeet, hasMoonshine);
                        usedLocalFinal = true;
                        fallbackNote = "used local model";
                    }
                    else
                    {
                        throw new GroqException("Add a Groq key or download Parakeet in Settings first.", false);
                    }
                }
                else
                {
                    string groqText = null;
                    GroqException groqErr = null;
                    try { groqText = await TranscribeAll(key, wav); }
                    catch (GroqException e) { groqErr = e; }

                    if (groqErr == null)
                    {
                        raw = groqText;
                    }
                    else
                    {
                        if (!canFallback || (!hasParakeet && !hasMoonshine)) throw groqErr;
                        string fallback = null;
                        try { fallback = await TranscribeLocalFallback(wav, localFinal, hasParakeet, hasMoonshine); }
                        catch (Exception fe) { Store.Log("Local fallback also failed: " + fe.Message); }
                        if (string.IsNullOrWhiteSpace(fallback)) throw groqErr;
                        Store.Log("Groq failed (" + groqErr.Message + "), used local model.");
                        raw = fallback;
                        usedLocalFinal = true;
                        fallbackNote = "used local model";
                    }
                }

                if (IsNothing(raw, seconds))
                {
                    if (liveSession != null && !string.IsNullOrEmpty(liveSession.Error))
                        throw new InvalidOperationException(liveSession.Error);
                    if (existing == null && !usedLocalFinal) DeleteFile(audio);
                    overlay.ShowMessage("Didn't catch any words there.", Bubble.Grey, 2000);
                    if (TestYapState != null) TestYapState("silence");
                    return;
                }
                raw = Tidy(raw);

                string text = raw;
                string style = StyleForApp(targetExe);
                string cleanupModel = Groq.Find(Groq.CleanupModels, Settings.CleanupModel).Id;
                if (!usedLocalFinal && cleanupModel.Length > 0 && style != "raw")
                {
                    overlay.ShowWorking("Tidying up");
                    if (TestYapState != null) TestYapState("tidying");
                    text = await CleanupWithBackup(key, cleanupModel, raw, style);
                }
                text = Tidy(Words.Apply(text));
                if (string.IsNullOrWhiteSpace(text))
                    throw new InvalidOperationException("Transcription produced no text.");

                if (entry == null)
                {
                    entry = new HistoryEntry();
                    entry.Id = id;
                    entry.TimeUtc = DateTime.UtcNow;
                    entry.Seconds = seconds;
                    History.Insert(0, entry);
                }
                entry.Raw = raw;
                entry.Text = text;
                entry.Failed = false;
                entry.Error = null;
                entry.AudioFile = audio;
                Store.SaveHistory(History);
                RefreshWindow();

                if (TestYapCompleted != null)
                {
                    if (Settings.KeepAudioDays <= 0) { Store.DeleteAudio(entry); Store.SaveHistory(History); }
                    overlay.ShowMessage("Done", Bubble.Green, string.IsNullOrEmpty(fallbackNote) ? 1100 : 2200);
                    if (!string.IsNullOrEmpty(fallbackNote)) overlay.ShowNote(fallbackNote);
                    TestYapCompleted(text, null);
                    return;
                }

                if (!pasteIntoActiveWindow)
                {
                    if (Settings.KeepAudioDays <= 0) { Store.DeleteAudio(entry); Store.SaveHistory(History); }
                    overlay.ShowMessage("Done. It's in History now.", Bubble.Green, string.IsNullOrEmpty(fallbackNote) ? 1600 : 2400);
                    if (!string.IsNullOrEmpty(fallbackNote)) overlay.ShowNote(fallbackNote);
                    return;
                }

                OutputResult result = await Paster.Deliver(text, Settings.Output);

                if (Settings.KeepAudioDays <= 0 && (result == OutputResult.Typed || result == OutputResult.Pasted || result == OutputResult.SavedOnly))
                {
                    Store.DeleteAudio(entry);
                    Store.SaveHistory(History);
                }

                if (result == OutputResult.Typed || result == OutputResult.Pasted)
                {
                    overlay.ShowMessage("Done", Bubble.Green, string.IsNullOrEmpty(fallbackNote) ? 1100 : 2200);
                    if (!string.IsNullOrEmpty(fallbackNote)) overlay.ShowNote(fallbackNote);
                }
                else if (result == OutputResult.SavedOnly)
                {
                    overlay.ShowMessage("Saved to History", Bubble.Green, string.IsNullOrEmpty(fallbackNote) ? 1400 : 2200);
                    if (!string.IsNullOrEmpty(fallbackNote)) overlay.ShowNote(fallbackNote);
                }
                else if (result == OutputResult.AdminWindow)
                    overlay.ShowMessage("Windows won't let apps type into admin windows. Copy it from History.", Bubble.Amber, 4000);
                else
                    overlay.ShowMessage("Couldn't type it here. Copy it from History.", Bubble.Amber, 3500);
            }
            catch (GroqException e)
            {
                Store.Log("Transcription failed: " + e.Message);
                SaveFailedEntry(ref entry, id, seconds, audio, e.Message);
                overlay.ShowMessage(e.Message + " The recording is saved in History.", Bubble.Amber, 5000);
                if (TestYapCompleted != null) TestYapCompleted(null, e.Message);
            }
            catch (Exception e)
            {
                Store.Log("Unexpected error: " + e);
                SaveFailedEntry(ref entry, id, seconds, audio, e.Message);
                overlay.ShowMessage("That broke: " + e.Message + " The recording is saved in History.", Bubble.Amber, 5000);
                if (TestYapCompleted != null) TestYapCompleted(null, e.Message);
            }
            finally
            {
                busy--;
                if (!recorder.IsRecording) SetTray(busy > 0 ? workingIcon : idleIcon);
                if (existing == null) MaybeShowMicAlert(micAlert);
                ScheduleTrim();
                NotifyStateChanged();
            }
        }

        void SaveFailedEntry(ref HistoryEntry entry, string id, double seconds, string audio, string error)
        {
            if (entry == null)
            {
                entry = new HistoryEntry();
                entry.Id = id;
                entry.TimeUtc = DateTime.UtcNow;
                entry.Seconds = seconds;
                History.Insert(0, entry);
            }
            entry.Failed = true;
            entry.Error = error;
            entry.AudioFile = audio; // failed recordings are always kept so you can retry them
            Store.SaveHistory(History);
            RefreshWindow();
        }

        // Tries the chosen cleanup model, then one other model (each has its own
        // free limit), and finally gives back the raw text so a yap never gets lost.
        async Task<string> CleanupWithBackup(string key, string model, string raw, string style)
        {
            // Qwen falls back to gpt-oss-120b, and the gpt-oss models fall back to Qwen.
            string backup = model == Groq.CleanupModels[0].Id ? Groq.CleanupModels[1].Id : Groq.CleanupModels[0].Id;
            foreach (string m in new[] { model, backup })
            {
                try { return await Groq.Cleanup(key, m, raw, style); }
                catch (GroqException e)
                {
                    Store.Log("Cleanup with " + m + " failed: " + e.Message);
                    if (!e.CanRetry) break;
                }
            }
            return raw;
        }

        async Task<string> TranscribeLocalFallback(byte[] wav, string localFinal, bool hasParakeet, bool hasMoonshine)
        {
            if (hasParakeet)
            {
                try { return await Task.Run(delegate { return ParakeetStt.TranscribeWav(wav); }); }
                catch (Exception e)
                {
                    Store.Log("Parakeet fallback failed: " + e.Message);
                    if (!hasMoonshine) throw;
                }
            }
            if (hasMoonshine)
            {
                return !string.IsNullOrWhiteSpace(localFinal)
                    ? localFinal
                    : await Task.Run(delegate { return LocalStt.TranscribeWav(Settings.LocalModel, wav); });
            }
            return "";
        }

        // Long recordings go to Groq in parts of up to 10 minutes, each cut at the
        // quietest moment near the boundary so no word gets split in half.
        Task<string> TranscribeAll(string key, byte[] wav)
        {
            string cloudModel = Settings.SpeechModel == ParakeetStt.ModelId
                ? Groq.SpeechModels[0].Id
                : Groq.Find(Groq.SpeechModels, Settings.SpeechModel).Id;
            return TranscribeLong(key, cloudModel, wav,
                Settings.Language, Words.ToPrompt(), ChunkSeconds,
                delegate(int part, int total) { overlay.ShowWorking("Writing it down, part " + part + " of " + total); });
        }

        public static async Task<string> TranscribeLong(string key, string model, byte[] wav, string language,
            string vocabulary, int chunkSeconds, Action<int, int> progress)
        {
            byte[] pcm = new byte[Math.Max(0, wav.Length - 44)];
            Buffer.BlockCopy(wav, Math.Min(44, wav.Length), pcm, 0, pcm.Length);
            int chunkBytes = chunkSeconds * Recorder.BytesPerSecond;
            if (pcm.Length <= chunkBytes)
                return await Groq.Transcribe(key, model, wav, language, vocabulary);

            var parts = new List<string>();
            int start = 0, index = 0, total = (pcm.Length + chunkBytes - 1) / chunkBytes;
            while (start < pcm.Length)
            {
                int end = pcm.Length;
                if (pcm.Length - start > chunkBytes)
                {
                    // Look for a pause in the last 5 seconds (or last half) of this part.
                    int window = Math.Min(5 * Recorder.BytesPerSecond, chunkBytes / 2);
                    end = QuietestCut(pcm, start + chunkBytes - window, start + chunkBytes);
                    end -= end % 2;
                    if (end <= start) end = start + chunkBytes;
                }
                var piece = new byte[end - start];
                Buffer.BlockCopy(pcm, start, piece, 0, piece.Length);
                index++;
                if (progress != null) progress(index, Math.Max(total, index));
                string text = await Groq.Transcribe(key, model, Recorder.ToWav(piece), language, vocabulary);
                if (!string.IsNullOrWhiteSpace(text)) parts.Add(text.Trim());
                start = end;
            }
            return string.Join(" ", parts);
        }

        // Finds the quietest 100 ms between two byte offsets and returns where it starts.
        static int QuietestCut(byte[] pcm, int from, int to)
        {
            int frame = Recorder.BytesPerSecond / 10;
            int best = to;
            double bestEnergy = double.MaxValue;
            for (int f = Math.Max(0, from); f + frame <= Math.Min(to, pcm.Length); f += frame)
            {
                double e = 0;
                for (int i = f; i + 1 < f + frame; i += 2)
                {
                    int s = (short)(pcm[i] | (pcm[i + 1] << 8));
                    e += (double)s * s;
                }
                if (e < bestEnergy) { bestEnergy = e; best = f; }
            }
            return best;
        }

        static void DeleteFile(string path)
        {
            try { if (path != null && File.Exists(path)) File.Delete(path); } catch (Exception) { }
        }

        // No em dashes or en dashes in the final text, ever. Commas read more human.
        public static string Tidy(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string t = text.Replace(" \u2014 ", ", ").Replace(" \u2013 ", ", ").Replace("\u2014", ", ").Replace("\u2013", "-");
            while (t.Contains(" ,")) t = t.Replace(" ,", ",");
            while (t.Contains(",,")) t = t.Replace(",,", ",");
            while (t.Contains("  ")) t = t.Replace("  ", " ");
            t = t.Replace("\r\n", "\n");
            while (t.Contains("\n\n\n")) t = t.Replace("\n\n\n", "\n\n");
            return t.Trim();
        }

        // Deletes recordings older than the "Keep recordings" setting. Recordings that
        // failed to send are kept for 30 days so they can still be retried.
        public void PruneAudio()
        {
            bool changed = false;
            var now = DateTime.UtcNow;
            foreach (var e in History)
            {
                if (string.IsNullOrEmpty(e.AudioFile)) continue;
                int days = e.Failed ? Math.Max(30, Settings.KeepAudioDays) : Settings.KeepAudioDays;
                if (!File.Exists(e.AudioFile) || (now - e.TimeUtc).TotalDays > days) { Store.DeleteAudio(e); changed = true; }
            }
            // Recordings no history item points to (for example after "Clear all").
            try
            {
                var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var e in History) if (!string.IsNullOrEmpty(e.AudioFile)) known.Add(e.AudioFile);
                if (Directory.Exists(Store.AudioDir))
                    foreach (string f in Directory.GetFiles(Store.AudioDir, "*.wav"))
                        if (!known.Contains(f) && (now - File.GetLastWriteTimeUtc(f)).TotalHours > 1) DeleteFile(f);
            }
            catch (Exception) { }
            if (changed) Store.SaveHistory(History);
        }

        // Whisper sometimes "hears" these in near-silence.
        static readonly string[] Phantoms =
        {
            "", ".", "you", "thank you", "thank you.", "thanks.", "thanks for watching!", "thanks for watching.",
            "thank you for watching.", "thank you for watching!", "bye.", "bye!", "okay.", "so"
        };

        static bool IsNothing(string raw, double seconds)
        {
            string t = (raw ?? "").Trim().ToLowerInvariant();
            if (t.Length == 0) return true;
            return seconds < 3 && Array.IndexOf(Phantoms, t) >= 0;
        }

        public async void Retry(HistoryEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.AudioFile) || !retrying.Add(entry.Id)) return;
            try
            {
                byte[] wav;
                try
                {
                    if (!File.Exists(entry.AudioFile)) throw new FileNotFoundException("Recording file is missing.");
                    wav = File.ReadAllBytes(entry.AudioFile);
                }
                catch (Exception e)
                {
                    Store.Log("Retry read failed: " + e.Message);
                    overlay.ShowMessage("Couldn't open that recording: " + e.Message, Bubble.Amber, 4000);
                    return;
                }
                overlay.ShowWorking("Writing it down");
                await Process(wav, entry.Seconds, entry, false, null, "", null);
            }
            finally { retrying.Remove(entry.Id); }
        }

        // ---- Window ----

        public void ShowSetup() { ShowSetup(1); }

        public void ShowSetup(int step)
        {
            EnsureWindow();
            window.ShowSetup(step);
        }

        public void ShowWindow(bool settings)
        {
            EnsureWindow();
            window.ShowTab(settings);
        }

        public void ShowMicSettings()
        {
            ShowWindow(true);
            window.ShowMicSection();
        }

        void EnsureWindow()
        {
            if (window == null)
            {
                var w = new MainWindow(this);
                w.Closed += delegate { if (window == w) window = null; hook.EnsureHealthy(false); ScheduleTrim(); };
                window = w;
            }
        }

        void RefreshWindow()
        {
            if (window != null) window.ReloadHistory();
        }

        public void RefreshHistory() { RefreshWindow(); }

        public void Quit()
        {
            Interlocked.Increment(ref session);
            hook.Dispose();
            hook.Recording = false;
            if (winEventHook != IntPtr.Zero) { Native.UnhookWinEvent(winEventHook); winEventHook = IntPtr.Zero; }
            if (recorder.IsRecording) recorder.Stop();
            var st = liveStream;
            liveStream = null;
            if (st != null) { var ignored = st.FinishAsync(true); }
            LocalStt.Unload(true);
            ParakeetStt.UnloadForce();
            tray.Visible = false;
            tray.Dispose();
            overlay.Close();
            if (window != null) window.Close();
            System.Windows.Application.Current.Shutdown();
        }
    }
}
