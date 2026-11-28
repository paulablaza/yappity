using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Yappity
{
    internal static class Options
    {
        public static readonly Choice[] Modes =
        {
            new Choice("toggle", "Toggle",
                "Press the shortcut once to start talking and press it again when you're done. If you change your mind halfway, press Esc and the recording gets thrown away."),
            new Choice("hold", "Hold",
                "Hold the shortcut down while you talk and let go when you're done. Try not to use Shift on its own here, because Windows turns on Filter Keys when you hold Shift for 8 seconds."),
        };

        public static readonly Choice[] Outputs =
        {
            new Choice("paste", "Paste it",
                "The text lands all at once with Ctrl+V, even if you talked for minutes, and whatever you had copied before gets put back right after. This works in almost every app. If one app ignores it, switch to Type it in."),
            new Choice("type", "Type it in",
                "Yappity types the text letter by letter like a keyboard, so it works in the rare apps that block pasting. It's slower, and anything over 400 characters still gets pasted so no words get lost."),
            new Choice("history", "History only",
                "Nothing gets typed anywhere. Open History and double-click a yap whenever you want to copy it."),
        };

        public static readonly Choice[] Bubbles =
        {
            new Choice("top", "Top center", "Shows up at the top of your screen, like a little notch, so it stays out of the way of whatever you're typing in."),
            new Choice("top-right", "Top right", "Shows up in the top right corner of your screen."),
            new Choice("top-left", "Top left", "Shows up in the top left corner of your screen."),
            new Choice("bottom", "Bottom center", "Shows up just above your taskbar in the middle of the screen."),
            new Choice("bottom-right", "Bottom right", "Shows up just above your taskbar in the bottom right corner."),
            new Choice("bottom-left", "Bottom left", "Shows up just above your taskbar in the bottom left corner."),
        };

        // Quick picks for the shortcut. Id is "vk:mods".
        public static readonly Choice[] Shortcuts =
        {
            new Choice("163:0", "Right Ctrl", ""),
            new Choice("165:0", "Right Alt", ""),
            new Choice("161:0", "Right Shift", ""),
            new Choice("75:3", "Ctrl + Shift + K", ""),
            new Choice("32:1", "Ctrl + Space", ""),
            new Choice("120:0", "F9", ""),
            new Choice("19:0", "Pause", ""),
            new Choice("custom", "Record my own", ""),
        };

        public static readonly Choice[] Styles =
        {
            new Choice("raw", "Raw", "Exactly what was heard, um's and all, with nothing changed. It's also the fastest, since there's no cleanup step."),
            new Choice("clean", "Clean up", "Takes out the um, uh and false starts and fixes punctuation. The text comes out as one block, the way you said it."),
            new Choice("format", "Clean up and format", "Same cleanup, then lays it out for reading: when you list things, each one goes on its own line with a dash, and long yaps get split into short paragraphs. Still only your words. Works best with Paste it, since typing can't do line breaks."),
            new Choice("organize", "Organize", "Turns a long ramble into a clear message you can send as is. Every point becomes a full sentence on its own dash line, grouped by topic, and the repeats and \"never mind\" bits get dropped. This one rewords a little, so your exact words are always kept in History."),
        };

        public static readonly Choice[] KeepAudio =
        {
            new Choice("1", "1 day", "Every recording stays in History for a day, so you can play it, send it again or drag it out. Recordings that failed to send stay for 30 days."),
            new Choice("3", "3 days", "Every recording stays in History for 3 days, so you can play it, send it again or drag it out. Recordings that failed to send stay for 30 days."),
            new Choice("7", "7 days", "Every recording stays in History for a week, so you can play it, send it again or drag it out. Recordings that failed to send stay for 30 days."),
            new Choice("30", "30 days", "Every recording stays in History for a month. A minute of talking takes about 2 MB, so this can add up if you yap a lot."),
            new Choice("0", "Don't keep", "Recordings are deleted as soon as the text comes back. Recordings that failed to send are still kept for 30 days so you can retry them."),
        };

        public static readonly Choice[] Themes =
        {
            new Choice("system", "Match Windows", "Yappity follows your Windows setting and switches between light and dark along with the rest of your PC."),
            new Choice("light", "Light", "Always light, no matter what Windows is set to."),
            new Choice("dark", "Dark", "Always dark, no matter what Windows is set to."),
        };
    }

    // History and Settings. Built when opened and thrown away when closed, so it
    // uses no memory while Yappity waits in the tray.
    internal sealed class MainWindow : Window
    {
        readonly App app;
        readonly Segmented tabs;
        readonly Grid body = new Grid();
        readonly HistoryPage history;
        readonly SettingsPage settings;
        SetupView setupView;
        double normalHeight = 720;

        public int SetupStep { get { return setupView != null && setupView.Visibility == Visibility.Visible ? setupView.CurrentStep : 0; } }
        internal SettingsPage SettingsView { get { return settings; } }
        internal SetupView SetupPage { get { return setupView; } }

        public MainWindow(App app)
        {
            this.app = app;
            K.Load();
            tabs = new Segmented("History", "Settings");
            Title = "Yappity";
            Width = 600;
            Height = 720;
            MinWidth = 480;
            MinHeight = 520;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = K.B(K.Bg);
            FontFamily = K.Font;
            UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            try
            {
                using (var ico = System.Drawing.Icon.ExtractAssociatedIcon(System.Windows.Forms.Application.ExecutablePath))
                    Icon = Imaging.CreateBitmapSourceFromHIcon(ico.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            }
            catch (Exception) { }

            history = new HistoryPage(app);
            settings = new SettingsPage(app);

            var root = new DockPanel();
            var header = new Grid { Margin = new Thickness(24, 18, 24, 14) };
            var brand = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            // Yappy-chan's wink next to the name.
            var logo = new Image { Source = K.Image("logo.png"), Height = 40, Margin = new Thickness(0, -4, 10, -2) };
            RenderOptions.SetBitmapScalingMode(logo, BitmapScalingMode.HighQuality);
            brand.Children.Add(logo);
            brand.Children.Add(K.T("Yappity", 21, K.Text, FontWeights.Bold));
            header.Children.Add(brand);
            tabs.VerticalAlignment = VerticalAlignment.Center;
            tabs.Selected += delegate(int i) { Switch(i == 1); };
            var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            right.Children.Add(ThemeButton());
            right.Children.Add(tabs);
            header.Children.Add(right);
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);

            body.Children.Add(history);
            body.Children.Add(settings);
            root.Children.Add(body);
            Content = root;

            SourceInitialized += delegate { StyleTitleBar(); };
            PreviewKeyDown += delegate { app.OnWindowKeySeen(); };
            Closed += delegate { settings.StopCapture(); settings.StopMicDetector(); settings.FlushSave(); settings.CancelLocalDownload(); settings.DetachEvents(); history.StopAudio(); CloseSetup(); };
        }

        // Opens a compact light / dark / match-Windows menu.
        FrameworkElement ThemeButton()
        {
            var bg = K.B(Colors.Transparent);
            var b = new Border { Width = 36, Height = 36, CornerRadius = new CornerRadius(18), Background = bg, Margin = new Thickness(0, 0, 10, 0), Cursor = Cursors.Hand, ToolTip = "Theme" };
            K.Hover(b, bg, Colors.Transparent, K.Dark ? K.Hex(0x25252C) : K.Hex(0xE6E6EB));
            var icon = new System.Windows.Shapes.Path { Width = 17, Height = 17, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            if (K.Dark)
            {
                // Sun
                var g = new GeometryGroup();
                g.Children.Add(new EllipseGeometry(new Point(12, 12), 4.5, 4.5));
                for (int i = 0; i < 8; i++)
                {
                    double a = i * Math.PI / 4;
                    g.Children.Add(new LineGeometry(new Point(12 + Math.Cos(a) * 7.5, 12 + Math.Sin(a) * 7.5), new Point(12 + Math.Cos(a) * 10, 12 + Math.Sin(a) * 10)));
                }
                icon.Data = g;
                icon.Stroke = K.B(K.Text);
                icon.StrokeThickness = 1.8;
                icon.StrokeStartLineCap = PenLineCap.Round;
                icon.StrokeEndLineCap = PenLineCap.Round;
            }
            else
            {
                // Moon
                icon.Data = new CombinedGeometry(GeometryCombineMode.Exclude, new EllipseGeometry(new Point(12, 12), 9, 9), new EllipseGeometry(new Point(17, 8), 7.5, 7.5));
                icon.Fill = K.B(K.Text);
            }
            b.Child = icon;
            var themePopup = new System.Windows.Controls.Primitives.Popup
            {
                PlacementTarget = b,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
                StaysOpen = false,
                AllowsTransparency = true,
                PopupAnimation = System.Windows.Controls.Primitives.PopupAnimation.Fade,
            };
            b.MouseLeftButtonUp += delegate
            {
                var list = new StackPanel();
                string current = string.IsNullOrEmpty(app.Settings.Theme) ? "system" : app.Settings.Theme;
                foreach (var c in Options.Themes)
                {
                    var choice = c;
                    var itemBg = new SolidColorBrush(Colors.Transparent);
                    var item = new Border { CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 7, 14, 7), Background = itemBg, Cursor = Cursors.Hand };
                    var row = new StackPanel { Orientation = Orientation.Horizontal };
                    var check = K.Check(K.Accent, 11);
                    check.Margin = new Thickness(0, 0, 10, 0);
                    check.Opacity = string.Equals(choice.Id, current, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                    row.Children.Add(check);
                    row.Children.Add(K.T(choice.Name, 13, K.Text, FontWeights.Normal));
                    item.Child = row;
                    K.Hover(item, itemBg, Colors.Transparent, K.Surface2);
                    item.MouseLeftButtonUp += delegate
                    {
                        themePopup.IsOpen = false;
                        app.Settings.Theme = choice.Id;
                        Store.SaveSettings(app.Settings);
                        app.ApplyTheme(Content is FrameworkElement && settings.Visibility == Visibility.Visible);
                    };
                    list.Children.Add(item);
                }
                var card = new Border
                {
                    Background = K.B(K.Surface),
                    BorderBrush = K.B(K.Line),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(12),
                    Padding = new Thickness(5),
                    Margin = new Thickness(10, 6, 10, 16),
                    Effect = K.Shadow(18, K.Dark ? 0.5 : 0.16),
                    Child = list,
                    MinWidth = 154,
                };
                themePopup.Child = card;
                themePopup.HorizontalOffset = -10;
                themePopup.IsOpen = true;
                K.Rise(card, 0);
            };
            return b;
        }

        public void ShowTab(bool showSettings)
        {
            CloseSetup();
            tabs.Select(showSettings ? 1 : 0, IsVisible);
            Switch(showSettings);
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }

        public void ShowSetup(int step)
        {
            if (setupView == null) normalHeight = Height;
            CloseSetup();
            settings.StopCapture();
            settings.StopMicDetector();
            settings.FlushSave();
            tabs.Visibility = Visibility.Collapsed;
            history.Visibility = Visibility.Collapsed;
            settings.Visibility = Visibility.Collapsed;
            MinHeight = 480;
            Height = 560;
            setupView = new SetupView(app, delegate(bool openSettings)
            {
                CloseSetup();
                settings.Reload();
                ShowTab(openSettings);
            }, step);
            body.Children.Add(setupView);
            K.Rise(setupView, 0);
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }

        void CloseSetup()
        {
            if (setupView == null) return;
            setupView.Cleanup();
            body.Children.Remove(setupView);
            setupView = null;
            tabs.Visibility = Visibility.Visible;
            MinHeight = 520;
            Height = normalHeight;
        }

        public void RefreshUpdateNotice()
        {
            settings.RefreshUpdateNotice();
        }

        public void ShowMicSection()
        {
            settings.ScrollToMic();
        }

        public void ShowMicSectionAndListen()
        {
            settings.ScrollToMic();
            settings.StartMicDetector();
        }

        public void StopMicDetector()
        {
            settings.StopMicDetector();
        }

        public void RefreshMicUi()
        {
            settings.RefreshMicUi();
            if (setupView != null && setupView.Visibility == Visibility.Visible)
                setupView.OnMicChangedExternally();
        }

        void Switch(bool showSettings)
        {
            FrameworkElement show = showSettings ? (FrameworkElement)settings : history;
            FrameworkElement hide = showSettings ? (FrameworkElement)history : settings;
            hide.Visibility = Visibility.Collapsed;
            if (show.Visibility != Visibility.Visible)
            {
                show.Visibility = Visibility.Visible;
                K.Rise(show, 0);
            }
            if (showSettings) settings.Opened();
            else { settings.StopCapture(); settings.StopMicDetector(); }
        }

        public void ReloadHistory() { history.Reload(); }

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        // Dark or light title bar that blends into the window (Windows 11 colors it to match).
        void StyleTitleBar()
        {
            try
            {
                IntPtr h = new WindowInteropHelper(this).Handle;
                int dark = K.Dark ? 1 : 0;
                DwmSetWindowAttribute(h, 20, ref dark, 4);
                int color = K.Bg.R | (K.Bg.G << 8) | (K.Bg.B << 16);
                DwmSetWindowAttribute(h, 35, ref color, 4);  // caption color
                DwmSetWindowAttribute(h, 34, ref color, 4);  // border color
                int round = 2;
                DwmSetWindowAttribute(h, 33, ref round, 4);
            }
            catch (Exception) { }
        }
    }

    // A scroll area with a thin indicator that only shows while scrolling.
    internal class Scroller : Grid
    {
        protected readonly ScrollViewer Viewer = new ScrollViewer();
        readonly Border thumb = new Border { Width = 4, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 5, 0), Opacity = 0, IsHitTestVisible = false };
        readonly DispatcherTimer fade = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };

        public Scroller()
        {
            Viewer.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
            Viewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            Viewer.FocusVisualStyle = null;
            thumb.Background = K.B(K.Alpha(K.Muted, 140));
            Children.Add(Viewer);
            Children.Add(thumb);
            Viewer.ScrollChanged += delegate
            {
                if (Viewer.ExtentHeight <= Viewer.ViewportHeight + 1) { thumb.Opacity = 0; return; }
                double h = Math.Max(30, Viewer.ViewportHeight * Viewer.ViewportHeight / Viewer.ExtentHeight);
                thumb.Height = h;
                thumb.Margin = new Thickness(0, Viewer.VerticalOffset / (Viewer.ExtentHeight - Viewer.ViewportHeight) * (Viewer.ViewportHeight - h), 5, 0);
                thumb.BeginAnimation(OpacityProperty, null);
                thumb.Opacity = 1;
                fade.Stop();
                fade.Start();
            };
            fade.Tick += delegate { fade.Stop(); K.To(thumb, OpacityProperty, 0, 400, K.Out); };
        }
    }

    internal sealed class HistoryPage : Grid
    {
        readonly App app;
        readonly Field search = new Field("Search yaps...", false, false);
        readonly Scroller scroller = new Scroller();
        readonly StackPanel list = new StackPanel { Margin = new Thickness(24, 2, 24, 16) };
        readonly TextBlock footer;
        readonly TextBlock clear;
        readonly Border toast = new Border { CornerRadius = new CornerRadius(17), Padding = new Thickness(16, 8, 16, 9), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 62), Opacity = 0, IsHitTestVisible = false };
        readonly DispatcherTimer toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1300) };
        readonly DispatcherTimer clearTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        string openId;
        bool armed;
        bool first = true;

        public HistoryPage(App app)
        {
            this.app = app;
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            search.Margin = new Thickness(24, 2, 24, 10);
            search.TextChanged += delegate { Reload(); };
            Children.Add(search);

            var host = (ScrollViewer)scroller.Children[0];
            host.Content = list;
            Grid.SetRow(scroller, 1);
            Children.Add(scroller);

            var bar = new Grid { Margin = new Thickness(28, 10, 28, 16) };
            footer = K.T("", 12.5, K.Muted, FontWeights.Normal);
            clear = K.T("Clear all", 12.5, K.Muted, FontWeights.Medium);
            clear.HorizontalAlignment = HorizontalAlignment.Right;
            clear.Cursor = Cursors.Hand;
            clear.MouseEnter += delegate { clear.Foreground = K.B(K.Danger); };
            clear.MouseLeave += delegate { if (!armed) clear.Foreground = K.B(K.Muted); };
            clear.MouseLeftButtonUp += delegate { ClearAll(); };
            bar.Children.Add(footer);
            bar.Children.Add(clear);
            Grid.SetRow(bar, 2);
            Children.Add(bar);

            toast.Background = K.B(K.Text);
            toast.Child = K.T("", 13, K.Bg, FontWeights.SemiBold);
            toast.RenderTransform = new TranslateTransform();
            Grid.SetRowSpan(toast, 3);
            Children.Add(toast);
            toastTimer.Tick += delegate
            {
                toastTimer.Stop();
                K.To(toast, OpacityProperty, 0, 250, K.Out);
            };
            clearTimer.Tick += delegate { clearTimer.Stop(); armed = false; clear.Text = "Clear all"; clear.Foreground = K.B(K.Muted); };
            // For screenshots: YAPPITY_OPEN_FIRST=1 opens the newest card.
            if (Environment.GetEnvironmentVariable("YAPPITY_OPEN_FIRST") == "1" && app.History.Count > 0) openId = app.History[0].Id;
            Reload();
        }

        public void Reload()
        {
            list.Children.Clear();
            int n = app.History.Count;
            search.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (n == 0)
            {
                list.Children.Add(Empty());
                footer.Text = "";
                clear.Visibility = Visibility.Collapsed;
                first = false;
                return;
            }

            string q = (search.Text ?? "").Trim();
            int i = 0;
            foreach (var e in app.History)
            {
                if (q.Length > 0)
                {
                    bool hit = ((e.Text ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) ||
                        ((e.Raw ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
                    if (!hit) continue;
                }
                var card = Card(e);
                list.Children.Add(card);
                if (first && i < 12) K.Rise(card, i * 35);
                i++;
            }
            if (i == 0)
            {
                var none = K.Wrap("No yaps match \"" + q + "\".", 13.5, K.Muted);
                none.Margin = new Thickness(6, 20, 6, 0);
                list.Children.Add(none);
            }
            first = false;
            footer.Text = q.Length > 0
                ? i + " of " + n + (n == 1 ? " yap" : " yaps")
                : n + (n == 1 ? " yap" : " yaps") + "  \u00B7  double-click one to copy it";
            clear.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        FrameworkElement Empty()
        {
            var p = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(20, 40, 20, 20) };
            if (K.Image("dance-0.png") != null)
            {
                // She dances while she waits for your first yap.
                var pic = new Image { Height = 190, Margin = new Thickness(0, 0, 0, 18) };
                RenderOptions.SetBitmapScalingMode(pic, BitmapScalingMode.HighQuality);
                new FrameLoop(pic).Play("dance", 170, false);
                p.Children.Add(pic);
                // She floats up and down a little while she waits.
                var bob = new TranslateTransform();
                pic.RenderTransform = bob;
                var a = new DoubleAnimation(0, -6, TimeSpan.FromSeconds(1.6)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
                bob.BeginAnimation(TranslateTransform.YProperty, a);
            }
            var title = K.T("No yaps yet", 20, K.Text, FontWeights.Bold);
            title.HorizontalAlignment = HorizontalAlignment.Center;
            p.Children.Add(title);
            var text = K.Wrap(app.HowTo() + " Whatever you say gets typed where your cursor is, and it shows up here too.", 13.5, K.Muted);
            text.TextAlignment = TextAlignment.Center;
            text.MaxWidth = 380;
            text.Margin = new Thickness(0, 8, 0, 0);
            p.Children.Add(text);
            return p;
        }

        FrameworkElement Card(HistoryEntry e)
        {
            var bg = K.B(K.Surface);
            var card = new Border
            {
                Background = bg,
                CornerRadius = new CornerRadius(14),
                BorderBrush = K.B(e.Id == openId ? K.Accent : (K.Dark ? K.Line : K.Alpha(K.Line, 170))),
                BorderThickness = new Thickness(e.Id == openId ? 1.5 : 1),
                Padding = new Thickness(16, 12, 16, 14),
                Margin = new Thickness(0, 0, 0, 10),
                Cursor = Cursors.Hand,
            };
            if (!K.Dark) card.Effect = K.Shadow(12, 0.05);
            K.Hover(card, bg, K.Surface, K.Dark ? K.Hex(0x212127) : K.Hex(0xFAFAFC));

            var stack = new StackPanel();
            var metaRow = new Grid { Margin = new Thickness(0, 0, 0, 5) };
            metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var meta = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var local = e.TimeUtc.ToLocalTime();
            string when = local.Date == DateTime.Today ? local.ToString("h:mm tt") :
                local.Date == DateTime.Today.AddDays(-1) ? "Yesterday, " + local.ToString("h:mm tt") : local.ToString("MMM d, h:mm tt");
            if (e.Seconds > 0) when += "  \u00B7  " + (e.Seconds < 60 ? Math.Max(1, (int)Math.Round(e.Seconds)) + "s" : ((int)e.Seconds / 60) + "m " + ((int)e.Seconds % 60) + "s");
            meta.Children.Add(K.T(when, 12, K.Muted, FontWeights.Normal));
            if (e.Failed)
            {
                var badge = new Border { Background = K.B(K.Alpha(K.Warn, (byte)(K.Dark ? 45 : 30))), CornerRadius = new CornerRadius(8), Padding = new Thickness(7, 1, 7, 2), Margin = new Thickness(8, 0, 0, 0) };
                badge.Child = K.T("Didn't send", 11.5, K.Warn, FontWeights.SemiBold);
                meta.Children.Add(badge);
            }
            metaRow.Children.Add(meta);
            if (!e.Failed && !string.IsNullOrEmpty(e.Text))
            {
                var copyAgain = K.T("Copy again", 12, K.Accent, FontWeights.SemiBold);
                copyAgain.Tag = "action";
                copyAgain.Cursor = Cursors.Hand;
                copyAgain.VerticalAlignment = VerticalAlignment.Center;
                copyAgain.MouseEnter += delegate { copyAgain.Opacity = 0.7; };
                copyAgain.MouseLeave += delegate { copyAgain.Opacity = 1; };
                copyAgain.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs ev) { ev.Handled = true; Copy(e.Text); };
                Grid.SetColumn(copyAgain, 1);
                metaRow.Children.Add(copyAgain);
            }
            stack.Children.Add(metaRow);

            bool open = e.Id == openId;
            var text = K.Wrap(e.Failed ? (e.Error ?? "Failed") : (e.Text ?? ""), 14.5, e.Failed ? K.Muted : K.Text);
            if (!open)
            {
                text.MaxHeight = text.LineHeight * 3 + 1;
                text.TextTrimming = TextTrimming.CharacterEllipsis;
            }
            stack.Children.Add(text);

            if (open)
            {
                var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
                if (!e.Failed)
                {
                    actions.Children.Add(Action("Copy", K.Accent, delegate { Copy(e.Text); }));
                    if (e.Raw != e.Text) actions.Children.Add(Action("Copy original", K.Accent, delegate { Copy(e.Raw); }));
                }
                if (HasAudio(e))
                {
                    actions.Children.Add(AudioChip(e));
                    actions.Children.Add(Action(e.Failed ? "Send again" : "Redo", K.Accent, delegate { Toast("Sending it again"); app.Retry(e); }));
                    actions.Children.Add(Action("Show file", K.Accent, delegate
                    {
                        try { Process.Start("explorer.exe", "/select,\"" + e.AudioFile + "\""); } catch (Exception) { }
                    }));
                }
                actions.Children.Add(Action("Delete", K.Muted, delegate
                {
                    StopAudio();
                    Store.DeleteAudio(e);
                    app.History.Remove(e);
                    Store.SaveHistory(app.History);
                    Reload();
                }));
                stack.Children.Add(actions);
                if (HasAudio(e))
                {
                    var tip = K.Wrap("Drag the recording into any app or folder to keep it. " +
                        (e.Failed ? "It stays here for 30 days so you can send it again." : "Old recordings get deleted on their own, you can change that in Settings."), 12, K.Muted);
                    tip.Margin = new Thickness(0, 8, 0, 0);
                    stack.Children.Add(tip);
                }
                if (!e.Failed && e.Raw != e.Text)
                {
                    var orig = K.Wrap("What it heard: " + e.Raw, 12.5, K.Muted);
                    orig.Margin = new Thickness(0, 10, 0, 0);
                    stack.Children.Insert(2, orig);
                }
            }
            card.Child = stack;

            card.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs ev)
            {
                if (ev.ClickCount == 2 && !e.Failed) { Copy(e.Text); ev.Handled = true; }
            };
            card.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs ev)
            {
                if (ev.OriginalSource is TextBlock && ((TextBlock)ev.OriginalSource).Tag as string == "action") return;
                openId = openId == e.Id ? null : e.Id;
                Reload();
            };
            return card;
        }

        static bool HasAudio(HistoryEntry e)
        {
            return !string.IsNullOrEmpty(e.AudioFile) && System.IO.File.Exists(e.AudioFile);
        }

        // ---- Playing and dragging recordings ----

        System.Media.SoundPlayer player;
        string playingId;
        readonly DispatcherTimer playTimer = new DispatcherTimer();

        // A small pill: click to play or stop, drag it out to copy the .wav file anywhere.
        FrameworkElement AudioChip(HistoryEntry e)
        {
            bool playing = playingId == e.Id;
            var bg = K.B(playing ? K.Accent : K.AccentSoft);
            var chip = new Border { Background = bg, CornerRadius = new CornerRadius(12), Padding = new Thickness(10, 3, 12, 4), Margin = new Thickness(0, 0, 18, 6), Cursor = Cursors.Hand, Tag = "action" };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var icon = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(playing ? "M0,0 L8,0 L8,8 L0,8 Z" : "M0,0 L8,4.5 L0,9 Z"),
                Fill = K.B(playing ? Colors.White : K.Accent),
                Width = 9, Height = 9, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 7, 0), Tag = "action",
            };
            row.Children.Add(icon);
            string len = e.Seconds < 60 ? "0:" + ((int)Math.Round(e.Seconds)).ToString("00") : ((int)e.Seconds / 60) + ":" + ((int)e.Seconds % 60).ToString("00");
            var t = K.T(playing ? "Stop" : "Play  " + len, 12.5, playing ? Colors.White : K.Accent, FontWeights.SemiBold);
            t.Tag = "action";
            row.Children.Add(t);
            chip.Child = row;

            Point down = new Point();
            bool pressed = false;
            chip.PreviewMouseLeftButtonDown += delegate(object s, MouseButtonEventArgs ev) { down = ev.GetPosition(chip); pressed = true; ev.Handled = true; };
            chip.PreviewMouseMove += delegate(object s, MouseEventArgs ev)
            {
                if (!pressed || ev.LeftButton != MouseButtonState.Pressed) return;
                var p = ev.GetPosition(chip);
                if (Math.Abs(p.X - down.X) < 6 && Math.Abs(p.Y - down.Y) < 6) return;
                pressed = false;
                var data = new DataObject(DataFormats.FileDrop, new[] { e.AudioFile });
                DragDrop.DoDragDrop(chip, data, DragDropEffects.Copy);
            };
            chip.PreviewMouseLeftButtonUp += delegate(object s, MouseButtonEventArgs ev)
            {
                ev.Handled = true;
                if (!pressed) return;
                pressed = false;
                if (playingId == e.Id) StopAudio(); else PlayAudio(e);
                Reload();
            };
            return chip;
        }

        void PlayAudio(HistoryEntry e)
        {
            StopAudio();
            try
            {
                player = new System.Media.SoundPlayer(e.AudioFile);
                player.Play();
                playingId = e.Id;
                playTimer.Stop();
                playTimer.Interval = TimeSpan.FromSeconds(Math.Max(1, e.Seconds) + 0.3);
                playTimer.Tick -= PlayDone;
                playTimer.Tick += PlayDone;
                playTimer.Start();
            }
            catch (Exception ex) { Store.Log("Couldn't play the recording: " + ex.Message); Toast("Couldn't play that one"); }
        }

        void PlayDone(object s, EventArgs ev) { StopAudio(); Reload(); }

        public void StopAudio()
        {
            playTimer.Stop();
            if (player != null) { try { player.Stop(); player.Dispose(); } catch (Exception) { } player = null; }
            playingId = null;
        }

        TextBlock Action(string text, Color color, Action click)
        {
            var t = K.T(text, 13, color, FontWeights.SemiBold);
            t.Tag = "action";
            t.Margin = new Thickness(0, 2, 20, 8);
            t.Cursor = Cursors.Hand;
            t.MouseEnter += delegate { t.Opacity = 0.7; };
            t.MouseLeave += delegate { t.Opacity = 1; };
            t.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs ev) { ev.Handled = true; click(); };
            return t;
        }

        void Copy(string text)
        {
            if (Paster.SetText(text)) Toast("Copied");
        }

        void Toast(string text)
        {
            ((TextBlock)toast.Child).Text = text;
            var move = (TranslateTransform)toast.RenderTransform;
            move.Y = 8;
            K.To(move, TranslateTransform.YProperty, 0, 300, K.Spring);
            K.To(toast, OpacityProperty, 1, 160, K.Out);
            toastTimer.Stop();
            toastTimer.Start();
        }

        // First click arms it, a second click within 3 seconds clears everything.
        void ClearAll()
        {
            if (!armed)
            {
                armed = true;
                clear.Text = "Click again to delete all " + app.History.Count;
                clear.Foreground = K.B(K.Danger);
                clearTimer.Start();
                return;
            }
            clearTimer.Stop();
            armed = false;
            clear.Text = "Clear all";
            StopAudio();
            foreach (var e in app.History) Store.DeleteAudio(e);
            app.History.Clear();
            Store.SaveHistory(app.History);
            Reload();
        }
    }

    // Settings save on their own as you change them.
    internal sealed class SettingsPage : Scroller
    {
        readonly App app;
        readonly Field key = new Field("gsk_...", false, true);
        readonly PillButton show = new PillButton("Show", false);
        readonly PillButton test = new PillButton("Test", false);
        readonly TextBlock keyStatus = K.Wrap("", 12.5, K.Muted);

        // Unified 3-option Speech engine selector + shared inline panels
        readonly EngineOption optCloud = new EngineOption("cloud", "Cloud, free with Groq key", "Fast, supports English, Tagalog, and 10+ languages, and removes filler words.");
        readonly EngineOption optOffline = new EngineOption("offline", "Offline with Parakeet", "Runs on this PC with no internet and no account. English only, raw words without cleanup.");
        readonly EngineOption optHybrid = new EngineOption("hybrid", "Cloud with offline backup", "Uses free Groq normally, and switches to Parakeet offline if Wi-Fi drops or Groq hits a limit.");
        readonly StackPanel groqControls = new StackPanel();
        readonly StackPanel parakeetControls = new StackPanel();
        readonly Rectangle parakeetDivider = new Rectangle { Height = 1, Fill = K.B(K.Line), Margin = new Thickness(0, 12, 0, 10), Visibility = Visibility.Collapsed };
        readonly TextBlock parakeetHeader = K.T("Offline backup", 12.5, K.Muted, FontWeights.SemiBold);
        readonly ModelRow parakeetRow = new ModelRow(ParakeetStt.ModelId, "Parakeet offline engine", false);
        string engineMode = "cloud";

        readonly Border capturingPill = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 7, 14, 8), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        readonly PillButton changeShortcut = new PillButton("Change", false);
        readonly Picker presets = new Picker();
        readonly TextBlock shortcutHint = K.Wrap("", 12.5, K.Muted);

        readonly TextBlock styleLangHeading;
        readonly Group styleLangGroup = new Group();
        readonly Picker style = new Picker(), language = new Picker();
        readonly TextBlock styleHint = K.Wrap("", 12.5, K.Muted), languageHint = K.Wrap("", 12.5, K.Muted);

        readonly TextBlock micHeading;
        readonly Group gMicBasic = new Group();
        readonly MicDetector micDetector;
        readonly StackPanel micList = new StackPanel();
        readonly Picker addMic = new Picker();

        readonly Field wordInput = new Field("Add a word or phrase", false, false);
        readonly PillButton addWord = new PillButton("Add", true);
        readonly WrapPanel wordChips = new WrapPanel();
        readonly TextBlock emptyWords = K.Wrap("No words yet.", 12.5, K.Muted);
        readonly Field fixes = new Field("yapity -> Yappity", true, false);
        readonly PillButton exportWords = new PillButton("Export", false);
        readonly PillButton importWords = new PillButton("Import", false);
        readonly PillButton toggleFixes = new PillButton("Show", false);
        readonly TextBlock fixesSummary = K.Wrap("", 12.5, K.Muted);
        readonly StackPanel fixesPanel = new StackPanel { Visibility = Visibility.Collapsed };
        readonly TextBlock wordsStatus = K.Wrap("", 12.5, K.Muted);

        readonly Toggle startup = new Toggle();
        readonly Toggle sounds = new Toggle();

        // Advanced (collapsed by default)
        readonly TextBlock advArrow = K.T("\u25B8", 13, K.Muted, FontWeights.Bold);
        readonly StackPanel advancedPanel = new StackPanel { Visibility = Visibility.Collapsed };
        readonly StackPanel cloudAdvSection = new StackPanel();
        readonly Picker mode = new Picker(), output = new Picker(), bubble = new Picker(), speech = new Picker(), cleanup = new Picker(), keep = new Picker();
        readonly PillButton resetSpot = new PillButton("Reset spot", false);
        readonly StackPanel cleanupRow = new StackPanel();
        readonly Picker appPicker = new Picker(), appStylePicker = new Picker();
        readonly PillButton addAppStyle = new PillButton("Add", true);
        readonly StackPanel appStyleRows = new StackPanel();
        readonly TextBlock emptyAppStyles = K.Wrap("No app rules yet.", 12.5, K.Muted);
        readonly TextBlock usage = K.Wrap("", 12.5, K.Muted);

        readonly Toggle liveWords = new Toggle();
        readonly StackPanel liveModelsPanel = new StackPanel { Visibility = Visibility.Collapsed };
        readonly ModelRow tinyRow = new ModelRow("tiny", "Fast (~62 MB)", true);
        readonly ModelRow smallRow = new ModelRow("small", "Accurate (~136 MB)", false);
        readonly TextBlock localStatus = K.Wrap("", 12.5, K.Muted);

        readonly TextBlock keepHint = K.Wrap("", 12.5, K.Muted);
        readonly TextBlock modeHint = K.Wrap("", 12.5, K.Muted), outputHint = K.Wrap("", 12.5, K.Muted), bubbleHint = K.Wrap("", 12.5, K.Muted);
        readonly TextBlock speechHint = K.Wrap("", 12.5, K.Muted), cleanupHint = K.Wrap("", 12.5, K.Muted);

        readonly TextBlock aboutText = K.Wrap("", 12, K.Muted);
        readonly TextBlock aboutLinks = new TextBlock { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(6, 8, 6, 0), FontFamily = K.Font, FontSize = 12, Foreground = K.B(K.Muted) };
        Border updateBanner;
        TextBlock updateTitle;
        FrameworkElement welcomeCard;

        readonly DispatcherTimer saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        CancellationTokenSource localCts;
        string downloadingId;
        DateTime downloadStartedUtc;
        bool localModelBusy;
        int shortcutVk, shortcutMods;
        bool capturing, loading;

        public SettingsPage(App app)
        {
            this.app = app;
            micDetector = new MicDetector(app);
            Visibility = Visibility.Collapsed;
            var page = new StackPanel { Margin = new Thickness(24, 0, 24, 28), MaxWidth = 620 };
            Viewer.Content = page;

            mode.SetChoices(Options.Modes);
            output.SetChoices(Options.Outputs);
            bubble.SetChoices(Options.Bubbles);
            speech.SetChoices(Groq.CloudSpeechModels);
            cleanup.SetChoices(Groq.CleanupModels);
            language.SetChoices(Groq.Languages);
            keep.SetChoices(Options.KeepAudio);
            style.SetChoices(Options.Styles);
            appStylePicker.SetChoices(Options.Styles);
            appStylePicker.Value = "clean";

            // Update notice for standalone .exe builds (collapsed unless a non-dismissed update is available).
            updateBanner = BuildUpdateBanner();
            page.Children.Add(updateBanner);

            // Welcome banner when neither cloud key nor offline engine is configured yet.
            welcomeCard = Welcome();
            page.Children.Add(welcomeCard);

            // ---- BASICS ----

            // 1. Speech engine (3 plain options)
            page.Children.Add(Heading("Speech engine"));
            BuildGroqControls();
            BuildParakeetControls();
            var gEngine = new Group();
            gEngine.Add(optCloud.Root);
            gEngine.Add(optOffline.Root);
            gEngine.Add(optHybrid.Root);
            page.Children.Add(gEngine);

            optCloud.Clicked += delegate { SelectEngine("cloud"); };
            optOffline.Clicked += delegate { SelectEngine("offline"); };
            optHybrid.Clicked += delegate { SelectEngine("hybrid"); };

            // 2. Shortcut
            page.Children.Add(Heading("Shortcut"));
            var gShortcut = new Group();
            capturingPill.Background = K.B(K.Accent);
            capturingPill.Child = K.T("Press your keys", 13, Colors.White, FontWeights.SemiBold);
            changeShortcut.Margin = new Thickness(8, 0, 0, 0);
            changeShortcut.Click += delegate { if (capturing) StopCapture(); else StartCapture(); };
            presets.SetChoices(Options.Shortcuts);
            presets.Changed += delegate
            {
                if (presets.Value == "custom") { StartCapture(); return; }
                var parts = presets.Value.Split(':');
                shortcutVk = int.Parse(parts[0]);
                shortcutMods = int.Parse(parts[1]);
                StopCapture();
                ShowShortcut(null);
                Changed();
            };
            var shortcutRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            shortcutRight.Children.Add(presets);
            shortcutRight.Children.Add(capturingPill);
            shortcutRight.Children.Add(changeShortcut);
            gShortcut.Add(Group.Row("Shortcut", shortcutHint, shortcutRight));
            page.Children.Add(gShortcut);

            // 3. Writing style & Language (hidden in Offline mode)
            styleLangHeading = Heading("Writing style & Language");
            page.Children.Add(styleLangHeading);
            styleLangGroup.Add(Group.Row("Writing style", styleHint, style));
            styleLangGroup.Add(Group.Row("Language", languageHint, language));
            page.Children.Add(styleLangGroup);

            // 4. Microphone
            micHeading = Heading("Microphone");
            page.Children.Add(micHeading);
            gMicBasic.Add(micDetector);
            page.Children.Add(gMicBasic);

            // 5. Dictionary
            page.Children.Add(Heading("Dictionary"));
            var gDict = new Group();
            var dictBlock = new StackPanel { Margin = new Thickness(16, 12, 14, 14) };
            var dictHint = K.Wrap("Names, brands, or words Yappity often misspells.", 12.5, K.Muted);
            dictHint.Margin = new Thickness(0, 0, 0, 10);
            dictBlock.Children.Add(dictHint);

            var addRow = new Grid();
            addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            addWord.Margin = new Thickness(8, 0, 0, 0);
            Grid.SetColumn(addWord, 1);
            addRow.Children.Add(wordInput);
            addRow.Children.Add(addWord);
            dictBlock.Children.Add(addRow);

            wordChips.Margin = new Thickness(0, 10, 0, 0);
            emptyWords.Margin = new Thickness(2, 10, 0, 2);
            dictBlock.Children.Add(wordChips);
            dictBlock.Children.Add(emptyWords);
            gDict.Add(dictBlock);

            // Word fixes & import/export tucked into a clean expandable row
            var fixesHeader = Group.Row("Word fixes & import", fixesSummary, toggleFixes);
            fixes.Box.AcceptsReturn = true;
            fixesPanel.Margin = new Thickness(16, 0, 14, 14);
            var fixesHint = K.Wrap("One per line, like \"yapity -> Yappity\". When Yappity hears the left side, it types the right side.", 12.5, K.Muted);
            fixesHint.Margin = new Thickness(0, 0, 0, 8);
            fixesPanel.Children.Add(fixesHint);
            fixesPanel.Children.Add(fixes);
            var wordButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
            exportWords.Margin = new Thickness(8, 0, 0, 0);
            wordButtons.Children.Add(importWords);
            wordButtons.Children.Add(exportWords);
            fixesPanel.Children.Add(wordButtons);
            var fixesWrap = new StackPanel();
            fixesWrap.Children.Add(fixesHeader);
            fixesWrap.Children.Add(fixesPanel);
            gDict.Add(fixesWrap);
            page.Children.Add(gDict);
            wordsStatus.Margin = new Thickness(6, 6, 6, 0);
            wordsStatus.Visibility = Visibility.Collapsed;
            page.Children.Add(wordsStatus);

            addWord.Click += AddWordFromInput;
            wordInput.Box.KeyDown += delegate(object s, KeyEventArgs ev)
            {
                if (ev.Key == Key.Enter) { ev.Handled = true; AddWordFromInput(); }
            };
            toggleFixes.Click += delegate
            {
                bool showFixes = fixesPanel.Visibility != Visibility.Visible;
                fixesPanel.Visibility = showFixes ? Visibility.Visible : Visibility.Collapsed;
                toggleFixes.Text = showFixes ? "Hide" : "Show";
            };
            exportWords.Click += ExportWords;
            importWords.Click += ImportWords;

            // 6. App basics
            page.Children.Add(Heading("App"));
            var gAppBasic = new Group();
            gAppBasic.Add(StartupRow());
            gAppBasic.Add(Group.Row("Sounds", K.Wrap("Play a soft chime when recording starts and stops.", 12.5, K.Muted), sounds));
            page.Children.Add(gAppBasic);

            // ---- ADVANCED (collapsed by default) ----
            var advToggle = BuildAdvancedToggle();
            page.Children.Add(advToggle);
            BuildAdvancedPanel();
            page.Children.Add(advancedPanel);

            // About footer
            aboutText.Margin = new Thickness(6, 18, 6, 0);
            aboutText.TextAlignment = TextAlignment.Center;
            page.Children.Add(aboutText);
            page.Children.Add(aboutLinks);

            Load();

            appPicker.Opening += RefreshAppPicker;
            addAppStyle.Click += AddAppStyle;

            saveTimer.Tick += delegate { saveTimer.Stop(); Save(); };
            key.TextChanged += delegate { Changed(); };
            fixes.TextChanged += delegate { Changed(); };
            foreach (var p in new[] { mode, output, speech, cleanup, language, keep, style })
                p.Changed += delegate { Hints(); RefreshOfflineVisibility(); Usage(); Changed(); };
            bubble.Changed += delegate
            {
                app.ResetBubbleSpots();
                Hints();
                RefreshSpotButton();
                Changed();
            };
            resetSpot.Click += delegate
            {
                app.ResetBubbleSpots();
                RefreshSpotButton();
            };
            sounds.Changed += delegate { Changed(); };
            addMic.Opening += RefreshAddMicChoices;
            addMic.Changed += delegate
            {
                string picked = addMic.Value;
                if (!string.IsNullOrEmpty(picked) && !app.Settings.MicPriority.Contains(picked))
                {
                    app.Settings.MicPriority.Add(picked);
                    Store.SaveSettings(app.Settings);
                    RebuildMicList();
                    micDetector.RefreshSelection();
                }
                RefreshAddMicChoices();
            };
            WireParakeetRow();
            WireModelRow(tinyRow);
            WireModelRow(smallRow);
            app.StateChanged += OnAppStateChanged;
            liveWords.Changed += delegate
            {
                if (liveWords.IsOn && string.IsNullOrEmpty(app.Settings.LocalModel))
                {
                    if (LocalStt.IsDownloaded("tiny")) app.Settings.LocalModel = "tiny";
                    else if (LocalStt.IsDownloaded("small")) app.Settings.LocalModel = "small";
                    else if (localCts == null) StartLocalDownload("tiny");
                }
                RefreshLocalUi();
                Changed();
            };
            startup.Changed += delegate
            {
                try { Store.StartsWithWindows = startup.IsOn; }
                catch (Exception e) { Store.Log("Startup setting failed: " + e.Message); }
            };
        }

        void BuildGroqControls()
        {
            groqControls.Margin = new Thickness(0, 10, 0, 0);
            var keyRow = new Grid();
            keyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            keyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            keyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            keyRow.Children.Add(key);
            show.Margin = new Thickness(8, 0, 0, 0);
            test.Margin = new Thickness(8, 0, 0, 0);
            Grid.SetColumn(show, 1);
            Grid.SetColumn(test, 2);
            keyRow.Children.Add(show);
            keyRow.Children.Add(test);
            groqControls.Children.Add(keyRow);

            var link = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 8, 2, 0), FontFamily = K.Font, FontSize = 12.5, Foreground = K.B(K.Muted) };
            link.Inlines.Add(new System.Windows.Documents.Run("Get a free key at "));
            var hl = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run("console.groq.com/keys")) { Foreground = K.B(K.Accent), TextDecorations = null, Cursor = Cursors.Hand };
            hl.Click += delegate { Open("https://console.groq.com/keys"); };
            link.Inlines.Add(hl);
            link.Inlines.Add(new System.Windows.Documents.Run(" (takes about a minute)."));
            groqControls.Children.Add(link);

            keyStatus.Margin = new Thickness(2, 4, 2, 0);
            groqControls.Children.Add(keyStatus);

            show.Click += delegate { key.Reveal = !key.Reveal; show.Text = key.Reveal ? "Hide" : "Show"; };
            test.Click += async delegate
            {
                test.IsEnabled = false;
                Status("Checking your key with Groq...", K.Muted);
                try
                {
                    await Groq.CheckKey(key.Text.Trim());
                    Status("Your key works, so you're good to go.", K.Success);
                }
                catch (GroqException ex) { Status(ex.Message, K.Danger); }
                catch (Exception ex) { Status("Couldn't check your key: " + ex.Message, K.Danger); }
                finally { test.IsEnabled = true; }
            };
        }

        void BuildParakeetControls()
        {
            parakeetHeader.Margin = new Thickness(0, 0, 0, 4);
            parakeetHeader.Visibility = Visibility.Collapsed;
            parakeetRow.Root.Margin = new Thickness(0, 8, 0, 0);
            parakeetControls.Children.Add(parakeetDivider);
            parakeetControls.Children.Add(parakeetHeader);
            parakeetControls.Children.Add(parakeetRow.Root);
        }

        FrameworkElement BuildAdvancedToggle()
        {
            var bg = K.B(K.Surface);
            var card = new Border
            {
                Background = bg,
                CornerRadius = new CornerRadius(14),
                BorderBrush = K.B(K.Dark ? K.Line : K.Alpha(K.Line, 160)),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 20, 0, 0),
                Padding = new Thickness(16, 12, 16, 12),
                Cursor = Cursors.Hand,
            };
            if (!K.Dark) card.Effect = K.Shadow(14, 0.05);
            K.Hover(card, bg, K.Surface, K.Surface2);

            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            advArrow.VerticalAlignment = VerticalAlignment.Center;
            advArrow.Margin = new Thickness(0, 0, 10, 0);
            g.Children.Add(advArrow);

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(K.T("Advanced", 14, K.Text, FontWeights.SemiBold));
            var sub = K.Wrap("Cloud models, live words, app rules, backup mics, recordings", 12.5, K.Muted);
            sub.Margin = new Thickness(0, 2, 0, 0);
            text.Children.Add(sub);
            Grid.SetColumn(text, 1);
            g.Children.Add(text);
            card.Child = g;

            card.MouseLeftButtonUp += delegate { SetAdvancedOpen(advancedPanel.Visibility != Visibility.Visible); };
            return card;
        }

        public void SetAdvancedOpen(bool open)
        {
            advancedPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            advArrow.Text = open ? "\u25BE" : "\u25B8";
        }

        internal void ScrollToAdvancedForTest()
        {
            advancedPanel.UpdateLayout();
            Viewer.ScrollToVerticalOffset(Math.Max(0, Viewer.ExtentHeight - Viewer.ViewportHeight - 420));
        }

        internal void ScrollToTopForTest()
        {
            Viewer.ScrollToTop();
        }

        internal void ScrollToBottomForTest()
        {
            Viewer.ScrollToEnd();
        }

        void BuildAdvancedPanel()
        {
            // Cloud models & Style per app (hidden in Offline mode)
            cloudAdvSection.Children.Add(Heading("Cloud models & app rules"));
            var gCloudAdv = new Group();
            var cloudModelBlock = new StackPanel();
            cloudModelBlock.Children.Add(Group.Row("Cloud speech model", speechHint, speech));
            cleanupRow.Children.Add(new Rectangle { Height = 1, Fill = K.B(K.Line), Margin = new Thickness(16, 0, 0, 0) });
            cleanupRow.Children.Add(Group.Row("Cleanup model", cleanupHint, cleanup));
            cloudModelBlock.Children.Add(cleanupRow);
            gCloudAdv.Add(cloudModelBlock);
            cloudAdvSection.Children.Add(gCloudAdv);
            usage.Margin = new Thickness(6, 8, 6, 0);
            cloudAdvSection.Children.Add(usage);

            var gAppStyles = new Group { Margin = new Thickness(0, 12, 0, 0) };
            var appHead = new StackPanel { Margin = new Thickness(16, 12, 14, 10) };
            appHead.Children.Add(K.T("Style per app", 14, K.Text, FontWeights.Medium));
            var appDesc = K.Wrap("Use a different style in specific apps. Everything else uses your default style.", 12.5, K.Muted);
            appDesc.Margin = new Thickness(0, 2, 0, 0);
            appHead.Children.Add(appDesc);
            gAppStyles.Add(appHead);

            var appAddRow = new Grid { Margin = new Thickness(16, 0, 14, 12) };
            appAddRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            appAddRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            appAddRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            appPicker.HorizontalAlignment = HorizontalAlignment.Stretch;
            appAddRow.Children.Add(appPicker);
            appStylePicker.Margin = new Thickness(8, 0, 0, 0);
            Grid.SetColumn(appStylePicker, 1);
            appAddRow.Children.Add(appStylePicker);
            addAppStyle.Margin = new Thickness(8, 0, 0, 0);
            Grid.SetColumn(addAppStyle, 2);
            appAddRow.Children.Add(addAppStyle);
            gAppStyles.Add(appAddRow);

            appStyleRows.Margin = new Thickness(16, 0, 14, 12);
            gAppStyles.Add(appStyleRows);
            cloudAdvSection.Children.Add(gAppStyles);
            advancedPanel.Children.Add(cloudAdvSection);

            // Live words (Moonshine)
            advancedPanel.Children.Add(Heading("Live words"));
            var gLive = new Group();
            var liveWrap = new StackPanel();
            liveWrap.Children.Add(Group.Row("Live words", K.Wrap("Shows words in the bubble while you talk (English only). Needs a one-time download.", 12.5, K.Muted), liveWords));
            liveModelsPanel.Children.Add(new Rectangle { Height = 1, Fill = K.B(K.Line), Margin = new Thickness(16, 0, 0, 0) });
            liveModelsPanel.Children.Add(tinyRow.Root);
            liveModelsPanel.Children.Add(new Rectangle { Height = 1, Fill = K.B(K.Line), Margin = new Thickness(16, 0, 0, 0) });
            liveModelsPanel.Children.Add(smallRow.Root);
            liveWrap.Children.Add(liveModelsPanel);
            gLive.Add(liveWrap);
            advancedPanel.Children.Add(gLive);
            localStatus.Margin = new Thickness(6, 6, 6, 0);
            localStatus.Visibility = Visibility.Collapsed;
            advancedPanel.Children.Add(localStatus);

            // Recording & bubble
            advancedPanel.Children.Add(Heading("Recording & bubble"));
            var gRecAdv = new Group();
            gRecAdv.Add(Group.Row("Shortcut mode", modeHint, mode));
            gRecAdv.Add(Group.Row("When you're done", outputHint, output));
            var bubbleRight = new StackPanel { Orientation = Orientation.Horizontal };
            resetSpot.Margin = new Thickness(8, 0, 0, 0);
            bubbleRight.Children.Add(bubble);
            bubbleRight.Children.Add(resetSpot);
            gRecAdv.Add(Group.Row("Bubble position", bubbleHint, bubbleRight));
            gRecAdv.Add(Group.Row("Keep recordings", keepHint, keep));
            var setupBtn = new PillButton("Open", false);
            setupBtn.Click += delegate { app.ShowSetup(1); };
            gRecAdv.Add(Group.Row("Setup guide", K.Wrap("Pick your speech engine, check your mic, and try a test yap.", 12.5, K.Muted), setupBtn));
            gRecAdv.Add(InstallRow());
            advancedPanel.Children.Add(gRecAdv);

            // Backup microphones
            advancedPanel.Children.Add(Heading("Backup microphones"));
            var gMicAdv = new Group();
            var micBlock = new StackPanel { Margin = new Thickness(16, 12, 14, 14) };
            var micHint = K.Wrap("Uses your top connected mic first, and moves down this list if one is unplugged or silent. It never switches to the Windows default on its own.", 12.5, K.Muted);
            micHint.Margin = new Thickness(0, 0, 0, 10);
            micBlock.Children.Add(micHint);
            micBlock.Children.Add(micList);
            var micAddRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            micAddRow.Children.Add(addMic);
            micBlock.Children.Add(micAddRow);
            gMicAdv.Add(micBlock);
            advancedPanel.Children.Add(gMicAdv);
        }

        sealed class EngineOption
        {
            public event Action Clicked;
            public readonly string Id;
            public readonly StackPanel Root = new StackPanel { Margin = new Thickness(16, 12, 14, 12) };
            public readonly StackPanel Body = new StackPanel { Margin = new Thickness(28, 0, 0, 0), Visibility = Visibility.Collapsed };
            readonly Border outerRing = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1.6), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 10, 0) };
            readonly Ellipse innerDot = new Ellipse { Width = 9, Height = 9, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };

            public EngineOption(string id, string title, string help)
            {
                Id = id;
                outerRing.Child = innerDot;
                outerRing.BorderBrush = K.B(K.Track);
                innerDot.Fill = K.B(K.Accent);

                var header = new Grid { Cursor = Cursors.Hand, Background = Brushes.Transparent };
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                header.Children.Add(outerRing);

                var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                text.Children.Add(K.T(title, 14, K.Text, FontWeights.SemiBold));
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
                outerRing.BorderBrush = K.B(selected ? K.Accent : K.Track);
                innerDot.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
                Body.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        static void DetachFromParent(FrameworkElement child)
        {
            var parent = child.Parent as Panel;
            if (parent != null) parent.Children.Remove(child);
        }

        public void SelectEngine(string modeId)
        {
            engineMode = modeId;
            RefreshEngineUi();
            RefreshOfflineVisibility();
            Hints();
            Usage();
            RefreshAboutText();
            if (!loading)
            {
                saveTimer.Stop();
                Save();
            }
        }

        void RefreshEngineUi()
        {
            optCloud.SetSelected(engineMode == "cloud");
            optOffline.SetSelected(engineMode == "offline");
            optHybrid.SetSelected(engineMode == "hybrid");

            DetachFromParent(groqControls);
            DetachFromParent(parakeetControls);

            if (engineMode == "cloud")
            {
                optCloud.Body.Children.Add(groqControls);
            }
            else if (engineMode == "offline")
            {
                parakeetDivider.Visibility = Visibility.Collapsed;
                parakeetHeader.Visibility = Visibility.Collapsed;
                parakeetRow.Root.Margin = new Thickness(0, 10, 0, 2);
                optOffline.Body.Children.Add(parakeetControls);
            }
            else
            {
                optHybrid.Body.Children.Add(groqControls);
                parakeetDivider.Visibility = Visibility.Visible;
                parakeetHeader.Visibility = Visibility.Visible;
                parakeetRow.Root.Margin = new Thickness(0, 4, 0, 2);
                optHybrid.Body.Children.Add(parakeetControls);
            }

            if (welcomeCard != null)
                welcomeCard.Visibility = (string.IsNullOrEmpty(key.Text.Trim()) && engineMode != "offline" && !ParakeetStt.IsDownloaded())
                    ? Visibility.Visible : Visibility.Collapsed;
        }

        void RefreshOfflineVisibility()
        {
            bool offline = engineMode == "offline";
            styleLangHeading.Visibility = offline ? Visibility.Collapsed : Visibility.Visible;
            styleLangGroup.Visibility = offline ? Visibility.Collapsed : Visibility.Visible;
            cloudAdvSection.Visibility = offline ? Visibility.Collapsed : Visibility.Visible;
            bool showCleanup = !offline && (style.Value != "raw" || HasNonRawAppStyle());
            cleanupRow.Visibility = showCleanup ? Visibility.Visible : Visibility.Collapsed;
        }

        void RefreshAboutText()
        {
            aboutText.Text = engineMode == "offline"
                ? "Yappity " + App.Version + ". Everything runs on this PC. Nothing is sent anywhere."
                : "Yappity " + App.Version + ". Cloud audio goes straight from your PC to Groq and nowhere else, and your key stays encrypted on this PC.";
        }

        Border BuildUpdateBanner()
        {
            var card = new Border
            {
                Background = K.B(K.AccentSoft),
                BorderBrush = K.B(K.Alpha(K.Accent, K.Dark ? (byte)75 : (byte)45)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(18, 14, 18, 14),
                Margin = new Thickness(0, 4, 0, 4),
                Visibility = Visibility.Collapsed,
            };
            if (!K.Dark) card.Effect = K.Shadow(14, 0.04);

            var stack = new StackPanel();
            updateTitle = K.T("", 15, K.Text, FontWeights.Bold);
            stack.Children.Add(updateTitle);

            var sub = K.Wrap("Get it on the Microsoft Store. It updates itself from there.", 12.5, K.Muted);
            sub.Margin = new Thickness(0, 3, 0, 0);
            stack.Children.Add(sub);

            var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            var storeBtn = new PillButton("Get it on the Microsoft Store", true);
            storeBtn.Margin = new Thickness(0, 2, 14, 2);
            storeBtn.Click += delegate { Updater.OpenStorePage(); };
            actions.Children.Add(storeBtn);

            var links = new TextBlock
            {
                FontFamily = K.Font,
                FontSize = 12,
                Foreground = K.B(K.Muted),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 4),
            };
            var exeLink = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run("Download .exe"))
            {
                Foreground = K.B(K.Accent),
                TextDecorations = null,
                Cursor = Cursors.Hand,
            };
            exeLink.Click += delegate
            {
                var u = app.AvailableUpdate;
                App.OpenUrl(u != null && !string.IsNullOrEmpty(u.Url) ? u.Url : Updater.ReleasesUrl);
            };
            var dismissLink = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run("Don't remind me for this version"))
            {
                Foreground = K.B(K.Muted),
                TextDecorations = null,
                Cursor = Cursors.Hand,
            };
            dismissLink.Click += delegate
            {
                var u = app.AvailableUpdate;
                if (u != null && !string.IsNullOrEmpty(u.Version))
                    app.Settings.DismissedUpdateVersion = u.Version;
                Store.SaveSettings(app.Settings);
                RefreshUpdateNotice();
                app.BuildTrayMenu();
            };
            links.Inlines.Add(exeLink);
            links.Inlines.Add(new System.Windows.Documents.Run("  \u00B7  ") { Foreground = K.B(K.Muted) });
            links.Inlines.Add(dismissLink);
            actions.Children.Add(links);

            stack.Children.Add(actions);
            card.Child = stack;
            return card;
        }

        public void RefreshUpdateNotice()
        {
            if (updateBanner != null)
            {
                if (app.ShouldShowUpdateNotice())
                {
                    updateTitle.Text = "Yappity " + app.AvailableUpdate.Version + " is out";
                    updateBanner.Visibility = Visibility.Visible;
                }
                else
                {
                    updateBanner.Visibility = Visibility.Collapsed;
                }
            }
            RefreshAboutLinks();
        }

        FrameworkElement Welcome()
        {
            var card = new Border { Background = K.B(K.AccentSoft), CornerRadius = new CornerRadius(16), Padding = new Thickness(18, 14, 18, 14), Margin = new Thickness(0, 4, 0, 4) };
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            if (K.Image("wave-0.png") != null)
            {
                var pic = new Image { Height = 104, Margin = new Thickness(0, -2, 16, -2) };
                RenderOptions.SetBitmapScalingMode(pic, BitmapScalingMode.HighQuality);
                new FrameLoop(pic).Play("wave", 150, true);
                g.Children.Add(pic);
            }
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(K.T("Hi, I'm Yappy-chan!", 17, K.Text, FontWeights.Bold));
            var body = K.Wrap("Pick Cloud (with a free Groq key) or Offline below and you're ready. " + app.HowTo() + " I'll type it wherever your cursor is.", 13, K.Muted);
            body.Margin = new Thickness(0, 5, 0, 0);
            text.Children.Add(body);
            Grid.SetColumn(text, 1);
            g.Children.Add(text);
            card.Child = g;
            return card;
        }

        FrameworkElement StartupRow()
        {
            if (!StoreApp.IsPackaged)
                return Group.Row("Start with Windows", K.Wrap("Yappity opens quietly in your tray when you sign in, so the shortcut always works.", 12.5, K.Muted), startup);
            var button = new PillButton("Open", false);
            button.Click += delegate
            {
                try { StoreApp.OpenStartupSettings(); }
                catch (Exception ex) { Store.Log("Couldn't open startup settings: " + ex.Message); }
            };
            return Group.Row("Start with Windows", K.Wrap("Yappity opens quietly in your tray when you sign in, so the shortcut always works. Turn it on or off in Windows Settings > Apps > Startup.", 12.5, K.Muted), button);
        }

        FrameworkElement InstallRow()
        {
            if (StoreApp.IsPackaged)
                return Group.Row("Installed from the Microsoft Store", K.Wrap("The Store keeps Yappity up to date. You can remove it any time from Windows Settings > Apps.", 12.5, K.Muted), null);
            if (Installer.IsInstalledCopy)
                return Group.Row("Installed", K.Wrap("Yappity is installed in your user folder and shows up in the Start menu. You can remove it any time from Windows Settings > Apps.", 12.5, K.Muted), null);
            if (Store.IsPortable)
                return Group.Row("Portable mode", K.Wrap("Settings, history and recordings live in the YappityData folder next to Yappity.exe, so you can carry it on a USB stick.", 12.5, K.Muted), null);
            var button = new PillButton(Installer.IsInstalled ? "Update" : "Install", true);
            button.Click += delegate
            {
                try { app.InstallAndRestart(); }
                catch (Exception ex) { Store.Log("Install failed: " + ex); Status("Couldn't install: " + ex.Message, K.Danger); }
            };
            string text = Installer.IsInstalled
                ? "An installed copy is already on this PC. Update it with this version and switch to it."
                : "Right now Yappity runs from wherever you saved it. Installing copies it to your user folder, adds it to the Start menu, and lets you uninstall it from Windows Settings like any other app. No admin needed, and your settings come along.";
            return Group.Row("Install on this PC", K.Wrap(text, 12.5, K.Muted), button);
        }

        static TextBlock Heading(string text)
        {
            var t = K.T(text, 13, K.Muted, FontWeights.SemiBold);
            t.Margin = new Thickness(6, 20, 0, 8);
            return t;
        }

        void Status(string text, Color color)
        {
            keyStatus.Text = text;
            keyStatus.Foreground = K.B(color);
            keyStatus.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        public void Opened()
        {
            Usage();
            RefreshMicUi();
            RebuildAppStyles();
            RefreshSpotButton();
            RefreshUpdateNotice();
            if (!StoreApp.IsPackaged && Updater.ShouldCheck(app.Settings))
            {
                var ignored = app.RefreshUpdateAsync();
            }
            if (engineMode != "offline" && key.Text.Length == 0) key.FocusInput();
        }

        public void RefreshMicUi()
        {
            micDetector.RefreshSelection();
            RebuildMicList();
            RefreshAddMicChoices();
        }

        public void StartMicDetector() { micDetector.Start(); }
        public void StopMicDetector() { micDetector.Stop(); }

        internal void ShowMicDetectorForTest()
        {
            micDetector.SetTestState(new[]
            {
                new MicDetector.TestMic("Microphone (High Definition Aud", 0.70f, true, false, true),
                new MicDetector.TestMic("Microphone (USB Audio Device)", 0.10f, false, true, false),
            }, true);
            UpdateLayout();
            var content = Viewer.Content as UIElement;
            if (content != null)
            {
                double y = micHeading.TransformToAncestor(content).Transform(new Point(0, 0)).Y;
                Viewer.ScrollToVerticalOffset(Math.Max(0, y - 12));
            }
        }

        public void ScrollToMic()
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, (Action)delegate
            {
                UpdateLayout();
                var content = Viewer.Content as UIElement;
                if (content == null) { micHeading.BringIntoView(); return; }
                // Put the Microphone heading near the top so the whole mic list is in view.
                double y = micHeading.TransformToAncestor(content).Transform(new Point(0, 0)).Y;
                Viewer.ScrollToVerticalOffset(Math.Max(0, y - 12));
            });
        }

        public void Reload() { Load(); }

        // ---- Shortcut recording ----

        void StartCapture()
        {
            capturing = true;
            presets.Visibility = Visibility.Collapsed;
            capturingPill.Visibility = Visibility.Visible;
            changeShortcut.Text = "Cancel";
            var pulse = new DoubleAnimation(1, 0.6, TimeSpan.FromMilliseconds(700)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
            capturingPill.BeginAnimation(OpacityProperty, pulse);
            shortcutHint.Text = "Press the keys you want to use, all at once. Press Esc to keep the one you have now.";
            shortcutHint.Foreground = K.B(K.Text);
            app.CaptureShortcut(delegate(int vk, int mods)
            {
                if (!capturing) return;
                capturing = false;
                string problem = KeyboardHook.Problem(vk, mods);
                if (vk >= 0 && problem == null)
                {
                    shortcutVk = vk;
                    shortcutMods = mods;
                    Changed();
                }
                ShowShortcut(problem);
            });
        }

        public void StopCapture()
        {
            if (!capturing) return;
            capturing = false;
            app.CancelCapture();
            ShowShortcut(null);
        }

        void ShowShortcut(string problem)
        {
            capturingPill.BeginAnimation(OpacityProperty, null);
            capturingPill.Opacity = 1;
            capturingPill.Visibility = Visibility.Collapsed;
            presets.Visibility = Visibility.Visible;
            changeShortcut.Text = "Change";
            string id = shortcutVk + ":" + shortcutMods;
            bool known = false;
            foreach (var c in Options.Shortcuts) if (c.Id == id) known = true;
            presets.Value = known ? id : "custom";
            if (!known) presets.Text = KeyboardHook.Describe(shortcutVk, shortcutMods);
            if (problem != null)
            {
                shortcutHint.Text = problem;
                shortcutHint.Foreground = K.B(K.Danger);
            }
            else
            {
                shortcutHint.Text = KeyboardHook.IsModifier(shortcutVk) && shortcutMods == 0
                    ? "Tap it to start and tap it again to stop. Pick a preset or click Change."
                    : "Pick a preset, or click Change and press your own keys.";
                shortcutHint.Foreground = K.B(K.Muted);
            }
        }

        // ---- Loading and saving ----

        void Hints()
        {
            modeHint.Text = mode.Selected.About;
            outputHint.Text = output.Selected.About;
            bubbleHint.Text = bubble.Selected.About;
            speechHint.Text = speech.Selected.About;
            cleanupHint.Text = cleanup.Selected.About;
            languageHint.Text = language.Selected.About;
            keepHint.Text = keep.Selected.About;
            styleHint.Text = style.Selected.About;
        }

        bool HasNonRawAppStyle()
        {
            if (app.Settings.AppStyles == null) return false;
            foreach (var kv in app.Settings.AppStyles)
                if (!string.Equals(kv.Value, "raw", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        void Usage()
        {
            if (engineMode == "offline")
            {
                usage.Text = "";
                usage.Visibility = Visibility.Collapsed;
                return;
            }
            usage.Visibility = Visibility.Visible;
            int a = Groq.Remaining(speech.Value);
            int b = Groq.Remaining(cleanup.Value);
            if (a < 0 && b < 0)
                usage.Text = "After your first yap, this line shows how many recordings and cleanups your key has left today.";
            else
                usage.Text = "Left on your key today: " +
                    (a >= 0 ? a.ToString("N0") + " recordings" : "") +
                    (a >= 0 && b >= 0 ? " and " : "") +
                    (b >= 0 ? b.ToString("N0") + " cleanups" : "") + ". Groq resets these every day.";
        }

        void Load()
        {
            loading = true;
            var s = app.Settings;
            engineMode = (s.LocalOnly || s.SpeechModel == ParakeetStt.ModelId) ? "offline" : s.AutoFallback ? "hybrid" : "cloud";

            key.Text = s.ApiKey;
            shortcutVk = s.ShortcutVk;
            shortcutMods = s.ShortcutMods;
            ShowShortcut(null);
            mode.Value = s.Mode;
            output.Value = s.Output;
            bubble.Value = s.Bubble;
            speech.Value = s.SpeechModel == ParakeetStt.ModelId ? Groq.CloudSpeechModels[0].Id : s.SpeechModel;
            cleanup.Value = string.IsNullOrEmpty(s.CleanupModel) ? Groq.CleanupModels[0].Id : s.CleanupModel;
            language.Value = s.Language;
            keep.Value = s.KeepAudioDays.ToString();
            style.Value = s.Style;
            liveWords.IsOn = string.Equals(s.LiveWords, "bubble", StringComparison.OrdinalIgnoreCase);
            sounds.IsOn = s.Sounds;

            RefreshEngineUi();
            RefreshOfflineVisibility();
            RefreshAboutText();
            RebuildAppStyles();
            RefreshUpdateNotice();
            RefreshLocalUi();
            micDetector.Reload();
            RebuildMicList();
            RefreshAddMicChoices();
            RefreshSpotButton();
            RebuildWordList();
            fixes.Text = app.Words.FixesText;
            UpdateFixesSummary();
            if (!StoreApp.IsPackaged)
                try { startup.IsOn = Store.StartsWithWindows; } catch (Exception) { }
            Status(string.IsNullOrEmpty(s.ApiKey) ? "Your key gets encrypted and stays on this PC." : "", K.Muted);
            Hints();
            Usage();
            loading = false;
        }

        void Changed()
        {
            if (loading) return;
            saveTimer.Stop();
            saveTimer.Start();
        }

        void Save()
        {
            var s = app.Settings;
            bool keyChanged = s.ApiKey != key.Text.Trim();
            int prevKeepDays = s.KeepAudioDays;
            bool shortcutChanged = s.ShortcutVk != shortcutVk || s.ShortcutMods != shortcutMods || s.Mode != mode.Value;
            s.ApiKey = key.Text;
            s.ShortcutVk = shortcutVk;
            s.ShortcutMods = shortcutMods;
            s.Mode = mode.Value;
            s.Output = output.Value;
            s.Bubble = bubble.Value;
            s.SpeechModel = engineMode == "offline" ? ParakeetStt.ModelId : speech.Value;
            s.CleanupModel = cleanup.Value;
            s.Language = language.Value;
            int days;
            if (int.TryParse(keep.Value, out days)) s.KeepAudioDays = days;
            s.Style = style.Value;
            s.LiveWords = liveWords.IsOn ? "bubble" : "off";
            s.LocalOnly = engineMode == "offline";
            s.AutoFallback = engineMode == "hybrid";
            s.Sounds = sounds.IsOn;
            app.ApplySettings();
            SaveWords();
            if (s.KeepAudioDays != prevKeepDays) app.PruneAudio();
            if (keyChanged)
            {
                Status(string.IsNullOrEmpty(s.ApiKey) ? "Your key was removed." : "Saved. Press Test to make sure Groq accepts it.", K.Muted);
                RefreshEngineUi();
            }
            Usage();
            if (shortcutChanged && app.History.Count == 0) app.RefreshHistory();
        }

        void RebuildWordList()
        {
            wordChips.Children.Clear();
            foreach (string word in app.Words.Words)
            {
                string w = word;
                var chip = new Border
                {
                    Background = K.B(K.Surface2),
                    BorderBrush = K.B(K.Line),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(9),
                    Padding = new Thickness(10, 4, 8, 5),
                    Margin = new Thickness(0, 0, 6, 6),
                };
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(K.T(w, 13, K.Text, FontWeights.Normal));
                var x = K.T("\u00D7", 14, K.Muted, FontWeights.SemiBold);
                x.Margin = new Thickness(8, -1, 0, 0);
                x.Cursor = Cursors.Hand;
                x.ToolTip = "Remove " + w;
                x.MouseEnter += delegate { x.Foreground = K.B(K.Danger); };
                x.MouseLeave += delegate { x.Foreground = K.B(K.Muted); };
                x.MouseLeftButtonUp += delegate
                {
                    if (!app.Words.RemoveWord(w)) return;
                    try { app.Words.Save(); }
                    catch (Exception e) { Store.Log("Couldn't save the dictionary: " + e.Message); WordsStatus("Couldn't save your dictionary: " + e.Message, K.Danger); return; }
                    RebuildWordList();
                    WordsStatus("", K.Muted);
                };
                row.Children.Add(x);
                chip.Child = row;
                wordChips.Children.Add(chip);
            }
            bool any = app.Words.Words.Count > 0;
            wordChips.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
            emptyWords.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        }

        void AddWordFromInput()
        {
            string raw = (wordInput.Text ?? "").Trim();
            if (raw.Length == 0) return;
            if (!app.Words.AddWord(raw))
            {
                WordsStatus("That word is already in your dictionary.", K.Muted);
                return;
            }
            wordInput.Text = "";
            try { app.Words.Save(); }
            catch (Exception e) { Store.Log("Couldn't save the dictionary: " + e.Message); WordsStatus("Couldn't save your dictionary: " + e.Message, K.Danger); return; }
            RebuildWordList();
            WordsStatus("", K.Muted);
        }

        void UpdateFixesSummary()
        {
            int n = app.Words.Fixes.Count;
            fixesSummary.Text = n == 0 ? "Swap wrong spellings and import or export words." : n + (n == 1 ? " fix active." : " fixes active.");
        }

        void SaveWords()
        {
            if (fixes.Text == app.Words.FixesText) return;
            app.Words.SetFixes(fixes.Text);
            UpdateFixesSummary();
            try { app.Words.Save(); }
            catch (Exception e) { Store.Log("Couldn't save the dictionary: " + e.Message); WordsStatus("Couldn't save your dictionary: " + e.Message, K.Danger); }
        }

        void WordsStatus(string text, Color color)
        {
            wordsStatus.Text = text;
            wordsStatus.Foreground = K.B(color);
            wordsStatus.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        void ExportWords()
        {
            saveTimer.Stop();
            Save();
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                FileName = "yappity-dictionary.txt",
                DefaultExt = ".txt",
                Filter = "Text files (*.txt)|*.txt"
            };
            if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
            try
            {
                app.Words.Export(dlg.FileName);
                WordsStatus("Saved. Import that .txt file on your other PC to bring your words along.", K.Success);
            }
            catch (Exception e) { WordsStatus("Couldn't save it there: " + e.Message, K.Danger); }
        }

        void ImportWords()
        {
            saveTimer.Stop();
            Save();
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                DefaultExt = ".txt",
                Filter = "Text files (*.txt)|*.txt"
            };
            if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
            try
            {
                string result = app.Words.Import(dlg.FileName);
                app.Words.Save();
                RebuildWordList();
                WordsStatus(result, K.Success);
            }
            catch (FormatException e) { WordsStatus(e.Message, K.Danger); }
            catch (Exception e) { WordsStatus("Couldn't read that file: " + e.Message, K.Danger); }
        }

        public void FlushSave()
        {
            if (saveTimer.IsEnabled) { saveTimer.Stop(); Save(); }
        }

        sealed class ModelRow
        {
            public readonly string Id;
            public readonly Grid Root = new Grid { Margin = new Thickness(16, 12, 14, 12) };
            public readonly TextBlock Title;
            public readonly Border RecBadge, StateBadge;
            public readonly TextBlock StateBadgeText;
            public readonly TextBlock Info = K.Wrap("", 12.5, K.Muted);
            public readonly StackPanel ProgressBox = new StackPanel { Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
            public readonly Border ProgressTrack = new Border { Height = 6, CornerRadius = new CornerRadius(3), Background = K.B(K.Track), ClipToBounds = true };
            public readonly ColumnDefinition FillCol = new ColumnDefinition { Width = new GridLength(0, GridUnitType.Star) };
            public readonly ColumnDefinition RestCol = new ColumnDefinition { Width = new GridLength(100, GridUnitType.Star) };
            public readonly Border FillBar = new Border { CornerRadius = new CornerRadius(3), Background = K.B(K.Accent) };
            public readonly TextBlock ProgressText = K.Wrap("", 12, K.Muted);
            public readonly PillButton PrimaryBtn = new PillButton("Install", false);
            public readonly PillButton RemoveBtn = new PillButton("Remove", false);

            public ModelRow(string id, string title, bool recommended)
            {
                Id = id;
                Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                Title = K.T(title, 14, K.Text, FontWeights.Medium);
                titleRow.Children.Add(Title);

                RecBadge = new Border { Background = K.B(K.AccentSoft), CornerRadius = new CornerRadius(6), Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                RecBadge.Child = K.T("Recommended", 11, K.Accent, FontWeights.SemiBold);
                RecBadge.Visibility = recommended ? Visibility.Visible : Visibility.Collapsed;
                titleRow.Children.Add(RecBadge);

                StateBadgeText = K.T("Installed", 11, K.Success, FontWeights.SemiBold);
                StateBadge = new Border { Background = K.B(K.Alpha(K.Success, 36)), CornerRadius = new CornerRadius(6), Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
                StateBadge.Child = StateBadgeText;
                titleRow.Children.Add(StateBadge);
                left.Children.Add(titleRow);

                Info.Margin = new Thickness(0, 3, 0, 0);
                left.Children.Add(Info);

                var barGrid = new Grid();
                barGrid.ColumnDefinitions.Add(FillCol);
                barGrid.ColumnDefinitions.Add(RestCol);
                barGrid.Children.Add(FillBar);
                ProgressTrack.Child = barGrid;
                ProgressBox.Children.Add(ProgressTrack);
                ProgressText.Margin = new Thickness(0, 5, 0, 0);
                ProgressBox.Children.Add(ProgressText);
                left.Children.Add(ProgressBox);

                var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0) };
                RemoveBtn.Margin = new Thickness(8, 0, 0, 0);
                actions.Children.Add(PrimaryBtn);
                actions.Children.Add(RemoveBtn);
                Grid.SetColumn(actions, 1);

                Root.Children.Add(left);
                Root.Children.Add(actions);
            }

            public void SetProgress(int pct, string msg, Color color)
            {
                int clamped = Math.Max(0, Math.Min(100, pct));
                FillCol.Width = new GridLength(clamped, GridUnitType.Star);
                RestCol.Width = new GridLength(100 - clamped, GridUnitType.Star);
                ProgressTrack.Visibility = clamped > 0 ? Visibility.Visible : Visibility.Collapsed;
                ProgressText.Margin = new Thickness(0, clamped > 0 ? 5 : 0, 0, 0);
                ProgressText.Text = msg ?? "";
                ProgressText.Foreground = K.B(color);
                ProgressBox.Visibility = string.IsNullOrEmpty(msg) && clamped == 0 ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        ModelRow RowFor(string id)
        {
            if (id == ParakeetStt.ModelId) return parakeetRow;
            if (id == "tiny") return tinyRow;
            if (id == "small") return smallRow;
            return null;
        }

        void WireParakeetRow()
        {
            parakeetRow.PrimaryBtn.Click += delegate
            {
                if (downloadingId == ParakeetStt.ModelId && localCts != null)
                {
                    if ((DateTime.UtcNow - downloadStartedUtc).TotalMilliseconds < 500) return;
                    localCts.Cancel();
                    return;
                }
                if (!ParakeetStt.IsDownloaded())
                    StartLocalDownload(ParakeetStt.ModelId);
            };
            parakeetRow.RemoveBtn.Click += async delegate
            {
                if (!ParakeetStt.IsDownloaded()) return;
                if (app.IsBusyOrRecording || localModelBusy)
                {
                    parakeetRow.SetProgress(0, "Finish recording before removing Parakeet.", K.Muted);
                    return;
                }
                localModelBusy = true;
                RefreshLocalUi();
                long freed;
                try
                {
                    freed = await System.Threading.Tasks.Task.Run(delegate { return ParakeetStt.DeleteModel(); });
                }
                catch (Exception e)
                {
                    localModelBusy = false;
                    RefreshLocalUi();
                    parakeetRow.SetProgress(0, e.Message, K.Danger);
                    return;
                }
                localModelBusy = false;
                app.ApplySettings(false);
                RefreshEngineUi();
                RefreshOfflineVisibility();
                RefreshLocalUi();
                parakeetRow.SetProgress(0, "Parakeet removed" + (freed > 0 ? " (freed " + LocalStt.FormatSize(freed) + ")." : "."), K.Muted);
            };
        }

        void OnAppStateChanged()
        {
            Dispatcher.BeginInvoke((Action)delegate { RefreshLocalUi(); });
        }

        public void DetachEvents()
        {
            app.StateChanged -= OnAppStateChanged;
        }

        void WireModelRow(ModelRow row)
        {
            row.PrimaryBtn.Click += async delegate
            {
                if (downloadingId == row.Id && localCts != null)
                {
                    if ((DateTime.UtcNow - downloadStartedUtc).TotalMilliseconds < 500) return;
                    localCts.Cancel();
                    return;
                }
                if (LocalStt.IsDownloaded(row.Id))
                {
                    if (app.IsBusyOrRecording || localModelBusy)
                    {
                        SetLocalStatus("Finish recording before changing live words.", K.Muted);
                        return;
                    }
                    if (app.Settings.LocalModel == row.Id)
                    {
                        app.Settings.LocalModel = "";
                        liveWords.IsOn = false;
                        app.Settings.LiveWords = "off";
                        app.ApplySettings(false);
                        localModelBusy = true;
                        RefreshLocalUi();
                        try
                        {
                            await System.Threading.Tasks.Task.Run(delegate { LocalStt.Unload(); Native.TrimMemory(); });
                        }
                        finally
                        {
                            localModelBusy = false;
                            RefreshLocalUi();
                        }
                    }
                    else
                    {
                        app.Settings.LocalModel = row.Id;
                        liveWords.IsOn = true;
                        app.Settings.LiveWords = "bubble";
                        var ignored = System.Threading.Tasks.Task.Run(delegate { LocalStt.CancelPendingUnload(); });
                        app.ApplySettings();
                        RefreshLocalUi();
                    }
                }
                else
                {
                    StartLocalDownload(row.Id);
                }
            };
            row.RemoveBtn.Click += async delegate
            {
                if (!LocalStt.IsDownloaded(row.Id)) return;
                if (app.IsBusyOrRecording || localModelBusy)
                {
                    SetLocalStatus("Finish recording before removing live words.", K.Muted);
                    return;
                }
                localModelBusy = true;
                RefreshLocalUi();
                long freed;
                try
                {
                    freed = await System.Threading.Tasks.Task.Run(delegate { return LocalStt.DeleteModel(row.Id); });
                }
                catch (Exception e)
                {
                    localModelBusy = false;
                    RefreshLocalUi();
                    SetLocalStatus(e.Message, K.Danger);
                    return;
                }
                localModelBusy = false;
                if (app.Settings.LocalModel == row.Id)
                {
                    string other = row.Id == "tiny" ? "small" : "tiny";
                    app.Settings.LocalModel = LocalStt.IsDownloaded(other) ? other : "";
                    if (app.Settings.LocalModel.Length == 0)
                    {
                        liveWords.IsOn = false;
                        app.Settings.LiveWords = "off";
                    }
                }
                app.ApplySettings(false);
                var trimIgnored = System.Threading.Tasks.Task.Run(delegate { Native.TrimMemory(); });
                RefreshLocalUi();
                string label = row.Id == "tiny" ? "Fast live words" : "Accurate live words";
                SetLocalStatus(label + " removed" + (freed > 0 ? " (freed " + LocalStt.FormatSize(freed) + ")." : "."), K.Muted);
            };
        }

        void SetLocalStatus(string msg, Color color)
        {
            localStatus.Text = msg ?? "";
            localStatus.Foreground = K.B(color);
            localStatus.Visibility = string.IsNullOrEmpty(msg) ? Visibility.Collapsed : Visibility.Visible;
        }

        public void CancelLocalDownload()
        {
            if (localCts != null) { localCts.Cancel(); localCts = null; }
            downloadingId = null;
        }

        void RefreshLocalUi()
        {
            bool anyInstalled = LocalStt.IsDownloaded("tiny") || LocalStt.IsDownloaded("small");
            bool liveDownloading = localCts != null && (downloadingId == "tiny" || downloadingId == "small");
            liveModelsPanel.Visibility = (liveWords.IsOn || anyInstalled || liveDownloading) ? Visibility.Visible : Visibility.Collapsed;

            RefreshParakeetRow();
            RefreshModelRow(tinyRow, anyInstalled);
            RefreshModelRow(smallRow, anyInstalled);
        }

        void RefreshParakeetRow()
        {
            bool downloading = downloadingId == ParakeetStt.ModelId && localCts != null;
            bool otherDownloading = localCts != null && downloadingId != ParakeetStt.ModelId;
            bool ready = ParakeetStt.IsDownloaded();
            bool sttBusy = app.IsBusyOrRecording || localModelBusy;

            if (ready)
            {
                string disk = LocalStt.FormatSize(ParakeetStt.InstalledBytes());
                parakeetRow.Info.Text = disk + " on this PC \u00B7 English only";
                parakeetRow.StateBadgeText.Text = "Ready";
                parakeetRow.StateBadge.Visibility = Visibility.Visible;
            }
            else
            {
                string dl = LocalStt.FormatSize(ParakeetStt.DownloadBytes());
                parakeetRow.Info.Text = "One-time " + dl + " download \u00B7 English only";
                parakeetRow.StateBadge.Visibility = Visibility.Collapsed;
            }

            if (!downloading) parakeetRow.SetProgress(0, null, K.Muted);

            if (downloading)
            {
                parakeetRow.PrimaryBtn.Primary = false;
                parakeetRow.PrimaryBtn.Text = "Cancel";
                parakeetRow.PrimaryBtn.IsEnabled = true;
                parakeetRow.PrimaryBtn.Visibility = Visibility.Visible;
                parakeetRow.RemoveBtn.Visibility = Visibility.Collapsed;
            }
            else if (ready)
            {
                parakeetRow.PrimaryBtn.Visibility = Visibility.Collapsed;
                parakeetRow.RemoveBtn.Text = "Remove";
                parakeetRow.RemoveBtn.IsEnabled = !otherDownloading && !sttBusy;
                parakeetRow.RemoveBtn.Visibility = Visibility.Visible;
            }
            else
            {
                parakeetRow.PrimaryBtn.Primary = true;
                parakeetRow.PrimaryBtn.Text = "Download (" + LocalStt.FormatSize(ParakeetStt.DownloadBytes()) + ")";
                parakeetRow.PrimaryBtn.IsEnabled = !otherDownloading;
                parakeetRow.PrimaryBtn.Visibility = Visibility.Visible;
                parakeetRow.RemoveBtn.Visibility = Visibility.Collapsed;
            }
        }

        void RefreshModelRow(ModelRow row, bool anyInstalled)
        {
            bool downloading = downloadingId == row.Id && localCts != null;
            bool otherDownloading = localCts != null && downloadingId != row.Id;
            bool ready = LocalStt.IsDownloaded(row.Id);
            bool active = ready && app.Settings.LocalModel == row.Id;
            bool sttBusy = app.IsBusyOrRecording || localModelBusy;
            string lead = row.Id == "tiny" ? "Quick live words as you talk" : "More accurate live words, uses more disk space";

            if (ready)
            {
                string disk = LocalStt.FormatSize(LocalStt.InstalledBytes(row.Id));
                row.Info.Text = lead + " \u00B7 " + disk + " on disk";
                row.StateBadgeText.Text = active ? "Active" : "Installed";
                row.StateBadge.Visibility = Visibility.Visible;
            }
            else
            {
                string dl = LocalStt.FormatSize(LocalStt.DownloadBytes(row.Id));
                row.Info.Text = lead + " \u00B7 " + dl + " download";
                row.StateBadge.Visibility = Visibility.Collapsed;
            }

            if (!downloading) row.SetProgress(0, null, K.Muted);

            if (downloading)
            {
                row.PrimaryBtn.Primary = false;
                row.PrimaryBtn.Text = "Cancel";
                row.PrimaryBtn.IsEnabled = true;
                row.RemoveBtn.Visibility = Visibility.Collapsed;
            }
            else if (ready)
            {
                row.PrimaryBtn.Primary = false;
                row.PrimaryBtn.Text = active ? "Turn off" : "Use";
                row.PrimaryBtn.IsEnabled = !otherDownloading && !sttBusy;
                row.RemoveBtn.Text = "Remove";
                row.RemoveBtn.IsEnabled = !otherDownloading && !sttBusy;
                row.RemoveBtn.Visibility = Visibility.Visible;
            }
            else
            {
                row.PrimaryBtn.Primary = row.Id == "tiny" && !anyInstalled;
                row.PrimaryBtn.Text = "Download";
                row.PrimaryBtn.IsEnabled = !otherDownloading;
                row.RemoveBtn.Visibility = Visibility.Collapsed;
            }
        }

        async void StartLocalDownload(string id)
        {
            if (localCts != null) { localCts.Cancel(); }
            var cts = new CancellationTokenSource();
            localCts = cts;
            downloadingId = id;
            downloadStartedUtc = DateTime.UtcNow;
            SetLocalStatus("", K.Muted);
            var row = RowFor(id);
            RefreshLocalUi();
            if (row != null) row.SetProgress(2, "Starting download...", K.Muted);
            try
            {
                int lastPct = -1;
                string lastMsg = null;
                long lastUiTick = 0;
                Action<string, int> reportProgress = delegate(string msg, int pct)
                {
                    long now = Stopwatch.GetTimestamp();
                    bool phaseChanged = msg != null && lastMsg != null && !msg.StartsWith("Downloading ", StringComparison.Ordinal);
                    if (!phaseChanged && pct == lastPct && (now - lastUiTick) < (Stopwatch.Frequency / 10)) return;
                    lastPct = pct;
                    lastMsg = msg;
                    lastUiTick = now;
                    Dispatcher.BeginInvoke((Action)delegate
                    {
                        if (localCts == cts && row != null) row.SetProgress(pct, msg, K.Muted);
                    });
                };
                if (id == ParakeetStt.ModelId)
                {
                    await ParakeetStt.EnsureDownloaded(reportProgress, cts.Token);
                    if (localCts == cts)
                    {
                        localCts = null;
                        downloadingId = null;
                        if (row != null) row.SetProgress(0, null, K.Muted);
                        RefreshEngineUi();
                        RefreshLocalUi();
                        parakeetRow.SetProgress(0, "Parakeet is installed and ready.", K.Success);
                    }
                    return;
                }
                await LocalStt.EnsureDownloaded(id, reportProgress, cts.Token);
                if (localCts == cts)
                {
                    localCts = null;
                    downloadingId = null;
                    saveTimer.Stop();
                    app.Settings.LocalModel = id;
                    app.Settings.LiveWords = liveWords.IsOn ? "bubble" : "off";
                    app.ApplySettings();
                    if (row != null) row.SetProgress(0, null, K.Muted);
                    RefreshLocalUi();
                    if (liveWords.IsOn)
                    {
                        var warmTask = LocalStt.WarmUpAsync(id, delegate { return app.Settings.LocalModel == id; });
                        RefreshLocalUi();
                        SetLocalStatus("Live words downloaded and loading...", K.Muted);
                        var ignored = warmTask.ContinueWith(delegate
                        {
                            Dispatcher.BeginInvoke((Action)delegate
                            {
                                RefreshLocalUi();
                                if (LocalStt.IsDownloaded(id) && app.Settings.LocalModel == id)
                                    SetLocalStatus("Live words ready.", K.Success);
                                app.ScheduleTrimPublic();
                            });
                        });
                    }
                    else
                    {
                        SetLocalStatus("Live words downloaded.", K.Success);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                if (localCts == cts)
                {
                    localCts = null;
                    downloadingId = null;
                    if (row != null) row.SetProgress(0, null, K.Muted);
                    RefreshLocalUi();
                    if (id == ParakeetStt.ModelId) parakeetRow.SetProgress(0, "Download cancelled.", K.Muted);
                    else SetLocalStatus("Download cancelled.", K.Muted);
                }
            }
            catch (Exception e)
            {
                if (localCts == cts)
                {
                    localCts = null;
                    downloadingId = null;
                    RefreshLocalUi();
                    if (row != null) row.SetProgress(0, "Couldn't download: " + e.Message, K.Danger);
                }
            }
        }

        void RefreshSpotButton()
        {
            bool hasSpots = app.Settings.BubbleSpots != null && app.Settings.BubbleSpots.Count > 0;
            resetSpot.Visibility = hasSpots ? Visibility.Visible : Visibility.Collapsed;
        }

        void RefreshAddMicChoices()
        {
            var connected = Recorder.ListDevices();
            var list = new List<Choice>();
            foreach (var d in connected)
            {
                bool already = false;
                foreach (string m in app.Settings.MicPriority)
                    if (string.Equals(m, d.Name, StringComparison.OrdinalIgnoreCase)) { already = true; break; }
                if (!already) list.Add(new Choice(d.Name, d.Name, ""));
            }
            if (list.Count == 0) list.Add(new Choice("", "No other mics connected", ""));
            addMic.SetChoices(list.ToArray());
            addMic.Value = "";
            addMic.Text = "Add backup mic";
        }

        void RebuildMicList()
        {
            micList.Children.Clear();
            var connected = Recorder.ListDevices();
            var liveNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in connected) liveNames.Add(d.Name);

            var list = app.Settings.MicPriority;
            for (int i = 0; i < list.Count; i++)
            {
                int idx = i;
                string name = list[i];
                bool online = liveNames.Contains(name);
                var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var title = K.T((i + 1) + ". " + name + (online ? "" : " (not connected)"), 13, online ? K.Text : K.Muted, FontWeights.Normal);
                title.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(title);

                var btns = new StackPanel { Orientation = Orientation.Horizontal };
                if (i > 0) btns.Children.Add(MicStep("\u2191", "Move up", delegate { MoveMic(idx, -1); }));
                if (i + 1 < list.Count) btns.Children.Add(MicStep("\u2193", "Move down", delegate { MoveMic(idx, 1); }));
                btns.Children.Add(MicStep("\u00D7", "Remove", delegate
                {
                    app.Settings.MicPriority.RemoveAt(idx);
                    Store.SaveSettings(app.Settings);
                    micDetector.RefreshSelection();
                    RebuildMicList();
                    RefreshAddMicChoices();
                }));
                Grid.SetColumn(btns, 1);
                row.Children.Add(btns);
                micList.Children.Add(row);
            }
            if (list.Count == 0)
            {
                var fallback = K.T("1. System default (follows Windows)", 13, K.Muted, FontWeights.Normal);
                fallback.Margin = new Thickness(0, 2, 0, 0);
                micList.Children.Add(fallback);
            }
        }

        void MoveMic(int index, int delta)
        {
            var list = app.Settings.MicPriority;
            int target = index + delta;
            if (target < 0 || target >= list.Count) return;
            string item = list[index];
            list[index] = list[target];
            list[target] = item;
            Store.SaveSettings(app.Settings);
            micDetector.RefreshSelection();
            RebuildMicList();
        }

        static TextBlock MicStep(string glyph, string tip, Action click)
        {
            var t = K.T(glyph, 13.5, K.Muted, FontWeights.SemiBold);
            t.Margin = new Thickness(8, 0, 2, 0);
            t.Cursor = Cursors.Hand;
            t.ToolTip = tip;
            t.MouseEnter += delegate { t.Foreground = K.B(K.Text); };
            t.MouseLeave += delegate { t.Foreground = K.B(K.Muted); };
            t.MouseLeftButtonUp += delegate { click(); };
            return t;
        }

        void RefreshAppPicker()
        {
            var recent = app.RecentApps();
            var list = new List<Choice>();
            var rules = app.Settings.AppStyles;
            foreach (string exe in recent)
            {
                if (rules != null && rules.ContainsKey(exe)) continue;
                list.Add(new Choice(exe, exe, ""));
            }
            if (list.Count == 0)
            {
                appPicker.SetChoices(new Choice[0]);
                appPicker.Value = "";
                appPicker.Text = "Open an app first";
                appPicker.IsEnabled = false;
                addAppStyle.IsEnabled = false;
            }
            else
            {
                appPicker.SetChoices(list.ToArray());
                bool keep = !string.IsNullOrEmpty(appPicker.Value) &&
                    list.Exists(delegate(Choice c) { return string.Equals(c.Id, appPicker.Value, StringComparison.OrdinalIgnoreCase); });
                if (!keep) appPicker.Value = list[0].Id;
                appPicker.IsEnabled = true;
                addAppStyle.IsEnabled = true;
            }
        }

        void RebuildAppStyles()
        {
            appStyleRows.Children.Clear();
            var rules = app.Settings.AppStyles;
            if (rules == null || rules.Count == 0)
            {
                appStyleRows.Children.Add(emptyAppStyles);
                RefreshAppPicker();
                return;
            }

            var keys = new List<string>(rules.Keys);
            keys.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (string exe in keys)
            {
                string appExe = exe;
                var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var label = K.T(appExe, 13.5, K.Text, FontWeights.Medium);
                label.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(label);

                var rowStyle = new Picker();
                rowStyle.SetChoices(Options.Styles);
                rowStyle.Value = rules[appExe];
                rowStyle.Changed += delegate
                {
                    if (app.Settings.AppStyles != null)
                        app.Settings.AppStyles[appExe] = rowStyle.Value;
                    app.ApplySettings();
                    RefreshOfflineVisibility();
                };
                Grid.SetColumn(rowStyle, 1);
                row.Children.Add(rowStyle);

                var remove = K.T("\u00D7", 15, K.Muted, FontWeights.SemiBold);
                remove.Margin = new Thickness(10, 0, 2, 0);
                remove.VerticalAlignment = VerticalAlignment.Center;
                remove.Cursor = Cursors.Hand;
                remove.ToolTip = "Remove " + appExe;
                remove.MouseEnter += delegate { remove.Foreground = K.B(K.Danger); };
                remove.MouseLeave += delegate { remove.Foreground = K.B(K.Muted); };
                remove.MouseLeftButtonUp += delegate
                {
                    if (app.Settings.AppStyles == null || !app.Settings.AppStyles.Remove(appExe)) return;
                    app.ApplySettings();
                    RefreshOfflineVisibility();
                    RebuildAppStyles();
                };
                Grid.SetColumn(remove, 2);
                row.Children.Add(remove);
                appStyleRows.Children.Add(row);
            }
            RefreshAppPicker();
        }

        void AddAppStyle()
        {
            string exe = (appPicker.Value ?? "").Trim().ToLowerInvariant();
            if (exe.Length == 0) return;
            if (app.Settings.AppStyles == null)
                app.Settings.AppStyles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string chosen = string.IsNullOrEmpty(appStylePicker.Value) ? "clean" : appStylePicker.Value;
            app.Settings.AppStyles[exe] = chosen;
            app.ApplySettings();
            RefreshOfflineVisibility();
            RebuildAppStyles();
        }

        public void RefreshAboutLinks()
        {
            aboutLinks.Inlines.Clear();
            if (app.ShouldShowUpdateNotice())
            {
                var hl = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run("Yappity " + app.AvailableUpdate.Version + " is out"))
                {
                    Foreground = K.B(K.Accent),
                    TextDecorations = null,
                    Cursor = Cursors.Hand,
                };
                hl.Click += delegate { Updater.OpenStorePage(); };
                aboutLinks.Inlines.Add(hl);
            }
            if (!string.IsNullOrWhiteSpace(App.SUPPORT_URL))
            {
                if (aboutLinks.Inlines.Count > 0)
                    aboutLinks.Inlines.Add(new System.Windows.Documents.Run("  \u00B7  ") { Foreground = K.B(K.Muted) });
                var support = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run("Buy me a coffee on Ko-fi"))
                {
                    Foreground = K.B(K.Accent),
                    TextDecorations = null,
                    Cursor = Cursors.Hand,
                };
                support.Click += delegate { App.OpenUrl(App.SUPPORT_URL); };
                aboutLinks.Inlines.Add(support);
            }
            aboutLinks.Visibility = aboutLinks.Inlines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        static void Open(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch (Exception) { }
        }
    }
}
