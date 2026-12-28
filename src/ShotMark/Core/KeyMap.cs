using System.Collections.Generic;
using Avalonia.Input;

namespace ShotMark.Core
{
    /// <summary>
    /// Converts between Avalonia keys and Win32 virtual-key codes. Hotkeys are stored as MOD_* flags plus a
    /// virtual-key code on every system (the settings file keeps its Windows format).
    /// </summary>
    public static class KeyMap
    {
        private static readonly Dictionary<Key, uint> ToVk = new Dictionary<Key, uint>();
        private static readonly Dictionary<uint, Key> FromVk = new Dictionary<uint, Key>();

        static KeyMap()
        {
            void Map(Key key, uint vk)
            {
                ToVk[key] = vk;
                if (!FromVk.ContainsKey(vk)) FromVk[vk] = key;
            }

            Map(Key.Cancel, 0x03);
            Map(Key.Back, 0x08);
            Map(Key.Tab, 0x09);
            Map(Key.Clear, 0x0C);
            Map(Key.Return, 0x0D);
            Map(Key.Pause, 0x13);
            Map(Key.CapsLock, 0x14);
            Map(Key.Escape, 0x1B);
            Map(Key.Space, 0x20);
            Map(Key.PageUp, 0x21);
            Map(Key.PageDown, 0x22);
            Map(Key.End, 0x23);
            Map(Key.Home, 0x24);
            Map(Key.Left, 0x25);
            Map(Key.Up, 0x26);
            Map(Key.Right, 0x27);
            Map(Key.Down, 0x28);
            Map(Key.Select, 0x29);
            Map(Key.Print, 0x2A);
            Map(Key.Execute, 0x2B);
            Map(Key.Snapshot, 0x2C);
            Map(Key.Insert, 0x2D);
            Map(Key.Delete, 0x2E);
            Map(Key.Help, 0x2F);
            for (int i = 0; i <= 9; i++) Map(Key.D0 + i, (uint)(0x30 + i));
            for (int i = 0; i < 26; i++) Map(Key.A + i, (uint)(0x41 + i));
            Map(Key.LWin, 0x5B);
            Map(Key.RWin, 0x5C);
            Map(Key.Apps, 0x5D);
            Map(Key.Sleep, 0x5F);
            for (int i = 0; i <= 9; i++) Map(Key.NumPad0 + i, (uint)(0x60 + i));
            Map(Key.Multiply, 0x6A);
            Map(Key.Add, 0x6B);
            Map(Key.Separator, 0x6C);
            Map(Key.Subtract, 0x6D);
            Map(Key.Decimal, 0x6E);
            Map(Key.Divide, 0x6F);
            for (int i = 0; i < 24; i++) Map(Key.F1 + i, (uint)(0x70 + i));
            Map(Key.NumLock, 0x90);
            Map(Key.Scroll, 0x91);
            Map(Key.LeftShift, 0xA0);
            Map(Key.RightShift, 0xA1);
            Map(Key.LeftCtrl, 0xA2);
            Map(Key.RightCtrl, 0xA3);
            Map(Key.LeftAlt, 0xA4);
            Map(Key.RightAlt, 0xA5);
            Map(Key.BrowserBack, 0xA6);
            Map(Key.BrowserForward, 0xA7);
            Map(Key.BrowserRefresh, 0xA8);
            Map(Key.BrowserStop, 0xA9);
            Map(Key.BrowserSearch, 0xAA);
            Map(Key.BrowserFavorites, 0xAB);
            Map(Key.BrowserHome, 0xAC);
            Map(Key.VolumeMute, 0xAD);
            Map(Key.VolumeDown, 0xAE);
            Map(Key.VolumeUp, 0xAF);
            Map(Key.MediaNextTrack, 0xB0);
            Map(Key.MediaPreviousTrack, 0xB1);
            Map(Key.MediaStop, 0xB2);
            Map(Key.MediaPlayPause, 0xB3);
            Map(Key.LaunchMail, 0xB4);
            Map(Key.SelectMedia, 0xB5);
            Map(Key.LaunchApplication1, 0xB6);
            Map(Key.LaunchApplication2, 0xB7);
            Map(Key.OemSemicolon, 0xBA);
            Map(Key.OemPlus, 0xBB);
            Map(Key.OemComma, 0xBC);
            Map(Key.OemMinus, 0xBD);
            Map(Key.OemPeriod, 0xBE);
            Map(Key.OemQuestion, 0xBF);
            Map(Key.OemTilde, 0xC0);
            Map(Key.AbntC1, 0xC1);
            Map(Key.AbntC2, 0xC2);
            Map(Key.OemOpenBrackets, 0xDB);
            Map(Key.OemPipe, 0xDC);
            Map(Key.OemCloseBrackets, 0xDD);
            Map(Key.OemQuotes, 0xDE);
            Map(Key.Oem8, 0xDF);
            Map(Key.OemBackslash, 0xE2);
        }

