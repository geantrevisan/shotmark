using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using ShotMark.Services;
using static ShotMark.Platform.Linux.X11Native;

namespace ShotMark.Platform.Linux
{
    /// <summary>
    /// X errors are reported asynchronously through one process-wide handler. Ours records the error
    /// for the calling thread when it belongs to one of our connections and hands everything else
    /// to whoever was installed before (Avalonia), so a vanished window never kills the process.
    /// </summary>
    internal static unsafe class X11Errors
    {
        [ThreadStatic] private static int t_lastError;
        private static IntPtr[] s_displays = Array.Empty<IntPtr>();
        private static IntPtr s_previous;
        private static readonly object s_gate = new object();
        private static readonly IntPtr s_handler = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, XErrorEvent*, int>)&Handler;

        public static int LastError => t_lastError;
        public static void Clear() => t_lastError = 0;

        public static void Register(IntPtr display)
        {
            lock (s_gate)
            {
                var copy = new IntPtr[s_displays.Length + 1];
                s_displays.CopyTo(copy, 0);
                copy[^1] = display;
                s_displays = copy;
            }
            Install();
        }

        public static void Unregister(IntPtr display)
        {
            lock (s_gate)
            {
                var list = new List<IntPtr>(s_displays);
                list.Remove(display);
                s_displays = list.ToArray();
            }
        }

        /// <summary>(Re)installs the handler; another library may have replaced it since the last call.</summary>
        public static void Install()
        {
            lock (s_gate)
            {
                IntPtr previous = XSetErrorHandler(s_handler);
                if (previous != s_handler) s_previous = previous;
            }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int Handler(IntPtr display, XErrorEvent* e)
        {
            var ours = s_displays;
            for (int i = 0; i < ours.Length; i++)
            {
                if (ours[i] == display)
                {
                    t_lastError = e->error_code;
                    return 0;
                }
            }
            IntPtr previous = s_previous;
            if (previous != IntPtr.Zero && previous != s_handler)
                return ((delegate* unmanaged[Cdecl]<IntPtr, XErrorEvent*, int>)previous)(display, e);
            return 0;
        }
    }

    /// <summary>
    /// Our own connection to the X server (separate from Avalonia's), used for queries, screen grabs
    /// and window tweaks. Every call goes through <see cref="Gate"/>, so any thread may use it.
    /// </summary>
    internal sealed unsafe partial class X11Session
    {
        public readonly object Gate = new object();
        public readonly IntPtr Display;
        public readonly nint Root;
        private readonly int _screen;
        private readonly Dictionary<string, nint> _atoms = new Dictionary<string, nint>();

        private X11Session(IntPtr display)
        {
            Display = display;
            _screen = XDefaultScreen(display);
            Root = XRootWindow(display, _screen);
            X11Errors.Register(display);
        }

