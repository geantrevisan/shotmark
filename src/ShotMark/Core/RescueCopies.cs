using System;
using System.IO;
using ShotMark.Services;

namespace ShotMark.Core
{
    /// <summary>
    /// Last resort for edits that could not be written to the library while the system was shutting down: a copy in
    /// the application data folder, brought back into the library the next time the editor opens.
    /// </summary>
    internal static class RescueCopies
    {
        private static string Folder => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "ShotMark", "recuperadas");

        public static void Save(CaptureDocument doc)
        {
            if (doc.SaveError is SavedToCopyException) return; // the last attempt left these very edits beside the file
            try
            {
                Directory.CreateDirectory(Folder);
                string name = doc.FilePath != null ? Path.GetFileNameWithoutExtension(doc.FilePath) : AppSettings.Current.BuildFileName(DateTime.Now);
                DocumentStore.Save(doc, Free(Folder, name));
                Log.Info("Captura guardada para recuperação: " + doc.FilePath);
            }
            catch (Exception ex)
            {
                Log.Error("Guardar captura para recuperação", ex);
            }
        }

        /// <summary>Moves the copies into the library. Returns how many came back.</summary>
        public static int Restore()
        {
            int count = 0;
            try
            {
                if (!Directory.Exists(Folder)) return 0;
                foreach (string file in Directory.GetFiles(Folder, "*" + DocumentStore.Extension))
                {
                    Directory.CreateDirectory(Library.Folder);
                    File.Move(file, Free(Library.Folder, Path.GetFileNameWithoutExtension(file) + " (recuperada)"));
                    count++;
                }
            }
            catch (Exception ex)
            {
                Log.Error("Recuperar capturas", ex);
            }
            return count;
        }

        private static string Free(string folder, string name)
        {
            string path = Path.Combine(folder, name + DocumentStore.Extension);
            for (int i = 2; File.Exists(path); i++) path = Path.Combine(folder, $"{name} ({i}){DocumentStore.Extension}");
            return path;
        }
    }
}
