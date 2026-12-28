using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Avalonia;
using static ShotMark.Platform.Linux.X11Native;

namespace ShotMark.Platform.Linux
{
    /// <summary>Top-level windows as the window manager publishes them (EWMH), and tweaks applied to our own windows.</summary>
    internal sealed unsafe partial class X11Session
    {
        private struct WindowInfo
        {
            public nint Window;
            public bool Viewable;
            public bool OverrideRedirect;
            public PixelRect Rect;
            public string Title;
            public int Pid;
            public nint[] Types;
            public nint[] States;
            public long Desktop;
        }

        private bool? _shape;

        /// <summary>Managed windows, top of the stack first.</summary>
        private List<nint> StackedWindows()
        {
            nint[] list = GetLongs(Root, "_NET_CLIENT_LIST_STACKING", 16384);
            if (list.Length == 0) list = GetLongs(Root, "_NET_CLIENT_LIST", 16384);
            var result = new List<nint>(list.Length);
            if (list.Length > 0)
            {
                for (int i = list.Length - 1; i >= 0; i--) result.Add(list[i]);
                return result;
            }

            // No EWMH window manager: the root's children are the top-level windows, bottom first.
            if (XQueryTree(Display, Root, out _, out _, out IntPtr children, out uint count) != 0 && children != IntPtr.Zero)
            {
                var span = new ReadOnlySpan<nint>((void*)children, (int)count);
                for (int i = span.Length - 1; i >= 0; i--) result.Add(span[i]);
                XFree(children);
            }
            return result;
        }

        private bool Describe(nint window, out WindowInfo info)
        {
            info = default;
            info.Window = window;
            X11Errors.Clear();
            if (XGetWindowAttributes(Display, window, out var attrs) == 0 || X11Errors.LastError != 0) return false;
            info.Viewable = attrs.map_state == IsViewable && attrs.c_class == InputOutput;
            info.OverrideRedirect = attrs.override_redirect != 0;
            info.Rect = FrameRect(window, attrs);
            info.Title = GetText(window, "_NET_WM_NAME");
            if (info.Title.Length == 0) info.Title = GetText(window, "WM_NAME");
            nint[] pid = GetLongs(window, "_NET_WM_PID");
            info.Pid = pid.Length > 0 ? (int)pid[0] : 0;
            info.Types = GetLongs(window, "_NET_WM_WINDOW_TYPE");
            info.States = GetLongs(window, "_NET_WM_STATE");
            nint[] desktop = GetLongs(window, "_NET_WM_DESKTOP");
            info.Desktop = desktop.Length > 0 ? (long)(uint)desktop[0] : -1;
            return X11Errors.LastError == 0;
        }

        /// <summary>
        /// What the user sees as "the window": the client area plus the window manager's frame
        /// (_NET_FRAME_EXTENTS), minus the invisible shadow margin of client-side decorated windows
        /// (_GTK_FRAME_EXTENTS).
        /// </summary>
        private PixelRect FrameRect(nint window, in XWindowAttributes attrs)
        {
            XTranslateCoordinates(Display, window, Root, 0, 0, out int x, out int y, out _);
            int w = attrs.width, h = attrs.height;

            nint[] frame = GetLongs(window, "_NET_FRAME_EXTENTS"); // left, right, top, bottom
            if (frame.Length >= 4)
            {
                x -= (int)frame[0];
                y -= (int)frame[2];
                w += (int)frame[0] + (int)frame[1];
                h += (int)frame[2] + (int)frame[3];
            }
            nint[] shadow = GetLongs(window, "_GTK_FRAME_EXTENTS");
            if (shadow.Length >= 4)
            {
                int nw = w - (int)shadow[0] - (int)shadow[1], nh = h - (int)shadow[2] - (int)shadow[3];
                if (nw > 0 && nh > 0)
                {
                    x += (int)shadow[0];
                    y += (int)shadow[2];
                    w = nw;
                    h = nh;
                }
            }
            return new PixelRect(x, y, Math.Max(0, w), Math.Max(0, h));
        }

