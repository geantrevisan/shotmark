using System;
using System.IO;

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
            File.WriteAllText(temp, text);
            try
            {
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Another program (antivirus, sync) holds the file against being replaced: write it in place.
                File.WriteAllText(path, text);
                File.Delete(temp);
            }
        }
    }
}
