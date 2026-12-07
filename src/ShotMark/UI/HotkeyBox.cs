using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using ShotMark.Core;

namespace ShotMark.UI
{
    /// <summary>Read-only text box that records the next key combination the user presses.</summary>
    public sealed class HotkeyBox : TextBox
    {
        private HotkeySetting _hotkey = new HotkeySetting();

        public HotkeyBox()
        {
            IsReadOnly = true;
            CaretBrush = Brushes.Transparent;
            Cursor = new Cursor(StandardCursorType.Hand);
            MinWidth = 210;
            ContextMenu = null;
            ContextFlyout = null;
            Text = _hotkey.ToString();
        }

        // Looks like every other text box.
        protected override Type StyleKeyOverride => typeof(TextBox);

        public HotkeySetting Hotkey
        {
            get => _hotkey.Clone();
            set
            {
                _hotkey = value?.Clone() ?? new HotkeySetting();
                Text = _hotkey.ToString();
            }
        }

        protected override void OnGotFocus(GotFocusEventArgs e)
        {
            base.OnGotFocus(e);
            Text = "Pressione a combinação…";
        }

        protected override void OnLostFocus(RoutedEventArgs e)
        {
            base.OnLostFocus(e);
            Text = _hotkey.ToString();
        }

        private void LeaveFocus()
        {
            TopLevel.GetTopLevel(this)?.FocusManager?.ClearFocus();
            // Whether or not that raised LostFocus, show the value.
            if (!IsFocused) Text = _hotkey.ToString();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            // The text box itself never handles keys: every press is either a hotkey or ignored.
            var key = e.Key;
            if (key == Key.Tab) return; // keyboard navigation goes on
            e.Handled = true;

            // X11 reports Print Screen as "Print"; it is stored as on Windows (VK_SNAPSHOT).
            if (key == Key.Print) key = Key.Snapshot;

            if (KeyMap.IsModifier(key)) return; // wait for the real key
            switch (key)
            {
                case Key.None:
                    return;
                case Key.Escape:
                    LeaveFocus();
                    return;
                case Key.Back:
                case Key.Delete:
                    _hotkey = new HotkeySetting();
                    LeaveFocus();
                    return;
            }

            uint mods = KeyMap.ToModifiers(e.KeyModifiers);
            bool functionKey = key >= Key.F1 && key <= Key.F24;
            if (mods == 0 && !functionKey)
            {
                Text = "Use Ctrl, Alt ou Shift + tecla";
                return;
            }

            uint vk = KeyMap.ToVirtualKey(key);
            if (vk == 0) return; // a key with no code to store

            _hotkey = new HotkeySetting(mods, vk);
            LeaveFocus();
        }

        protected override void OnTextInput(TextInputEventArgs e)
        {
            e.Handled = true;
        }
    }
}
