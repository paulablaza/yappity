using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Yappity
{
    internal static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            // Isolated child worker for Parakeet (sherpa-onnx) so onnxruntime.dll never collides with Moonshine.
            if (args.Length >= 1 && args[0] == "--parakeet-worker")
                return ParakeetStt.RunWorker();
            if (args.Length >= 3 && args[0] == "--parakeet-test")
                return TestParakeet(args[1], args[2]);
            // Developer commands, used by build.ps1 and the test script.
            if (args.Length >= 2 && args[0] == "--write-icon")
            {
                Icons.WriteIco(args[1]);
                return 0;
            }
            if (args.Length >= 3 && args[0] == "--clean-test")
            {
                // Each line of the input file goes through cleanup on its own.
                string key = Environment.GetEnvironmentVariable("GROQ_API_KEY");
                string model = Environment.GetEnvironmentVariable("YAPPITY_CLEANUP") ?? Groq.CleanupModels[0].Id;
                var sb = new StringBuilder();
                foreach (string line in File.ReadAllLines(args[1], Encoding.UTF8))
                {
                    if (line.Trim().Length == 0) continue;
                    string outText;
                    try { outText = Groq.Cleanup(key, model, line, Environment.GetEnvironmentVariable("YAPPITY_STYLE") ?? "clean").GetAwaiter().GetResult(); }
                    catch (Exception e) { outText = "ERROR: " + e.Message; }
                    sb.AppendLine("IN:  " + line).AppendLine("OUT: " + outText).AppendLine();
                }
                File.WriteAllText(args[2], sb.ToString(), Encoding.UTF8);
                return 0;
            }
            if (args.Length >= 3 && args[0] == "--dict-test")
            {
                // Runs each line of the input file through the dictionary fixes, no Groq involved.
                var words = WordBook.Load(Store.LoadSettings());
                var sb = new StringBuilder();
                sb.AppendLine("PROMPT: " + words.ToPrompt()).AppendLine();
                foreach (string line in File.ReadAllLines(args[1], Encoding.UTF8))
                    if (line.Trim().Length > 0) sb.AppendLine("IN:  " + line).AppendLine("OUT: " + words.Apply(line)).AppendLine();
                File.WriteAllText(args[2], sb.ToString(), Encoding.UTF8);
                return 0;
            }
            // The Store copy is installed and removed by Windows, not by Yappity.
            if (StoreApp.IsPackaged && args.Length >= 1 && (args[0] == "--install" || args[0] == "--uninstall"))
                return 1;
            if (args.Length >= 1 && args[0] == "--uninstall")
                return Installer.Uninstall();
            if (args.Length >= 1 && args[0] == "--install")
            {
                // Same as Settings > Install, then starts the installed copy.
                Installer.Install();
                System.Diagnostics.Process.Start(Installer.InstalledExe);
                return 0;
            }
            // After installing, the new copy waits for the old one to quit before starting.
            int waitFor = Array.IndexOf(args, "--wait-for");
            if (waitFor >= 0 && waitFor + 1 < args.Length)
            {
                try { System.Diagnostics.Process.GetProcessById(int.Parse(args[waitFor + 1])).WaitForExit(10000); } catch (Exception) { }
            }
            if (args.Length >= 3 && args[0] == "--type-test")
            {
                // Opens a text box, delivers the file's text into it like a real yap, and
                // reports whether every character arrived.
                string expected = File.ReadAllText(args[1], Encoding.UTF8).Trim();
                var form = new Form { Width = 900, Height = 600, Text = "Yappity type test", TopMost = true };
                var box = new TextBox { Multiline = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical };
                form.Controls.Add(box);
                string report = "";
                form.Shown += async delegate
                {
                    form.Activate();
                    box.Focus();
                    await System.Threading.Tasks.Task.Delay(400);
                    Clipboard.SetText("clipboard before the test");
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var result = await Paster.Deliver(expected, "type");
                    await System.Threading.Tasks.Task.Delay(1500);
                    string got = box.Text.Replace("\r\n", "\n").Trim();
                    string want = expected.Replace("\r\n", " ").Replace('\n', ' ');
                    report = "result=" + result + " chars expected=" + want.Length + " got=" + got.Length +
                        " match=" + (got == want || got == expected) + " ms=" + sw.ElapsedMilliseconds +
                        " clipboard restored=" + (Clipboard.GetText() == "clipboard before the test");
                    form.Close();
                };
                Application.Run(form);
                File.WriteAllText(args[2], report);
                return 0;
            }
            if (args.Length >= 2 && args[0] == "--tray-icons")
            {
                // Saves the idle, recording and working tray icons side by side.
                var colors = new[] { System.Drawing.Color.Empty, System.Drawing.Color.FromArgb(255, 69, 58), System.Drawing.Color.FromArgb(251, 191, 36) };
                using (var sheet = new System.Drawing.Bitmap(3 * 72, 72))
                {
                    using (var g = System.Drawing.Graphics.FromImage(sheet))
                    {
                        g.Clear(System.Drawing.Color.FromArgb(32, 32, 36));
                        for (int i = 0; i < 3; i++)
                            using (var ico = Icons.Tray(64, colors[i])) g.DrawIcon(ico, new System.Drawing.Rectangle(i * 72 + 4, 4, 64, 64));
                    }
                    sheet.Save(args[1]);
                }
                return 0;
            }
            if (args.Length >= 3 && args[0] == "--bubble-test")
                return TestBubble(args[1], args[2]);
            if (args.Length >= 2 && args[0] == "--ui-test")
                return TestUi(args[1]);
            if (args.Length >= 3 && args[0] == "--test")
                return TestFile(args[1], args[2]);
            if (args.Length >= 3 && args[0] == "--record-test")
                return TestRecord(double.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture), args[2]);
            if (args.Length >= 1 && args[0] == "--mic-info")
            {
                var sb = new StringBuilder();
                string def = Recorder.DefaultDeviceName();
                sb.AppendLine("DefaultDeviceName: " + (def ?? "(null)"));
                var devs = Recorder.ListDevices();
                sb.AppendLine("Devices (" + devs.Count + "):");
                foreach (var d in devs)
                    sb.AppendLine("  [" + d.Id + "] " + d.Name);
                string text = sb.ToString();
                if (args.Length >= 2) File.WriteAllText(args[1], text, Encoding.UTF8);
                Console.Write(text);
                return 0;
            }

            bool first;
            // One copy per data folder, so a test copy with YAPPITY_HOME can run next to the real one.
            string instance = @"Local\Yappity-" + Store.Dir.ToLowerInvariant().GetHashCode().ToString("x");
            using (var mutex = new Mutex(true, instance, out first))
            {
                var show = new EventWaitHandle(false, EventResetMode.AutoReset, instance + "-show");
                if (!first)
                {
                    // Already running (maybe hidden in the tray), so ask that copy to open its window.
                    show.Set();
                    return 0;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { Store.Log("UI error: " + e.Exception); };
                AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e) { Store.Log("Crash: " + e.ExceptionObject); };

                try
                {
                    Store.EnsureDir();
                    // WPF runs the UI message loop; the keyboard hook runs on its own dedicated thread.
                    var wpf = new System.Windows.Application();
                    wpf.ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;
                    wpf.DispatcherUnhandledException += delegate(object s, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
                    {
                        Store.Log("UI error: " + e.Exception);
                        e.Handled = true;
                    };
                    wpf.Startup += delegate
                    {
                        var app = new App();
                        var listener = new Thread(delegate()
                        {
                            while (show.WaitOne())
                                wpf.Dispatcher.BeginInvoke((Action)delegate { app.ShowWindow(false); });
                        });
                        listener.IsBackground = true;
                        listener.Start();
                        Installer.EnsureStartMenu();
                        if (Array.IndexOf(args, "--history") >= 0) app.ShowWindow(false);
                        if (Array.IndexOf(args, "--settings") >= 0) app.ShowWindow(true);
                    };
                    wpf.Run();
                }
                catch (Exception e)
                {
                    Store.Log("Startup failed: " + e);
                    MessageBox.Show("Yappity couldn't start: " + e.Message, "Yappity", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }
            }
            return 0;
        }

        // Yappity.exe --test input.wav output.txt
        // Sends a WAV file through the same Whisper + cleanup path the app uses.
        static int TestFile(string wavPath, string outPath)
        {
            try
            {
                string key = Environment.GetEnvironmentVariable("GROQ_API_KEY");
                if (string.IsNullOrEmpty(key)) key = Store.LoadSettings().ApiKey;
                var s = Store.LoadSettings();
                byte[] wav = File.ReadAllBytes(wavPath);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                string speechModel = Environment.GetEnvironmentVariable("YAPPITY_SPEECH") ?? s.SpeechModel;
                string cleanModel = Environment.GetEnvironmentVariable("YAPPITY_CLEANUP") ?? s.CleanupModel;
                string lang = Environment.GetEnvironmentVariable("YAPPITY_LANG") ?? s.Language;
                int chunk;
                if (!int.TryParse(Environment.GetEnvironmentVariable("YAPPITY_CHUNK_SECONDS"), out chunk)) chunk = 600;
                int parts = 0;
                var words = WordBook.Load(s);
                string raw;
                if (speechModel == ParakeetStt.ModelId)
                {
                    if (!ParakeetStt.IsDownloaded())
                        ParakeetStt.EnsureDownloaded(null, CancellationToken.None).GetAwaiter().GetResult();
                    raw = ParakeetStt.TranscribeWav(wav);
                    ParakeetStt.UnloadForce();
                }
                else
                {
                    raw = App.TranscribeLong(key, speechModel, wav, lang, words.ToPrompt(), chunk,
                        delegate(int part, int total) { parts = total; }).GetAwaiter().GetResult();
                }
                long whisperMs = sw.ElapsedMilliseconds;
                sw.Restart();
                string clean = words.Apply(speechModel != ParakeetStt.ModelId && cleanModel.Length > 0 ? Groq.Cleanup(key, cleanModel, raw).GetAwaiter().GetResult() : raw);
                long cleanupMs = sw.ElapsedMilliseconds;
                File.WriteAllText(outPath,
                    speechModel + " + " + cleanModel + "  (parts: " + Math.Max(1, parts) + ")" + Environment.NewLine + "RAW (" + whisperMs + " ms): " + raw + Environment.NewLine +
                    "CLEAN (" + cleanupMs + " ms): " + clean + Environment.NewLine + "LEFT TODAY: " + Groq.Remaining(speechModel) + " recordings, " + Groq.Remaining(cleanModel) + " cleanups" + Environment.NewLine, Encoding.UTF8);
                return 0;
            }
            catch (Exception e)
            {
                File.WriteAllText(outPath, "ERROR: " + e.Message + Environment.NewLine, Encoding.UTF8);
                return 1;
            }
        }

        // Yappity.exe --bubble-test top|top-right|bottom... output.png
        // Shows the listening bubble for a moment and saves a screenshot of that screen area.
        // Captures the bubble in each state: listening, working and done.
        static int TestBubble(string position, string outPrefix)
        {
            var wpf = new System.Windows.Application();
            wpf.ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;
            wpf.Startup += async delegate
            {
                K.Load();
                var bubble = new Bubble();
                bubble.Position = position;
                var rnd = new Random(1);
                var levels = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
                levels.Tick += delegate { bubble.PushLevel((float)(0.2 + rnd.NextDouble() * 0.7)); };
                levels.Start();
                bubble.ShowListening();
                await System.Threading.Tasks.Task.Delay(600);
                bubble.ShowLiveText("Testing live words in the bubble while talking, trimmed cleanly to the last couple of lines.");
                await System.Threading.Tasks.Task.Delay(900);
                Snap(bubble, outPrefix + "-listening.png");
                levels.Stop();
                bubble.ShowWorking("Tidying up");
                await System.Threading.Tasks.Task.Delay(900);
                Snap(bubble, outPrefix + "-working.png");
                bubble.ShowMessage("Done", Bubble.Green, 3000);
                await System.Threading.Tasks.Task.Delay(700);
                Snap(bubble, outPrefix + "-done.png");
                bubble.Close();
                wpf.Shutdown();
            };
            wpf.Run();
            return 0;
        }

        // Renders the window's own pixels with a transparent background, so nothing on
        // the screen behind it ends up in the picture.
        static void Snap(System.Windows.Window w, string path)
        {
            var visual = (System.Windows.FrameworkElement)w.Content;
            var prevBg = visual is System.Windows.Controls.Panel ? ((System.Windows.Controls.Panel)visual).Background : null;
            if (visual is System.Windows.Controls.Panel && prevBg == null && w.Background != null && w.Background != System.Windows.Media.Brushes.Transparent)
                ((System.Windows.Controls.Panel)visual).Background = w.Background;
            visual.UpdateLayout();
            double scale = 2;
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                (int)(w.ActualWidth * scale), (int)(w.ActualHeight * scale), 96 * scale, 96 * scale,
                System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(visual);
            if (visual is System.Windows.Controls.Panel)
                ((System.Windows.Controls.Panel)visual).Background = prevBg;
            var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
            png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            using (var f = File.Create(path)) png.Save(f);
        }

        // Yappity.exe --ui-test outDir
        // Renders Setup, Settings (Cloud / Offline / Backup / Advanced), and History off-screen to PNGs.
        static int TestUi(string outDir)
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("YAPPITY_HOME")))
            {
                string tmp = Path.Combine(Path.GetTempPath(), "yappity-ui-test-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                Environment.SetEnvironmentVariable("YAPPITY_HOME", tmp);
            }
            Directory.CreateDirectory(outDir);
            Store.EnsureDir();
            var seed = new Settings { SetupCompleted = true, Theme = "dark" };
            Store.SaveSettings(seed);
            Environment.SetEnvironmentVariable("YAPPITY_OPEN_FIRST", "1");

            var wpf = new System.Windows.Application();
            wpf.ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;
            wpf.Startup += async delegate
            {
                var app = new App();
                app.History.Insert(0, new HistoryEntry
                {
                    Id = "sample1",
                    TimeUtc = DateTime.UtcNow.AddMinutes(-4),
                    Seconds = 6.2,
                    Raw = "um okay so let us test the new layout",
                    Text = "Okay, so let us test the new layout.",
                });
                var w = new MainWindow(app);
                w.WindowStartupLocation = System.Windows.WindowStartupLocation.Manual;
                w.Left = -32000;
                w.Top = -32000;
                w.ShowInTaskbar = false;
                w.ShowActivated = false;

                w.ShowSetup(1);
                w.SetupPage.SelectEngineForTest("offline");
                await System.Threading.Tasks.Task.Delay(450);
                Snap(w, Path.Combine(outDir, "setup-step1-offline.png"));

                w.SetupPage.SelectEngineForTest("cloud");
                await System.Threading.Tasks.Task.Delay(250);
                Snap(w, Path.Combine(outDir, "setup-step1-cloud.png"));

                app.Settings.ApiKey = "gsk_test_sample_key_00000000000000";
                w.ShowSetup(2);
                await System.Threading.Tasks.Task.Delay(450);
                Snap(w, Path.Combine(outDir, "setup-step2.png"));

                w.ShowTab(true);
                w.SettingsView.Reload();
                w.SettingsView.SelectEngine("cloud");
                await System.Threading.Tasks.Task.Delay(450);
                Snap(w, Path.Combine(outDir, "settings-cloud.png"));

                w.SettingsView.SelectEngine("offline");
                await System.Threading.Tasks.Task.Delay(250);
                Snap(w, Path.Combine(outDir, "settings-offline.png"));

                w.SettingsView.SelectEngine("hybrid");
                await System.Threading.Tasks.Task.Delay(250);
                Snap(w, Path.Combine(outDir, "settings-hybrid.png"));

                w.SettingsView.SelectEngine("cloud");
                w.SettingsView.SetAdvancedOpen(false);
                w.SettingsView.ShowMicDetectorForTest();
                await System.Threading.Tasks.Task.Delay(250);
                Snap(w, Path.Combine(outDir, "settings-mic-detector.png"));

                w.SettingsView.SelectEngine("cloud");
                w.SettingsView.SetAdvancedOpen(true);
                await System.Threading.Tasks.Task.Delay(250);
                w.SettingsView.ScrollToAdvancedForTest();
                await System.Threading.Tasks.Task.Delay(200);
                Snap(w, Path.Combine(outDir, "settings-advanced-top.png"));
                w.SettingsView.ScrollToBottomForTest();
                await System.Threading.Tasks.Task.Delay(200);
                Snap(w, Path.Combine(outDir, "settings-advanced.png"));

                w.SettingsView.SetAdvancedOpen(false);
                w.SettingsView.SelectEngine("cloud");
                app.AvailableUpdate = new Updater.UpdateInfo("9.9.9", Updater.ReleasesUrl);
                w.RefreshUpdateNotice();
                w.SettingsView.ScrollToTopForTest();
                await System.Threading.Tasks.Task.Delay(250);
                Snap(w, Path.Combine(outDir, "settings-update-banner.png"));

                w.ReloadHistory();
                w.ShowTab(false);
                await System.Threading.Tasks.Task.Delay(450);
                Snap(w, Path.Combine(outDir, "history.png"));

                w.Close();
                app.Quit();
            };
            wpf.Run();
            return 0;
        }

        // Yappity.exe --parakeet-test input.wav output.txt
        static int TestParakeet(string wavPath, string outPath)
        {
            try
            {
                Store.EnsureDir();
                var sb = new StringBuilder();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                if (!ParakeetStt.IsDownloaded())
                {
                    int lastPct = -1;
                    ParakeetStt.EnsureDownloaded(delegate(string msg, int pct)
                    {
                        if (pct >= lastPct + 20 || pct == 100)
                        {
                            lastPct = pct;
                            sb.AppendLine("DL " + pct + "%: " + msg);
                        }
                    }, CancellationToken.None).GetAwaiter().GetResult();
                    sb.AppendLine("DOWNLOAD_MS: " + sw.ElapsedMilliseconds);
                }
                byte[] wav = File.ReadAllBytes(wavPath);
                sw.Restart();
                string first = ParakeetStt.TranscribeWav(wav);
                long coldMs = sw.ElapsedMilliseconds;
                sw.Restart();
                string second = ParakeetStt.TranscribeWav(wav);
                long warmMs = sw.ElapsedMilliseconds;
                ParakeetStt.UnloadForce();
                sb.AppendLine("COLD_MS: " + coldMs);
                sb.AppendLine("WARM_MS: " + warmMs);
                sb.AppendLine("TEXT: " + first);
                sb.AppendLine("MATCH: " + (first == second));
                File.WriteAllText(outPath, sb.ToString(), Encoding.UTF8);
                return 0;
            }
            catch (Exception e)
            {
                File.WriteAllText(outPath, "ERROR: " + e.Message + Environment.NewLine + e.StackTrace + Environment.NewLine, Encoding.UTF8);
                return 1;
            }
        }

        // Yappity.exe --record-test seconds output.wav
        static int TestRecord(double seconds, string outPath)
        {
            try
            {
                var r = new Recorder();
                int updates = 0;
                r.LevelChanged = delegate { Interlocked.Increment(ref updates); };
                r.Start();
                Thread.Sleep((int)(seconds * 1000));
                byte[] pcm = r.Stop();
                File.WriteAllBytes(outPath, Recorder.ToWav(pcm));
                File.WriteAllText(outPath + ".txt", "bytes=" + pcm.Length + " seconds=" +
                    (pcm.Length / (double)Recorder.BytesPerSecond).ToString("0.00") + " peak=" + Recorder.Peak(pcm) +
                    " levelUpdates=" + updates + Environment.NewLine);
                return 0;
            }
            catch (Exception e)
            {
                File.WriteAllText(outPath + ".txt", "ERROR: " + e.Message + Environment.NewLine);
                return 1;
            }
        }
    }
}
