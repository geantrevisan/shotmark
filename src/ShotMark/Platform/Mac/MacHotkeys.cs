using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia.Threading;
using ShotMark.Services;

namespace ShotMark.Platform.Mac
{
    /// <summary>
    /// System-wide hotkeys through Carbon's RegisterEventHotKey: no permission needed, and the events are
    /// delivered by the application's main run loop (the one Avalonia runs).
    /// </summary>
    internal sealed unsafe class MacHotkeys : IHotkeyBackend
    {
        private const string Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon";

        [StructLayout(LayoutKind.Sequential)]
        private struct EventTypeSpec
        {
            public uint EventClass;
            public uint EventKind;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct EventHotKeyID
        {
            public uint Signature;
            public uint Id;
        }

        [DllImport(Carbon)] private static extern IntPtr GetApplicationEventTarget();

        [DllImport(Carbon)]
        private static extern int InstallEventHandler(IntPtr target, delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int> handler,
            nuint numTypes, EventTypeSpec* list, IntPtr userData, out IntPtr handlerRef);

        [DllImport(Carbon)]
        private static extern int RegisterEventHotKey(uint keyCode, uint modifiers, EventHotKeyID id, IntPtr target, uint options, out IntPtr hotKeyRef);

        [DllImport(Carbon)] private static extern int UnregisterEventHotKey(IntPtr hotKeyRef);

        [DllImport(Carbon)]
        private static extern int GetEventParameter(IntPtr evt, uint name, uint type, IntPtr actualType, nuint bufferSize, IntPtr actualSize, void* data);

        private const uint kEventClassKeyboard = 0x6B657962;   // 'keyb'
        private const uint kEventHotKeyPressed = 5;
        private const uint kEventParamDirectObject = 0x2D2D2D2D; // '----'
        private const uint typeEventHotKeyID = 0x686B6964;     // 'hkid'
        private const uint Signature = 0x53484D4B;             // 'SHMK'
        private const int eventNotHandledErr = -9874;

        private const uint cmdKey = 0x0100, shiftKey = 0x0200, optionKey = 0x0800, controlKey = 0x1000;
        private const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_WIN = 8;

        // Shared by every instance: one native handler for the process, never removed. The callback is a
        // static [UnmanagedCallersOnly] function, so there is no delegate the GC could collect.
        private static readonly object Gate = new object();
        private static readonly Dictionary<uint, Action> Actions = new Dictionary<uint, Action>();
        private static bool _handlerInstalled;
        private static IntPtr _handlerRef;
        private static uint _nextId = 1;

        private readonly List<(uint Id, IntPtr Ref)> _registered = new List<(uint, IntPtr)>();

        public bool Register(uint modifiers, uint virtualKey, Action action)
        {
            if (!Dispatcher.UIThread.CheckAccess())
                return Dispatcher.UIThread.Invoke(() => Register(modifiers, virtualKey, action));

            try
            {
                if (!MacKeyCodes.TryFromVirtualKey(virtualKey, out uint keyCode)) return false;
                if (!EnsureHandler()) return false;

                uint mods = 0;
                if ((modifiers & MOD_CONTROL) != 0) mods |= controlKey;
                if ((modifiers & MOD_ALT) != 0) mods |= optionKey;
                if ((modifiers & MOD_SHIFT) != 0) mods |= shiftKey;
                if ((modifiers & MOD_WIN) != 0) mods |= cmdKey;

                uint id;
                lock (Gate) id = _nextId++;
                var hotKeyId = new EventHotKeyID { Signature = Signature, Id = id };
                int status = RegisterEventHotKey(keyCode, mods, hotKeyId, GetApplicationEventTarget(), 0, out IntPtr hotKeyRef);
                if (status != 0 || hotKeyRef == IntPtr.Zero) return false;

                lock (Gate) Actions[id] = action;
                _registered.Add((id, hotKeyRef));
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("Registrar atalho global (macOS)", ex);
                return false;
            }
        }