        /// <summary>Null when there is no X server (or libX11 is missing).</summary>
        public static X11Session? TryOpen()
        {
            try
            {
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))) return null;
                XInitThreads();
                IntPtr display = XOpenDisplay(IntPtr.Zero);
                return display == IntPtr.Zero ? null : new X11Session(display);
            }
            catch (Exception ex)
            {
                Log.Error("Abrir conexão X11", ex);
                return null;
            }
        }

        /// <summary>
        /// Avalonia only looks for these names, it does not create them. In a session where no program has used the
        /// clipboard yet they do not exist, and its copies would silently go nowhere. Call it before Avalonia starts.
        /// </summary>
        public static void CreateClipboardAtoms()
        {
            try
            {
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))) return;
                XInitThreads();
                IntPtr display = XOpenDisplay(IntPtr.Zero);
                if (display == IntPtr.Zero) return;
                foreach (string name in new[]
                         {
                             "CLIPBOARD", "CLIPBOARD_MANAGER", "SAVE_TARGETS", "TARGETS", "MULTIPLE", "ATOM_PAIR", "INCR",
                             "UTF8_STRING", "UTF16_STRING", "text/uri-list",
                         })
                    XInternAtom(display, name, 0);
                XSync(display, 0);
                // Left open on purpose: a server whose last client leaves starts over and forgets the names.
            }
            catch (Exception)
            {
                // No libX11: Avalonia will tell.
            }
        }

        public nint Atom(string name)
        {
            if (!_atoms.TryGetValue(name, out nint atom))
            {
                atom = XInternAtom(Display, name, 0);
                _atoms[name] = atom;
            }
            return atom;
        }

        // ---- properties ----

        /// <summary>A format-32 property (atoms, cardinals, windows) as native integers; empty when absent.</summary>
        public nint[] GetLongs(nint window, string property, int max = 4096)
        {
            if (XGetWindowProperty(Display, window, Atom(property), 0, max, 0, 0,
                    out _, out int format, out nuint count, out _, out IntPtr data) != 0 || data == IntPtr.Zero)
                return Array.Empty<nint>();
            try
            {
                if (format != 32 || count == 0) return Array.Empty<nint>();
                var result = new nint[(int)count];
                new ReadOnlySpan<nint>((void*)data, result.Length).CopyTo(result);
                return result;
            }
            finally
            {
                XFree(data);
            }
        }

        public string GetText(nint window, string property)
        {
            if (XGetWindowProperty(Display, window, Atom(property), 0, 1024, 0, 0,
                    out _, out int format, out nuint count, out _, out IntPtr data) != 0 || data == IntPtr.Zero)
                return "";
            try
            {
                if (format != 8 || count == 0) return "";
                return Encoding.UTF8.GetString((byte*)data, (int)count).TrimEnd('\0');
            }
            finally
            {
                XFree(data);
            }
        }

        public bool HasAtom(nint[] values, string name)
        {
            nint atom = Atom(name);
            return Array.IndexOf(values, atom) >= 0;
        }

        /// <summary>Whether the window manager advertises an EWMH feature in _NET_SUPPORTED.</summary>
        public bool WmSupports(string atomName) => HasAtom(GetLongs(Root, "_NET_SUPPORTED"), atomName);

        public void SendRootMessage(nint window, string messageType, nint l0, nint l1 = 0, nint l2 = 0, nint l3 = 0, nint l4 = 0)
        {
            XEvent ev = default;
            ev.client.type = ClientMessage;
            ev.client.send_event = 1;
            ev.client.display = Display;
            ev.client.window = window;
            ev.client.message_type = Atom(messageType);
            ev.client.format = 32;
            ev.client.l0 = l0;
            ev.client.l1 = l1;
            ev.client.l2 = l2;
            ev.client.l3 = l3;
            ev.client.l4 = l4;
            XSendEvent(Display, Root, 0, (nint)(SubstructureNotifyMask | SubstructureRedirectMask), &ev);
        }

        // ---- screens ----

        private List<MonitorInfo>? _monitors;
        private long _monitorsStamp;

        public PixelSize RootSize()
        {
            lock (Gate)
            {
                return XGetWindowAttributes(Display, Root, out var a) != 0 ? new PixelSize(a.width, a.height) : new PixelSize(0, 0);
            }
        }

        /// <summary>Monitors from XRandR (1.5 monitors, else CRTCs, else the whole X screen). Cached briefly.</summary>
        public List<MonitorInfo> GetMonitors()
        {
            lock (Gate)
            {
                long now = Environment.TickCount64;
                if (_monitors != null && now - _monitorsStamp < 1000) return _monitors;

                var rects = new List<(PixelRect Rect, bool Primary)>();
                try
                {
                    if (XRRQueryExtension(Display, out _, out _) != 0 && XRRQueryVersion(Display, out int major, out int minor) != 0)
                    {
                        if (major > 1 || (major == 1 && minor >= 5)) ReadRandrMonitors(rects);
                        if (rects.Count == 0) ReadRandrCrtcs(rects);
                    }
                }
                catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
                {
                    Log.Info("XRandR indisponível: usando a tela X inteira como um monitor.");
                }

                if (rects.Count == 0)
                {
                    XGetWindowAttributes(Display, Root, out var a);
                    rects.Add((new PixelRect(0, 0, Math.Max(1, a.width), Math.Max(1, a.height)), true));
                }
                if (!rects.Exists(r => r.Primary)) rects[0] = (rects[0].Rect, true);

                double scale = DetectScale();
                PixelRect? work = ReadWorkArea();
                var list = new List<MonitorInfo>(rects.Count);
                foreach (var (rect, primary) in rects)
                {
                    PixelRect workArea = rect;
                    if (work is PixelRect w)
                    {
                        var clipped = rect.Intersect(w);
                        if (clipped.Width > 0 && clipped.Height > 0) workArea = clipped;
                    }
                    list.Add(new MonitorInfo(rect, workArea, scale, primary));
                }
                // Primary first, as callers expect from the Windows list.
                list.Sort((a, b) => b.IsPrimary.CompareTo(a.IsPrimary));

                _monitors = list;
                _monitorsStamp = now;
                return list;
            }
        }

        private void ReadRandrMonitors(List<(PixelRect, bool)> rects)
        {
            XRRMonitorInfo* monitors = XRRGetMonitors(Display, Root, 1, out int count);
            if (monitors == null) return;
            for (int i = 0; i < count; i++)
            {
                var m = monitors[i];
                if (m.width > 0 && m.height > 0) rects.Add((new PixelRect(m.x, m.y, m.width, m.height), m.primary != 0));
            }
            XRRFreeMonitors(monitors);
        }

        private void ReadRandrCrtcs(List<(PixelRect, bool)> rects)
        {
            XRRScreenResources* res = XRRGetScreenResourcesCurrent(Display, Root);
            if (res == null) return;
            nint primaryOutput = XRRGetOutputPrimary(Display, Root);
            for (int i = 0; i < res->ncrtc; i++)
            {
                XRRCrtcInfo* crtc = XRRGetCrtcInfo(Display, res, res->crtcs[i]);
                if (crtc == null) continue;
                if (crtc->mode != 0 && crtc->width > 0 && crtc->height > 0)
                {
                    bool primary = false;
                    for (int o = 0; o < crtc->noutput; o++)
                        if (crtc->outputs[o] == primaryOutput && primaryOutput != 0) primary = true;
                    var rect = new PixelRect(crtc->x, crtc->y, (int)crtc->width, (int)crtc->height);
                    if (!rects.Exists(r => r.Item1 == rect)) rects.Add((rect, primary)); // mirrored outputs share a rectangle
                }
                XRRFreeCrtcInfo(crtc);
            }
            XRRFreeScreenResources(res);
        }

        /// <summary>_NET_WORKAREA of the current desktop (one rectangle for the whole X screen).</summary>
        private PixelRect? ReadWorkArea()
        {
            nint[] areas = GetLongs(Root, "_NET_WORKAREA");
            if (areas.Length < 4) return null;
            nint[] current = GetLongs(Root, "_NET_CURRENT_DESKTOP");
            int index = current.Length > 0 ? (int)current[0] : 0;
            if (index < 0 || (index + 1) * 4 > areas.Length) index = 0;
            var rect = new PixelRect((int)areas[index * 4], (int)areas[index * 4 + 1], (int)areas[index * 4 + 2], (int)areas[index * 4 + 3]);
            return rect.Width > 0 && rect.Height > 0 ? rect : null;
        }

        /// <summary>
        /// The desktop scale factor, resolved the way Avalonia's X11 backend does by default (checked
        /// against Window.DesktopScaling): its own override variable, then Xft.dpi from the resource database.
        /// </summary>
        private double DetectScale()
        {
            if (TryParseScale(Environment.GetEnvironmentVariable("AVALONIA_GLOBAL_SCALE_FACTOR"), out double forced)) return forced;

            try
            {
                IntPtr resources = XResourceManagerString(Display);
                if (resources != IntPtr.Zero)
                {
                    string text = Marshal.PtrToStringAnsi(resources) ?? "";
                    foreach (string line in text.Split('\n'))
                    {
                        if (!line.StartsWith("Xft.dpi:", StringComparison.Ordinal)) continue;
                        if (double.TryParse(line.Substring(8).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double dpi) && dpi >= 48)
                            return dpi / 96.0;
                    }
                }
            }
            catch (Exception)
            {
                // No resource database: fall through to the environment.
            }

            // GDK_SCALE is deliberately not read: Avalonia ignores it, and the two must agree.
            return 1.0;
        }

        private static bool TryParseScale(string? text, out double scale)
        {
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out scale) && scale >= 0.5 && scale <= 8;
        }

        // ---- pointer ----

        public PixelPoint GetCursor()
        {
            lock (Gate)
            {
                XQueryPointer(Display, Root, out _, out _, out int x, out int y, out _, out _, out _);
                return new PixelPoint(x, y);
            }
        }

        public void SetCursor(int x, int y)
        {
            lock (Gate)
            {
                XWarpPointer(Display, 0, Root, 0, 0, 0, 0, x, y);
                XFlush(Display);
            }
        }

        private bool? _xtest;

        /// <summary>Wheel notches through XTest: button 5 scrolls down, button 4 up.</summary>
        public void Scroll(int notchesDown)
        {
            if (notchesDown == 0) return;
            lock (Gate)
            {
                try
                {
                    _xtest ??= XTestQueryExtension(Display, out _, out _, out _, out _) != 0;
                }
                catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
                {
                    _xtest = false;
                }
                if (_xtest != true)
                {
                    Log.Info("XTest indisponível (libXtst): não é possível rolar a página automaticamente.");
                    return;
                }
                uint button = notchesDown > 0 ? 5u : 4u;
                for (int i = Math.Abs(notchesDown); i > 0; i--)
                {
                    XTestFakeButtonEvent(Display, button, 1, 0);
                    XTestFakeButtonEvent(Display, button, 0, 0);
                }
                XFlush(Display);
            }
        }
    }
}
