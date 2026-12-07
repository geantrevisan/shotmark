using System;
using System.Collections.Generic;
using System.Threading;
using Avalonia.Threading;
using ShotMark.Services;
using static ShotMark.Platform.Linux.X11Native;

namespace ShotMark.Platform.Linux
{
    /// <summary>
    /// System-wide hotkeys with passive key grabs on the root window. The grabs live on a dedicated
    /// X connection whose events are read by a background thread, so slow work on the UI thread never
    /// delays them; the actions themselves are posted to the UI thread.
    /// </summary>
    internal sealed unsafe class X11Hotkeys : IHotkeyBackend
    {
        private const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_WIN = 8;

        private readonly object _gate = new object();
        private readonly Dictionary<(int Keycode, uint Mods), Action> _actions = new Dictionary<(int, uint), Action>();
        private readonly Dictionary<int, ulong> _down = new Dictionary<int, ulong>();
        private readonly Dictionary<int, ulong> _released = new Dictionary<int, ulong>();
        private IntPtr _display;
        private nint _root;
        private uint _numLock, _scrollLock;
        private Thread? _thread;
        private volatile bool _stop;

        public X11Hotkeys()
        {
            try
            {
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))) return;
                XInitThreads();
                _display = XOpenDisplay(IntPtr.Zero);
                if (_display == IntPtr.Zero) return;
                X11Errors.Register(_display);
                _root = XRootWindow(_display, XDefaultScreen(_display));
                // A held key then repeats as presses only, with one release at the end.
                XkbSetDetectableAutoRepeat(_display, 1, out _);
                FindLockMasks();

