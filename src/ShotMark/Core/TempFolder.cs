using System;
using System.IO;

namespace ShotMark.Core
{
    /// <summary>
    /// The folder for working files (images printed, copied as a file or dragged out, OCR input, updates).
    /// They show the user's screen, so nobody else may read or replace them. Windows and macOS have a temporary
    /// folder per user; on Linux it is /tmp, shared by every account, so ~/.cache/ShotMark (mode 0700) is used.
    /// </summary>
    internal static class TempFolder
    {
        private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

        /// <summary>Long enough for a file that was copied to be pasted days later.</summary>
        private static readonly TimeSpan KeepFor = TimeSpan.FromDays(3);

        private static readonly object Gate = new object();
        private static string? _root;

        /// <summary>The folder, created if needed.</summary>
        public static string Root
        {
            get
            {
                lock (Gate)
                {
                    if (_root == null || !Directory.Exists(_root)) _root = Create();
                    return _root;
                }
            }
        }

        /// <summary>A path that does not exist yet, for a file deleted right after use.</summary>
        public static string NewFile(string prefix, string extension) =>
            Path.Combine(Root, prefix + "-" + Guid.NewGuid().ToString("N") + extension);

        private static string SharedFolder => Path.Combine(Path.GetTempPath(), "ShotMark");

        private static string Create()
        {
            if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
                return Directory.CreateDirectory(SharedFolder).FullName;

            try
            {
                string? cache = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
                if (string.IsNullOrEmpty(cache) || !Path.IsPathRooted(cache))
                {
                    string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    if (string.IsNullOrEmpty(home)) throw new DirectoryNotFoundException("HOME");
                    cache = Path.Combine(home, ".cache");
                }
                string folder = Path.Combine(cache, "ShotMark");
                if (TryOwn(folder)) return folder;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // No usable home folder: a random folder in /tmp, also private.
            }
            return Directory.CreateTempSubdirectory("shotmark-").FullName;
        }

        /// <summary>Creates the folder or closes it to others. False when it is not ours: only the owner may change the mode.</summary>
        private static bool TryOwn(string folder)
        {
            if (OperatingSystem.IsWindows()) return true;
            Directory.CreateDirectory(folder, OwnerOnly);
            try
            {
                File.SetUnixFileMode(folder, OwnerOnly);
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>Deletes what was left behind days ago. Never throws; for a worker thread.</summary>
        public static void DeleteOld()
        {
            try { DeleteOldIn(Root, KeepFor); }
            catch (Exception) { /* next time */ }

            if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) return;
            try
            {
                // Up to version 1.2.1 the files went to /tmp/ShotMark. Someone else's folder (or link) is left alone.
                var old = new DirectoryInfo(SharedFolder);
                if (old.Exists && old.LinkTarget == null && TryOwn(old.FullName))
                {
                    DeleteOldIn(old.FullName, KeepFor);
                    if (Directory.GetFileSystemEntries(old.FullName).Length == 0) old.Delete();
                }
            }
            catch (Exception) { /* next time */ }
        }

        internal static void DeleteOldIn(string folder, TimeSpan keepFor)
        {
            DateTime limit = DateTime.UtcNow - keepFor;
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            {
                try
                {
                    if (entry is DirectoryInfo dir && dir.LinkTarget == null)
                    {
                        DeleteOldIn(dir.FullName, keepFor);
                        if (dir.LastWriteTimeUtc < limit && Directory.GetFileSystemEntries(dir.FullName).Length == 0) dir.Delete();
                    }
                    else if (entry.LastWriteTimeUtc < limit)
                    {
                        entry.Delete();
                    }
                }
                catch (Exception)
                {
                    // In use or gone.
                }
            }
        }
    }
}