        private long CurrentDesktop()
        {
            nint[] current = GetLongs(Root, "_NET_CURRENT_DESKTOP");
            return current.Length > 0 ? (long)(uint)current[0] : -1;
        }

        private bool IsToolType(in WindowInfo info)
        {
            return HasAtom(info.Types, "_NET_WM_WINDOW_TYPE_UTILITY") || HasAtom(info.Types, "_NET_WM_WINDOW_TYPE_TOOLBAR")
                   || HasAtom(info.Types, "_NET_WM_WINDOW_TYPE_MENU") || HasAtom(info.Types, "_NET_WM_WINDOW_TYPE_SPLASH")
                   || HasAtom(info.Types, "_NET_WM_WINDOW_TYPE_DROPDOWN_MENU") || HasAtom(info.Types, "_NET_WM_WINDOW_TYPE_POPUP_MENU")
                   || HasAtom(info.Types, "_NET_WM_WINDOW_TYPE_TOOLTIP") || HasAtom(info.Types, "_NET_WM_WINDOW_TYPE_NOTIFICATION")
                   || HasAtom(info.Types, "_NET_WM_WINDOW_TYPE_COMBO") || HasAtom(info.Types, "_NET_WM_WINDOW_TYPE_DND")
                   || HasAtom(info.States, "_NET_WM_STATE_SKIP_TASKBAR");
        }

        private bool IsShell(in WindowInfo info)
        {
            return HasAtom(info.Types, "_NET_WM_WINDOW_TYPE_DESKTOP") || HasAtom(info.Types, "_NET_WM_WINDOW_TYPE_DOCK");
        }

        private bool OnOtherDesktop(in WindowInfo info, long currentDesktop)
        {
            return info.Desktop >= 0 && info.Desktop != 0xFFFFFFFF && currentDesktop >= 0 && info.Desktop != currentDesktop;
        }

