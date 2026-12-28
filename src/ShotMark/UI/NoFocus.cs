using System;
using Avalonia.Controls;
using ShotMark.Platform;

namespace ShotMark.UI
{
    /// <summary>
    /// Windows that can be clicked without taking the keyboard away from the program in use.
    /// <c>ShowActivated = false</c> only covers the moment they open.
    /// </summary>
    internal static class NoFocus
    {
        /// <summary>Call before the window is shown.</summary>
        public static void NeverTakeFocus(this Window window)
        {
            if (OperatingSystem.IsWindows())
            {
                Win32Properties.AddWndProcHookCallback(window, (IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                {
                    if (msg != 0x0021 /* WM_MOUSEACTIVATE */) return IntPtr.Zero;
                    handled = true;
                    return new IntPtr(3); // MA_NOACTIVATE
                });
                return;
            }
            PlatformServices.Current.ApplyTraits(window, WindowTraits.NoFocus);
            window.Opened += (_, _) => PlatformServices.Current.ApplyTraits(window, WindowTraits.NoFocus);
        }
    }
}
