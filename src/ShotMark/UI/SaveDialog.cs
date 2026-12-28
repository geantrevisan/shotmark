using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using ShotMark.Core;

namespace ShotMark.UI
{
    /// <summary>The "save as" dialog, shared by the editor and the capture action bar.</summary>
    internal static class SaveDialog
    {
        /// <summary>The formats an image can be exported to, in the order they are offered.</summary>
        public static IReadOnlyList<FilePickerFileType> ImageTypes { get; } = new[]
        {
            FileType("PNG (*.png)", "png"),
            FileType("JPEG (*.jpg)", "jpg", "jpeg"),
            FileType("Bitmap (*.bmp)", "bmp"),
            FileType("GIF (*.gif)", "gif"),
            FileType("TIFF (*.tif)", "tif", "tiff"),
            FileType("PDF (*.pdf)", "pdf"),
        };

        public static FilePickerFileType FileType(string name, params string[] extensions) =>
            new FilePickerFileType(name) { Patterns = extensions.Select(x => "*." + x).ToArray() };

        /// <summary>Asks where to export an image; the default format is the one from the settings.</summary>
        public static Task<string?> PickImagePathAsync(TopLevel owner, string fileName)
        {
            int selected = AppSettings.Current.ExportFormat == "jpg" ? 1 : AppSettings.Current.ExportFormat == "bmp" ? 2 : 0;
            return PickPathAsync(owner, ImageTypes, selected, fileName, DefaultFolder(Environment.SpecialFolder.MyPictures));
        }

        /// <summary>Shows the save dialog; the returned path always carries one of the offered extensions.</summary>
        public static async Task<string?> PickPathAsync(TopLevel owner, IReadOnlyList<FilePickerFileType> types, int selected, string fileName, string folder)
        {
            selected = Math.Max(0, Math.Min(types.Count - 1, selected));
            // The Linux dialogs confirm the name as typed; the extension is added after that ("foto" → "foto.png",
            // by Avalonia or below), so the question about the real file has to be asked here.
            bool askHere = OperatingSystem.IsLinux();
            while (true)
            {
                var result = await owner.StorageProvider.SaveFilePickerWithResultAsync(new FilePickerSaveOptions
                {
                    FileTypeChoices = types,
                    SuggestedFileType = types[selected],
                    DefaultExtension = ExtensionOf(types[selected]),
                    SuggestedFileName = fileName,
                    SuggestedStartLocation = await StartFolderAsync(owner, folder),
                    ShowOverwritePrompt = !askHere,
                });
                string? typed = result.File?.TryGetLocalPath();
                if (string.IsNullOrEmpty(typed)) return null;

                var type = result.SelectedFileType ?? types[selected];
                string path = WithKnownExtension(typed, types, type);
                if (!File.Exists(path) || (path == typed && !askHere)) return path;
                var answer = await MessageBox.ShowAsync(owner as Window, $"O arquivo \"{Path.GetFileName(path)}\" já existe. Deseja substituí-lo?",
                    "Salvar", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning);
                if (answer == MessageBoxResult.Yes) return path;
                if (answer != MessageBoxResult.No) return null;

                // No: choose again, starting from the same choice.
                fileName = Path.GetFileName(typed);
                folder = Path.GetDirectoryName(typed) ?? folder;
                for (int i = 0; i < types.Count; i++)
                    if (types[i].Name == type.Name) selected = i;
            }
        }

        /// <summary>
        /// Some dialogs (GTK, portals) return the name exactly as typed, without the extension of the chosen
        /// type. "Captura 2026-12-27 18.32.11" has no extension either: ".11" is not one of the offered ones.
        /// </summary>
        public static string WithKnownExtension(string path, IReadOnlyList<FilePickerFileType> types, FilePickerFileType chosen)
        {
            string ext = Path.GetExtension(path).TrimStart('.');
            bool known = types.Any(t => t.Patterns != null && t.Patterns.Any(p => string.Equals(p.TrimStart('*', '.'), ext, StringComparison.OrdinalIgnoreCase)));
            return known ? path : path.TrimEnd('.') + "." + ExtensionOf(chosen);
        }

        /// <summary>Writes the image in the format of the file's extension. Safe to call on any thread.</summary>
        public static void WriteImage(Bitmap image, string path)
        {
            if (string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase))
                PdfWriter.WriteImage(image, path);
            else
                ImageUtil.SaveImage(image, path);
        }

        /// <summary>A folder of the user, or the home folder where the system does not have it.</summary>
        public static string DefaultFolder(Environment.SpecialFolder folder)
        {
            string path = Environment.GetFolderPath(folder);
            return string.IsNullOrEmpty(path) ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : path;
        }

        private static string ExtensionOf(FilePickerFileType type) =>
            (type.Patterns?.FirstOrDefault() ?? "*.png").TrimStart('*', '.');

        private static async Task<IStorageFolder?> StartFolderAsync(TopLevel owner, string path)
        {
            try
            {
                return string.IsNullOrEmpty(path) || !Directory.Exists(path) ? null : await owner.StorageProvider.TryGetFolderFromPathAsync(path);
            }
            catch (Exception)
            {
                return null; // the dialog opens in its default folder
            }
        }
    }
}