        /// <summary>True when the window lets every click through (empty input shape).</summary>
        private bool IsClickThrough(nint window)
        {
            try
            {
                _shape ??= XShapeQueryExtension(Display, out _, out _) != 0;
                if (_shape != true) return false;
                X11Errors.Clear();
                IntPtr rects = XShapeGetRectangles(Display, window, ShapeInput, out int count, out _);
                if (rects != IntPtr.Zero) XFree(rects);
                return count == 0 && X11Errors.LastError == 0;
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
            {
                _shape = false;
                return false;
            }
        }

        /// <summary>
        /// Filters out what the user cannot see or click, as the Windows version does: minimized and
        /// other-desktop windows, panels and the desktop, click-through overlays, our own untitled
        /// helper windows, untitled tool windows and untitled full-screen overlays.
        /// </summary>
        private string? SkipReason(in WindowInfo info, long currentDesktop, List<MonitorInfo> monitors)
        {
            if (!info.Viewable) return "not viewable";
            if (HasAtom(info.States, "_NET_WM_STATE_HIDDEN")) return "minimized";
            if (OnOtherDesktop(info, currentDesktop)) return "other desktop";
            if (IsShell(info)) return "desktop";
            bool untitled = info.Title.Length == 0;
            if (untitled && info.Pid == Environment.ProcessId) return "own helper window";
            if (IsClickThrough(info.Window)) return "click-through";
            if (untitled && IsToolType(info)) return "untitled tool window";
            if (untitled)
            {
                var rect = info.Rect;
                if (monitors.Exists(m => rect.Contains(m.Bounds.TopLeft) && rect.Contains(m.Bounds.BottomRight - new PixelPoint(1, 1))))
                    return "full-screen overlay";
            }
            return null;
        }

        public List<SnapRegion> GetWindowRegions(PixelRect virtualScreen, StringBuilder? log = null)
        {
            var list = new List<SnapRegion>();
            var monitors = GetMonitors();
            lock (Gate)
            {
                X11Errors.Install();
                long desktop = CurrentDesktop();
                foreach (nint window in StackedWindows())
                {
                    if (!Describe(window, out var info)) continue;
                    string? skip = SkipReason(info, desktop, monitors);
                    log?.AppendLine($"{(skip == null ? "USE " : "skip")} 0x{(long)window:X8} {info.Rect} pid={info.Pid} title='{info.Title}' {skip}");
                    if (skip != null) continue;

                    var rect = info.Rect.Intersect(virtualScreen);
                    if (rect.Width < 8 || rect.Height < 8) continue;
                    list.Add(new SnapRegion(new PixelRect(rect.X - virtualScreen.X, rect.Y - virtualScreen.Y, rect.Width, rect.Height), window, "Janela"));
                }
            }
            return list;
        }

        public nint GetActiveWindow()
        {
            lock (Gate)
            {
                X11Errors.Install();
                nint[] active = GetLongs(Root, "_NET_ACTIVE_WINDOW");
                if (active.Length > 0 && active[0] != 0) return active[0];

                // No EWMH: climb from the focused window to the managed top-level that contains it.
                XGetInputFocus(Display, out nint focus, out _);
                if (focus == 0 || focus == 1 /* PointerRoot */ || focus == Root) return 0;
                var managed = new HashSet<nint>(StackedWindows());
                for (int depth = 0; depth < 32 && focus != 0 && focus != Root; depth++)
                {
                    if (managed.Contains(focus)) return focus;
                    X11Errors.Clear();
                    if (XQueryTree(Display, focus, out _, out nint parent, out IntPtr children, out _) == 0 || X11Errors.LastError != 0) break;
                    if (children != IntPtr.Zero) XFree(children);
                    focus = parent;
                }
                return 0;
            }
        }

        private bool IsAppWindow(in WindowInfo info, long currentDesktop, bool requireTitle)
        {
            if (!info.Viewable || HasAtom(info.States, "_NET_WM_STATE_HIDDEN") || OnOtherDesktop(info, currentDesktop)) return false;
            if (IsShell(info) || IsToolType(info) || IsClickThrough(info.Window)) return false;
            if (requireTitle && info.Title.Length == 0) return false;
            return info.Rect.Width > 1 && info.Rect.Height > 1;
        }

        /// <summary>
        /// The foreground window when it is an ordinary application window; otherwise (a panel, the
        /// desktop, a menu) the topmost ordinary, titled, not always-on-top window.
        /// </summary>
        public nint ResolveTargetWindow(nint foreground)
        {
            lock (Gate)
            {
                X11Errors.Install();
                long desktop = CurrentDesktop();
                if (foreground != 0 && Describe(foreground, out var fg) && IsAppWindow(fg, desktop, requireTitle: false)) return foreground;

                foreach (nint window in StackedWindows())
                {
                    if (!Describe(window, out var info)) continue;
                    if (HasAtom(info.States, "_NET_WM_STATE_ABOVE")) continue; // pinned images, widgets, overlays
                    if (IsAppWindow(info, desktop, requireTitle: true)) return window;
                }
                return 0;
            }
        }

        public PixelRect GetWindowBounds(nint window)
        {
            if (window == 0) return default;
            lock (Gate)
            {
                X11Errors.Install();
                X11Errors.Clear();
                if (XGetWindowAttributes(Display, window, out var attrs) == 0 || X11Errors.LastError != 0) return default;
                var rect = FrameRect(window, attrs);
                return X11Errors.LastError == 0 ? rect : default;
            }
        }

        public int GetWindowPid(nint window)
        {
            if (window == 0) return 0;
            lock (Gate)
            {
                X11Errors.Install();
                nint[] pid = GetLongs(window, "_NET_WM_PID");
                return pid.Length > 0 ? (int)pid[0] : 0;
            }
        }

        /// <summary>True when a window was created by this process (by its _NET_WM_PID).</summary>
        public bool IsOwnWindow(nint window) => GetWindowPid(window) == Environment.ProcessId;

        // ---- tweaks for our own windows ----

        /// <summary>An empty input shape sends every pointer event to whatever is below; None restores the default.</summary>
        public void SetClickThrough(nint window, bool enabled)
        {
            lock (Gate)
            {
                X11Errors.Install();
                if (enabled)
                {
                    nint region = XFixesCreateRegion(Display, IntPtr.Zero, 0);
                    XFixesSetWindowShapeRegion(Display, window, ShapeInput, 0, 0, region);
                    XFixesDestroyRegion(Display, region);
                }
                else
                {
                    XFixesSetWindowShapeRegion(Display, window, ShapeInput, 0, 0, 0);
                }
                XSync(Display, 0);
            }
        }

        /// <summary>
        /// Tells the window manager never to focus the window: no input hint, and no offer to take the focus
        /// by itself (either one is enough for a click to give it the keyboard).
        /// </summary>
        public void RefuseFocus(nint window)
        {
            const int inputHint = 1;
            lock (Gate)
            {
                X11Errors.Install();
                nint hintsAtom = Atom("WM_HINTS");
                var hints = new nint[9]; // flags, input, then icon, state and group
                nint[] current = GetLongs(window, "WM_HINTS");
                Array.Copy(current, hints, Math.Min(current.Length, hints.Length));
                hints[0] |= inputHint;
                hints[1] = 0;
                fixed (nint* p = hints)
                    XChangeProperty(Display, window, hintsAtom, hintsAtom, 32, PropModeReplace, (byte*)p, hints.Length);

                nint takeFocus = Atom("WM_TAKE_FOCUS");
                var protocols = new List<nint>(GetLongs(window, "WM_PROTOCOLS"));
                if (protocols.Remove(takeFocus))
                {
                    nint[] data = protocols.ToArray();
                    fixed (nint* p = data)
                        XChangeProperty(Display, window, Atom("WM_PROTOCOLS"), 4 /* XA_ATOM */, 32, PropModeReplace, (byte*)p, data.Length);
                }
                XFlush(Display);
            }
        }

        /// <summary>Asks GTK-style window managers (GNOME, Xfce, Cinnamon...) for the dark title bar.</summary>
        public void SetDarkVariant(nint window)
        {
            lock (Gate)
            {
                X11Errors.Install();
                byte[] value = Encoding.ASCII.GetBytes("dark");
                fixed (byte* p = value)
                    XChangeProperty(Display, window, Atom("_GTK_THEME_VARIANT"), Atom("UTF8_STRING"), 8, PropModeReplace, p, value.Length);
                XFlush(Display);
            }
        }

        /// <summary>
        /// Moves/resizes one of our windows in root pixels.
        ///
        /// A topmost window that covers at least one whole monitor (the capture overlay, which spans
        /// every monitor) is taken away from the window manager: it is withdrawn, flagged
        /// override-redirect and mapped again. A managed window would be confined to one monitor,
        /// kept below panels or animated by most window managers, and _NET_WM_FULLSCREEN_MONITORS is
        /// not implemented everywhere (Openbox, i3...). Override-redirect works with any window
        /// manager; the price is that the window manager no longer focuses the window, so the focus is
        /// set here when <paramref name="activate"/> is asked.
        ///
        /// Any other window stays managed: a configure request plus _NET_WM_STATE_ABOVE.
        /// </summary>
        public void SetBounds(nint window, PixelRect bounds, bool topmost, bool activate)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            var monitors = GetMonitors();
            lock (Gate)
            {
                X11Errors.Install();
                X11Errors.Clear();
                if (XGetWindowAttributes(Display, window, out var attrs) == 0 || X11Errors.LastError != 0) return;

                bool isOverride = attrs.override_redirect != 0;
                bool coversMonitor = monitors.Exists(m => bounds.Contains(m.Bounds.TopLeft) && bounds.Contains(m.Bounds.BottomRight - new PixelPoint(1, 1)));

                if (!isOverride && topmost && coversMonitor)
                {
                    if (attrs.map_state != 0)
                    {
                        XWithdrawWindow(Display, window, _screen);
                        XSync(Display, 0);
                        WaitUntilReparentedToRoot(window);
                    }
                    var set = new XSetWindowAttributes { override_redirect = 1 };
                    XChangeWindowAttributes(Display, window, CWOverrideRedirect, ref set);
                    XMoveResizeWindow(Display, window, bounds.X, bounds.Y, (uint)bounds.Width, (uint)bounds.Height);
                    XMapRaised(Display, window);
                    isOverride = true;
                }
                else if (isOverride)
                {
                    XMoveResizeWindow(Display, window, bounds.X, bounds.Y, (uint)bounds.Width, (uint)bounds.Height);
                    if (topmost) XRaiseWindow(Display, window);
                }
                else
                {
                    RelaxFixedSize(window, bounds.Width, bounds.Height);
                    XMoveResizeWindow(Display, window, bounds.X, bounds.Y, (uint)bounds.Width, (uint)bounds.Height);
                    if (topmost) SetAbove(window, attrs.map_state != 0);
                }

                XSync(Display, 0);
                if (activate) Activate(window, isOverride);
            }
        }

