using System;

namespace ShotMark.Platform
{
    /// <summary>
    /// Picks the backend for the system the app is running on. The backends live in Platform/Windows,
    /// Platform/Linux and Platform/Mac; the project file defines HAS_*_BACKEND when the entry class of a
    /// backend exists (Platform/Windows/WindowsPlatform.cs, Platform/Linux/LinuxPlatform.cs,
    /// Platform/Mac/MacPlatform.cs), so the app builds and runs (without capture) before they are written.
    /// </summary>
    public static class PlatformFactory
    {
        public static IPlatform Create()
        {
#if WINDOWS
#if HAS_WINDOWS_BACKEND
            return new ShotMark.Platform.Windows.WindowsPlatform();
#else
            return new NullPlatform();
#endif
#else
#if HAS_LINUX_BACKEND
            if (OperatingSystem.IsLinux()) return new ShotMark.Platform.Linux.LinuxPlatform();
#endif
#if HAS_MAC_BACKEND
            if (OperatingSystem.IsMacOS()) return new ShotMark.Platform.Mac.MacPlatform();
#endif
            return new NullPlatform();
#endif
        }
    }
}