                _thread = new Thread(EventLoop) { IsBackground = true, Name = "ShotMark X11 hotkeys" };
                _thread.Start();
            }
            catch (Exception ex)
            {
                Log.Error("Iniciar atalhos globais (X11)", ex);
                _display = IntPtr.Zero;
            }
        }

        /// <summary>Num Lock and Scroll Lock sit on whichever Mod2..Mod5 bit the keymap assigned them.</summary>
        private void FindLockMasks()
        {
            _numLock = _scrollLock = 0;
            byte numLock = XKeysymToKeycode(_display, 0xFF7F), scrollLock = XKeysymToKeycode(_display, 0xFF14);
            XModifierKeymap* map = XGetModifierMapping(_display);
            if (map == null) return;
            for (int mod = 0; mod < 8; mod++)
            {
                for (int k = 0; k < map->max_keypermod; k++)
                {
                    byte code = map->modifiermap[mod * map->max_keypermod + k];
                    if (code == 0) continue;
                    if (code == numLock) _numLock = 1u << mod;
                    if (code == scrollLock) _scrollLock = 1u << mod;
                }
            }
            XFreeModifiermap(map);
        }

        private uint[] LockVariants()
        {
            var set = new HashSet<uint>();
            uint[] locks = { LockMask, _numLock, _scrollLock };
            for (int bits = 0; bits < 8; bits++)
            {
                uint mask = 0;
                for (int i = 0; i < 3; i++)
                    if ((bits & (1 << i)) != 0) mask |= locks[i];
                set.Add(mask);
            }
            var result = new uint[set.Count];
            set.CopyTo(result);
            return result;
        }

        private uint RelevantMods => ShiftMask | ControlMask | Mod1Mask | Mod4Mask;

        public bool Register(uint modifiers, uint virtualKey, Action action)
        {
            if (_display == IntPtr.Zero) return false;
            lock (_gate)
            {
                int keycode = KeycodeFor(virtualKey);
                if (keycode == 0) return false;

                uint mods = 0;
                if ((modifiers & MOD_ALT) != 0) mods |= Mod1Mask;
                if ((modifiers & MOD_CONTROL) != 0) mods |= ControlMask;
                if ((modifiers & MOD_SHIFT) != 0) mods |= ShiftMask;
                if ((modifiers & MOD_WIN) != 0) mods |= Mod4Mask;
                if (_actions.ContainsKey((keycode, mods))) return false;

                // BadAccess arrives asynchronously when another client already grabbed the combination.
                X11Errors.Install();
                XSync(_display, 0);
                X11Errors.Clear();
                uint[] variants = LockVariants();
                foreach (uint extra in variants)
                    XGrabKey(_display, keycode, mods | extra, _root, 0, GrabModeAsync, GrabModeAsync);
                XSync(_display, 0);
                if (X11Errors.LastError != 0)
                {
                    foreach (uint extra in variants) XUngrabKey(_display, keycode, mods | extra, _root);
                    XSync(_display, 0);
                    X11Errors.Clear();
                    return false;
                }

                _actions[(keycode, mods)] = action;
                return true;
            }
        }

        public void UnregisterAll()
        {
            if (_display == IntPtr.Zero) return;
            lock (_gate)
            {
                uint[] variants = LockVariants();
                foreach (var key in _actions.Keys)
                    foreach (uint extra in variants)
                        XUngrabKey(_display, key.Keycode, key.Mods | extra, _root);
                _actions.Clear();
                _down.Clear();
                _released.Clear();
                XSync(_display, 0);
            }
        }

        private void EventLoop()
        {
            int fd = XConnectionNumber(_display);
            XEvent ev;
            while (!_stop)
            {
                var pfd = new PollFd { fd = fd, events = 1 /* POLLIN */ };
                poll(&pfd, 1, 100); // also wakes up for events Xlib queued while Register was syncing
                if (_stop) break;

                lock (_gate)
                {
                    if (_display == IntPtr.Zero) break;
                    while (XPending(_display) > 0)
                    {
                        XNextEvent(_display, &ev);
                        Handle(ref ev);
                    }
                }
            }
        }

        private void Handle(ref XEvent ev)
        {
            if (ev.type == MappingNotify)
            {
                fixed (XEvent* p = &ev) XRefreshKeyboardMapping(p);
                return;
            }
            int keycode = (int)ev.key.keycode;
            ulong time = ev.key.time;
            if (ev.type == KeyRelease)
            {
                _down.Remove(keycode);
                _released[keycode] = time;
                return;
            }
            if (ev.type != KeyPress) return;

            // Auto-repeat must not fire again (the Windows version registers with MOD_NOREPEAT). With
            // detectable repeat a held key sends presses only; without it, a release and a press that
            // carry the same timestamp. The time window keeps a lost release from disabling the key.
            bool repeat = (_down.TryGetValue(keycode, out ulong last) && time - last < 1000)
                          || (_released.TryGetValue(keycode, out ulong released) && time - released <= 1);
            _down[keycode] = time;
            if (repeat) return;
            if (_actions.TryGetValue((keycode, ev.key.state & RelevantMods), out var action))
            {
                Dispatcher.UIThread.Post(() =>
                {
                    try
                    {
                        action();
                    }
                    catch (Exception ex)
                    {
                        Log.Error("Atalho global", ex);
                    }
                });
            }
        }

        public void Dispose()
        {
            if (_display == IntPtr.Zero) return;
            UnregisterAll();
            _stop = true;
            _thread?.Join(1000);
            lock (_gate)
            {
                X11Errors.Unregister(_display);
                XCloseDisplay(_display);
                _display = IntPtr.Zero;
            }
        }

        // ---- Win32 virtual keys -> X keycodes ----

        private int KeycodeFor(uint vk)
        {
            nuint keysym = KeysymFor(vk);
            int keycode = keysym != 0 ? XKeysymToKeycode(_display, keysym) : 0;
            // Punctuation the layout does not have (e.g. ';' on ABNT2): use the physical key Windows means.
            if (keycode == 0 && PhysicalKeycodes.TryGetValue(vk, out int physical)) keycode = physical;
            return keycode;
        }

        private static readonly Dictionary<uint, int> PhysicalKeycodes = new Dictionary<uint, int>
        {
            [0xBA] = 47, [0xBB] = 21, [0xBC] = 59, [0xBD] = 20, [0xBE] = 60, [0xBF] = 61,
            [0xC0] = 49, [0xDB] = 34, [0xDC] = 51, [0xDD] = 35, [0xDE] = 48, [0xE2] = 94,
        };

        private static readonly Dictionary<uint, uint> Keysyms = new Dictionary<uint, uint>
        {
            [0x08] = 0xFF08, // Backspace
            [0x09] = 0xFF09, // Tab
            [0x0D] = 0xFF0D, // Enter
            [0x13] = 0xFF13, // Pause
            [0x14] = 0xFFE5, // Caps Lock
            [0x1B] = 0xFF1B, // Escape
            [0x20] = 0x0020, // Space
            [0x21] = 0xFF55, // Page Up
            [0x22] = 0xFF56, // Page Down
            [0x23] = 0xFF57, // End
            [0x24] = 0xFF50, // Home
            [0x25] = 0xFF51, // Left
            [0x26] = 0xFF52, // Up
            [0x27] = 0xFF53, // Right
            [0x28] = 0xFF54, // Down
            [0x2C] = 0xFF61, // Print Screen
            [0x2D] = 0xFF63, // Insert
            [0x2E] = 0xFFFF, // Delete
            [0x5D] = 0xFF67, // Menu
            [0x6A] = 0xFFAA, // Numpad *
            [0x6B] = 0xFFAB, // Numpad +
            [0x6C] = 0xFFAC, // Numpad separator
            [0x6D] = 0xFFAD, // Numpad -
            [0x6E] = 0xFFAE, // Numpad decimal
            [0x6F] = 0xFFAF, // Numpad /
            [0x90] = 0xFF7F, // Num Lock
            [0x91] = 0xFF14, // Scroll Lock
            [0xBA] = 0x003B, // ;
            [0xBB] = 0x003D, // =
            [0xBC] = 0x002C, // ,
            [0xBD] = 0x002D, // -
            [0xBE] = 0x002E, // .
            [0xBF] = 0x002F, // /
            [0xC0] = 0x0060, // `
            [0xDB] = 0x005B, // [
            [0xDC] = 0x005C, // \
            [0xDD] = 0x005D, // ]
            [0xDE] = 0x0027, // '
            [0xE2] = 0x003C, // < (the extra key of ISO keyboards)
        };

        private static nuint KeysymFor(uint vk)
        {
            if (vk >= 0x30 && vk <= 0x39) return vk;                      // 0-9
            if (vk >= 0x41 && vk <= 0x5A) return vk + 0x20;               // A-Z -> a-z
            if (vk >= 0x60 && vk <= 0x69) return 0xFFB0 + (vk - 0x60);    // numpad 0-9
            if (vk >= 0x70 && vk <= 0x87) return 0xFFBE + (vk - 0x70);    // F1-F24
            return Keysyms.TryGetValue(vk, out uint keysym) ? keysym : 0;
        }
    }

    /// <summary>Print Screen (plain / Alt / Shift) taken through the same key grabs.</summary>
    internal sealed class X11PrintScreenHook : IDisposable
    {
        private readonly X11Hotkeys _hotkeys = new X11Hotkeys();

        private X11PrintScreenHook()
        {
        }

        /// <summary>Null when plain Print Screen already belongs to another program (typically the desktop's own screenshot tool).</summary>
        public static X11PrintScreenHook? TryCreate(Action<PrintScreenAction> onPress)
        {
            const uint VK_SNAPSHOT = 0x2C;
            var hook = new X11PrintScreenHook();
            if (!hook._hotkeys.Register(0, VK_SNAPSHOT, () => onPress(PrintScreenAction.Region)))
            {
                hook.Dispose();
                return null;
            }
            // The window manager often keeps these two for itself; plain Print Screen still works without them.
            if (!hook._hotkeys.Register(1 /* MOD_ALT */, VK_SNAPSHOT, () => onPress(PrintScreenAction.ActiveWindow)))
                Log.Info("Alt+Print Screen já está em uso por outro programa.");
            if (!hook._hotkeys.Register(4 /* MOD_SHIFT */, VK_SNAPSHOT, () => onPress(PrintScreenAction.FullScreen)))
                Log.Info("Shift+Print Screen já está em uso por outro programa.");
            return hook;
        }

        public void Dispose() => _hotkeys.Dispose();
    }
}
