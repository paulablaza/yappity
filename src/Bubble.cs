using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Yappity
{
    // The floating pill with Yappy-chan at its edge. While you talk she
    // moves her mouth with your voice; then she writes, tidies up, and gives a
    // thumbs up. You can drag it anywhere per monitor; it never steals focus.
    internal sealed class Bubble : Window
    {
        enum Mode { Hidden, Listening, Working, Message }

        public static readonly Color Green = Color.FromRgb(52, 211, 153);
        public static readonly Color Amber = Color.FromRgb(251, 191, 36);
        public static readonly Color Grey = Color.FromRgb(161, 161, 170);
        static readonly Color Red = Color.FromRgb(255, 69, 58);

        // "top", "top-left", "top-right", "bottom", "bottom-left" or "bottom-right".
        public string Position = "top";
        public Dictionary<string, string> Spots;
        public Action SpotSaved;
        bool useGlass = true;
        public bool UseGlass
        {
            get { return useGlass; }
            set { if (useGlass != value) { useGlass = value; ApplyPillLook(); } }
        }

        const int Bars = 14;
        const double FigureHeight = 64;
        readonly Rectangle[] bars = new Rectangle[Bars];
        readonly double[] targets = new double[Bars];
        readonly double[] heights = new double[Bars];
        int barPos;
        double voice;      // smoothed loudness, drives her mouth
        int talkFrame = -1;

        readonly Grid root = new Grid();
        readonly Border pill = new Border();
        readonly ScaleTransform pillScale = new ScaleTransform(1, 1);
        readonly Image figure = new Image { Height = FigureHeight, VerticalAlignment = VerticalAlignment.Bottom };
        readonly TranslateTransform figureMove = new TranslateTransform();
        readonly ScaleTransform figureScale = new ScaleTransform(1, 1);
        readonly Grid status = new Grid { Width = 18, Height = 18, Margin = new Thickness(0, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };
        readonly StackPanel barPanel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 12, 0), Height = 22, VerticalAlignment = VerticalAlignment.Center };
        readonly StackPanel dots = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        readonly TextBlock label = new TextBlock();
        readonly TextBlock note = new TextBlock();
        readonly Border liveCard = new Border();
        readonly ScrollViewer liveScroll = new ScrollViewer();
        readonly TextBlock live = new TextBlock();
        readonly System.Windows.Documents.Run liveCommitted = new System.Windows.Documents.Run();
        readonly System.Windows.Documents.Run liveTentative = new System.Windows.Documents.Run();
        bool hasLiveWords;
        bool showingHint;
        bool cardAbove;
        HorizontalAlignment cardAlign = HorizontalAlignment.Center;
        bool hasCardLayout;
        bool placing;
        readonly DispatcherTimer frame = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        readonly DispatcherTimer hideTimer = new DispatcherTimer();
        readonly Stopwatch sinceSw = new Stopwatch();
        readonly Stopwatch loopSw = new Stopwatch();
        Mode mode = Mode.Hidden;
        string pose;
        List<ImageSource> loop;  // frames of the animation that's playing
        int loopMs;
        double tick;
        bool dragging;
        int dragCursorX, dragCursorY;
        double dragLeft, dragTop;
        string dragMonitor;

        public Bubble()
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            Focusable = false;

            // Back layer: separate soft-glass live-text card stacked cleanly above or below the pill.
            liveCommitted.Foreground = new SolidColorBrush(Color.FromRgb(248, 248, 252));
            liveTentative.Foreground = new SolidColorBrush(Color.FromRgb(200, 202, 220));
            live.FontFamily = K.Font;
            live.FontSize = 13.5;
            live.LineHeight = 19;
            live.TextWrapping = TextWrapping.Wrap;
            live.MaxWidth = 386;
            live.Inlines.Add(liveCommitted);
            live.Inlines.Add(liveTentative);
            TextOptions.SetTextFormattingMode(live, TextFormattingMode.Display);

            liveScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
            liveScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            liveScroll.MaxHeight = 76; // 4 lines at 19pt before scrolling smoothly
            liveScroll.Focusable = false;
            liveScroll.Content = live;

            liveCard.Background = new SolidColorBrush(Color.FromArgb(204, 40, 40, 48));
            liveCard.BorderBrush = new SolidColorBrush(Color.FromArgb(68, 255, 255, 255));
            liveCard.BorderThickness = new Thickness(1);
            liveCard.CornerRadius = new CornerRadius(18);
            liveCard.Effect = K.Shadow(16, 0.28);
            liveCard.Width = 420;
            liveCard.Visibility = Visibility.Collapsed;
            liveCard.Child = liveScroll;
            Panel.SetZIndex(liveCard, 0);

            // Front layer: original compact pill when Live words is off; soft-glass pill when Live words is on.
            pill.CornerRadius = new CornerRadius(25);
            pill.MinHeight = 50;
            pill.Padding = new Thickness(6, 0, 20, 0);
            pill.BorderThickness = new Thickness(1);
            pill.Cursor = Cursors.SizeAll;
            pill.RenderTransform = pillScale;
            pill.RenderTransformOrigin = new Point(0.5, 0.5);
            Panel.SetZIndex(pill, 1);
            ApplyPillLook();

            // She stands on the bottom edge of the pill and pokes out above it.
            var tg = new TransformGroup();
            tg.Children.Add(figureScale);
            tg.Children.Add(figureMove);
            figure.RenderTransform = tg;
            figure.RenderTransformOrigin = new Point(0.5, 1);
            figure.Margin = new Thickness(-2, -(FigureHeight - 44), 6, 3);
            RenderOptions.SetBitmapScalingMode(figure, BitmapScalingMode.HighQuality);

            for (int i = 0; i < Bars; i++)
            {
                bars[i] = new Rectangle { Width = 3, Height = 3, RadiusX = 1.5, RadiusY = 1.5, Fill = Brushes.White, Margin = new Thickness(0, 0, 2.5, 0), VerticalAlignment = VerticalAlignment.Center };
                barPanel.Children.Add(bars[i]);
            }
            for (int i = 0; i < 3; i++)
                dots.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = new SolidColorBrush(Color.FromRgb(167, 155, 255)), Margin = new Thickness(0, 0, 4, 0), RenderTransform = new TranslateTransform() });

            label.FontFamily = K.Font;
            label.FontSize = 13.5;
            label.FontWeight = FontWeights.SemiBold;
            label.Foreground = new SolidColorBrush(Color.FromRgb(245, 245, 247));
            label.VerticalAlignment = VerticalAlignment.Center;
            TextOptions.SetTextFormattingMode(label, TextFormattingMode.Display);

            note.FontFamily = K.Font;
            note.FontSize = 12;
            note.FontWeight = FontWeights.Medium;
            note.Foreground = new SolidColorBrush(Amber);
            note.Margin = new Thickness(8, 1, 0, 0);
            note.VerticalAlignment = VerticalAlignment.Center;
            note.Visibility = Visibility.Collapsed;
            TextOptions.SetTextFormattingMode(note, TextFormattingMode.Display);

            var topBar = new StackPanel { Orientation = Orientation.Horizontal, MinHeight = 48, VerticalAlignment = VerticalAlignment.Center };
            topBar.Children.Add(figure);
            topBar.Children.Add(status);
            topBar.Children.Add(barPanel);
            topBar.Children.Add(dots);
            topBar.Children.Add(label);
            topBar.Children.Add(note);
            pill.Child = topBar;

            // Room above for her head poking out, and around for shadows.
            root.Margin = new Thickness(26, 34, 26, 32);
            root.Children.Add(liveCard);
            root.Children.Add(pill);
            ApplyCardOrientation(false, HorizontalAlignment.Center);
            Content = root;

            frame.Tick += delegate { Animate(); };
            hideTimer.Tick += delegate { hideTimer.Stop(); HideNow(); };
            SizeChanged += delegate { if (!placing) Place(); };

            pill.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.ClickCount == 2)
                {
                    ClearCurrentSpot();
                    e.Handled = true;
                    return;
                }
                dragging = true;
                Native.POINT pt;
                Native.GetCursorPos(out pt);
                dragCursorX = pt.X;
                dragCursorY = pt.Y;
                dragLeft = Left;
                dragTop = Top;
                pill.CaptureMouse();
                e.Handled = true;
            };
            pill.MouseMove += delegate
            {
                if (!dragging) return;
                Native.POINT pt;
                Native.GetCursorPos(out pt);
                double sx, sy;
                Dpi(out sx, out sy);
                Left = dragLeft + (pt.X - dragCursorX) / sx;
                Top = dragTop + (pt.Y - dragCursorY) / sy;
            };
            pill.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                if (!dragging) return;
                dragging = false;
                pill.ReleaseMouseCapture();
                Place(SaveCurrentSpot());
                e.Handled = true;
            };
            pill.LostMouseCapture += delegate
            {
                if (!dragging) return;
                dragging = false;
                Place(SaveCurrentSpot());
            };

            SourceInitialized += delegate
            {
                // TOOLWINDOW | NOACTIVATE (transparent outer margin passes clicks through; pill is draggable without focus)
                IntPtr h = new WindowInteropHelper(this).Handle;
                int ex = GetWindowLong(h, -20);
                SetWindowLong(h, -20, (ex & ~0x20) | 0x80 | 0x08000000);
            };
        }

        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);

        public void ShowListening()
        {
            if (mode == Mode.Hidden) dragMonitor = null;
            mode = Mode.Listening;
            sinceSw.Restart();
            figureMove.BeginAnimation(TranslateTransform.XProperty, null);
            figureMove.BeginAnimation(TranslateTransform.YProperty, null);
            figureMove.X = figureMove.Y = 0;
            voice = 0;
            talkFrame = -1;
            for (int i = 0; i < Bars; i++) { targets[i] = 0; heights[i] = 3; }
            SetPose("talk-0");
            SetStatus(Red, false);
            barPanel.Visibility = Visibility.Visible;
            dots.Visibility = Visibility.Collapsed;
            note.Visibility = Visibility.Collapsed;
            note.Text = "";
            ClearLivePanel();
            label.MinWidth = useGlass ? 116 : 0;
            label.Text = "Yap away  0:00";
            Present(0);
        }

        void ApplyPillLook()
        {
            if (useGlass)
            {
                pill.Background = new SolidColorBrush(Color.FromArgb(214, 20, 20, 26));
                pill.BorderBrush = new SolidColorBrush(Color.FromArgb(56, 255, 255, 255));
                pill.Effect = K.Shadow(22, 0.35);
            }
            else
            {
                pill.Background = new SolidColorBrush(Color.FromArgb(242, 22, 22, 26));
                pill.BorderBrush = new SolidColorBrush(Color.FromArgb(38, 255, 255, 255));
                pill.Effect = K.Shadow(26, 0.45);
                ClearLivePanel();
            }
        }

        public void ShowNote(string text)
        {
            string s = (text ?? "").Trim();
            note.Text = s.Length > 0 ? "\u00B7 " + s : "";
            note.Visibility = s.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        void ClearLivePanel()
        {
            hasLiveWords = false;
            showingHint = false;
            liveScroll.MinHeight = 0;
            liveCommitted.Text = "";
            liveTentative.Text = "";
            liveCard.Visibility = Visibility.Collapsed;
            SyncPlacement();
        }

        static string SingleLine(string text)
        {
            return (text ?? "").Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
        }

        public void ShowLiveText(string text)
        {
            ShowLiveText(text, "");
        }

        public void ShowLiveText(string committed, string tentative)
        {
            if (!useGlass || (mode != Mode.Listening && mode != Mode.Working)) return;
            string c = SingleLine(committed);
            string t = SingleLine(tentative);
            if (c.Length == 0 && t.Length == 0)
            {
                // Never flash-collapse existing spoken words on a transient empty hypothesis.
                if (!hasLiveWords && !showingHint) ClearLivePanel();
                return;
            }
            showingHint = false;
            hasLiveWords = true;

            // Keep a generous rolling buffer so the 3-4 line ScrollViewer can always scroll to the newest words.
            const int maxKeep = 900;
            string sep = (c.Length > 0 && t.Length > 0) ? " " : "";
            int total = c.Length + sep.Length + t.Length;
            if (total > maxKeep)
            {
                int start = total - (maxKeep - 3);
                string combined = c + sep + t;
                int sp = combined.IndexOf(' ', start);
                if (sp > start && sp - start < 24) start = sp + 1;
                if (c.Length > start)
                {
                    c = "..." + c.Substring(start);
                    t = t.Length > 0 ? " " + t : "";
                }
                else
                {
                    c = "";
                    t = "..." + combined.Substring(start);
                }
            }
            else if (sep.Length > 0)
            {
                t = " " + t;
            }
            liveCommitted.Text = c;
            liveTentative.Text = t;
            liveCard.Visibility = Visibility.Visible;
            liveCard.UpdateLayout();
            liveScroll.MinHeight = Math.Max(liveScroll.MinHeight, Math.Min(76, liveScroll.ExtentHeight));
            liveScroll.ScrollToEnd();
            SyncPlacement();
        }

        public void ShowLiveHint(string text)
        {
            if (!useGlass || (mode != Mode.Listening && mode != Mode.Working)) return;
            if (hasLiveWords) return;
            string s = SingleLine(text);
            if (s.Length == 0)
            {
                if (showingHint) ClearLivePanel();
                return;
            }
            showingHint = true;
            liveCommitted.Text = "";
            liveTentative.Text = s;
            liveCard.Visibility = Visibility.Visible;
            liveCard.UpdateLayout();
            liveScroll.ScrollToEnd();
            SyncPlacement();
        }

        void SyncPlacement()
        {
            if (!IsVisible || dragging || placing) return;
            placing = true;
            try
            {
                UpdateLayout();
                Place();
            }
            finally { placing = false; }
        }

        public void ShowWorking(string text)
        {
            bool wasWorking = mode == Mode.Working;
            bool wasHidden = mode == Mode.Hidden;
            mode = Mode.Working;
            figureMove.BeginAnimation(TranslateTransform.YProperty, null);
            if (text.StartsWith("Tidying")) Loop("tidy", 150); else Loop("type", 115);
            SetStatus(Colors.Transparent, false);
            barPanel.Visibility = Visibility.Collapsed;
            dots.Visibility = Visibility.Visible;
            note.Visibility = Visibility.Collapsed;
            note.Text = "";
            label.MinWidth = 0;
            // Keep actual live words visible while finalizing an active session, never carry over from Hidden.
            if (wasHidden || !hasLiveWords) ClearLivePanel();
            label.Text = text;
            if (!wasWorking) Present(0);
            else SyncPlacement();
        }

        public void ShowMessage(string text, Color color, int ms)
        {
            mode = Mode.Message;
            barPanel.Visibility = Visibility.Collapsed;
            dots.Visibility = Visibility.Collapsed;
            note.Visibility = Visibility.Collapsed;
            note.Text = "";
            label.MinWidth = 0;
            ClearLivePanel();
            label.Text = text;
            if (color == Green) Loop("done", 150);
            else SetPose(color == Amber ? "oops" : "sleepy");
            SetStatus(color, color == Green);
            Present(ms);
            if (color == Green) Hop();
            else if (color == Amber) Wobble();
        }

        // Safe to call from the recorder thread.
        public void PushLevel(float level)
        {
            Dispatcher.BeginInvoke((Action)delegate
            {
                targets[barPos] = level;
                barPos = (barPos + 1) % Bars;
                voice = Math.Max(level, voice * 0.6);
            });
        }

        public void HideNow()
        {
            if (mode == Mode.Hidden) return;
            mode = Mode.Hidden;
            hasLiveWords = false;
            showingHint = false;
            dragging = false;
            dragMonitor = null;
            if (pill.IsMouseCaptured) pill.ReleaseMouseCapture();
            hideTimer.Stop();
            var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180));
            fade.Completed += delegate { if (mode == Mode.Hidden) { ClearLivePanel(); Hide(); frame.Stop(); } };
            root.BeginAnimation(OpacityProperty, fade);
            K.To(pillScale, ScaleTransform.ScaleXProperty, 0.92, 180, K.Out);
            K.To(pillScale, ScaleTransform.ScaleYProperty, 0.92, 180, K.Out);
        }

        void Loop(string name, int ms)
        {
            var frames = FrameLoop.Frames(name);
            if (frames.Count == 0) { SetPose(name); return; }
            bool changed = pose != name;
            SetPose(name + "-0");
            pose = name;
            loop = frames;
            loopMs = ms;
            loopSw.Restart();
            if (!changed) return;
        }

        void SetPose(string name)
        {
            if (!name.StartsWith("talk-") || pose == null || !pose.StartsWith("talk-")) loop = null;
            if (name == pose) return;
            bool talking = name.StartsWith("talk-") && pose != null && pose.StartsWith("talk-");
            pose = name;
            var img = K.Image(name + ".png");
            if (img != null) figure.Source = img;
            if (talking) return;
            figureScale.ScaleX = figureScale.ScaleY = 0.82;
            var ease = new BackEase { Amplitude = 0.6, EasingMode = EasingMode.EaseOut };
            K.To(figureScale, ScaleTransform.ScaleXProperty, 1, 380, ease);
            K.To(figureScale, ScaleTransform.ScaleYProperty, 1, 380, ease);
        }

        void SetStatus(Color color, bool check)
        {
            status.Children.Clear();
            status.Visibility = color.A == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (color.A == 0) return;
            if (check)
            {
                status.Children.Add(new Ellipse { Fill = new SolidColorBrush(color) });
                var c = K.Check(Color.FromRgb(16, 24, 20), 8);
                c.HorizontalAlignment = HorizontalAlignment.Center;
                status.Children.Add(c);
                var s = new ScaleTransform(0.3, 0.3);
                status.RenderTransform = s;
                status.RenderTransformOrigin = new Point(0.5, 0.5);
                var ease = new BackEase { Amplitude = 0.7, EasingMode = EasingMode.EaseOut };
                K.To(s, ScaleTransform.ScaleXProperty, 1, 380, ease);
                K.To(s, ScaleTransform.ScaleYProperty, 1, 380, ease);
            }
            else
            {
                status.RenderTransform = null;
                status.Children.Add(new Ellipse { Width = 10, Height = 10, Fill = new SolidColorBrush(color) });
            }
        }

        void Hop()
        {
            var a = new DoubleAnimationUsingKeyFrames();
            a.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            a.KeyFrames.Add(new EasingDoubleKeyFrame(-9, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(170)), new QuadraticEase { EasingMode = EasingMode.EaseOut }));
            a.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(360)), new BounceEase { Bounces = 1, Bounciness = 3, EasingMode = EasingMode.EaseOut }));
            figureMove.BeginAnimation(TranslateTransform.YProperty, a);
        }

        void Wobble()
        {
            var a = new DoubleAnimationUsingKeyFrames();
            double[] xs = { 0, -3, 3, -2, 2, 0 };
            for (int i = 0; i < xs.Length; i++)
                a.KeyFrames.Add(new LinearDoubleKeyFrame(xs[i], KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(i * 70))));
            figureMove.BeginAnimation(TranslateTransform.XProperty, a);
        }

        void Present(int autoHideMs)
        {
            hideTimer.Stop();
            if (autoHideMs > 0) { hideTimer.Interval = TimeSpan.FromMilliseconds(autoHideMs); hideTimer.Start(); }
            bool appearing = !IsVisible || root.Opacity < 0.99;
            if (!IsVisible) { root.Opacity = 0; Show(); }
            Place();
            if (appearing)
            {
                pillScale.ScaleX = pillScale.ScaleY = 0.85;
                root.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(180)));
                var ease = new BackEase { Amplitude = 0.45, EasingMode = EasingMode.EaseOut };
                K.To(pillScale, ScaleTransform.ScaleXProperty, 1, 420, ease);
                K.To(pillScale, ScaleTransform.ScaleYProperty, 1, 420, ease);
            }
            frame.Start();
        }

        void Dpi(out double sx, out double sy)
        {
            sx = sy = 1;
            var source = PresentationSource.FromVisual(this);
            if (source != null && source.CompositionTarget != null)
            {
                sx = source.CompositionTarget.TransformToDevice.M11;
                sy = source.CompositionTarget.TransformToDevice.M22;
            }
        }

        const double MarginL = 26, MarginT = 34, MarginR = 26, MarginB = 32;

        void PillOffsets(out double px, out double py, out double pillW, out double pillH)
        {
            pillW = pill.ActualWidth > 0 ? pill.ActualWidth : 260;
            pillH = pill.ActualHeight > 0 ? pill.ActualHeight : 50;
            double rw = root.ActualWidth > 0 ? root.ActualWidth : pillW;
            double rh = root.ActualHeight > 0 ? root.ActualHeight : pillH;
            double extraW = Math.Max(0, rw - pillW);
            double extraH = Math.Max(0, rh - pillH);
            double rx = cardAlign == HorizontalAlignment.Left ? 0 : cardAlign == HorizontalAlignment.Right ? extraW : extraW / 2;
            double ry = cardAbove ? extraH : 0;
            px = MarginL + rx;
            py = MarginT + ry;
        }

        void ApplyCardOrientation(bool above, HorizontalAlignment hAlign)
        {
            if (hasCardLayout && cardAbove == above && cardAlign == hAlign) return;
            hasCardLayout = true;
            cardAbove = above;
            cardAlign = hAlign;
            pill.HorizontalAlignment = hAlign;
            liveCard.HorizontalAlignment = hAlign;
            if (above)
            {
                pill.VerticalAlignment = VerticalAlignment.Bottom;
                liveCard.VerticalAlignment = VerticalAlignment.Bottom;
                // 8px clean gap above the 50px pill so translucent layers never muddy each other or clip her head.
                liveCard.Margin = new Thickness(0, 0, 0, 58);
                liveCard.Padding = new Thickness(16, 11, 16, 13);
            }
            else
            {
                pill.VerticalAlignment = VerticalAlignment.Top;
                liveCard.VerticalAlignment = VerticalAlignment.Top;
                liveCard.Margin = new Thickness(0, 58, 0, 0);
                liveCard.Padding = new Thickness(16, 11, 16, 12);
            }
        }

        System.Windows.Forms.Screen ScreenForPillCenter()
        {
            double sx, sy;
            Dpi(out sx, out sy);
            double px, py, pw, ph;
            PillOffsets(out px, out py, out pw, out ph);
            int cx = (int)Math.Round((Left + px + pw / 2) * sx);
            int cy = (int)Math.Round((Top + py + ph / 2) * sy);
            return System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(cx, cy));
        }

        static System.Windows.Forms.Screen FindScreenByName(string deviceName)
        {
            if (string.IsNullOrEmpty(deviceName)) return null;
            foreach (var s in System.Windows.Forms.Screen.AllScreens)
                if (string.Equals(s.DeviceName, deviceName, StringComparison.Ordinal)) return s;
            return null;
        }

        static void ClampPillSpot(ref double x, ref double y, double left, double top, double width, double height, double w, double h)
        {
            double minX = left + 12;
            double maxX = Math.Max(minX, left + width - w - 12);
            double minY = top + 22;
            double maxY = Math.Max(minY, top + height - h - 12);
            x = Math.Max(minX, Math.Min(x, maxX));
            y = Math.Max(minY, Math.Min(y, maxY));
        }

        System.Windows.Forms.Screen SaveCurrentSpot()
        {
            var scr = ScreenForPillCenter();
            double sx, sy;
            Dpi(out sx, out sy);
            var area = scr.WorkingArea;
            double left = area.Left / sx, top = area.Top / sy, width = area.Width / sx, height = area.Height / sy;
            double px, py, pillW, pillH;
            PillOffsets(out px, out py, out pillW, out pillH);
            double pillX = Left + px, pillY = Top + py;
            ClampPillSpot(ref pillX, ref pillY, left, top, width, height, pillW, pillH);

            UpdateStackDirectionForPill(left, top, width, height, pillX, pillY, pillW, pillH);
            dragMonitor = scr.DeviceName;

            if (Spots != null)
            {
                double relX = pillX - left;
                double relY = pillY - top;
                Spots[scr.DeviceName] = relX.ToString("0.#", CultureInfo.InvariantCulture) + "," + relY.ToString("0.#", CultureInfo.InvariantCulture);
                if (SpotSaved != null) SpotSaved();
            }
            return scr;
        }

        void UpdateStackDirectionForPill(double left, double top, double width, double height,
            double pillX, double pillY, double pillW, double pillH)
        {
            double cx = pillX + pillW / 2;
            double cy = pillY + pillH / 2;
            bool above = cy >= top + height * 0.5;
            HorizontalAlignment hAlign = HorizontalAlignment.Center;
            if (pillX < left + 40 || cx < left + width * 0.25) hAlign = HorizontalAlignment.Left;
            else if (pillX + pillW > left + width - 40 || cx > left + width * 0.75) hAlign = HorizontalAlignment.Right;
            ApplyCardOrientation(above, hAlign);
        }

        void ClearCurrentSpot()
        {
            dragMonitor = null;
            var scr = IsVisible ? ScreenForPillCenter() : System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position);
            if (Spots != null && Spots.Remove(scr.DeviceName) && SpotSaved != null) SpotSaved();
            Place(scr);
        }

        void Place() { Place(null); }

        // Positions the bubble on the active (or dragged) monitor, anchoring the front pill
        // while growing the stacked live-text card above/below and aligned away from screen edges.
        void Place(System.Windows.Forms.Screen preferred)
        {
            if (mode == Mode.Hidden || !IsVisible || dragging) return;
            var scr = preferred ?? (mode != Mode.Hidden ? FindScreenByName(dragMonitor) : null) ??
                System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position);
            var screen = scr.WorkingArea;
            double sx, sy;
            Dpi(out sx, out sy);
            double left = screen.Left / sx, top = screen.Top / sy, width = screen.Width / sx, height = screen.Height / sy;
            double cardW = Math.Min(420, Math.Max(340, width - 80));
            if (Math.Abs(liveCard.Width - cardW) > 0.5) liveCard.Width = cardW;
            live.MaxWidth = cardW - 34;

            double px, py, pillW, pillH;
            PillOffsets(out px, out py, out pillW, out pillH);

            double pillX = 0, pillY = 0;
            bool usedSpot = false;
            string rawSpot;
            if (Spots != null && Spots.TryGetValue(scr.DeviceName, out rawSpot) && !string.IsNullOrEmpty(rawSpot))
            {
                string[] parts = rawSpot.Split(',');
                double rx, ry;
                if (parts.Length == 2 &&
                    double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out rx) &&
                    double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out ry))
                {
                    pillX = left + rx;
                    pillY = top + ry;
                    if (pillX + pillW < left + 24 || pillX > left + width - 24 || pillY + pillH < top + 24 || pillY > top + height - 24)
                    {
                        Spots.Remove(scr.DeviceName);
                        if (SpotSaved != null) SpotSaved();
                    }
                    else
                    {
                        usedSpot = true;
                        ClampPillSpot(ref pillX, ref pillY, left, top, width, height, pillW, pillH);
                    }
                }
            }
            if (!usedSpot)
            {
                pillX = Position.EndsWith("left") ? left + 16 : Position.EndsWith("right") ? left + width - pillW - 16 : left + (width - pillW) / 2;
                pillY = Position.StartsWith("bottom") ? top + height - pillH - 14 : top + 24;
            }

            bool prevPlacing = placing;
            placing = true;
            try
            {
                UpdateStackDirectionForPill(left, top, width, height, pillX, pillY, pillW, pillH);
                UpdateLayout();
                PillOffsets(out px, out py, out pillW, out pillH);
                double w = ActualWidth, h = ActualHeight;
                double x = pillX - px;
                double y = pillY - py;
                double minX = left - MarginL + 8, maxX = Math.Max(minX, left + width - w + MarginR - 8);
                double minY = top - MarginT + 18, maxY = Math.Max(minY, top + height - h + MarginB - 8);
                x = Math.Max(minX, Math.Min(x, maxX));
                y = Math.Max(minY, Math.Min(y, maxY));
                Left = x;
                Top = y;
            }
            finally { placing = prevPlacing; }
        }

        void Animate()
        {
            tick += 1;
            if (mode == Mode.Listening)
            {
                var t = sinceSw.Elapsed;
                string time = (int)t.TotalMinutes + ":" + t.Seconds.ToString("00");
                if (!label.Text.EndsWith(time)) label.Text = "Yap away  " + time;
                status.Opacity = 0.55 + 0.45 * (0.5 + 0.5 * Math.Sin(tick * 0.3));
                for (int i = 0; i < Bars; i++)
                {
                    double target = 3 + targets[(barPos + i) % Bars] * 19;
                    heights[i] += (target - heights[i]) * 0.5;
                    bars[i].Height = heights[i];
                }
                voice *= 0.88;
                int want = voice < 0.18 ? 0 : voice < 0.42 ? ((int)(tick / 2) % 2 == 0 ? 1 : 3) : 2;
                if (want != talkFrame)
                {
                    talkFrame = want;
                    SetPose("talk-" + want);
                }
            }
            else
            {
                status.Opacity = 1;
                if (loop != null && loop.Count > 0)
                {
                    int i = (int)(Math.Max(0, loopSw.ElapsedMilliseconds) / loopMs) % loop.Count;
                    if (figure.Source != loop[i]) figure.Source = loop[i];
                }
                if (mode == Mode.Working)
                {
                    figureMove.Y = -2.5 * Math.Abs(Math.Sin(tick * 0.24));
                    for (int i = 0; i < dots.Children.Count; i++)
                    {
                        double phase = tick * 0.33 - i * 0.8;
                        double lift = Math.Max(0, Math.Sin(phase));
                        var dot = (Ellipse)dots.Children[i];
                        ((TranslateTransform)dot.RenderTransform).Y = -lift * 4;
                        dot.Opacity = 0.45 + 0.55 * lift;
                    }
                }
            }
        }
    }
}