        private static bool EnsureHandler()
        {
            if (_handlerInstalled) return true;
            var spec = new EventTypeSpec { EventClass = kEventClassKeyboard, EventKind = kEventHotKeyPressed };
            int status = InstallEventHandler(GetApplicationEventTarget(), &OnHotKey, 1, &spec, IntPtr.Zero, out _handlerRef);
            _handlerInstalled = status == 0;
            if (!_handlerInstalled) Log.Info("InstallEventHandler falhou: " + status);
            return _handlerInstalled;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int OnHotKey(IntPtr callRef, IntPtr evt, IntPtr userData)
        {
            try
            {
                EventHotKeyID id;
                int status = GetEventParameter(evt, kEventParamDirectObject, typeEventHotKeyID, IntPtr.Zero,
                    (nuint)sizeof(EventHotKeyID), IntPtr.Zero, &id);
                if (status != 0 || id.Signature != Signature) return eventNotHandledErr;

                Action? action;
                lock (Gate) Actions.TryGetValue(id.Id, out action);
                if (action == null) return eventNotHandledErr;

                // Run after the native event dispatch has unwound (the action may open windows).
                Dispatcher.UIThread.Post(() =>
                {
                    try { action(); }
                    catch (Exception ex) { Log.Error("Atalho global", ex); }
                });
                return 0;
            }
            catch (Exception)
            {
                // Nothing may escape into native code.
                return eventNotHandledErr;
            }
        }

        public void UnregisterAll()
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Invoke(UnregisterAll);
                return;
            }
            foreach (var (id, hotKeyRef) in _registered)
            {
                try { UnregisterEventHotKey(hotKeyRef); }
                catch (Exception ex) { Log.Error("Remover atalho global (macOS)", ex); }
                lock (Gate) Actions.Remove(id);
            }
            _registered.Clear();
        }

        public void Dispose() => UnregisterAll();
    }

    /// <summary>Win32 virtual-key codes to macOS virtual keycodes (kVK_*, physical ANSI layout positions).</summary>
    internal static class MacKeyCodes
    {
        private static readonly Dictionary<uint, uint> Map = Build();

        public static bool TryFromVirtualKey(uint vk, out uint keyCode) => Map.TryGetValue(vk, out keyCode);