        /// <summary>The Win32 virtual-key code of a key (0 when it has none).</summary>
        public static uint ToVirtualKey(Key key) => ToVk.TryGetValue(key, out var vk) ? vk : 0;

        /// <summary>The key for a Win32 virtual-key code (Key.None when unknown).</summary>
        public static Key FromVirtualKey(uint virtualKey) => FromVk.TryGetValue(virtualKey, out var key) ? key : Key.None;

        /// <summary>Avalonia modifiers as Win32 MOD_* flags (Meta/Command counts as the Windows key).</summary>
        public static uint ToModifiers(KeyModifiers modifiers)
        {
            uint m = 0;
            if ((modifiers & KeyModifiers.Alt) != 0) m |= HotkeySetting.ModAlt;
            if ((modifiers & KeyModifiers.Control) != 0) m |= HotkeySetting.ModControl;
            if ((modifiers & KeyModifiers.Shift) != 0) m |= HotkeySetting.ModShift;
            if ((modifiers & KeyModifiers.Meta) != 0) m |= HotkeySetting.ModWin;
            return m;
        }

        public static KeyModifiers FromModifiers(uint modifiers)
        {
            var m = KeyModifiers.None;
            if ((modifiers & HotkeySetting.ModAlt) != 0) m |= KeyModifiers.Alt;
            if ((modifiers & HotkeySetting.ModControl) != 0) m |= KeyModifiers.Control;
            if ((modifiers & HotkeySetting.ModShift) != 0) m |= KeyModifiers.Shift;
            if ((modifiers & HotkeySetting.ModWin) != 0) m |= KeyModifiers.Meta;
            return m;
        }

        /// <summary>True for Shift, Ctrl, Alt and the Windows/Command keys (they cannot be a hotkey by themselves).</summary>
        public static bool IsModifier(Key key) => key switch
        {
            Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin => true,
            _ => false,
        };

        /// <summary>Name shown to the user for a key ("Print Screen", "7", "F5", "X"...).</summary>
        public static string DisplayName(Key key) => key switch
        {
            Key.Snapshot => "Print Screen",
            >= Key.D0 and <= Key.D9 => ((int)key - (int)Key.D0).ToString(),
            Key.OemPlus => "+",
            Key.OemMinus => "-",
            _ => key.ToString(),
        };

        /// <summary>Name shown to the user for a Win32 virtual-key code.</summary>
        public static string DisplayName(uint virtualKey) => DisplayName(FromVirtualKey(virtualKey));

        /// <summary>The character a key gives without modifiers in the current keyboard layout ('\0' = none or unknown).</summary>
        public static char BaseCharacter(Key key, string? keySymbol)
        {
            if (keySymbol is { Length: 1 } && !char.IsControl(keySymbol[0])) return keySymbol[0];
            // With Ctrl held Windows gives no text for the key: ask the layout itself.
            uint c = LayoutCharacter(ToVirtualKey(key));
            return (c & 0x80000000) != 0 ? '\0' : (char)(c & 0xFFFF); // top bit: a dead key
        }

        private static uint LayoutCharacter(uint vk)
        {
#if WINDOWS
            return Platform.Windows.NativeMethods.MapVirtualKey(vk, 2); // MAPVK_VK_TO_CHAR
#else
            return 0; // the other systems name the keys after the layout, or give the text
#endif
        }

        /// <summary>Whether some key of the layout gives a bracket by itself; the names of the keys are then irrelevant.</summary>
        public static bool LayoutHasBrackets
        {
            get
            {
                for (uint vk = 0xBA; vk <= 0xE2; vk++)
                    if (LayoutCharacter(vk) is '[' or ']') return true;
                return false;
            }
        }
    }
}
