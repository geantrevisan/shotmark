using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using ShotMark.Platform;

namespace ShotMark.Services
{
    /// <summary>Copies text (colour codes, OCR results, messages) so that other programs can paste it.</summary>
    public static class TextClipboard
    {
        public static async Task<bool> SetAsync(TopLevel? owner, string text)
        {
            ImageClipboard.Cancel(); // neither a picture on its way nor later edits may replace the text
            try
            {
#if HAS_LINUX_BACKEND
                if (PlatformServices.Current is ShotMark.Platform.Linux.LinuxPlatform linux && linux.SetClipboardText(text))
                    return true;
#endif
#if HAS_WINDOWS_BACKEND
                if (ShotMark.Platform.Windows.WindowsClipboard.SetText(text)) return true;
#endif
                if (owner?.Clipboard is { } clipboard)
                {
                    await clipboard.SetTextAsync(text);
                    return true;
                }
            }
            catch (Exception ex)
            {
                Log.Error("Copiar texto", ex);
            }
            return false;
        }
    }
}
