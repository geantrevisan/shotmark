using System;
using System.Collections.Generic;
using Avalonia.Threading;

namespace ShotMark.Platform.Windows
{
    /// <summary>System-wide hotkeys via RegisterHotKey on a hidden message-only window.</summary>
    internal sealed class WindowsHotkeys : IHotkeyBackend
    {
        private readonly MessageWindow _window;
        private readonly Dictionary<int, Action> _actions = new Dictionary<int, Action>();
        private int _nextId = 1;

        public WindowsHotkeys()
        {
            // WM_HOTKEY is posted to the thread that owns the window, so the window must live on the
            // UI thread: the application's message loop is the one that delivers it.
            _window = Dispatcher.UIThread.CheckAccess()
                ? new MessageWindow("ShotMarkHotkeys", WndProc)
                : Dispatcher.UIThread.Invoke(() => new MessageWindow("ShotMarkHotkeys", WndProc));
        }

        /// <returns>false if another application already owns the combination.</returns>
        public bool Register(uint modifiers, uint virtualKey, Action action)
        {
            // Only a successful registration uses up an id: taken combinations are retried for as long
            // as the app runs, and Windows accepts ids up to 0xBFFF only.
            int id = _nextId;
            if (!NativeMethods.RegisterHotKey(_window.Handle, id, modifiers | NativeMethods.MOD_NOREPEAT, virtualKey))
                return false;
            _nextId++;
            _actions[id] = action;
            return true;
        }

        private bool WndProc(uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == NativeMethods.WM_HOTKEY && _actions.TryGetValue(wParam.ToInt32(), out var action))
            {
                // Run it as an ordinary dispatcher job, not inside the native window procedure.
                Dispatcher.UIThread.Post(action);
                return true;
            }
            return false;
        }

        public void UnregisterAll()
        {
            foreach (var id in _actions.Keys) NativeMethods.UnregisterHotKey(_window.Handle, id);
            _actions.Clear();
            _nextId = 1;
        }

        public void Dispose()
        {
            UnregisterAll();
            _window.Dispose();
        }
    }
}
