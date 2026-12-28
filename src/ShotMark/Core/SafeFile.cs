using System;
using System.IO;
using System.Threading;

namespace ShotMark.Core
{
    /// <summary>
    /// Writes a small file through a temporary one, so a crash or power loss in the middle never leaves it
    /// cut short (a damaged settings.json would silently bring back the default hotkeys).
    /// </summary>
    internal static class SafeFile
    {
        public static void WriteAllText(string path, string text)
        {
            string temp = path + ".tmp";
            try
            {
                File.WriteAllText(temp, text);
                try
                {
                    Retry(() => File.Move(temp, path, overwrite: true), 20, 60);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Another program (antivirus, sync) holds the file against being replaced: write it in place.
                    File.WriteAllText(path, text);
                }
            }
            finally
            {
                TryDelete(temp); // e.g. the disk is full
            }
        }

        /// <summary>
        /// Opens a file letting others write to it or delete it meanwhile. Windows may still refuse to replace it
        /// while it is open, so close it as soon as it has been read.
        /// </summary>
        public static FileStream OpenShared(string path) =>
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        /// <summary>
        /// Runs the action again after each wait while it fails the way a file held for a moment by another program
        /// (antivirus, OneDrive, backup, indexer) does. The last error is thrown.
        /// </summary>
        public static void Retry(Action action, params int[] waitsMs)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    action();
                    return;
                }
                catch (Exception ex) when (attempt < waitsMs.Length && IsPassing(ex))
                {
                    Thread.Sleep(waitsMs[attempt]);
                }
            }
        }

        /// <summary>False for errors that waiting does not solve (full disk, missing folder, no permission).</summary>
        private static bool IsPassing(Exception ex)
        {
            // Replacing a file in use is "access denied" on Windows; elsewhere that is really about permissions.
            if (ex is UnauthorizedAccessException) return OperatingSystem.IsWindows();
            if (ex is not IOException || ex is DirectoryNotFoundException or FileNotFoundException or PathTooLongException) return false;
            const int diskFull = unchecked((int)0x80070070), handleDiskFull = unchecked((int)0x80070027), enospc = 28;
            return ex.HResult is not (diskFull or handleDiskFull or enospc);
        }

        public static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (Exception) { /* a leftover does no harm */ }
        }
    }
}
