using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using Avalonia;
using ShotMark.Services;

namespace ShotMark.Platform.Mac
{
    /// <summary>
    /// Finds the UI element under a point with the Accessibility API and returns the chain from the
    /// deepest element up to (but excluding) the window. Needs the Accessibility permission.
    /// </summary>
    internal static unsafe class MacAccessibility
    {
        private const int MaxDepth = 64;
        private const int BudgetMs = 250;
        private const float TimeoutSeconds = 0.3f;

        private static long _trustCheckedAt = -100000;
        private static bool _trusted;
        private static bool _promptTried;

        /// <summary>Cached for a couple of seconds: this is asked on every mouse move.</summary>
        public static bool IsTrusted()
        {
            long now = Environment.TickCount64;
            if (now - _trustCheckedAt > 2000)
            {
                try { _trusted = CF.AXIsProcessTrusted(); }
                catch (Exception) { _trusted = false; }
                _trustCheckedAt = now;
            }
            return _trusted;
        }

        private static string PromptMarker => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "ShotMark", "accessibility-prompted");

        /// <summary>
        /// The app has no Apple signature, so macOS ties a permission to one exact build: after an update the list
        /// still shows ShotMark turned on, but that entry belongs to the old version.
        /// </summary>
        public const string StaleEntryHint =
            "\n\nSe o ShotMark já aparece ativado nessa lista, a permissão é de uma versão anterior: selecione-o, remova com o botão \"–\" e adicione o aplicativo de novo.";

        /// <summary>
        /// Shows the system dialog that adds ShotMark to Privacy › Accessibility. Done a single time per version
        /// (remembered across runs) so the capture overlay is never interrupted again; an update loses the permission.
        /// </summary>
        public static void PromptOnce()
        {
            if (_promptTried) return;
            _promptTried = true;
            try
            {
                string marker = PromptMarker;
                string version = UpdateService.Format(UpdateService.CurrentVersion);
                if (File.Exists(marker) && File.ReadAllText(marker).Trim() == version) return;
                Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
                File.WriteAllText(marker, version);

                using var pool = ObjC.Pool.Create();
                // kAXTrustedCheckOptionPrompt is the CFString "AXTrustedCheckOptionPrompt".
                IntPtr key = CF.Str("AXTrustedCheckOptionPrompt");
                try
                {
                    IntPtr yes = ObjC.SendBoolArg(ObjC.Class("NSNumber"), ObjC.Sel("numberWithBool:"), 1);
                    IntPtr options = ObjC.Send(ObjC.Class("NSDictionary"), ObjC.Sel("dictionaryWithObject:forKey:"), yes, key);
                    if (options != IntPtr.Zero) CF.AXIsProcessTrustedWithOptions(options);
                }
                finally
                {
                    CF.Release(key);
                }
                Log.Info("Permissão de Acessibilidade solicitada (necessária para detectar elementos e rolar a página).");
            }
            catch (Exception ex)
            {
                Log.Error("Pedir permissão de Acessibilidade", ex);
            }
        }

