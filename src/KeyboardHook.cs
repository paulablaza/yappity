using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Yappity
{
    // Watches the keyboard in every app so the shortcut works anywhere.
    //
    // Runs on its own high-priority Win32 message-loop thread so UI work (opening
    // Settings, saving history, downloading or starting a speech model) can never
    // stall the callback and cause Windows to silently drop WH_KEYBOARD_LL.
    //
    // Toggle mode: press the shortcut once to start and again to stop.
    // Hold mode: hold the shortcut while talking and let go to stop.
    // Esc throws away the recording in both modes.
    internal sealed class KeyboardHook : IDisposable
    {
        public const int ModCtrl = 1, ModShift = 2, ModAlt = 4, ModWin = 8;
        const int VK_ESCAPE = 0x1B;
        const uint WM_REINSTALL = Native.WM_USER + 1;
        const uint WatchdogIntervalMs = 15000;
        const long IdleRefreshSeconds = 15;

        public volatile int Vk = 0x4B;           // K
        public volatile int Mods = ModCtrl | ModShift;
        public volatile bool HoldMode;
        public volatile bool Recording;          // lets Esc cancel only while recording

        public event Action Pressed;             // hold mode: shortcut went down
        public event Action Released;            // hold mode: shortcut came up
        public event Action Toggled;             // toggle mode: shortcut pressed
        public event Action Interrupted;         // hold mode: another key was pressed with a lone modifier
        public event Action Cancelled;           // Esc while recording

        // State mutated exclusively on the dedicated hook thread.
        bool held;
        bool tapPending;                         // toggle mode with a lone modifier key
        bool altGrCtrl;                          // synthetic Left Ctrl sent before Right Alt on AltGr layouts
        int swallowUpVk = -1;
        bool swallowEscUp;
        int captureModifier;
        bool reinstallPending;
        IntPtr hook = IntPtr.Zero;
        Native.LowLevelKeyboardProc proc;        // kept in a field so it is not garbage collected

        // Cross-thread coordination (never blocks the hook callback).
        readonly object lifeGate = new object();
        SynchronizationContext ui;
        Thread hookThread;
        uint hookThreadId;
        volatile bool disposed;
        volatile bool resetStatePending;
        volatile Action<int, int> capture;       // set while the user records a new shortcut
        long lastEventTicks;
        int callbackCount;
        int reinstallCount;
        int lostRecoveryCount;
        bool systemEventsAttached;

        public bool IsRunning
        {
            get
            {
                lock (lifeGate)
                {
                    return !disposed && hookThread != null && hookThread.IsAlive && hook != IntPtr.Zero;
                }
            }
        }

        public int ReinstallCount { get { return Interlocked.CompareExchange(ref reinstallCount, 0, 0); } }
        public int LostRecoveryCount { get { return Interlocked.CompareExchange(ref lostRecoveryCount, 0, 0); } }
        public int CallbackCount { get { return Interlocked.CompareExchange(ref callbackCount, 0, 0); } }
        public bool HasHookHandle { get { return hook != IntPtr.Zero; } }

        public void Install()
        {
            lock (lifeGate)
            {
                if (disposed) throw new ObjectDisposedException("KeyboardHook");
                ui = SynchronizationContext.Current;
                proc = Callback;
                AttachSystemEventsLocked();
                StartHookThreadLocked(true);
            }
        }

        void AttachSystemEventsLocked()
        {
            if (systemEventsAttached) return;
            try
            {
                SystemEvents.SessionSwitch += OnSessionSwitch;
                SystemEvents.PowerModeChanged += OnPowerModeChanged;
                systemEventsAttached = true;
            }
            catch (Exception) { }
        }

        void DetachSystemEventsLocked()
        {
            if (!systemEventsAttached) return;
            systemEventsAttached = false;
            try { SystemEvents.SessionSwitch -= OnSessionSwitch; } catch (Exception) { }
            try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch (Exception) { }
        }

        void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionUnlock ||
                e.Reason == SessionSwitchReason.ConsoleConnect ||
                e.Reason == SessionSwitchReason.RemoteConnect)
                EnsureHealthy(true);
        }

        void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume)
                EnsureHealthy(true);
        }

        void StartHookThreadLocked(bool throwOnFail)
        {
            if (disposed) return;
            if (hookThread != null && hookThread.IsAlive) return;

            var ready = new ManualResetEvent(false);
            Exception installErr = null;
            var t = new Thread(delegate()
            {
                Native.MSG dummy;
                Native.PeekMessage(out dummy, IntPtr.Zero, 0, 0, Native.PM_NOREMOVE);
                hookThreadId = Native.GetCurrentThreadId();
                IntPtr timerId = IntPtr.Zero;
                try
                {
                    IntPtr h = InstallNativeHook();
                    if (h == IntPtr.Zero)
                    {
                        installErr = new InvalidOperationException("Couldn't watch the keyboard (error " + Marshal.GetLastWin32Error() + ").");
                        ready.Set();
                        return;
                    }
                    hook = h;
                    Interlocked.Exchange(ref lastEventTicks, Stopwatch.GetTimestamp());
                    timerId = Native.SetTimer(IntPtr.Zero, IntPtr.Zero, WatchdogIntervalMs, IntPtr.Zero);
                    ready.Set();

                    Native.MSG msg;
                    while (!disposed && Native.GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
                    {
                        if (msg.hwnd == IntPtr.Zero && msg.message == WM_REINSTALL)
                        {
                            ReinstallOnHookThread(msg.wParam != IntPtr.Zero);
                        }
                        else if (msg.hwnd == IntPtr.Zero && msg.message == Native.WM_TIMER)
                        {
                            CheckHealthOnHookThread();
                        }
                        else
                        {
                            Native.TranslateMessage(ref msg);
                            Native.DispatchMessage(ref msg);
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (installErr == null) installErr = ex;
                    try { ready.Set(); } catch (Exception) { }
                    LogAsync("Keyboard hook loop exited: " + ex.Message);
                }
                finally
                {
                    if (timerId != IntPtr.Zero) Native.KillTimer(IntPtr.Zero, timerId);
                    IntPtr old = hook;
                    hook = IntPtr.Zero;
                    if (old != IntPtr.Zero) Native.UnhookWindowsHookEx(old);
                    hookThreadId = 0;
                }
            });
            t.IsBackground = true;
            t.Priority = ThreadPriority.AboveNormal;
            t.Name = "Yappity keyboard hook";
            hookThread = t;
            t.Start();

            bool signaled = ready.WaitOne(5000);
            ready.Dispose();
            if (!signaled && installErr == null)
                installErr = new InvalidOperationException("Timed out starting keyboard hook thread.");
            if (installErr != null && throwOnFail)
                throw installErr;
        }

        IntPtr InstallNativeHook()
        {
            return Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, proc, Native.GetModuleHandle(null), 0);
        }

        bool IsIdleForReinstall()
        {
            return !held && !tapPending && swallowUpVk == -1 && !swallowEscUp && capture == null && !Recording && !Down(Vk);
        }

        void CheckHealthOnHookThread()
        {
            if (disposed) return;
            if (hook == IntPtr.Zero)
            {
                ReinstallOnHookThread(true);
                return;
            }
            if (reinstallPending && IsIdleForReinstall())
            {
                reinstallPending = false;
                ReinstallOnHookThread(true);
                return;
            }
            if (!IsIdleForReinstall()) return;

            long elapsedTicks = Stopwatch.GetTimestamp() - Interlocked.Read(ref lastEventTicks);
            double elapsedSec = elapsedTicks / (double)Stopwatch.Frequency;
            if (elapsedSec >= IdleRefreshSeconds)
                ReinstallOnHookThread(false);
        }

        void ReinstallOnHookThread(bool force)
        {
            if (disposed) return;
            if (!force && hook != IntPtr.Zero && !IsIdleForReinstall()) return;
            if (force && hook != IntPtr.Zero && !IsIdleForReinstall())
            {
                reinstallPending = true;
                return;
            }
            reinstallPending = false;

            IntPtr old = hook;
            hook = IntPtr.Zero;
            bool oldWasAlive = true;
            if (old != IntPtr.Zero)
                oldWasAlive = Native.UnhookWindowsHookEx(old);

            IntPtr fresh = InstallNativeHook();
            if (fresh != IntPtr.Zero)
            {
                hook = fresh;
                Interlocked.Exchange(ref lastEventTicks, Stopwatch.GetTimestamp());
                Interlocked.Increment(ref reinstallCount);
                if (!oldWasAlive || old == IntPtr.Zero)
                {
                    Interlocked.Increment(ref lostRecoveryCount);
                    LogAsync("Keyboard hook was lost and automatically restored.");
                }
            }
            else
            {
                int err = Marshal.GetLastWin32Error();
                LogAsync("Keyboard hook reinstall failed (error " + err + "); will retry.");
            }
        }

        // Ensures the hook thread and native hook are alive. Safe to call from any thread;
        // never blocks the hook callback or waits on model/UI work.
        public void EnsureHealthy(bool forceReinstall)
        {
            uint tid = 0;
            lock (lifeGate)
            {
                if (disposed) return;
                if (hookThread == null || !hookThread.IsAlive)
                {
                    StartHookThreadLocked(false);
                    if (hook != IntPtr.Zero)
                    {
                        Interlocked.Increment(ref reinstallCount);
                        Interlocked.Increment(ref lostRecoveryCount);
                        LogAsync("Keyboard hook thread restarted automatically.");
                    }
                    return;
                }
                tid = hookThreadId;
            }
            if (tid != 0 && (forceReinstall || hook == IntPtr.Zero))
                Native.PostThreadMessage(tid, WM_REINSTALL, forceReinstall ? (IntPtr)1 : IntPtr.Zero, IntPtr.Zero);
        }

        // Called when Yappity's own window receives a keyboard event. If the LL hook has not
        // seen any event in the last 500 ms, Windows silently dropped it -> reinstall immediately.
        public void OnExternalKeySeen()
        {
            if (disposed) return;
            long elapsedTicks = Stopwatch.GetTimestamp() - Interlocked.Read(ref lastEventTicks);
            if (hook == IntPtr.Zero || (elapsedTicks / (double)Stopwatch.Frequency) > 0.5)
                EnsureHealthy(true);
        }

        // Test helper: simulates Windows silently unhooking the native LL hook handle so
        // automated tests can prove self-heal restores it.
        internal void SimulateLostHookForTest()
        {
            IntPtr old = hook;
            if (old != IntPtr.Zero) Native.UnhookWindowsHookEx(old);
        }

        public void Set(int vk, int mods, bool holdMode)
        {
            bool changed = Vk != vk || Mods != mods || HoldMode != holdMode;
            if (changed)
            {
                Vk = vk;
                Mods = mods;
                HoldMode = holdMode;
                resetStatePending = true;
            }
            EnsureHealthy(false);
        }

        // The next shortcut the user presses is handed to `done` as (vk, mods),
        // or (-1, 0) if they press Esc.
        public void Capture(Action<int, int> done)
        {
            captureModifier = 0;
            capture = done;
            EnsureHealthy(false);
        }

        public void CancelCapture() { capture = null; }

        IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            Interlocked.Exchange(ref lastEventTicks, Stopwatch.GetTimestamp());
            Interlocked.Increment(ref callbackCount);
            if (nCode >= 0)
            {
                try
                {
                    if (resetStatePending)
                    {
                        resetStatePending = false;
                        held = false;
                        tapPending = false;
                        altGrCtrl = false;
                        swallowUpVk = -1;
                        swallowEscUp = false;
                    }
                    var k = (Native.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.KBDLLHOOKSTRUCT));
                    if ((k.flags & Native.LLKHF_INJECTED) == 0 && Handle((int)k.vkCode, k.scanCode, wParam.ToInt32()))
                        return (IntPtr)1;
                }
                catch (Exception ex)
                {
                    LogAsync("Keyboard hook callback error: " + ex.Message);
                }
            }
            return Native.CallNextHookEx(hook, nCode, wParam, lParam);
        }

        // Returns true to hide the key from other apps.
        bool Handle(int vk, uint scanCode, int msg)
        {
            bool down = msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN;
            bool up = msg == Native.WM_KEYUP || msg == Native.WM_SYSKEYUP;
            int targetVk = Vk;
            int targetMods = Mods;
            bool holdMode = HoldMode;

            if (IsAltGrCtrl(vk, scanCode))
            {
                if (down) altGrCtrl = true;
                else if (up) altGrCtrl = false;
            }
            else if (vk == 0xA2 && up) altGrCtrl = false;

            if (held && !(vk == targetVk && up) && !Down(targetVk))
            {
                held = false;
                tapPending = false;
                // A missed key-up (UAC, lock screen) would leave a hold-mode yap stuck. Only trust this for
                // modifier keys: a swallowed non-modifier key-down may not show up in GetAsyncKeyState.
                if (holdMode && IsModifier(targetVk)) Raise(Released);
            }

            if (up && vk == VK_ESCAPE && swallowEscUp)
            {
                swallowEscUp = false;
                if (reinstallPending && IsIdleForReinstall())
                {
                    reinstallPending = false;
                    Native.PostThreadMessage(hookThreadId, WM_REINSTALL, (IntPtr)1, IntPtr.Zero);
                }
                return true;
            }

            if (up && vk == swallowUpVk)
            {
                swallowUpVk = -1;
                if (vk == targetVk && held)
                {
                    held = false;
                    if (holdMode) Raise(Released);
                    else if (tapPending) { tapPending = false; Raise(Toggled); }
                }
                if (reinstallPending && IsIdleForReinstall())
                {
                    reinstallPending = false;
                    Native.PostThreadMessage(hookThreadId, WM_REINSTALL, (IntPtr)1, IntPtr.Zero);
                }
                return true;
            }

            if (capture != null) return HandleCapture(vk, down, up);

            if (down && vk == VK_ESCAPE && Recording)
            {
                Raise(Cancelled);
                swallowEscUp = true;
                return true;
            }

            bool lone = IsModifier(vk) && vk == targetVk;

            if (vk == targetVk)
            {
                if (down && !held)
                {
                    if (CurrentMods(targetVk) != targetMods) return false;
                    held = true;
                    if (holdMode) Raise(Pressed);
                    else if (lone) tapPending = true;
                    else Raise(Toggled);
                    if (!IsModifier(vk)) { swallowUpVk = vk; return true; }
                    return false;
                }
                if (down && held) return !IsModifier(vk); // key repeat
                if (up && held)
                {
                    held = false;
                    if (holdMode) Raise(Released);
                    else if (tapPending) { tapPending = false; Raise(Toggled); }
                    if (reinstallPending && IsIdleForReinstall())
                    {
                        reinstallPending = false;
                        Native.PostThreadMessage(hookThreadId, WM_REINSTALL, (IntPtr)1, IntPtr.Zero);
                    }
                }
                return false;
            }

            if (down && held && IsModifier(targetVk) && !IsAltGrCtrl(vk, scanCode))
            {
                // A lone modifier used in a normal shortcut, like Right Ctrl + C.
                tapPending = false;
                if (holdMode) Raise(Interrupted);
            }
            return false;
        }

        bool HandleCapture(int vk, bool down, bool up)
        {
            if (down && IsModifier(vk))
            {
                captureModifier = vk;
                return false;
            }
            if (down)
            {
                var done = capture;
                capture = null;
                swallowUpVk = vk;
                int mods = CurrentMods(vk);
                if (vk == VK_ESCAPE && mods == 0) RaiseCapture(done, -1, 0);
                else RaiseCapture(done, vk, mods);
                return true;
            }
            if (up && IsModifier(vk) && vk == captureModifier)
            {
                // Only a modifier was pressed and released: use it on its own (like Right Ctrl).
                var done = capture;
                capture = null;
                RaiseCapture(done, vk, 0);
            }
            return false;
        }

        public static bool IsModifier(int vk)
        {
            return (vk >= 0xA0 && vk <= 0xA5) || vk == 0x10 || vk == 0x11 || vk == 0x12 || vk == 0x5B || vk == 0x5C;
        }

        static bool Down(int vk) { return (Native.GetAsyncKeyState(vk) & 0x8000) != 0; }

        // Modifiers held right now, not counting the key itself when it is one.
        int CurrentMods(int self)
        {
            int m = 0;
            bool skipAltGrCtrl = self == 0xA5 && altGrCtrl && !Down(0xA3);
            if (Down(0x11) && Family(self) != ModCtrl && !skipAltGrCtrl) m |= ModCtrl;
            if (Down(0x10) && Family(self) != ModShift) m |= ModShift;
            if (Down(0x12) && Family(self) != ModAlt) m |= ModAlt;
            if ((Down(0x5B) || Down(0x5C)) && Family(self) != ModWin) m |= ModWin;
            return m;
        }

        static int Family(int vk)
        {
            if (vk == 0x11 || vk == 0xA2 || vk == 0xA3) return ModCtrl;
            if (vk == 0x10 || vk == 0xA0 || vk == 0xA1) return ModShift;
            if (vk == 0x12 || vk == 0xA4 || vk == 0xA5) return ModAlt;
            if (vk == 0x5B || vk == 0x5C) return ModWin;
            return 0;
        }

        // Right Alt on many layouts sends a fake Left Ctrl along with it (AltGr).
        static bool IsAltGrCtrl(int vk, uint scanCode)
        {
            return vk == 0xA2 && (scanCode & 0x200) != 0;
        }

        // Shortcuts that would get in the way of normal typing.
        public static string Problem(int vk, int mods)
        {
            if (vk < 0) return null;
            bool plainKey = (vk >= 0x30 && vk <= 0x5A) || (vk >= 0xBA && vk <= 0xE2) || vk == 0x20 || vk == 0x0D || vk == 0x08 || vk == 0x09;
            if (plainKey && (mods & ~ModShift) == 0)
                return "That key types text, so add Ctrl, Alt or Win to it.";
            if (vk == VK_ESCAPE) return "Esc is used to cancel a recording, so pick another key.";
            return null;
        }

        public static string Describe(int vk, int mods)
        {
            var sb = new StringBuilder();
            if ((mods & ModCtrl) != 0) sb.Append("Ctrl + ");
            if ((mods & ModAlt) != 0) sb.Append("Alt + ");
            if ((mods & ModShift) != 0) sb.Append("Shift + ");
            if ((mods & ModWin) != 0) sb.Append("Win + ");
            sb.Append(KeyName(vk));
            return sb.ToString();
        }

        static string KeyName(int vk)
        {
            switch (vk)
            {
                case 0xA2: return "Left Ctrl";
                case 0xA3: return "Right Ctrl";
                case 0xA0: return "Left Shift";
                case 0xA1: return "Right Shift";
                case 0xA4: return "Left Alt";
                case 0xA5: return "Right Alt";
                case 0x5B: case 0x5C: return "Win";
                case 0x20: return "Space";
                case 0x13: return "Pause";
                case 0x91: return "Scroll Lock";
                case 0x14: return "Caps Lock";
                case 0x2D: return "Insert";
                case 0x2E: return "Delete";
                case 0x24: return "Home";
                case 0x23: return "End";
                case 0x21: return "Page Up";
                case 0x22: return "Page Down";
                case 0xC0: return "`";
                case 0xBD: return "-";
                case 0xBB: return "=";
                case 0xDB: return "[";
                case 0xDD: return "]";
                case 0xDC: return "\\";
                case 0xBA: return ";";
                case 0xDE: return "'";
                case 0xBC: return ",";
                case 0xBE: return ".";
                case 0xBF: return "/";
            }
            if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();
            if (vk >= 0x41 && vk <= 0x5A) return ((char)vk).ToString();
            if (vk >= 0x60 && vk <= 0x69) return "Num " + (vk - 0x60);
            return ((Keys)vk).ToString();
        }

        // The hook must return fast, so the real work runs on the UI thread afterwards.
        void Raise(Action a)
        {
            if (a == null) return;
            if (ui != null) ui.Post(delegate { a(); }, null);
            else a();
        }

        void RaiseCapture(Action<int, int> done, int vk, int mods)
        {
            if (done == null) return;
            if (ui != null) ui.Post(delegate { done(vk, mods); }, null);
            else done(vk, mods);
        }

        static void LogAsync(string msg)
        {
            Task.Run(delegate { Store.Log(msg); });
        }

        public void Dispose()
        {
            Thread toJoin = null;
            uint tid = 0;
            lock (lifeGate)
            {
                if (disposed) return;
                disposed = true;
                DetachSystemEventsLocked();
                tid = hookThreadId;
                toJoin = hookThread;
            }
            if (tid != 0) Native.PostThreadMessage(tid, Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            if (toJoin != null && toJoin.IsAlive && toJoin != Thread.CurrentThread)
                toJoin.Join(1500);
            IntPtr rem = hook;
            hook = IntPtr.Zero;
            if (rem != IntPtr.Zero) Native.UnhookWindowsHookEx(rem);
        }
    }
}
