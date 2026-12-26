using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia.Threading;
using ShotMark.Services;

namespace ShotMark.Platform.Windows
{
    /// <summary>
    /// Takes over the Print Screen key system-wide with a low-level keyboard hook, so it works in
    /// every application even when another tool (Windows Snipping Tool, other capture apps) has
    /// registered it as a hotkey. Win+PrtSc and Ctrl+PrtSc are left to Windows.
    ///
    /// The hook lives on its own thread with its own message loop. Low-level hooks are called on
    /// the thread that installed them, so if that were the UI thread, any slow work there (saving a
    /// big capture, OCR…) would delay every key press in Windows, and Windows silently removes a
    /// hook that keeps timing out — Print Screen would stop working until ShotMark restarted.
    ///
    /// Even so, Windows can drop the hook without telling anyone: one late answer is enough after a
    /// long idle time (memory paged out), a resume from sleep or a moment of heavy load. There is no
    /// way to ask whether a hook is still alive, so it is simply installed again every few seconds.
    /// </summary>
    internal sealed class PrintScreenHook : IDisposable
    {
        private readonly NativeMethods.LowLevelKeyboardProc _proc; // keep a reference: the GC must not collect the callback
        private readonly Action<PrintScreenAction> _onPress;
        private readonly Thread _thread;
        private IntPtr _hook;
        private uint _threadId;
        private bool _disposed;
        private bool _held;
        private long _lastDown;

        private const uint RenewIntervalMs = 10_000;
        private const int RepeatWindowMs = 1000; // the longest keyboard repeat delay Windows offers

        public PrintScreenHook(Action<PrintScreenAction> onPress)
        {
            _onPress = onPress;
            _proc = Callback;

            int error = 0;
            using var ready = new ManualResetEventSlim(false);
            _thread = new Thread(() =>
            {
                _threadId = NativeMethods.GetCurrentThreadId();
                _hook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _proc, NativeMethods.GetModuleHandle(null), 0);
                if (_hook == IntPtr.Zero) error = Marshal.GetLastWin32Error();
                ready.Set();
                if (_hook == IntPtr.Zero) return;

                NativeMethods.SetTimer(IntPtr.Zero, UIntPtr.Zero, RenewIntervalMs, IntPtr.Zero);

                // The hook is only called while this thread pumps messages.
                while (NativeMethods.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
                {
                    if (msg.message == NativeMethods.WM_TIMER && msg.hwnd == IntPtr.Zero)
                    {
                        Renew();
                        continue;
                    }
                    NativeMethods.TranslateMessage(ref msg);
                    NativeMethods.DispatchMessage(ref msg);
                }
                NativeMethods.UnhookWindowsHookEx(_hook);
                _hook = IntPtr.Zero;
            })
            {
                IsBackground = true,
                Name = "ShotMark Print Screen hook",
                Priority = ThreadPriority.AboveNormal,
            };
            _thread.Start();
            ready.Wait();
            if (error != 0 || _hook == IntPtr.Zero) throw new Win32Exception(error);
        }

        /// <summary>
        /// Installs the hook again. The new one goes in before the old one comes out, and neither is
        /// called until this thread reads its messages again, so no key press is lost or seen twice.
        /// </summary>
        private void Renew()
        {
            IntPtr fresh = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _proc, NativeMethods.GetModuleHandle(null), 0);
            if (fresh == IntPtr.Zero) return; // keep the old one; the next round tries again
            IntPtr old = _hook;
            _hook = fresh;
            if (!NativeMethods.UnhookWindowsHookEx(old))
                Log.Info("O Windows havia removido o gancho da tecla Print Screen; ele foi reinstalado.");
        }

        /// <summary>
        /// A held key arrives as a stream of presses: only the first one counts. The time limit keeps a
        /// lost release (e.g. the screen was locked meanwhile) from disabling the key.
        /// </summary>
        private bool IsRepeat()
        {
            long now = Environment.TickCount64;
            bool repeat = _held && now - _lastDown < RepeatWindowMs;
            _held = true;
            _lastDown = now;
            return repeat;
        }

        private IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                var k = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                if (k.vkCode == NativeMethods.VK_SNAPSHOT)
                {
                    bool ctrl = NativeMethods.IsKeyDown(NativeMethods.VK_CONTROL);
                    bool win = NativeMethods.IsKeyDown(NativeMethods.VK_LWIN) || NativeMethods.IsKeyDown(NativeMethods.VK_RWIN);
                    if (!ctrl && !win)
                    {
                        int msg = wParam.ToInt32();
                        if (msg != NativeMethods.WM_KEYDOWN && msg != NativeMethods.WM_SYSKEYDOWN)
                        {
                            _held = false;
                        }
                        else if (!IsRepeat())
                        {
                            bool alt = (k.flags & NativeMethods.LLKHF_ALTDOWN) != 0;
                            bool shift = NativeMethods.IsKeyDown(NativeMethods.VK_SHIFT);
                            var action = alt ? PrintScreenAction.ActiveWindow
                                       : shift ? PrintScreenAction.FullScreen
                                       : PrintScreenAction.Region;
                            // Never do real work inside the hook: hand it to the UI thread and return at once.
                            Dispatcher.UIThread.Post(() => _onPress(action));
                        }
                        return new IntPtr(1); // swallow both key down and key up
                    }
                }
            }
            return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_threadId != 0)
            {
                NativeMethods.PostThreadMessage(_threadId, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
                _thread.Join(1000);
            }
        }
    }
}
