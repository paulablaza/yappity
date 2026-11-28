using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Yappity
{
    internal enum OutputResult { Typed, Pasted, SavedOnly, AdminWindow, Failed }

    // Gets the text into the app you're using. By default it pastes with Ctrl+V and
    // puts your old clipboard back right after. Also supports live typing as you talk.
    internal static class Paster
    {
        static readonly bool SelfElevated = Native.IsProcessElevated(Native.GetCurrentProcess());
        static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);
        const uint KEYEVENTF_UNICODE = 0x0004;
        const ushort VK_BACK = 0x08;
        public const int TypeLimit = 400;

        public static bool CanLiveType(IntPtr target)
        {
            return target != IntPtr.Zero && (SelfElevated || !Native.IsWindowElevated(target));
        }

        public static async Task<OutputResult> Deliver(string text, string mode)
        {
            if (mode == "history") return OutputResult.SavedOnly;

            IntPtr target = Native.GetForegroundWindow();
            if (!SelfElevated && Native.IsWindowElevated(target)) return OutputResult.AdminWindow;

            await Gate.WaitAsync();
            try
            {
                await WaitForModifiersReleased();
                target = Native.GetForegroundWindow();
                if (!SelfElevated && Native.IsWindowElevated(target)) return OutputResult.AdminWindow;
                return await DeliverUnlocked(text, mode);
            }
            finally { Gate.Release(); }
        }

        public sealed class LiveOutcome
        {
            public readonly string Text;
            public readonly bool Aborted;
            public LiveOutcome(string text, bool aborted) { Text = text; Aborted = aborted; }
        }

        // Types only the delta between what was already live-typed and `newText`, checking
        // same-window focus and no held modifiers before every chunk. If anything is uncertain,
        // stops editing immediately and returns the exact text currently in the target window.
        public static async Task<LiveOutcome> LiveUpdate(IntPtr target, string currentTyped, string newText)
        {
            string want = SingleLine(newText);
            if (want == currentTyped) return new LiveOutcome(currentTyped, false);
            await Gate.WaitAsync();
            try
            {
                if (Native.GetForegroundWindow() != target || ShortcutModifierDown())
                    return new LiveOutcome(currentTyped, true);
                int prefix = 0;
                int lim = Math.Min(currentTyped.Length, want.Length);
                while (prefix < lim && currentTyped[prefix] == want[prefix]) prefix++;
                int del = currentTyped.Length - prefix;
                if (del > 0)
                {
                    int actualDel = await BackspacesSafe(target, del, true);
                    if (actualDel != del)
                        return new LiveOutcome(currentTyped.Substring(0, currentTyped.Length - actualDel), true);
                }
                string add = want.Substring(prefix);
                if (add.Length > 0)
                {
                    int actualAdd = await TypeSafe(target, add, true);
                    if (actualAdd != add.Length)
                        return new LiveOutcome(want.Substring(0, prefix + actualAdd), true);
                }
                return new LiveOutcome(want, false);
            }
            finally { Gate.Release(); }
        }

        // Swaps live-typed text for the clean final text if focus is still on `target`.
        // Returns SavedOnly (with focusLost=true) if focus moved or modifiers are stuck held;
        // never sends Ctrl+Backspace and never deletes user text on uncertainty.
        public static async Task<OutputResult> ReplaceLive(IntPtr target, int charsTyped, string finalText, string mode, Action<bool> focusLost)
        {
            await Gate.WaitAsync();
            try
            {
                await WaitForModifiersReleased();
                if (Native.GetForegroundWindow() != target || ShortcutModifierDown())
                {
                    if (focusLost != null) focusLost(true);
                    return OutputResult.SavedOnly;
                }
                if (!SelfElevated && Native.IsWindowElevated(target)) return OutputResult.AdminWindow;
                if (charsTyped > 0)
                {
                    int deleted = await BackspacesSafe(target, charsTyped, true);
                    if (deleted != charsTyped)
                    {
                        if (Native.GetForegroundWindow() != target && focusLost != null) focusLost(true);
                        return Native.GetForegroundWindow() != target ? OutputResult.SavedOnly : OutputResult.Failed;
                    }
                    await Task.Delay(25);
                    if (Native.GetForegroundWindow() != target || ShortcutModifierDown())
                    {
                        if (focusLost != null) focusLost(true);
                        return OutputResult.SavedOnly;
                    }
                }
                if (mode == "history") return OutputResult.SavedOnly;
                return await DeliverUnlocked(finalText, mode);
            }
            finally { Gate.Release(); }
        }

        public static async Task ClearLive(IntPtr target, int charsTyped)
        {
            if (charsTyped <= 0 || target == IntPtr.Zero) return;
            await Gate.WaitAsync();
            try
            {
                await WaitForModifiersReleased();
                if (Native.GetForegroundWindow() == target && !ShortcutModifierDown())
                    await BackspacesSafe(target, charsTyped, true);
            }
            finally { Gate.Release(); }
        }

        static async Task<OutputResult> DeliverUnlocked(string text, string mode)
        {
            // Long text gets pasted even in "type" mode. Typing thousands of characters can
            // overrun a busy app (terminals especially) and it silently drops a chunk from the
            // middle. A paste always lands in one piece, and the clipboard is put back after.
            if (mode == "paste" || text.Length > TypeLimit)
                return await PasteWithClipboard(text) ? OutputResult.Pasted : OutputResult.Failed;
            return await TypeSafe(IntPtr.Zero, SingleLine(text), false) == SingleLine(text).Length ? OutputResult.Typed : OutputResult.Failed;
        }

        static string SingleLine(string text)
        {
            return (text ?? "").Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ');
        }

        // Sends text as Unicode key presses, checking focus and modifiers before every chunk when live.
        static async Task<int> TypeSafe(IntPtr target, string clean, bool liveGuard)
        {
            if (clean.Length == 0) return 0;
            int size = Marshal.SizeOf(typeof(Native.INPUT));
            const int chunk = 12;
            int sentChars = 0;
            for (int start = 0; start < clean.Length; )
            {
                if (liveGuard && (Native.GetForegroundWindow() != target || ShortcutModifierDown())) break;
                int end = Math.Min(clean.Length, start + chunk);
                if (end < clean.Length && char.IsHighSurrogate(clean[end - 1]) && char.IsLowSurrogate(clean[end]))
                    end++;
                var inputs = new List<Native.INPUT>((end - start) * 2);
                for (int i = start; i < end; i++)
                {
                    inputs.Add(Unicode(clean[i], false));
                    inputs.Add(Unicode(clean[i], true));
                }
                uint sent = Native.SendInput((uint)inputs.Count, inputs.ToArray(), size);
                sentChars += (int)(sent / 2);
                if (sent != inputs.Count) break;
                start = end;
                if (start < clean.Length) await Task.Delay(15);
            }
            return sentChars;
        }

        static async Task<int> BackspacesSafe(IntPtr target, int count, bool liveGuard)
        {
            if (count <= 0) return 0;
            int size = Marshal.SizeOf(typeof(Native.INPUT));
            const int chunk = 12;
            int deleted = 0;
            for (int done = 0; done < count; done += chunk)
            {
                if (liveGuard && (Native.GetForegroundWindow() != target || ShortcutModifierDown())) break;
                int n = Math.Min(chunk, count - done);
                var inputs = new Native.INPUT[n * 2];
                for (int i = 0; i < n; i++)
                {
                    inputs[i * 2] = Key(VK_BACK, false);
                    inputs[i * 2 + 1] = Key(VK_BACK, true);
                }
                uint sent = Native.SendInput((uint)inputs.Length, inputs, size);
                deleted += (int)(sent / 2);
                if (sent != inputs.Length) break;
                if (done + n < count) await Task.Delay(10);
            }
            return deleted;
        }

        static Native.INPUT Unicode(char c, bool up)
        {
            var i = new Native.INPUT();
            i.type = Native.INPUT_KEYBOARD;
            i.U.ki.wVk = 0;
            i.U.ki.wScan = c;
            i.U.ki.dwFlags = KEYEVENTF_UNICODE | (up ? Native.KEYEVENTF_KEYUP : 0);
            return i;
        }

        // Copy, Ctrl+V, then put the old clipboard back.
        static async Task<bool> PasteWithClipboard(string text)
        {
            string fallbackText;
            object fallbackImage;
            object fallbackFiles;
            DataObject saved = Snapshot(out fallbackText, out fallbackImage, out fallbackFiles);
            if (!SetText(text.Replace("\r\n", "\n").Replace("\n", "\r\n"))) return false;
            var inputs = new[] { Key(0x11, false), Key(0x56, false), Key(0x56, true), Key(0x11, true) };
            uint sent = Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(Native.INPUT)));
            if (sent != inputs.Length)
            {
                Restore(saved, fallbackText, fallbackImage, fallbackFiles);
                return false;
            }
            if (saved != null)
            {
                // Give the app time to read the clipboard before swapping it back.
                await Task.Delay(700);
                Restore(saved, fallbackText, fallbackImage, fallbackFiles);
            }
            return true;
        }

        static void Restore(DataObject saved, string fallbackText, object fallbackImage, object fallbackFiles)
        {
            if (saved == null) return;
            try { Clipboard.SetDataObject(saved, true, 5, 100); }
            catch (Exception e)
            {
                Store.Log("Couldn't restore full clipboard, trying fallback: " + e.Message);
                try
                {
                    if (fallbackText != null) Clipboard.SetDataObject(new DataObject(DataFormats.UnicodeText, fallbackText), true, 5, 100);
                    else if (fallbackImage != null) Clipboard.SetDataObject(new DataObject(DataFormats.Bitmap, fallbackImage), true, 5, 100);
                    else if (fallbackFiles != null) Clipboard.SetDataObject(new DataObject(DataFormats.FileDrop, fallbackFiles), true, 5, 100);
                }
                catch (Exception ex) { Store.Log("Couldn't restore the clipboard: " + ex.Message); }
            }
        }

        public static bool SetText(string text)
        {
            try
            {
                Clipboard.SetDataObject(new DataObject(DataFormats.UnicodeText, text), true, 10, 100);
                return true;
            }
            catch (Exception e)
            {
                Store.Log("Clipboard busy: " + e.Message);
                return false;
            }
        }

        static DataObject Snapshot(out string fallbackText, out object fallbackImage, out object fallbackFiles)
        {
            fallbackText = null;
            fallbackImage = null;
            fallbackFiles = null;
            try
            {
                IDataObject current = null;
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    try { current = Clipboard.GetDataObject(); break; }
                    catch (Exception)
                    {
                        if (attempt == 5) return null;
                        Thread.Sleep(50);
                    }
                }
                if (current == null) return null;
                try { if (current.GetDataPresent(DataFormats.UnicodeText)) fallbackText = current.GetData(DataFormats.UnicodeText) as string; } catch (Exception) { }
                try { if (current.GetDataPresent(DataFormats.Bitmap)) fallbackImage = current.GetData(DataFormats.Bitmap); } catch (Exception) { }
                try { if (current.GetDataPresent(DataFormats.FileDrop)) fallbackFiles = current.GetData(DataFormats.FileDrop); } catch (Exception) { }
                var copy = new DataObject();
                int kept = 0;
                foreach (string format in current.GetFormats(false))
                {
                    try
                    {
                        object data = current.GetData(format, false);
                        if (data != null) { copy.SetData(format, false, data); kept++; }
                    }
                    catch (Exception) { } // some formats can't be copied, so skip them
                }
                return kept > 0 ? copy : null;
            }
            catch (Exception) { return null; }
        }

        static bool ShortcutModifierDown()
        {
            int[] mods = { 0x11, 0x12, 0x5B, 0x5C };
            foreach (int m in mods) if ((Native.GetAsyncKeyState(m) & 0x8000) != 0) return true;
            return false;
        }

        // If you're still holding Ctrl or Shift from the shortcut, typed letters would
        // turn into shortcuts, so wait until you let go (up to 2 seconds).
        static async Task WaitForModifiersReleased()
        {
            int[] mods = { 0x10, 0x11, 0x12, 0x5B, 0x5C };
            for (int tries = 0; tries < 80; tries++)
            {
                bool any = false;
                foreach (int m in mods) if ((Native.GetAsyncKeyState(m) & 0x8000) != 0) any = true;
                if (!any) return;
                await Task.Delay(25);
            }
        }

        static Native.INPUT Key(ushort vk, bool up)
        {
            var i = new Native.INPUT();
            i.type = Native.INPUT_KEYBOARD;
            i.U.ki.wVk = vk;
            i.U.ki.wScan = (ushort)Native.MapVirtualKey(vk, 0);
            i.U.ki.dwFlags = up ? Native.KEYEVENTF_KEYUP : 0;
            return i;
        }
    }
}
