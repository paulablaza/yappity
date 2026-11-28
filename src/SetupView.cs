using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Yappity
{
    // 2-step first-run setup hosted inside MainWindow:
    //   1) Pick Offline (1-click Parakeet download) or Cloud (free Groq key)
    //   2) Check your mic with a live level bar and try a test yap
    internal sealed class SetupView : Grid
    {
        readonly App app;
        readonly Action<bool> onFinish;

        readonly TextBlock stepLabel = K.T("", 12.5, K.Muted, FontWeights.SemiBold);
        readonly TextBlock stepTitle = K.T("", 19, K.Text, FontWeights.Bold);
        readonly Grid stepHost = new Grid();
        readonly PillButton backBtn = new PillButton("Back", false);
        readonly PillButton nextBtn = new PillButton("Next", true);
        readonly TextBlock skipBtn = K.T("Skip setup", 13, K.Muted, FontWeights.Medium);

        // Step 1: Engine choice (Offline vs Cloud)
        readonly ChoiceCard offlineCard = new ChoiceCard("offline", "Offline with Parakeet", "No account needed. One-time ~108 MB download, works without internet (English only).");
        readonly ChoiceCard cloudCard = new ChoiceCard("cloud", "Cloud, free with Groq key", "Best accuracy, supports English + Tagalog, and cleans up filler words.");
        readonly StackPanel pkBtnRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        readonly PillButton pkCancelBtn = new PillButton("Cancel", false);
        readonly Border pkReadyBadge = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(7, 2, 7, 2), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        readonly StackPanel pkProgressBox = new StackPanel { Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
        readonly ColumnDefinition pkFillCol = new ColumnDefinition { Width = new GridLength(0, GridUnitType.Star) };
        readonly ColumnDefinition pkRestCol = new ColumnDefinition { Width = new GridLength(100, GridUnitType.Star) };
        readonly TextBlock pkStatus = K.Wrap("", 12.5, K.Muted);

        readonly Field keyField = new Field("gsk_...", false, true);
        readonly PillButton showBtn = new PillButton("Show", false);
        readonly TextBlock keyStatus = K.Wrap("Your key gets encrypted and stays on this PC.", 12.5, K.Muted);

        string selectedEngine = "offline";
        CancellationTokenSource pkCts;
        DateTime pkStartedUtc;
        bool validatingKey;

        // Step 2: Mic check + shortcut + test yap
        readonly TextBlock step2Body = new TextBlock { TextWrapping = TextWrapping.Wrap, FontFamily = K.Font, FontSize = 13.5, LineHeight = 19, Foreground = K.B(K.Muted) };
        readonly StackPanel shortcutEditor = new StackPanel { Margin = new Thickness(0, 12, 0, 0), Visibility = Visibility.Collapsed };
        readonly Border capturingPill = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 7, 14, 8), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        readonly PillButton pressBtn = new PillButton("Change", false);
        readonly Picker presets = new Picker();
        readonly TextBlock shortcutHint = K.Wrap("", 12.5, K.Muted);

        readonly Picker micPicker = new Picker();
        readonly ColumnDefinition micFillCol = new ColumnDefinition { Width = new GridLength(0, GridUnitType.Star) };
        readonly ColumnDefinition micRestCol = new ColumnDefinition { Width = new GridLength(100, GridUnitType.Star) };
        readonly Border micFillBar = new Border { CornerRadius = new CornerRadius(4), Background = K.B(K.Accent) };
        readonly TextBlock micHint = K.T("Speak to check your mic...", 12, K.Muted, FontWeights.Normal);

        readonly TextBlock resultText = K.Wrap("Your words will show up here.", 14.5, K.Muted);
        readonly TextBlock yapStatus = K.Wrap("", 12.5, K.Muted);

        FrameworkElement step1, step2;
        int currentStep = 1;
        bool capturing;
        bool testRecording;
        int micGen;
        Recorder micMonitor;
        readonly object micLock = new object();
        double smoothLevel;
        Action<string> attachedState;
        Action<string, string> attachedCompleted;
        Action<float> attachedLevel;

        public int CurrentStep { get { return currentStep; } }
        internal void SelectEngineForTest(string id) { selectedEngine = id; RefreshStep1Selection(); }

        public SetupView(App app, Action<bool> onFinish, int initialStep)
        {
            this.app = app;
            this.onFinish = onFinish;
            Margin = new Thickness(24, 4, 24, 22);
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // Top strip (header already shows Yappy-chan)
            var titleStack = new StackPanel { Margin = new Thickness(2, 0, 0, 14), VerticalAlignment = VerticalAlignment.Center };
            titleStack.Children.Add(stepLabel);
            stepTitle.Margin = new Thickness(0, 2, 0, 0);
            titleStack.Children.Add(stepTitle);
            Children.Add(titleStack);

            step1 = BuildStep1();
            step2 = BuildStep2();
            stepHost.Children.Add(step1);
            stepHost.Children.Add(step2);
            var scroll = new ScrollViewer
            {
                Content = stepHost,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                FocusVisualStyle = null,
            };
            Grid.SetRow(scroll, 1);
            Children.Add(scroll);

            // Bottom bar
            var bar = new Grid { Margin = new Thickness(0, 16, 0, 0) };
            skipBtn.VerticalAlignment = VerticalAlignment.Center;
            skipBtn.HorizontalAlignment = HorizontalAlignment.Left;
            skipBtn.Cursor = Cursors.Hand;
            skipBtn.MouseEnter += delegate { skipBtn.Foreground = K.B(K.Text); };
            skipBtn.MouseLeave += delegate { skipBtn.Foreground = K.B(K.Muted); };
            skipBtn.MouseLeftButtonUp += delegate { Skip(); };
            bar.Children.Add(skipBtn);

            var nav = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            backBtn.Margin = new Thickness(0, 0, 8, 0);
            backBtn.Click += delegate { if (currentStep > 1) ShowStep(currentStep - 1); };
            nextBtn.Click += OnNext;
            nav.Children.Add(backBtn);
            nav.Children.Add(nextBtn);
            bar.Children.Add(nav);
            Grid.SetRow(bar, 2);
            Children.Add(bar);

            selectedEngine = (app.Settings.LocalOnly || app.Settings.SpeechModel == ParakeetStt.ModelId)
                ? "offline"
                : (!string.IsNullOrEmpty(app.Settings.ApiKey) ? "cloud" : "offline");
            RefreshStep1Selection();
            ShowStep(initialStep < 1 || initialStep > 2 ? 1 : initialStep);
        }

        sealed class ChoiceCard
        {
            public event Action Clicked;
            public readonly StackPanel Root = new StackPanel { Margin = new Thickness(16, 14, 16, 14) };
            public readonly StackPanel Body = new StackPanel { Margin = new Thickness(28, 10, 0, 0), Visibility = Visibility.Collapsed };
            readonly Border ring = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1.6), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 10, 0) };
            readonly System.Windows.Shapes.Ellipse dot = new System.Windows.Shapes.Ellipse { Width = 9, Height = 9, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };

            public ChoiceCard(string id, string title, string help)
            {
                ring.Child = dot;
                ring.BorderBrush = K.B(K.Track);
                dot.Fill = K.B(K.Accent);

                var header = new Grid { Cursor = Cursors.Hand, Background = Brushes.Transparent };
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                header.Children.Add(ring);

                var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                text.Children.Add(K.T(title, 14.5, K.Text, FontWeights.SemiBold));
                var desc = K.Wrap(help, 12.5, K.Muted);
                desc.Margin = new Thickness(0, 2, 0, 0);
                text.Children.Add(desc);
                Grid.SetColumn(text, 1);
                header.Children.Add(text);

                header.MouseLeftButtonUp += delegate { if (Clicked != null) Clicked(); };
                Root.Children.Add(header);
                Root.Children.Add(Body);
            }

            public void SetSelected(bool selected)
            {
                ring.BorderBrush = K.B(selected ? K.Accent : K.Track);
                dot.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
                Body.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        FrameworkElement BuildStep1()
        {
            var g = new Group { VerticalAlignment = VerticalAlignment.Top };

            // Offline card body (only shown while downloading, ready, or showing an error)
            pkReadyBadge.Background = K.B(K.Alpha(K.Success, 36));
            pkReadyBadge.Child = K.T("Ready", 11, K.Success, FontWeights.SemiBold);
            pkCancelBtn.Visibility = Visibility.Collapsed;
            pkBtnRow.Children.Add(pkCancelBtn);
            pkBtnRow.Children.Add(pkReadyBadge);
            offlineCard.Body.Children.Add(pkBtnRow);

            var track = new Border { Height = 6, CornerRadius = new CornerRadius(3), Background = K.B(K.Track), ClipToBounds = true };
            var barGrid = new Grid();
            barGrid.ColumnDefinitions.Add(pkFillCol);
            barGrid.ColumnDefinitions.Add(pkRestCol);
            barGrid.Children.Add(new Border { CornerRadius = new CornerRadius(3), Background = K.B(K.Accent) });
            track.Child = barGrid;
            pkProgressBox.Children.Add(track);
            offlineCard.Body.Children.Add(pkProgressBox);

            pkStatus.Margin = new Thickness(2, 6, 2, 0);
            offlineCard.Body.Children.Add(pkStatus);

            pkCancelBtn.Click += delegate { CancelParakeetDownload(); };

            // Cloud card body
            var desc = new TextBlock { TextWrapping = TextWrapping.Wrap, FontFamily = K.Font, FontSize = 12.5, LineHeight = 18, Foreground = K.B(K.Muted) };
            desc.Inlines.Add(new Run("Get a free key at "));
            var hl = new Hyperlink(new Run("console.groq.com/keys")) { Foreground = K.B(K.Accent), TextDecorations = null, Cursor = Cursors.Hand };
            hl.Click += delegate { OpenUrl("https://console.groq.com/keys"); };
            desc.Inlines.Add(hl);
            desc.Inlines.Add(new Run(" (takes about a minute) and paste it below."));
            cloudCard.Body.Children.Add(desc);

            keyField.Text = app.Settings.ApiKey;
            var keyRow = new Grid { Margin = new Thickness(0, 10, 0, 0) };
            keyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            keyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            keyRow.Children.Add(keyField);
            showBtn.Margin = new Thickness(8, 0, 0, 0);
            Grid.SetColumn(showBtn, 1);
            keyRow.Children.Add(showBtn);
            cloudCard.Body.Children.Add(keyRow);

            keyStatus.Margin = new Thickness(2, 8, 2, 0);
            cloudCard.Body.Children.Add(keyStatus);
            showBtn.Click += delegate { keyField.Reveal = !keyField.Reveal; showBtn.Text = keyField.Reveal ? "Hide" : "Show"; };
            keyField.KeyDown += delegate(object s, KeyEventArgs ev)
            {
                if (ev.Key == Key.Enter && currentStep == 1 && selectedEngine == "cloud") { ev.Handled = true; OnNext(); }
            };

            offlineCard.Clicked += delegate { selectedEngine = "offline"; RefreshStep1Selection(); };
            cloudCard.Clicked += delegate { selectedEngine = "cloud"; RefreshStep1Selection(); keyField.FocusInput(); };

            g.Add(offlineCard.Root);
            g.Add(cloudCard.Root);
            return g;
        }

        void RefreshStep1Selection()
        {
            offlineCard.SetSelected(selectedEngine == "offline");
            cloudCard.SetSelected(selectedEngine == "cloud");

            bool downloading = pkCts != null;
            bool ready = ParakeetStt.IsDownloaded();
            if (downloading)
            {
                pkBtnRow.Visibility = Visibility.Visible;
                pkCancelBtn.Visibility = Visibility.Visible;
                pkReadyBadge.Visibility = Visibility.Collapsed;
                pkProgressBox.Visibility = Visibility.Visible;
                pkStatus.Visibility = Visibility.Visible;
                if (selectedEngine == "offline") offlineCard.Body.Visibility = Visibility.Visible;
            }
            else if (ready)
            {
                pkBtnRow.Visibility = Visibility.Visible;
                pkCancelBtn.Visibility = Visibility.Collapsed;
                pkReadyBadge.Visibility = Visibility.Visible;
                pkProgressBox.Visibility = Visibility.Collapsed;
                pkStatus.Text = "Installed on this PC (" + LocalStt.FormatSize(ParakeetStt.InstalledBytes()) + "). Click Next to test your mic.";
                pkStatus.Foreground = K.B(K.Muted);
                pkStatus.Visibility = Visibility.Visible;
                if (selectedEngine == "offline") offlineCard.Body.Visibility = Visibility.Visible;
            }
            else
            {
                pkBtnRow.Visibility = Visibility.Collapsed;
                pkCancelBtn.Visibility = Visibility.Collapsed;
                pkReadyBadge.Visibility = Visibility.Collapsed;
                pkProgressBox.Visibility = Visibility.Collapsed;
                bool hasStatus = !string.IsNullOrEmpty(pkStatus.Text);
                pkStatus.Visibility = hasStatus ? Visibility.Visible : Visibility.Collapsed;
                if (selectedEngine == "offline")
                    offlineCard.Body.Visibility = hasStatus ? Visibility.Visible : Visibility.Collapsed;
            }

            if (currentStep == 1)
            {
                if (selectedEngine == "offline")
                {
                    if (downloading)
                    {
                        nextBtn.Text = "Downloading...";
                        nextBtn.IsEnabled = false;
                    }
                    else if (ready)
                    {
                        nextBtn.Text = "Next";
                        nextBtn.IsEnabled = true;
                    }
                    else
                    {
                        nextBtn.Text = "Download & continue";
                        nextBtn.IsEnabled = true;
                    }
                }
                else
                {
                    nextBtn.Text = validatingKey ? "Checking..." : "Next";
                    nextBtn.IsEnabled = !validatingKey;
                }
            }
        }

        async void StartParakeetDownload()
        {
            if (pkCts != null) return;
            var cts = new CancellationTokenSource();
            pkCts = cts;
            pkStartedUtc = DateTime.UtcNow;
            pkFillCol.Width = new GridLength(2, GridUnitType.Star);
            pkRestCol.Width = new GridLength(98, GridUnitType.Star);
            pkStatus.Text = "Starting download...";
            pkStatus.Foreground = K.B(K.Muted);
            RefreshStep1Selection();

            try
            {
                int lastPct = -1;
                string lastMsg = null;
                long lastTick = 0;
                await ParakeetStt.EnsureDownloaded(delegate(string msg, int pct)
                {
                    long now = Stopwatch.GetTimestamp();
                    bool phaseChanged = msg != null && lastMsg != null && !msg.StartsWith("Downloading ", StringComparison.Ordinal);
                    if (!phaseChanged && pct == lastPct && (now - lastTick) < (Stopwatch.Frequency / 10)) return;
                    lastPct = pct;
                    lastMsg = msg;
                    lastTick = now;
                    Dispatcher.BeginInvoke((Action)delegate
                    {
                        if (pkCts != cts) return;
                        int clamped = Math.Max(0, Math.Min(100, pct));
                        pkFillCol.Width = new GridLength(clamped, GridUnitType.Star);
                        pkRestCol.Width = new GridLength(100 - clamped, GridUnitType.Star);
                        pkStatus.Text = msg ?? "";
                    });
                }, cts.Token);

                if (pkCts == cts)
                {
                    pkCts = null;
                    if (currentStep == 1 && selectedEngine == "offline")
                    {
                        app.Settings.SpeechModel = ParakeetStt.ModelId;
                        app.Settings.LocalOnly = true;
                        app.Settings.AutoFallback = false;
                        app.ApplySettings();
                        RefreshStep1Selection();
                        ShowStep(2);
                    }
                    else
                    {
                        RefreshStep1Selection();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                if (pkCts == cts)
                {
                    pkCts = null;
                    pkStatus.Text = "Download cancelled.";
                    pkStatus.Foreground = K.B(K.Muted);
                    RefreshStep1Selection();
                }
            }
            catch (Exception e)
            {
                if (pkCts == cts)
                {
                    pkCts = null;
                    pkStatus.Text = "Couldn't download: " + e.Message;
                    pkStatus.Foreground = K.B(K.Danger);
                    RefreshStep1Selection();
                }
            }
        }

        void CancelParakeetDownload()
        {
            if (pkCts == null) return;
            if ((DateTime.UtcNow - pkStartedUtc).TotalMilliseconds < 400) return;
            pkCts.Cancel();
        }

        FrameworkElement BuildStep2()
        {
            var g = new Group { VerticalAlignment = VerticalAlignment.Top };
            var stack = new StackPanel { Margin = new Thickness(18, 16, 18, 18) };

            stack.Children.Add(step2Body);

            // Inline collapsible shortcut editor (hidden unless user clicks Change shortcut)
            presets.SetChoices(Options.Shortcuts);
            capturingPill.Background = K.B(K.Accent);
            capturingPill.Child = K.T("Press your keys", 13, Colors.White, FontWeights.SemiBold);
            pressBtn.Click += delegate { if (capturing) StopCapture(); else StartCapture(); };
            presets.Changed += delegate
            {
                if (presets.Value == "custom") { StartCapture(); return; }
                var parts = presets.Value.Split(':');
                app.Settings.ShortcutVk = int.Parse(parts[0]);
                app.Settings.ShortcutMods = int.Parse(parts[1]);
                app.ApplySettings();
                StopCapture();
                ShowShortcut(null, true);
                RefreshStep2Copy();
            };

            var scRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            scRow.Children.Add(presets);
            scRow.Children.Add(capturingPill);
            pressBtn.Margin = new Thickness(8, 0, 0, 0);
            scRow.Children.Add(pressBtn);
            shortcutEditor.Children.Add(scRow);
            shortcutHint.Margin = new Thickness(2, 8, 2, 0);
            shortcutEditor.Children.Add(shortcutHint);
            stack.Children.Add(shortcutEditor);

            // Microphone picker + live voice level bar
            var micBox = new Border
            {
                Background = K.B(K.Surface2),
                BorderBrush = K.B(K.Line),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 14, 0, 0),
            };
            var micStack = new StackPanel();
            var micRow = new Grid();
            micRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            micRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var micLabel = K.T("Microphone", 13, K.Text, FontWeights.SemiBold);
            micLabel.VerticalAlignment = VerticalAlignment.Center;
            micLabel.Margin = new Thickness(0, 0, 12, 0);
            micRow.Children.Add(micLabel);
            micPicker.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(micPicker, 1);
            micRow.Children.Add(micPicker);
            micStack.Children.Add(micRow);

            var levelTrack = new Border { Height = 8, CornerRadius = new CornerRadius(4), Background = K.B(K.Track), ClipToBounds = true, Margin = new Thickness(0, 10, 0, 0) };
            var levelGrid = new Grid();
            levelGrid.ColumnDefinitions.Add(micFillCol);
            levelGrid.ColumnDefinitions.Add(micRestCol);
            levelGrid.Children.Add(micFillBar);
            levelTrack.Child = levelGrid;
            micStack.Children.Add(levelTrack);

            micHint.Margin = new Thickness(0, 6, 0, 0);
            micStack.Children.Add(micHint);
            micBox.Child = micStack;
            stack.Children.Add(micBox);

            micPicker.Opening += RefreshMicChoices;
            micPicker.Changed += delegate
            {
                string picked = micPicker.Value ?? "";
                if (picked.Length == 0)
                {
                    app.Settings.MicPriority.Clear();
                }
                else
                {
                    app.Settings.MicPriority.RemoveAll(delegate(string m) { return string.Equals(m, picked, StringComparison.OrdinalIgnoreCase); });
                    app.Settings.MicPriority.Insert(0, picked);
                }
                app.ApplySettings();
                StartMicMonitor();
            };

            // Result box
            var box = new Border
            {
                Background = K.B(K.Surface2),
                BorderBrush = K.B(K.Line),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 12, 14, 12),
                MinHeight = 82,
                Margin = new Thickness(0, 12, 0, 0),
            };
            box.Child = resultText;
            stack.Children.Add(box);

            yapStatus.Margin = new Thickness(2, 10, 2, 0);
            stack.Children.Add(yapStatus);

            g.Add(stack);
            return g;
        }

        void RefreshStep2Copy()
        {
            step2Body.Inlines.Clear();
            bool ready = !string.IsNullOrEmpty(app.Settings.ApiKey) || ParakeetStt.IsDownloaded() || LocalStt.IsDownloaded(app.Settings.LocalModel);
            if (ready)
            {
                step2Body.Inlines.Add(new Run(app.HowTo() + " Say a quick sentence and watch it show up below. "));
                var change = new Hyperlink(new Run("Change shortcut")) { Foreground = K.B(K.Accent), TextDecorations = null, Cursor = Cursors.Hand };
                change.Click += delegate
                {
                    bool open = shortcutEditor.Visibility != Visibility.Visible;
                    shortcutEditor.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
                    if (open) ShowShortcut(null, false);
                    else StopCapture();
                };
                step2Body.Inlines.Add(change);
            }
            else
            {
                step2Body.Inlines.Add(new Run("You haven't picked Offline or added a Groq key yet. Go back to Step 1, or click Done to set it up in Settings later."));
            }
        }

        public void ShowStep(int step)
        {
            if (currentStep == 2 && step != 2)
            {
                StopCapture();
                DetachTestYap();
                StopMicMonitor();
            }

            currentStep = step;
            step1.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
            step2.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;

            stepLabel.Text = "Step " + step + " of 2";
            backBtn.Visibility = step > 1 ? Visibility.Visible : Visibility.Collapsed;
            nextBtn.Text = step == 2 ? "Done" : "Next";
            nextBtn.IsEnabled = true;

            if (step == 1)
            {
                stepTitle.Text = "How should Yappity listen?";
                RefreshStep1Selection();
                if (selectedEngine == "cloud") keyField.FocusInput();
            }
            else
            {
                stepTitle.Text = "Try a quick test yap";
                RefreshStep2Copy();
                bool ready = !string.IsNullOrEmpty(app.Settings.ApiKey) || ParakeetStt.IsDownloaded() || LocalStt.IsDownloaded(app.Settings.LocalModel);
                yapStatus.Text = ready ? "Waiting for " + app.ShortcutName + "..." : "";
                yapStatus.Foreground = K.B(K.Muted);
                RefreshMicChoices();
                AttachTestYap();
                StartMicMonitor();
            }
        }

        async void OnNext()
        {
            if (currentStep == 1)
            {
                if (selectedEngine == "offline")
                {
                    if (ParakeetStt.IsDownloaded())
                    {
                        app.Settings.SpeechModel = ParakeetStt.ModelId;
                        app.Settings.LocalOnly = true;
                        app.Settings.AutoFallback = false;
                        app.ApplySettings();
                        ShowStep(2);
                    }
                    else if (pkCts == null)
                    {
                        StartParakeetDownload();
                    }
                    return;
                }

                string k = keyField.Text.Trim();
                if (k.Length == 0)
                {
                    keyStatus.Text = "Paste your Groq key first, or pick Offline above.";
                    keyStatus.Foreground = K.B(K.Warn);
                    return;
                }
                if (validatingKey) return;
                validatingKey = true;
                nextBtn.IsEnabled = false;
                nextBtn.Text = "Checking...";
                keyStatus.Text = "Checking your key with Groq...";
                keyStatus.Foreground = K.B(K.Muted);
                try
                {
                    await Groq.CheckKey(k);
                    app.Settings.ApiKey = k;
                    if (app.Settings.SpeechModel == ParakeetStt.ModelId)
                        app.Settings.SpeechModel = Groq.SpeechModels[0].Id;
                    app.Settings.LocalOnly = false;
                    app.Settings.AutoFallback = false;
                    app.ApplySettings();
                    keyStatus.Text = "Your key works, so you're good to go.";
                    keyStatus.Foreground = K.B(K.Success);
                    ShowStep(2);
                }
                catch (GroqException ex)
                {
                    keyStatus.Text = ex.Message;
                    keyStatus.Foreground = K.B(K.Danger);
                    nextBtn.Text = "Next";
                    nextBtn.IsEnabled = true;
                }
                catch (Exception ex)
                {
                    keyStatus.Text = "Couldn't check your key: " + ex.Message;
                    keyStatus.Foreground = K.B(K.Danger);
                    nextBtn.Text = "Next";
                    nextBtn.IsEnabled = true;
                }
                finally { validatingKey = false; }
                return;
            }
            Finish(app.History.Count == 0 && string.IsNullOrEmpty(app.Settings.ApiKey) && !ParakeetStt.IsDownloaded());
        }

        void Skip()
        {
            Cleanup();
            app.Settings.SetupCompleted = true;
            app.ApplySettings();
            bool openSettings = string.IsNullOrEmpty(app.Settings.ApiKey) && !LocalStt.IsDownloaded(app.Settings.LocalModel) && !ParakeetStt.IsDownloaded();
            onFinish(openSettings);
        }

        void Finish(bool openSettings)
        {
            Cleanup();
            app.Settings.SetupCompleted = true;
            app.ApplySettings();
            onFinish(openSettings);
        }

        // ---- Mic selection and live level monitor ----

        void RefreshMicChoices()
        {
            var connected = Recorder.ListDevices();
            var list = new List<Choice>();
            list.Add(new Choice("", "System default", ""));
            string current = app.Settings.MicPriority != null && app.Settings.MicPriority.Count > 0 ? app.Settings.MicPriority[0] : "";
            bool found = string.IsNullOrEmpty(current);
            foreach (var d in connected)
            {
                list.Add(new Choice(d.Name, d.Name, ""));
                if (!found && string.Equals(d.Name, current, StringComparison.OrdinalIgnoreCase)) found = true;
            }
            if (!found && !string.IsNullOrEmpty(current))
                list.Add(new Choice(current, current + " (not connected)", ""));
            micPicker.SetChoices(list.ToArray());
            micPicker.Value = current;
        }

        uint ResolveSelectedMicId()
        {
            string preferred = app.Settings.MicPriority != null && app.Settings.MicPriority.Count > 0 ? app.Settings.MicPriority[0] : "";
            if (!string.IsNullOrEmpty(preferred))
            {
                foreach (var d in Recorder.ListDevices())
                    if (string.Equals(d.Name, preferred, StringComparison.OrdinalIgnoreCase)) return d.Id;
            }
            return Native.WAVE_MAPPER;
        }

        void StartMicMonitor()
        {
            StopMicMonitor();
            if (currentStep != 2 || testRecording) return;
            int gen = Interlocked.Increment(ref micGen);
            smoothLevel = 0;
            UpdateMicLevelUi(0);
            micHint.Text = "Speak to check your mic...";
            micHint.Foreground = K.B(K.Muted);

            Task.Run(delegate
            {
                if (gen != Thread.VolatileRead(ref micGen) || testRecording) return;
                var rec = new Recorder();
                rec.LevelChanged = delegate(float lvl)
                {
                    if (gen != Thread.VolatileRead(ref micGen)) return;
                    Dispatcher.BeginInvoke((Action)delegate
                    {
                        if (gen == micGen && currentStep == 2 && !testRecording)
                            UpdateMicLevelUi(lvl);
                    });
                };
                try
                {
                    uint devId = ResolveSelectedMicId();
                    lock (micLock)
                    {
                        if (gen != Thread.VolatileRead(ref micGen) || testRecording) return;
                        rec.Start(devId);
                        micMonitor = rec;
                    }
                }
                catch (Exception e)
                {
                    try { if (rec.IsRecording) rec.Stop(); } catch (Exception) { }
                    Dispatcher.BeginInvoke((Action)delegate
                    {
                        if (gen == micGen && currentStep == 2)
                        {
                            micHint.Text = "Couldn't open microphone: " + e.Message;
                            micHint.Foreground = K.B(K.Warn);
                        }
                    });
                }
            });
        }

        void StopMicMonitor()
        {
            Interlocked.Increment(ref micGen);
            Recorder r;
            lock (micLock)
            {
                r = micMonitor;
                micMonitor = null;
            }
            if (r != null)
            {
                try { if (r.IsRecording) r.Stop(); } catch (Exception) { }
            }
        }

        void UpdateMicLevelUi(float lvl)
        {
            smoothLevel = Math.Max(lvl, smoothLevel * 0.65);
            int pct = (int)Math.Max(0, Math.Min(100, Math.Round(smoothLevel * 100)));
            micFillCol.Width = new GridLength(pct, GridUnitType.Star);
            micRestCol.Width = new GridLength(100 - pct, GridUnitType.Star);
            if (smoothLevel >= 0.14)
            {
                micFillBar.Background = K.B(K.Success);
                micHint.Text = "Mic is hearing you.";
                micHint.Foreground = K.B(K.Success);
            }
            else
            {
                micFillBar.Background = K.B(K.Accent);
            }
        }

        // ---- Inline shortcut capture ----

        void StartCapture()
        {
            capturing = true;
            presets.Visibility = Visibility.Collapsed;
            capturingPill.Visibility = Visibility.Visible;
            pressBtn.Text = "Cancel";
            var pulse = new DoubleAnimation(1, 0.6, TimeSpan.FromMilliseconds(700)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
            capturingPill.BeginAnimation(OpacityProperty, pulse);
            shortcutHint.Text = "Press the key or combo you want. Press Esc to keep the one you have.";
            shortcutHint.Foreground = K.B(K.Text);
            app.CaptureShortcut(delegate(int vk, int mods)
            {
                if (!capturing) return;
                capturing = false;
                string problem = KeyboardHook.Problem(vk, mods);
                bool saved = false;
                if (vk >= 0 && problem == null)
                {
                    app.Settings.ShortcutVk = vk;
                    app.Settings.ShortcutMods = mods;
                    app.ApplySettings();
                    saved = true;
                    RefreshStep2Copy();
                    if (!testRecording) yapStatus.Text = "Waiting for " + app.ShortcutName + "...";
                }
                ShowShortcut(problem, saved);
            });
        }

        void StopCapture()
        {
            if (!capturing) return;
            capturing = false;
            app.CancelCapture();
            ShowShortcut(null, false);
        }

        void ShowShortcut(string problem, bool saved)
        {
            capturingPill.BeginAnimation(OpacityProperty, null);
            capturingPill.Opacity = 1;
            capturingPill.Visibility = Visibility.Collapsed;
            presets.Visibility = Visibility.Visible;
            pressBtn.Text = "Change";
            string id = app.Settings.ShortcutVk + ":" + app.Settings.ShortcutMods;
            bool known = false;
            foreach (var c in Options.Shortcuts) if (c.Id == id) known = true;
            presets.Value = known ? id : "custom";
            if (!known) presets.Text = KeyboardHook.Describe(app.Settings.ShortcutVk, app.Settings.ShortcutMods);
            if (problem != null)
            {
                shortcutHint.Text = problem;
                shortcutHint.Foreground = K.B(K.Danger);
            }
            else if (saved)
            {
                shortcutHint.Text = "Saved. " + app.HowTo();
                shortcutHint.Foreground = K.B(K.Success);
            }
            else
            {
                shortcutHint.Text = app.HowTo();
                shortcutHint.Foreground = K.B(K.Muted);
            }
        }

        void AttachTestYap()
        {
            attachedState = delegate(string state)
            {
                if (state == "listening")
                {
                    testRecording = true;
                    StopMicMonitor();
                    yapStatus.Text = "Listening...";
                    yapStatus.Foreground = K.B(K.Accent);
                }
                else if (state == "working")
                {
                    testRecording = false;
                    yapStatus.Text = "Writing it down...";
                    yapStatus.Foreground = K.B(K.Muted);
                }
                else if (state == "tidying")
                {
                    yapStatus.Text = "Tidying up...";
                    yapStatus.Foreground = K.B(K.Muted);
                }
                else if (state == "silence")
                {
                    testRecording = false;
                    yapStatus.Text = "Didn't hear anything. Check your mic above and try again.";
                    yapStatus.Foreground = K.B(K.Warn);
                    StartMicMonitor();
                }
                else if (state == "cancelled")
                {
                    testRecording = false;
                    yapStatus.Text = "Waiting for " + app.ShortcutName + "...";
                    yapStatus.Foreground = K.B(K.Muted);
                    StartMicMonitor();
                }
            };
            attachedCompleted = delegate(string text, string error)
            {
                testRecording = false;
                if (!string.IsNullOrEmpty(error))
                {
                    yapStatus.Text = error;
                    yapStatus.Foreground = K.B(K.Danger);
                }
                else if (!string.IsNullOrEmpty(text))
                {
                    resultText.Text = text;
                    resultText.Foreground = K.B(K.Text);
                    yapStatus.Text = "Nice, that worked! You're all set.";
                    yapStatus.Foreground = K.B(K.Success);
                }
                StartMicMonitor();
            };
            attachedLevel = delegate(float lvl)
            {
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (currentStep == 2 && testRecording)
                        UpdateMicLevelUi(lvl);
                });
            };
            app.TestYapState = attachedState;
            app.TestYapCompleted = attachedCompleted;
            app.TestYapLevel = attachedLevel;
        }

        void DetachTestYap()
        {
            if (object.ReferenceEquals(app.TestYapCompleted, attachedCompleted)) app.TestYapCompleted = null;
            if (object.ReferenceEquals(app.TestYapState, attachedState)) app.TestYapState = null;
            if (object.ReferenceEquals(app.TestYapLevel, attachedLevel)) app.TestYapLevel = null;
            attachedCompleted = null;
            attachedState = null;
            attachedLevel = null;
            testRecording = false;
        }

        public void Cleanup()
        {
            if (pkCts != null) { pkCts.Cancel(); pkCts = null; }
            StopCapture();
            DetachTestYap();
            StopMicMonitor();
        }

        static void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch (Exception) { }
        }
    }
}
