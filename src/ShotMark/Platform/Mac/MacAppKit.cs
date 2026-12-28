using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using ShotMark.Core;
using ShotMark.Services;

namespace ShotMark.Platform.Mac
{
    /// <summary>NSPasteboard through the Objective-C runtime.</summary>
    internal static unsafe class MacClipboard
    {
        private const string Png = "public.png";
        private const string Tiff = "public.tiff";
        private const nint NSBitmapImageFileTypePNG = 4;

        private static IntPtr Pasteboard() => ObjC.Send(ObjC.Class("NSPasteboard"), ObjC.Sel("generalPasteboard"));

        /// <summary>Grows each time any program changes the pasteboard (0 = could not be read).</summary>
        public static long ChangeCount()
        {
            try
            {
                using var pool = ObjC.Pool.Create();
                IntPtr pasteboard = Pasteboard();
                return pasteboard == IntPtr.Zero ? 0 : ObjC.GetInt(pasteboard, ObjC.Sel("changeCount"));
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static IntPtr Data(byte[] bytes)
        {
            fixed (byte* p = bytes)
                return ObjC.SendPtrInt(ObjC.Class("NSData"), ObjC.Sel("dataWithBytes:length:"), (IntPtr)p, bytes.Length);
        }

        private static byte[]? Bytes(IntPtr data)
        {
            if (data == IntPtr.Zero) return null;
            nint length = ObjC.GetInt(data, ObjC.Sel("length"));
            IntPtr bytes = ObjC.Send(data, ObjC.Sel("bytes"));
            if (length <= 0 || bytes == IntPtr.Zero) return null;
            var result = new byte[(int)length];
            Marshal.Copy(bytes, result, 0, result.Length);
            return result;
        }

        public static bool SetImage(Bitmap image) => SetPng(ImageUtil.CachedPng(image));

        public static bool SetPng(byte[] png)
        {
            IntPtr pngType = IntPtr.Zero, tiffType = IntPtr.Zero;
            try
            {
                using var pool = ObjC.Pool.Create();
                IntPtr pasteboard = Pasteboard();
                if (pasteboard == IntPtr.Zero) return false;
                IntPtr data = Data(png);
                if (data == IntPtr.Zero) return false;

                pngType = CF.Str(Png);
                tiffType = CF.Str(Tiff);
                ObjC.GetInt(pasteboard, ObjC.Sel("clearContents"));
                bool ok = ObjC.GetBool(pasteboard, ObjC.Sel("setData:forType:"), data, pngType) != 0;

                // TIFF is the classic pasteboard image type: older apps only look for it.
                try
                {
                    IntPtr rep = ObjC.Send(ObjC.Class("NSBitmapImageRep"), ObjC.Sel("imageRepWithData:"), data);
                    IntPtr tiff = rep == IntPtr.Zero ? IntPtr.Zero : ObjC.Send(rep, ObjC.Sel("TIFFRepresentation"));
                    if (tiff != IntPtr.Zero) ok |= ObjC.GetBool(pasteboard, ObjC.Sel("setData:forType:"), tiff, tiffType) != 0;
                }
                catch (Exception)
                {
                    // TIFF is a bonus; the PNG above is enough for most apps.
                }
                return ok;
            }
            catch (Exception ex)
            {
                Log.Error("Copiar para a área de transferência", ex);
                return false;
            }
            finally
            {
                CF.Release(pngType);
                CF.Release(tiffType);
            }
        }

        public static Bitmap? GetImage()
        {
            IntPtr pngType = IntPtr.Zero, tiffType = IntPtr.Zero;
            try
            {
                byte[]? png;
                using (ObjC.Pool.Create())
                {
                    IntPtr pasteboard = Pasteboard();
                    if (pasteboard == IntPtr.Zero) return null;
                    pngType = CF.Str(Png);
                    tiffType = CF.Str(Tiff);

                    IntPtr data = ObjC.Send(pasteboard, ObjC.Sel("dataForType:"), pngType);
                    if (data == IntPtr.Zero)
                    {
                        IntPtr tiff = ObjC.Send(pasteboard, ObjC.Sel("dataForType:"), tiffType);
                        if (tiff == IntPtr.Zero) return null;
                        IntPtr rep = ObjC.Send(ObjC.Class("NSBitmapImageRep"), ObjC.Sel("imageRepWithData:"), tiff);
                        if (rep == IntPtr.Zero) return null;
                        IntPtr properties = ObjC.Send(ObjC.Class("NSDictionary"), ObjC.Sel("dictionary"));
                        data = ObjC.SendIntPtr(rep, ObjC.Sel("representationUsingType:properties:"), NSBitmapImageFileTypePNG, properties);
                    }
                    png = Bytes(data);
                }
                if (png == null) return null;
                using var stream = new MemoryStream(png);
                return ImageUtil.Decode(stream);
            }
            catch (Exception ex)
            {
                Log.Error("Ler imagem da área de transferência", ex);
                return null;
            }
            finally
            {
                CF.Release(pngType);
                CF.Release(tiffType);
            }
        }

        public static bool SetFiles(IReadOnlyList<string> paths)
        {
            if (paths == null || paths.Count == 0) return false;
            try
            {
                using var pool = ObjC.Pool.Create();
                IntPtr pasteboard = Pasteboard();
                if (pasteboard == IntPtr.Zero) return false;
                IntPtr urls = ObjC.Send(ObjC.Class("NSMutableArray"), ObjC.Sel("array"));
                nint added = 0;
                foreach (string path in paths)
                {
                    if (string.IsNullOrEmpty(path)) continue;
                    IntPtr str = CF.Str(Path.GetFullPath(path));
                    try
                    {
                        IntPtr url = ObjC.Send(ObjC.Class("NSURL"), ObjC.Sel("fileURLWithPath:"), str);
                        if (url == IntPtr.Zero) continue;
                        ObjC.Send(urls, ObjC.Sel("addObject:"), url);
                        added++;
                    }
                    finally
                    {
                        CF.Release(str);
                    }
                }
                if (added == 0) return false;
                ObjC.GetInt(pasteboard, ObjC.Sel("clearContents"));
                return ObjC.GetBool(pasteboard, ObjC.Sel("writeObjects:"), urls) != 0;
            }
            catch (Exception ex)
            {
                Log.Error("Copiar arquivos para a área de transferência", ex);
                return false;
            }
        }
    }

    /// <summary>NSWindow / NSApplication tweaks Avalonia does not expose.</summary>
    internal static class MacWindows
    {
        private const nint NSWindowSharingNone = 0;
        private const nint NSStatusWindowLevel = 25;
        // Above the menu bar (24), the Dock (20) and status items (25), below pop-up menus (101) so that
        // Avalonia's own popups, menus and tooltips still show over the capture overlay.
        private const nint OverlayWindowLevel = 100;
        private const nint CanJoinAllSpaces = 1 << 0;
        private const nint FullScreenAuxiliary = 1 << 8;

        /// <summary>The NSWindow behind an Avalonia window (zero before it is shown).</summary>
        public static IntPtr Handle(Window window)
        {
            IPlatformHandle? handle = window.TryGetPlatformHandle();
            if (handle == null) return IntPtr.Zero;
            if (handle is IMacOSTopLevelPlatformHandle mac && mac.NSWindow != IntPtr.Zero) return mac.NSWindow;
            if (handle.Handle == IntPtr.Zero) return IntPtr.Zero;
            // Avalonia.Native describes its top-level handle as "NSWindow"; embedded content would be an "NSView".
            if (handle.HandleDescriptor == "NSWindow") return handle.Handle;
            if (handle.HandleDescriptor == "NSView") return ObjC.Send(handle.Handle, ObjC.Sel("window"));
            return IntPtr.Zero;
        }

        /// <summary>AppKit only on the main thread.</summary>
        private static void OnUi(Action action, string context)
        {
            void Run()
            {
                try
                {
                    using var pool = ObjC.Pool.Create();
                    action();
                }
                catch (Exception ex)
                {
                    Log.Error(context, ex);
                }
            }

            if (Dispatcher.UIThread.CheckAccess()) Run();
            else Dispatcher.UIThread.Invoke(Run);
        }

        public static void ApplyTraits(Window window, WindowTraits traits)
        {
            // DarkTitleBar: nothing to do, the title bar follows the app/system appearance.
            if ((traits & (WindowTraits.ClickThrough | WindowTraits.ExcludeFromCapture)) == 0) return;
            OnUi(() =>
            {
                IntPtr ns = Handle(window);
                if (ns == IntPtr.Zero) return;
                if ((traits & WindowTraits.ClickThrough) != 0)
                    ObjC.SendBool(ns, ObjC.Sel("setIgnoresMouseEvents:"), 1);
                if ((traits & WindowTraits.ExcludeFromCapture) != 0)
                    ObjC.SendInt(ns, ObjC.Sel("setSharingType:"), NSWindowSharingNone);
            }, "Ajustar janela (macOS)");
        }

        public static void SetPixelBounds(Window window, PixelRect bounds, bool topmost, bool activate)
        {
            OnUi(() =>
            {
                IntPtr ns = Handle(window);
                if (ns == IntPtr.Zero) return;
                var displays = MacDisplays.Current;

                if (topmost)
                {
                    // A window covering a whole monitor is the capture overlay: it must also cover the
                    // menu bar and the Dock. Smaller ones (recording frame, toolbars) stay just above them.
                    bool coversMonitor = false;
                    foreach (var d in displays.Displays)
                    {
                        if (bounds.Contains(displays.ToPixels(d.Points))) { coversMonitor = true; break; }
                    }
                    ObjC.SendInt(ns, ObjC.Sel("setLevel:"), coversMonitor ? OverlayWindowLevel : NSStatusWindowLevel);
                    // Replaces the behaviour wholesale: several of its flags are mutually exclusive.
                    ObjC.SendInt(ns, ObjC.Sel("setCollectionBehavior:"), CanJoinAllSpaces | FullScreenAuxiliary);
                }

                if (bounds.Width > 0 && bounds.Height > 0)
                {
                    CGRect frame = displays.FlipY(displays.ToPoints(bounds)); // AppKit: bottom-left origin
                    ObjC.SendRectBool(ns, ObjC.Sel("setFrame:display:"), frame, 1);
                }

                if (activate) Activate(ns);
                else if (topmost) ObjC.Send(ns, ObjC.Sel("orderFrontRegardless"));
            }, "Posicionar janela (macOS)");
        }

        public static void ForceForeground(Window window)
        {
            OnUi(() =>
            {
                IntPtr ns = Handle(window);
                if (ns == IntPtr.Zero) return;
                Activate(ns);
            }, "Trazer janela para frente (macOS)");
        }

        private static void Activate(IntPtr ns)
        {
            IntPtr app = ObjC.Send(ObjC.Class("NSApplication"), ObjC.Sel("sharedApplication"));
            if (app != IntPtr.Zero) ObjC.SendBool(app, ObjC.Sel("activateIgnoringOtherApps:"), 1);
            ObjC.Send(ns, ObjC.Sel("makeKeyAndOrderFront:"), IntPtr.Zero);
        }

        /// <summary>Process id of the frontmost application (0 when unknown).</summary>
        public static int FrontmostPid()
        {
            try
            {
                using var pool = ObjC.Pool.Create();
                IntPtr cls = ObjC.Class("NSWorkspace");
                if (cls == IntPtr.Zero) return 0;
                IntPtr workspace = ObjC.Send(cls, ObjC.Sel("sharedWorkspace"));
                IntPtr app = workspace == IntPtr.Zero ? IntPtr.Zero : ObjC.Send(workspace, ObjC.Sel("frontmostApplication"));
                return app == IntPtr.Zero ? 0 : ObjC.GetInt32(app, ObjC.Sel("processIdentifier"));
            }
            catch (Exception ex)
            {
                Log.Error("Aplicativo em primeiro plano (macOS)", ex);
                return 0;
            }
        }
    }
}