        /// <summary>A reparenting window manager puts the window back under the root once it sees it withdrawn.</summary>
        private void WaitUntilReparentedToRoot(nint window)
        {
            for (int attempt = 0; attempt < 60; attempt++)
            {
                if (XQueryTree(Display, window, out _, out nint parent, out IntPtr children, out _) == 0) return;
                if (children != IntPtr.Zero) XFree(children);
                if (parent == Root || parent == 0) return;
                Thread.Sleep(5);
            }
        }

        /// <summary>A non-resizable window carries min == max size hints; follow them or the window manager refuses the new size.</summary>
        private void RelaxFixedSize(nint window, int width, int height)
        {
            if (XGetWMNormalHints(Display, window, out var hints, out _) == 0) return;
            bool hasMin = ((long)hints.flags & PMinSize) != 0, hasMax = ((long)hints.flags & PMaxSize) != 0;
            if (!hasMin || !hasMax || hints.min_width != hints.max_width || hints.min_height != hints.max_height) return;
            if (hints.min_width == width && hints.min_height == height) return;
            hints.min_width = hints.max_width = width;
            hints.min_height = hints.max_height = height;
            XSetWMNormalHints(Display, window, ref hints);
        }

        private void SetAbove(nint window, bool mapped)
        {
            nint above = Atom("_NET_WM_STATE_ABOVE");
            if (mapped)
            {
                SendRootMessage(window, "_NET_WM_STATE", 1 /* add */, above, 0, 1 /* normal application */);
                return;
            }
            // Before the window is mapped the window manager reads the property itself.
            var states = new List<nint>(GetLongs(window, "_NET_WM_STATE"));
            if (states.Contains(above)) return;
            states.Add(above);
            nint[] data = states.ToArray();
            fixed (nint* p = data)
                XChangeProperty(Display, window, Atom("_NET_WM_STATE"), 4 /* XA_ATOM */, 32, PropModeReplace, (byte*)p, data.Length);
        }

        private void Activate(nint window, bool overrideRedirect)
        {
            X11Errors.Clear();
            if (overrideRedirect)
            {
                XRaiseWindow(Display, window);
                XSetInputFocus(Display, window, RevertToParent, 0);
            }
            else
            {
                XMapRaised(Display, window); // also brings a minimized window back
                // Source 2 ("pager") is honoured even when focus-stealing prevention would refuse an application.
                SendRootMessage(window, "_NET_ACTIVE_WINDOW", 2, 0, 0);
            }
            XSync(Display, 0);
        }

        public void ForceForeground(nint window)
        {
            lock (Gate)
            {
                X11Errors.Install();
                X11Errors.Clear();
                if (XGetWindowAttributes(Display, window, out var attrs) == 0 || X11Errors.LastError != 0) return;
                Activate(window, attrs.override_redirect != 0);
            }
        }
    }
}
