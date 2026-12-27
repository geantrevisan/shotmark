using System;
using System.IO;
using Avalonia.Media.Imaging;
using ShotMark.Core;

namespace ShotMark.Services
{
    /// <summary>
    /// PNG files handed to other programs (dragging a capture out). They must outlive the drop, because the
    /// other program may read the file later, so old ones are removed the next time one is written. The folder
    /// is the user's own: captures do not belong in a temp folder that other accounts can read.
    /// </summary>
    internal static class TempImages
    {
        private static readonly TimeSpan Lifetime = TimeSpan.FromDays(2);

        private static string Folder => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "ShotMark", "temp");

        /// <summary>Writes the image and returns the path. Safe to call on any thread.</summary>
        public static string WritePng(Bitmap image, string name)
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(Folder);
            else Directory.CreateDirectory(Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            RemoveOld();
            foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            if (string.IsNullOrWhiteSpace(name)) name = "Captura";
            string path = Path.Combine(Folder, name + ".png");
            File.WriteAllBytes(path, ImageUtil.CachedPng(image));
            return path;
        }

        private static void RemoveOld()
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(Folder, "*.png"))
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > Lifetime) File.Delete(file);
                }
            }
            catch (Exception)
            {
                // Still in use by another program: next time.
            }
        }
    }
}
