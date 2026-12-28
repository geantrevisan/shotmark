using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using ShotMark.Platform;

namespace ShotMark.UI
{
    /// <summary>Drags a file out of ShotMark into another program (e-mail, chat, file manager).</summary>
    internal static class FileDrag
    {
        /// <summary>
        /// To be called from a pointer event with the left button down; completes when the button is released.
        /// True when a program took the file.
        /// </summary>
        public static async Task<bool> RunAsync(PointerEventArgs e, TopLevel owner, string path)
        {
#if HAS_LINUX_BACKEND
            if (PlatformServices.Current is ShotMark.Platform.Linux.LinuxPlatform)
                return await ShotMark.Platform.Linux.X11DragSource.DragFileAsync(path);
#endif
            var file = await owner.StorageProvider.TryGetFileFromPathAsync(path);
            if (file == null) return false;
            var data = new DataTransfer();
            data.Add(DataTransferItem.CreateFile(file));
            return await DragDrop.DoDragDropAsync(e, data, DragDropEffects.Copy) != DragDropEffects.None;
        }
    }
}
