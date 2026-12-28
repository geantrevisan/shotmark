using System;
using System.IO;
using System.Linq;

namespace ShotMark.Services
{
    /// <summary>
    /// Where programs cannot register global hotkeys (Wayland), the desktop itself can start a capture: the user
    /// creates a keyboard shortcut in the system settings that runs one of these commands.
    /// </summary>
    internal static class SystemShortcut
    {
        /// <summary>The full command line (ShotMark is not on the PATH), ready to paste in the system settings.</summary>
        /// <param name="option">--capture, --window or --fullscreen.</param>
        public static string Command(string option)
        {
            string exe = ExecutablePath;
            bool plain = exe.All(c => char.IsLetterOrDigit(c) || "/._-+".Contains(c));
            return (plain ? exe : "\"" + exe.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("$", "\\$").Replace("`", "\\`") + "\"") + " " + option;
        }

        public static string ExecutablePath
        {
            get
            {
                // An AppImage runs from a temporary mount: the image file itself is what must be started.
                string? exe = Environment.GetEnvironmentVariable("APPIMAGE");
                if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) exe = Environment.ProcessPath;
                return string.IsNullOrEmpty(exe) ? "ShotMark" : exe;
            }
        }
    }
}
