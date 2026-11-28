using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Yappity
{
    // Shows connected microphones with live 20-segment level meters so the user
    // can talk, see which mic hears them, and pick it in one click.
    internal sealed class MicDetector : StackPanel
    {
        const int Segments = 20;
        const double Threshold = 0.14;
        const int MaxListenSeconds = 60;

        readonly App app;
        readonly PillButton listenBtn = new PillButton("Listen", true);
        readonly Ellipse pulseDot = new Ellipse
        {
            Width = 8,
            Height = 8,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        readonly StackPanel rowsPanel = new StackPanel { Margin = new Thickness(12, 0, 12, 12) };
        readonly DispatcherTimer tickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        readonly SolidColorBrush trackBrush, accentBrush, successBrush;

        readonly List<RowItem> rows = new List<RowItem>();
        readonly List<Recorder> activeRecorders = new List<Recorder>();
        readonly object recLock = new object();

        int micGen;
        bool listening;
        DateTime listenStartedUtc;
        string defaultMicName;

        internal sealed class TestMic
        {
            public readonly string Name;
            public readonly float Level;
            public readonly bool Picked;
            public readonly bool IsDefault;
            public readonly bool IsBest;
            public TestMic(string name, float level, bool picked, bool isDefault, bool isBest)
            {
                Name = name;
                Level = level;
                Picked = picked;
                IsDefault = isDefault;
                IsBest = isBest;
            }
        }

        sealed class RowItem
        {
            public string Value;
            public uint DeviceId;
            public bool IsDevice;
            public bool IsDefault;
            public bool IsMissing;

            public Border Card;
            public SolidColorBrush BgBrush;
            public SolidColorBrush BorderBrush;
            public Border Ring;
            public Ellipse Dot;
            public TextBlock NameText;
            public WrapPanel StatusRow;
            public Border BestTag;
            public StackPanel MeterStack;
            public TextBlock ErrorText;
            public Border[] Segs;
            public int[] SegState;

            public volatile float TargetLevel;
            public double ShownLevel;
            public float PeakLevel;
            public bool Hovered;
            public bool HearingNow;
            public bool IsBest;
            public bool OpenFailed;
            public bool HasColors;
            public Color LastBg;
            public Color LastBorder;
            public string LastStatusKey;
        }

        public MicDetector(App app)
        {
            this.app = app;
            trackBrush = K.B(K.Track);
            accentBrush = K.B(K.Accent);
            successBrush = K.B(K.Success);
            pulseDot.Fill = successBrush;

            var header = new Grid { Margin = new Thickness(16, 13, 14, 10) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(K.T("Which mic hears you?", 14, K.Text, FontWeights.Medium));
            var desc = K.Wrap("Talk, and the mic that hears you lights up. Click one to use it.", 12.5, K.Muted);
            desc.Margin = new Thickness(0, 3, 0, 0);
            left.Children.Add(desc);
            header.Children.Add(left);

            var right = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(16, 0, 0, 0),
            };
            right.Children.Add(pulseDot);
            right.Children.Add(listenBtn);
            Grid.SetColumn(right, 1);
            header.Children.Add(right);

            Children.Add(header);
            Children.Add(rowsPanel);

            listenBtn.Click += delegate
            {
                if (listening) Stop();
                else Start();
            };

            tickTimer.Tick += OnTick;
            Unloaded += delegate { Stop(); };

            Reload();
        }

        string CurrentPicked()
        {
            return app.Settings.MicPriority != null && app.Settings.MicPriority.Count > 0
                ? (app.Settings.MicPriority[0] ?? "").Trim()
                : "";
        }

        bool IsPicked(string value)
        {
            string current = CurrentPicked();
            if (value.Length == 0) return current.Length == 0;
            return current.Length > 0 && string.Equals(value, current, StringComparison.OrdinalIgnoreCase);
        }

        public void Reload()
        {
            Stop();
            List<MicDevice> devices = Recorder.ListDevices();
            defaultMicName = Recorder.DefaultDeviceName();
            RebuildRows(devices, defaultMicName, CurrentPicked());
        }

        void RebuildRows(List<MicDevice> devices, string defName, string picked)
        {
            rowsPanel.Children.Clear();
            rows.Clear();

            bool foundPicked = picked.Length == 0;
            foreach (var d in devices)
            {
                bool isDef = !string.IsNullOrEmpty(defName) &&
                    string.Equals(d.Name, defName, StringComparison.OrdinalIgnoreCase);
                if (!foundPicked && string.Equals(d.Name, picked, StringComparison.OrdinalIgnoreCase))
                    foundPicked = true;
                rows.Add(CreateRow(d.Name, d.Id, true, isDef, false));
            }

            if (!foundPicked && picked.Length > 0)
                rows.Add(CreateRow(picked, 0, false, false, true));

            rows.Add(CreateRow("", 0, false, false, false));

            for (int i = 0; i < rows.Count; i++)
            {
                RowItem row = rows[i];
                row.Card.Margin = new Thickness(0, 0, 0, i + 1 < rows.Count ? 6 : 0);
                rowsPanel.Children.Add(row.Card);
                ApplySelectionVisuals(row, picked, false);
            }
        }

        RowItem CreateRow(string value, uint deviceId, bool isDevice, bool isDefault, bool isMissing)
        {
            var row = new RowItem
            {
                Value = value,
                DeviceId = deviceId,
                IsDevice = isDevice,
                IsDefault = isDefault,
                IsMissing = isMissing,
                BgBrush = new SolidColorBrush(),
                BorderBrush = new SolidColorBrush(),
            };

            var card = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(16, 10, 14, 10),
                Background = row.BgBrush,
                BorderBrush = row.BorderBrush,
            };
            row.Card = card;

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var ring = new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(9),
                BorderThickness = new Thickness(1.6),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0),
                BorderBrush = trackBrush,
            };
            var dot = new Ellipse
            {
                Width = 9,
                Height = 9,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Fill = accentBrush,
                Visibility = Visibility.Collapsed,
            };
            ring.Child = dot;
            row.Ring = ring;
            row.Dot = dot;
            grid.Children.Add(ring);

            var center = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            string displayName;
            if (value.Length == 0) displayName = "Follow Windows default";
            else if (isMissing) displayName = App.PrettyMic(value) + " (not connected)";
            else displayName = App.PrettyMic(value);

            var nameText = K.T(displayName, 13.5, isMissing ? K.Muted : K.Text, FontWeights.Medium);
            nameText.TextTrimming = TextTrimming.CharacterEllipsis;
            row.NameText = nameText;
            center.Children.Add(nameText);

            var statusRow = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
            row.StatusRow = statusRow;
            center.Children.Add(statusRow);

            var bestTag = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 1, 6, 2),
                Background = K.B(K.Alpha(K.Success, K.Dark ? (byte)48 : (byte)32)),
                BorderBrush = K.B(K.Alpha(K.Success, 105)),
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Center,
            };
            bestTag.Child = K.T("Hears you best", 10.5, K.Success, FontWeights.SemiBold);
            row.BestTag = bestTag;

            Grid.SetColumn(center, 1);
            grid.Children.Add(center);

            if (isDevice)
            {
                var rightHost = new Grid { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
                var meterStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                row.Segs = new Border[Segments];
                row.SegState = new int[Segments];
                for (int i = 0; i < Segments; i++)
                {
                    var seg = new Border
                    {
                        Width = 5,
                        Height = 14,
                        CornerRadius = new CornerRadius(2.5),
                        Background = trackBrush,
                        Margin = new Thickness(i == 0 ? 0 : 3, 0, 0, 0),
                    };
                    row.Segs[i] = seg;
                    meterStack.Children.Add(seg);
                }
                row.MeterStack = meterStack;
                rightHost.Children.Add(meterStack);

                var errText = K.T("Can't open", 12, K.Muted, FontWeights.Normal);
                errText.VerticalAlignment = VerticalAlignment.Center;
                errText.HorizontalAlignment = HorizontalAlignment.Right;
                errText.Visibility = Visibility.Collapsed;
                row.ErrorText = errText;
                rightHost.Children.Add(errText);

                Grid.SetColumn(rightHost, 2);
                grid.Children.Add(rightHost);
            }

            card.Child = grid;

            if (!isMissing)
            {
                card.Cursor = Cursors.Hand;
                card.MouseEnter += delegate { row.Hovered = true; UpdateCardColors(row, CurrentPicked(), true); };
                card.MouseLeave += delegate { row.Hovered = false; UpdateCardColors(row, CurrentPicked(), true); };
                card.MouseLeftButtonUp += delegate { app.UseMic(row.Value); };
            }

            return row;
        }

        public void RefreshSelection()
        {
            string picked = CurrentPicked();
            if (!listening)
            {
                bool hasPicked = picked.Length == 0;
                bool hasMissingRow = false;
                foreach (var r in rows)
                {
                    if (r.IsMissing) hasMissingRow = true;
                    if (r.Value.Length > 0 && string.Equals(r.Value, picked, StringComparison.OrdinalIgnoreCase))
                        hasPicked = true;
                }
                if (!hasPicked || (hasMissingRow && !IsMissingRowPicked(picked)))
                {
                    RebuildRows(Recorder.ListDevices(), defaultMicName = Recorder.DefaultDeviceName(), picked);
                    return;
                }
            }

            foreach (var r in rows)
                ApplySelectionVisuals(r, picked, true);
        }

        bool IsMissingRowPicked(string picked)
        {
            foreach (var r in rows)
                if (r.IsMissing && picked.Length > 0 && string.Equals(r.Value, picked, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        void ApplySelectionVisuals(RowItem row, string picked, bool animate)
        {
            bool isPicked = row.Value.Length == 0
                ? picked.Length == 0
                : picked.Length > 0 && string.Equals(row.Value, picked, StringComparison.OrdinalIgnoreCase);

            row.Ring.BorderBrush = isPicked ? accentBrush : trackBrush;
            row.Dot.Visibility = isPicked ? Visibility.Visible : Visibility.Collapsed;
            UpdateStatusRow(row, isPicked);
            UpdateCardColors(row, picked, animate);
        }

        void UpdateStatusRow(RowItem row, bool isPicked)
        {
            string key = (isPicked ? "1" : "0") + "|" + (row.IsDefault ? "1" : "0") + "|" +
                (listening ? "1" : "0") + "|" + (row.HearingNow ? "1" : "0") + "|" + (row.IsBest ? "1" : "0");
            if (key == row.LastStatusKey) return;
            row.LastStatusKey = key;

            row.StatusRow.Children.Clear();
            int count = 0;

            if (isPicked)
            {
                AddStatusToken(row.StatusRow, "In use", K.Accent, FontWeights.SemiBold, ref count);
            }
            if (row.IsDefault)
            {
                AddStatusToken(row.StatusRow, "Windows default", K.Muted, FontWeights.Normal, ref count);
            }
            else if (row.Value.Length == 0 && !row.IsMissing)
            {
                string defText = !string.IsNullOrEmpty(defaultMicName)
                    ? "Currently " + App.PrettyMic(defaultMicName)
                    : "Follows your Windows setting";
                AddStatusToken(row.StatusRow, defText, K.Muted, FontWeights.Normal, ref count);
            }
            if (listening && row.HearingNow)
            {
                AddStatusToken(row.StatusRow, "Hears you", K.Success, FontWeights.SemiBold, ref count);
            }
            if (row.IsBest)
            {
                row.BestTag.Margin = new Thickness(count > 0 ? 6 : 0, 0, 0, 0);
                row.StatusRow.Children.Add(row.BestTag);
            }

            if (row.StatusRow.Children.Count > 0)
                row.StatusRow.Visibility = Visibility.Visible;
            else if (listening && row.IsDevice)
                row.StatusRow.Visibility = Visibility.Hidden;
            else
                row.StatusRow.Visibility = Visibility.Collapsed;
        }

        static void AddStatusToken(WrapPanel panel, string text, Color color, FontWeight weight, ref int count)
        {
            if (count > 0)
            {
                var sep = K.T(" \u00B7 ", 11.5, K.Muted, FontWeights.Normal);
                sep.VerticalAlignment = VerticalAlignment.Center;
                panel.Children.Add(sep);
            }
            var t = K.T(text, 11.5, color, weight);
            t.VerticalAlignment = VerticalAlignment.Center;
            panel.Children.Add(t);
            count++;
        }

        void UpdateCardColors(RowItem row, string picked, bool animate)
        {
            bool isPicked = row.Value.Length == 0
                ? picked.Length == 0
                : picked.Length > 0 && string.Equals(row.Value, picked, StringComparison.OrdinalIgnoreCase);

            Color bg;
            Color border;
            if (listening && row.HearingNow)
            {
                bg = K.Alpha(K.Success, K.Dark ? (byte)52 : (byte)34);
                border = K.Alpha(K.Success, K.Dark ? (byte)150 : (byte)130);
            }
            else if (isPicked)
            {
                bg = K.AccentSoft;
                border = K.Alpha(K.Accent, K.Dark ? (byte)130 : (byte)110);
            }
            else if (row.Hovered)
            {
                bg = K.Dark ? K.Hex(0x2B2B35) : K.Hex(0xEAEAF0);
                border = row.Value.Length == 0 ? K.Line : K.Alpha(K.Line, K.Dark ? (byte)210 : (byte)200);
            }
            else if (row.Value.Length == 0)
            {
                bg = Colors.Transparent;
                border = Colors.Transparent;
            }
            else
            {
                bg = K.Dark ? K.Surface2 : K.Hex(0xF6F6FA);
                border = K.Alpha(K.Line, K.Dark ? (byte)190 : (byte)180);
            }

            if (!row.HasColors || row.LastBg != bg)
            {
                row.LastBg = bg;
                if (animate && row.HasColors) K.ColorTo(row.BgBrush, bg, 180);
                else { row.BgBrush.BeginAnimation(SolidColorBrush.ColorProperty, null); row.BgBrush.Color = bg; }
            }
            if (!row.HasColors || row.LastBorder != border)
            {
                row.LastBorder = border;
                if (animate && row.HasColors) K.ColorTo(row.BorderBrush, border, 180);
                else { row.BorderBrush.BeginAnimation(SolidColorBrush.ColorProperty, null); row.BorderBrush.Color = border; }
            }
            row.HasColors = true;
        }

        public void Start()
        {
            Stop();
            int gen = Interlocked.Increment(ref micGen);
            List<MicDevice> devices = Recorder.ListDevices();
            defaultMicName = Recorder.DefaultDeviceName();
            string picked = CurrentPicked();
            RebuildRows(devices, defaultMicName, picked);

            if (devices.Count == 0) return;

            listening = true;
            listenStartedUtc = DateTime.UtcNow;
            listenBtn.Text = "Stop";
            pulseDot.Visibility = Visibility.Visible;
            var pulse = new DoubleAnimation(1.0, 0.25, TimeSpan.FromMilliseconds(650))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
            };
            pulseDot.BeginAnimation(OpacityProperty, pulse);

            foreach (var r in rows)
                UpdateStatusRow(r, IsPicked(r.Value));

            tickTimer.Start();

            foreach (var r in rows)
            {
                if (!r.IsDevice) continue;
                RowItem row = r;
                Task.Run(delegate
                {
                    if (gen != Thread.VolatileRead(ref micGen)) return;
                    var rec = new Recorder();
                    rec.KeepPcm = false;
                    rec.LevelChanged = delegate(float lvl)
                    {
                        if (gen != Thread.VolatileRead(ref micGen)) return;
                        row.TargetLevel = lvl;
                    };
                    try
                    {
                        rec.Start(row.DeviceId);
                        lock (recLock)
                        {
                            if (gen != Thread.VolatileRead(ref micGen))
                            {
                                try { if (rec.IsRecording) rec.Stop(); } catch (Exception) { }
                                return;
                            }
                            activeRecorders.Add(rec);
                        }
                    }
                    catch (Exception)
                    {
                        try { if (rec.IsRecording) rec.Stop(); } catch (Exception) { }
                        Dispatcher.BeginInvoke((Action)delegate
                        {
                            if (gen != micGen || !listening) return;
                            row.OpenFailed = true;
                            if (row.MeterStack != null) row.MeterStack.Visibility = Visibility.Collapsed;
                            if (row.ErrorText != null) row.ErrorText.Visibility = Visibility.Visible;
                        });
                    }
                });
            }
        }

        public void Stop()
        {
            Interlocked.Increment(ref micGen);
            tickTimer.Stop();

            bool wasListening = listening;
            listening = false;

            pulseDot.BeginAnimation(OpacityProperty, null);
            pulseDot.Opacity = 1;
            pulseDot.Visibility = Visibility.Collapsed;
            listenBtn.Text = "Listen";

            List<Recorder> toStop;
            lock (recLock)
            {
                toStop = new List<Recorder>(activeRecorders);
                activeRecorders.Clear();
            }
            if (toStop.Count > 0)
            {
                Task.Run(delegate
                {
                    foreach (var r in toStop)
                    {
                        try { if (r.IsRecording) r.Stop(); } catch (Exception) { }
                    }
                });
            }

            if (wasListening)
            {
                string picked = CurrentPicked();
                foreach (var r in rows)
                {
                    r.TargetLevel = 0;
                    r.ShownLevel = 0;
                    r.HearingNow = false;
                    RenderMeter(r, 0, false);
                    UpdateStatusRow(r, r.Value.Length == 0 ? picked.Length == 0 : string.Equals(r.Value, picked, StringComparison.OrdinalIgnoreCase));
                    UpdateCardColors(r, picked, true);
                }
            }
        }

        void OnTick(object sender, EventArgs e)
        {
            if (!listening) return;
            if ((DateTime.UtcNow - listenStartedUtc).TotalSeconds >= MaxListenSeconds)
            {
                Stop();
                return;
            }

            string picked = CurrentPicked();
            RowItem bestRow = null;
            float bestPeak = 0;
            foreach (var r in rows)
            {
                if (!r.IsDevice || r.OpenFailed) continue;
                float target = r.TargetLevel;
                r.ShownLevel = Math.Max(target, r.ShownLevel * 0.85);
                if (target > r.PeakLevel) r.PeakLevel = target;
                if (r.PeakLevel >= Threshold && r.PeakLevel > bestPeak)
                {
                    bestPeak = r.PeakLevel;
                    bestRow = r;
                }
            }

            foreach (var r in rows)
            {
                if (!r.IsDevice || r.OpenFailed) continue;
                bool hearing = r.ShownLevel >= Threshold;
                bool isBest = object.ReferenceEquals(r, bestRow);
                r.HearingNow = hearing;
                r.IsBest = isBest;
                RenderMeter(r, r.ShownLevel, hearing);
                bool isPicked = picked.Length > 0 && string.Equals(r.Value, picked, StringComparison.OrdinalIgnoreCase);
                UpdateStatusRow(r, isPicked);
                UpdateCardColors(r, picked, true);
            }
        }

        void RenderMeter(RowItem row, double level, bool aboveThreshold)
        {
            if (row.Segs == null) return;
            int lit = 0;
            if (level > 0.01)
            {
                lit = (int)Math.Round(Math.Max(0.0, Math.Min(1.0, level)) * Segments);
                if (lit == 0) lit = 1;
            }
            int litState = aboveThreshold ? 2 : 1;
            SolidColorBrush litBrush = aboveThreshold ? successBrush : accentBrush;

            for (int i = 0; i < Segments; i++)
            {
                int want = i < lit ? litState : 0;
                if (row.SegState[i] != want)
                {
                    row.SegState[i] = want;
                    row.Segs[i].Background = want == 0 ? trackBrush : (want == 2 ? successBrush : accentBrush);
                }
            }
        }

        // Used by --ui-test to render a deterministic listening state without opening mics.
        internal void SetTestState(TestMic[] items, bool isListening)
        {
            Stop();
            rowsPanel.Children.Clear();
            rows.Clear();
            defaultMicName = null;
            string picked = "";
            foreach (var item in items)
            {
                if (item.IsDefault) defaultMicName = item.Name;
                if (item.Picked) picked = item.Name;
            }

            listening = isListening;
            listenBtn.Text = isListening ? "Stop" : "Listen";
            pulseDot.BeginAnimation(OpacityProperty, null);
            pulseDot.Opacity = 0.9;
            pulseDot.Visibility = isListening ? Visibility.Visible : Visibility.Collapsed;

            foreach (var item in items)
            {
                var row = CreateRow(item.Name, 0, true, item.IsDefault, false);
                row.TargetLevel = item.Level;
                row.ShownLevel = item.Level;
                row.PeakLevel = item.Level;
                row.HearingNow = isListening && item.Level >= Threshold;
                row.IsBest = isListening && item.IsBest;
                rows.Add(row);
            }
            rows.Add(CreateRow("", 0, false, false, false));

            for (int i = 0; i < rows.Count; i++)
            {
                RowItem row = rows[i];
                row.Card.Margin = new Thickness(0, 0, 0, i + 1 < rows.Count ? 6 : 0);
                rowsPanel.Children.Add(row.Card);
                if (row.IsDevice) RenderMeter(row, row.ShownLevel, row.HearingNow);
                ApplySelectionVisuals(row, picked, false);
            }
        }
    }
}
