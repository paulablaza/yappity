using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Yappity
{
    // 3-step first-run setup hosted inside MainWindow:
    //   1) Add and test your free Groq key
    //   2) Pick your shortcut
    //   3) Try a test yap right inside the window
    internal sealed class SetupView : Grid
    {
        readonly App app;
        readonly Action<bool> onFinish;

        readonly Image mascot = new Image { Height = 64, Margin = new Thickness(0, 0, 14, 0) };
        readonly FrameLoop mascotLoop;
        readonly TextBlock stepLabel = K.T("", 12.5, K.Muted, FontWeights.SemiBold);
        readonly TextBlock stepTitle = K.T("", 19, K.Text, FontWeights.Bold);
        readonly Grid stepHost = new Grid();
        readonly PillButton backBtn = new PillButton("Back", false);
        readonly PillButton nextBtn = new PillButton("Next", true);
        readonly TextBlock skipBtn = K.T("Skip setup", 13, K.Muted, FontWeights.Medium);

        // Step 1 controls
        readonly Field keyField = new Field("gsk_...", false, true);
        readonly PillButton showBtn = new PillButton("Show", false);
        readonly PillButton testBtn = new PillButton("Test", false);
        readonly TextBlock keyStatus = K.Wrap("Your key gets encrypted and stays on this PC.", 12.5, K.Muted);

        // Step 2 controls
        readonly Border shortcutButton = new Border { Cursor = Cursors.Hand, Padding = new Thickness(2), CornerRadius = new CornerRadius(9) };
        readonly KeyCaps caps = new KeyCaps();
        readonly PillButton pressBtn = new PillButton("Press to set", false);
        readonly Picker presets = new Picker();
        readonly TextBlock shortcutHint = K.Wrap("", 12.5, K.Muted);

        // Step 3 controls
        readonly TextBlock step3Body = K.Wrap("", 13.5, K.Muted);
        readonly TextBlock resultText = K.Wrap("Your words will show up here.", 14.5, K.Muted);
        readonly TextBlock yapStatus = K.Wrap("", 12.5, K.Muted);

        FrameworkElement step1, step2, step3;
        int currentStep = 1;
        bool capturing;
        Action<string> attachedState;
        Action<string, string> attachedCompleted;

        public int CurrentStep { get { return currentStep; } }

        public SetupView(App app, Action<bool> onFinish, int initialStep)
        {
            this.app = app;
            this.onFinish = onFinish;
            Margin = new Thickness(24, 4, 24, 22);
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // Top strip
            var top = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 16), VerticalAlignment = VerticalAlignment.Center };
            RenderOptions.SetBitmapScalingMode(mascot, BitmapScalingMode.HighQuality);
            mascotLoop = new FrameLoop(mascot);
            top.Children.Add(mascot);
            var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            titleStack.Children.Add(stepLabel);
            stepTitle.Margin = new Thickness(0, 2, 0, 0);
            titleStack.Children.Add(stepTitle);
            top.Children.Add(titleStack);
            Children.Add(top);

            step1 = BuildStep1();
            step2 = BuildStep2();
            step3 = BuildStep3();
            stepHost.Children.Add(step1);
            stepHost.Children.Add(step2);
            stepHost.Children.Add(step3);
            Grid.SetRow(stepHost, 1);
            Children.Add(stepHost);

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

            ShowStep(initialStep < 1 || initialStep > 3 ? 1 : initialStep);
        }

        FrameworkElement BuildStep1()
        {
            var g = new Group { VerticalAlignment = VerticalAlignment.Top };
            var stack = new StackPanel { Margin = new Thickness(18, 16, 18, 18) };

            var desc = new TextBlock { TextWrapping = TextWrapping.Wrap, FontFamily = K.Font, FontSize = 13.5, LineHeight = 19, Foreground = K.B(K.Muted) };
            desc.Inlines.Add(new Run("Yappity uses Groq's free plan to turn your voice into text. Grab a free key at "));
            var hl = new Hyperlink(new Run("console.groq.com/keys")) { Foreground = K.B(K.Accent), TextDecorations = null, Cursor = Cursors.Hand };
            hl.Click += delegate { OpenUrl("https://console.groq.com/keys"); };
            desc.Inlines.Add(hl);
            desc.Inlines.Add(new Run(" (takes about a minute) and paste it below."));
            stack.Children.Add(desc);

            keyField.Text = app.Settings.ApiKey;
            var row = new Grid { Margin = new Thickness(0, 14, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(keyField);
            showBtn.Margin = new Thickness(8, 0, 0, 0);
            testBtn.Margin = new Thickness(8, 0, 0, 0);
            Grid.SetColumn(showBtn, 1);
            Grid.SetColumn(testBtn, 2);
            row.Children.Add(showBtn);
            row.Children.Add(testBtn);
            stack.Children.Add(row);

            keyStatus.Margin = new Thickness(2, 10, 2, 0);
            stack.Children.Add(keyStatus);

            showBtn.Click += delegate { keyField.Reveal = !keyField.Reveal; showBtn.Text = keyField.Reveal ? "Hide" : "Show"; };
            testBtn.Click += delegate { TestKeyAsync(); };

            g.Add(stack);
            return g;
        }

        FrameworkElement BuildStep2()
        {
            var g = new Group { VerticalAlignment = VerticalAlignment.Top };
            var stack = new StackPanel { Margin = new Thickness(18, 16, 18, 18) };

            var desc = K.Wrap("Right Ctrl is the default. Tap it to start talking and tap it again to stop, or press a different key below.", 13.5, K.Muted);
            stack.Children.Add(desc);

            presets.SetChoices(Options.Shortcuts);
            shortcutButton.Child = caps;
            shortcutButton.MouseLeftButtonUp += delegate { if (capturing) StopCapture(); else StartCapture(); };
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
            };

            var row = new Grid { Margin = new Thickness(0, 16, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            shortcutButton.HorizontalAlignment = HorizontalAlignment.Left;
            row.Children.Add(shortcutButton);

            var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            pressBtn.Margin = new Thickness(0, 0, 8, 0);
            right.Children.Add(pressBtn);
            right.Children.Add(presets);
            Grid.SetColumn(right, 1);
            row.Children.Add(right);
            stack.Children.Add(row);

            shortcutHint.Margin = new Thickness(2, 12, 2, 0);
            stack.Children.Add(shortcutHint);
            ShowShortcut(null, false);

            g.Add(stack);
            return g;
        }

        FrameworkElement BuildStep3()
        {
            var g = new Group { VerticalAlignment = VerticalAlignment.Top };
            var stack = new StackPanel { Margin = new Thickness(18, 16, 18, 18) };

            stack.Children.Add(step3Body);

            var box = new Border
            {
                Background = K.B(K.Surface2),
                BorderBrush = K.B(K.Line),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 12, 14, 12),
                MinHeight = 88,
                Margin = new Thickness(0, 14, 0, 0),
            };
            box.Child = resultText;
            stack.Children.Add(box);

            yapStatus.Margin = new Thickness(2, 10, 2, 0);
            stack.Children.Add(yapStatus);

            g.Add(stack);
            return g;
        }

        public void ShowStep(int step)
        {
            if (currentStep == 2 && step != 2) StopCapture();
            if (currentStep == 3 && step != 3) DetachTestYap();

            currentStep = step;
            step1.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
            step2.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
            step3.Visibility = step == 3 ? Visibility.Visible : Visibility.Collapsed;

            stepLabel.Text = "Step " + step + " of 3";
            backBtn.Visibility = step > 1 ? Visibility.Visible : Visibility.Collapsed;
            nextBtn.Text = step == 3 ? "Done" : "Next";

            if (step == 1)
            {
                stepTitle.Text = "Add your free Groq key";
                mascotLoop.Play("wave", 150, true);
                keyField.FocusInput();
            }
            else if (step == 2)
            {
                stepTitle.Text = "Pick your shortcut";
                mascotLoop.Still("wave-0");
                ShowShortcut(null, false);
            }
            else
            {
                stepTitle.Text = "Try a test yap";
                mascotLoop.Play("dance", 170, false);
                bool ready = !string.IsNullOrEmpty(app.Settings.ApiKey) || LocalStt.IsDownloaded(app.Settings.LocalModel) || ParakeetStt.IsDownloaded() || app.Settings.SpeechModel == ParakeetStt.ModelId;
                step3Body.Text = ready
                    ? app.HowTo() + " Say a quick sentence and watch it show up below."
                    : "You haven't added a Groq key yet. Go back to Step 1 to add one, or click Done and set it up in Settings later.";
                yapStatus.Text = ready ? "Waiting for " + app.ShortcutName + "..." : "";
                yapStatus.Foreground = K.B(K.Muted);
                AttachTestYap();
            }
        }

        async void TestKeyAsync()
        {
            testBtn.IsEnabled = false;
            keyStatus.Text = "Checking your key with Groq...";
            keyStatus.Foreground = K.B(K.Muted);
            try
            {
                string k = keyField.Text.Trim();
                await Groq.CheckKey(k);
                app.Settings.ApiKey = k;
                app.ApplySettings();
                keyStatus.Text = "Your key works, so you're good to go.";
                keyStatus.Foreground = K.B(K.Success);
            }
            catch (GroqException ex)
            {
                keyStatus.Text = ex.Message;
                keyStatus.Foreground = K.B(K.Danger);
            }
            catch (Exception ex)
            {
                keyStatus.Text = "Couldn't check your key: " + ex.Message;
                keyStatus.Foreground = K.B(K.Danger);
            }
            finally { testBtn.IsEnabled = true; }
        }

        void OnNext()
        {
            if (currentStep == 1)
            {
                string k = keyField.Text.Trim();
                if (k.Length > 0)
                {
                    app.Settings.ApiKey = k;
                    app.ApplySettings();
                    ShowStep(2);
                    return;
                }
                if (LocalStt.IsDownloaded(app.Settings.LocalModel) || ParakeetStt.IsDownloaded() || app.Settings.SpeechModel == ParakeetStt.ModelId)
                {
                    ShowStep(2);
                    return;
                }
                keyStatus.Text = "Paste a key first, or click Skip setup to do this later.";
                keyStatus.Foreground = K.B(K.Muted);
                return;
            }
            if (currentStep == 2)
            {
                ShowStep(3);
                return;
            }
            Finish(app.History.Count == 0);
        }

        void Skip()
        {
            Cleanup();
            app.Settings.SetupCompleted = true;
            app.ApplySettings();
            bool openSettings = string.IsNullOrEmpty(app.Settings.ApiKey) && !LocalStt.IsDownloaded(app.Settings.LocalModel) && !ParakeetStt.IsDownloaded() && app.Settings.SpeechModel != ParakeetStt.ModelId;
            onFinish(openSettings);
        }

        void Finish(bool openSettings)
        {
            Cleanup();
            app.Settings.SetupCompleted = true;
            app.ApplySettings();
            onFinish(openSettings);
        }

        void StartCapture()
        {
            capturing = true;
            caps.Children.Clear();
            var t = K.T("Press your keys", 13, Colors.White, FontWeights.SemiBold);
            var pill = new Border { Background = K.B(K.Accent), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 5, 12, 6), Child = t };
            caps.Children.Add(pill);
            var pulse = new DoubleAnimation(1, 0.6, TimeSpan.FromMilliseconds(700)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
            pill.BeginAnimation(OpacityProperty, pulse);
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
            caps.Show(KeyboardHook.Describe(app.Settings.ShortcutVk, app.Settings.ShortcutMods));
            string id = app.Settings.ShortcutVk + ":" + app.Settings.ShortcutMods;
            bool known = false;
            foreach (var c in Options.Shortcuts) if (c.Id == id) known = true;
            presets.Value = known ? id : "custom";
            if (!known) presets.Text = "Presets";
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
                    yapStatus.Text = "Listening...";
                    yapStatus.Foreground = K.B(K.Accent);
                }
                else if (state == "working")
                {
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
                    yapStatus.Text = "Didn't hear anything. Check your mic and try again.";
                    yapStatus.Foreground = K.B(K.Warn);
                }
                else if (state == "cancelled")
                {
                    yapStatus.Text = "Waiting for " + app.ShortcutName + "...";
                    yapStatus.Foreground = K.B(K.Muted);
                }
            };
            attachedCompleted = delegate(string text, string error)
            {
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
            };
            app.TestYapState = attachedState;
            app.TestYapCompleted = attachedCompleted;
        }

        void DetachTestYap()
        {
            if (object.ReferenceEquals(app.TestYapCompleted, attachedCompleted)) app.TestYapCompleted = null;
            if (object.ReferenceEquals(app.TestYapState, attachedState)) app.TestYapState = null;
            attachedCompleted = null;
            attachedState = null;
        }

        public void Cleanup()
        {
            StopCapture();
            DetachTestYap();
        }

        static void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch (Exception) { }
        }
    }
}
