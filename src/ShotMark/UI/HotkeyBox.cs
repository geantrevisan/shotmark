using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using ShotMark.Core;

namespace ShotMark.UI
{
    /// <summary>
    /// Read-only text box that records the next key combination the user presses. While it waits, ShotMark's own
    /// global hotkeys are off: they would take the keys before the box sees them, and start a capture.
    /// </summary>
    public sealed class HotkeyBox : TextBox
    {
        private HotkeySetting _hotkey = new HotkeySetting();
        private WindowBase? _window;
        private bool _recording;
        private bool _finished;

        /// <summary>The user recorded or removed a combination.</summary>
        public event EventHandler? HotkeyChanged;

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
            StartRecording();
        }

        protected override void OnLostFocus(RoutedEventArgs e)
        {
            base.OnLostFocus(e);
            StopRecording();
        }

        private void StartRecording()
        {
            Text = "Pressione a combinação…";
            _finished = false;
            if (_recording) return;
            _recording = true;
            (Application.Current as App)?.SuspendHotkeys();
        }

        private void StopRecording()
        {
            Text = _hotkey.ToString();
            if (!_recording) return;
            _recording = false;
            (Application.Current as App)?.ResumeHotkeys();
        }

        // Another program in front, or the window closed, with the box still focused: the hotkeys must come back.
        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            _window = TopLevel.GetTopLevel(this) as WindowBase;
            if (_window == null) return;
            _window.Deactivated += Window_Deactivated;
            _window.Activated += Window_Activated;
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            StopRecording();
            if (_window == null) return;
            _window.Deactivated -= Window_Deactivated;
            _window.Activated -= Window_Activated;
            _window = null;
        }

        private void Window_Deactivated(object? sender, EventArgs e) => StopRecording();

        private void Window_Activated(object? sender, EventArgs e)
        {
            if (IsFocused) StartRecording();
        }

        private void LeaveFocus()
        {
            // The window itself takes the focus: after ClearFocus() it would give it back to this box the next
            // time it is activated, and the box would start to record again on its own.
            if (TopLevel.GetTopLevel(this) is { } top)
            {
                top.Focusable = true;
                top.Focus();
            }
            // Whether or not that raised LostFocus, show the value.
            if (!IsFocused) StopRecording();
        }

        /// <summary>
        /// Shows the result, but keeps the focus until the keys are released: with the global hotkeys back, a key
        /// still held (and repeating) would start a capture.
        /// </summary>
        private void Finish(HotkeySetting hotkey)
        {
            bool changed = hotkey.Modifiers != _hotkey.Modifiers || hotkey.Key != _hotkey.Key;
            _hotkey = hotkey;
            _finished = true;
            Text = _hotkey.ToString();
            if (changed) HotkeyChanged?.Invoke(this, EventArgs.Empty);
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            if (OperatingSystem.IsWindows() && e.Key == Key.Snapshot) OnKeyDown(e); // reported only on release
            if (_finished) LeaveFocus();
            e.Handled = true;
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
                    Finish(_hotkey);
                    return;
                case Key.Back:
                case Key.Delete:
                    Finish(new HotkeySetting());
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

            Finish(new HotkeySetting(mods, vk));
        }

        protected override void OnTextInput(TextInputEventArgs e)
        {
            e.Handled = true;
        }
    }
}