        private static Dictionary<uint, uint> Build()
        {
            var m = new Dictionary<uint, uint>();

            // Letters: kVK_ANSI_A … kVK_ANSI_Z (the Mac codes follow the keyboard, not the alphabet).
            uint[] letters =
            {
                0x00, 0x0B, 0x08, 0x02, 0x0E, 0x03, 0x05, 0x04, 0x22, 0x26, 0x28, 0x25, 0x2E, // A-M
                0x2D, 0x1F, 0x23, 0x0C, 0x0F, 0x01, 0x11, 0x20, 0x09, 0x0D, 0x07, 0x10, 0x06, // N-Z
            };
            for (uint i = 0; i < 26; i++) m[0x41 + i] = letters[i];

            // Digits 0-9 (top row).
            uint[] digits = { 0x1D, 0x12, 0x13, 0x14, 0x15, 0x17, 0x16, 0x1A, 0x1C, 0x19 };
            for (uint i = 0; i < 10; i++) m[0x30 + i] = digits[i];

            // F1-F20 (VK_F1 = 0x70).
            uint[] function =
            {
                0x7A, 0x78, 0x63, 0x76, 0x60, 0x61, 0x62, 0x64, 0x65, 0x6D, // F1-F10
                0x67, 0x6F, 0x69, 0x6B, 0x71, 0x6A, 0x40, 0x4F, 0x50, 0x5A, // F11-F20
            };
            for (uint i = 0; i < 20; i++) m[0x70 + i] = function[i];

            // Numeric keypad 0-9 (VK_NUMPAD0 = 0x60).
            uint[] keypad = { 0x52, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5B, 0x5C };
            for (uint i = 0; i < 10; i++) m[0x60 + i] = keypad[i];
            m[0x6A] = 0x43; // VK_MULTIPLY  -> kVK_ANSI_KeypadMultiply
            m[0x6B] = 0x45; // VK_ADD       -> kVK_ANSI_KeypadPlus
            m[0x6C] = 0x4C; // VK_SEPARATOR -> kVK_ANSI_KeypadEnter
            m[0x6D] = 0x4E; // VK_SUBTRACT  -> kVK_ANSI_KeypadMinus
            m[0x6E] = 0x41; // VK_DECIMAL   -> kVK_ANSI_KeypadDecimal
            m[0x6F] = 0x4B; // VK_DIVIDE    -> kVK_ANSI_KeypadDivide
            m[0x0C] = 0x47; // VK_CLEAR     -> kVK_ANSI_KeypadClear

            m[0x08] = 0x33; // VK_BACK   -> kVK_Delete
            m[0x09] = 0x30; // VK_TAB    -> kVK_Tab
            m[0x0D] = 0x24; // VK_RETURN -> kVK_Return
            m[0x1B] = 0x35; // VK_ESCAPE -> kVK_Escape
            m[0x20] = 0x31; // VK_SPACE  -> kVK_Space

            m[0x21] = 0x74; // VK_PRIOR  -> kVK_PageUp
            m[0x22] = 0x79; // VK_NEXT   -> kVK_PageDown
            m[0x23] = 0x77; // VK_END    -> kVK_End
            m[0x24] = 0x73; // VK_HOME   -> kVK_Home
            m[0x25] = 0x7B; // VK_LEFT   -> kVK_LeftArrow
            m[0x26] = 0x7E; // VK_UP     -> kVK_UpArrow
            m[0x27] = 0x7C; // VK_RIGHT  -> kVK_RightArrow
            m[0x28] = 0x7D; // VK_DOWN   -> kVK_DownArrow
            m[0x2D] = 0x72; // VK_INSERT -> kVK_Help (the key in the Insert position)
            m[0x2E] = 0x75; // VK_DELETE -> kVK_ForwardDelete

            // PC keys without a Mac equivalent sit where F13-F15 are on Apple keyboards
            // (PC keyboards plugged into a Mac send exactly these codes).
            m[0x2C] = 0x69; // VK_SNAPSHOT (Print Screen) -> kVK_F13
            m[0x91] = 0x6B; // VK_SCROLL                   -> kVK_F14
            m[0x13] = 0x71; // VK_PAUSE                    -> kVK_F15

            m[0xBA] = 0x29; // VK_OEM_1      ;  -> kVK_ANSI_Semicolon
            m[0xBB] = 0x18; // VK_OEM_PLUS   =  -> kVK_ANSI_Equal
            m[0xBC] = 0x2B; // VK_OEM_COMMA  ,  -> kVK_ANSI_Comma
            m[0xBD] = 0x1B; // VK_OEM_MINUS  -  -> kVK_ANSI_Minus
            m[0xBE] = 0x2F; // VK_OEM_PERIOD .  -> kVK_ANSI_Period
            m[0xBF] = 0x2C; // VK_OEM_2      /  -> kVK_ANSI_Slash
            m[0xC0] = 0x32; // VK_OEM_3      `  -> kVK_ANSI_Grave
            m[0xDB] = 0x21; // VK_OEM_4      [  -> kVK_ANSI_LeftBracket
            m[0xDC] = 0x2A; // VK_OEM_5      \  -> kVK_ANSI_Backslash
            m[0xDD] = 0x1E; // VK_OEM_6      ]  -> kVK_ANSI_RightBracket
            m[0xDE] = 0x27; // VK_OEM_7      '  -> kVK_ANSI_Quote
            m[0xE2] = 0x0A; // VK_OEM_102       -> kVK_ISO_Section
            return m;
        }
    }
}