        public static List<SnapRegion> Chain(IntPtr window, int screenX, int screenY, PixelRect virtualScreen, PixelRect windowRect)
        {
            var result = new List<SnapRegion>();
            if (window == IntPtr.Zero) return result;
            if (!IsTrusted())
            {
                PromptOnce();
                return result;
            }

            // Hit-test inside the application that owns the window: a system-wide hit test would return
            // our own capture overlay, which sits above everything.
            MacWindow? info = MacScreen.WindowById((uint)window.ToInt64());
            if (info == null || info.Value.Pid == Environment.ProcessId || info.Value.Pid <= 0) return result;

            var displays = MacDisplays.Current;
            CGPoint at = displays.ToPoints(screenX, screenY);
            var windowAbs = new PixelRect(windowRect.X + virtualScreen.X, windowRect.Y + virtualScreen.Y, windowRect.Width, windowRect.Height);

            IntPtr app = IntPtr.Zero, element = IntPtr.Zero;
            IntPtr aRole = CF.Str("AXRole"), aPosition = CF.Str("AXPosition"), aSize = CF.Str("AXSize"),
                   aParent = CF.Str("AXParent"), aDescription = CF.Str("AXRoleDescription");
            try
            {
                app = CF.AXUIElementCreateApplication(info.Value.Pid);
                if (app == IntPtr.Zero) return result;
                CF.AXUIElementSetMessagingTimeout(app, TimeoutSeconds);
                if (CF.AXUIElementCopyElementAtPosition(app, (float)at.X, (float)at.Y, out element) != 0 || element == IntPtr.Zero)
                    return result;

                var clock = Stopwatch.StartNew();
                for (int depth = 0; depth < MaxDepth && element != IntPtr.Zero && clock.ElapsedMilliseconds < BudgetMs; depth++)
                {
                    string role = CopyString(element, aRole) ?? "";
                    if (role == "AXWindow" || role == "AXApplication" || role == "AXSheet" || role == "AXDrawer") break;

                    if (TryFrame(element, aPosition, aSize, out CGRect frame))
                    {
                        PixelRect abs = displays.ToPixels(frame).Intersect(windowAbs);
                        if (abs.Width >= 4 && abs.Height >= 4)
                        {
                            var rel = new PixelRect(abs.X - virtualScreen.X, abs.Y - virtualScreen.Y, abs.Width, abs.Height);
                            bool sameAsWindow = Math.Abs(rel.X - windowRect.X) <= 2 && Math.Abs(rel.Y - windowRect.Y) <= 2
                                                && Math.Abs(rel.Width - windowRect.Width) <= 4 && Math.Abs(rel.Height - windowRect.Height) <= 4;
                            bool sameAsPrevious = result.Count > 0 && result[^1].Rect.Equals(rel);
                            if (!sameAsWindow && !sameAsPrevious)
                                result.Add(new SnapRegion(rel, window, KindOf(element, aDescription)));
                        }
                    }

                    // Walk up: the list is built deepest (smallest) first.
                    IntPtr parent = IntPtr.Zero;
                    if (CF.AXUIElementCopyAttributeValue(element, aParent, out parent) != 0) parent = IntPtr.Zero;
                    CF.Release(element);
                    element = parent;
                }
            }
            catch (Exception)
            {
                // Accessibility can fail for hung or exotic applications: fall back to the window.
            }
            finally
            {
                CF.Release(element);
                CF.Release(app);
                CF.Release(aRole); CF.Release(aPosition); CF.Release(aSize); CF.Release(aParent); CF.Release(aDescription);
            }
            return result;
        }

        private static string? CopyString(IntPtr element, IntPtr attribute)
        {
            if (CF.AXUIElementCopyAttributeValue(element, attribute, out IntPtr value) != 0 || value == IntPtr.Zero) return null;
            try { return CF.ToString(value); }
            finally { CF.Release(value); }
        }

        private static bool TryFrame(IntPtr element, IntPtr aPosition, IntPtr aSize, out CGRect frame)
        {
            frame = default;
            CGPoint position;
            CGSize size;
            if (!TryValue(element, aPosition, CF.kAXValueCGPointType, &position)) return false;
            if (!TryValue(element, aSize, CF.kAXValueCGSizeType, &size)) return false;
            if (double.IsNaN(position.X) || double.IsNaN(position.Y) || size.Width <= 0 || size.Height <= 0) return false;
            frame = new CGRect(position.X, position.Y, size.Width, size.Height);
            return true;
        }

        private static bool TryValue(IntPtr element, IntPtr attribute, uint type, void* result)
        {
            if (CF.AXUIElementCopyAttributeValue(element, attribute, out IntPtr value) != 0 || value == IntPtr.Zero) return false;
            try
            {
                return CF.CFGetTypeID(value) == CF.AXValueGetTypeID() && CF.AXValueGetValue(value, type, result);
            }
            finally
            {
                CF.Release(value);
            }
        }

        private static string KindOf(IntPtr element, IntPtr aDescription)
        {
            string? s = CopyString(element, aDescription);
            if (!string.IsNullOrWhiteSpace(s))
                return char.ToUpper(s[0], CultureInfo.CurrentCulture) + s.Substring(1);
            return "Elemento";
        }
    }
}
