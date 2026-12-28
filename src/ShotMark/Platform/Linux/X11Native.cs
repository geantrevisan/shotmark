using System;
using System.Runtime.InteropServices;

namespace ShotMark.Platform.Linux
{
    /// <summary>Xlib and extension entry points (64-bit layouts: C long / XID / Atom are native-sized).</summary>
    internal static unsafe class X11Native
    {
        private const string X11 = "libX11.so.6";
        private const string Xext = "libXext.so.6";
        private const string Xfixes = "libXfixes.so.3";
        private const string Xrandr = "libXrandr.so.2";
        private const string Xtst = "libXtst.so.6";
        private const string Libc = "libc";

        public const int ZPixmap = 2;
        public const int IsViewable = 2;
        public const int InputOutput = 1;
        public const int KeyPress = 2;
        public const int KeyRelease = 3;
        public const int MappingNotify = 34;
        public const int PropertyNotify = 28;
        public const int SelectionClear = 29;
        public const int SelectionRequest = 30;
        public const int SelectionNotify = 31;
        public const long PropertyChangeMask = 1L << 22;
        public const int ClientMessage = 33;
        public const int GrabModeAsync = 1;
        public const int PropModeReplace = 0;
        public const int PropertyDelete = 1;
        public const int ShapeBounding = 0;
        public const int ShapeInput = 2;
        public const int RevertToParent = 2;
        public const int BadAccess = 10;

        public const uint ShiftMask = 1, LockMask = 2, ControlMask = 4, Mod1Mask = 8, Mod4Mask = 64;
        public const long SubstructureNotifyMask = 1L << 19, SubstructureRedirectMask = 1L << 20, StructureNotifyMask = 1L << 17;
        public const nuint CWOverrideRedirect = 1 << 9;
        public const long PMinSize = 1L << 4, PMaxSize = 1L << 5;
        public static readonly nuint AllPlanes = unchecked((nuint)(-1L));

        [StructLayout(LayoutKind.Sequential)]
        public struct XWindowAttributes
        {
            public int x, y, width, height, border_width, depth;
            public IntPtr visual;
            public nint root;
            public int c_class, bit_gravity, win_gravity, backing_store;
            public nuint backing_planes, backing_pixel;
            public int save_under;
            public nint colormap;
            public int map_installed, map_state;
            public nint all_event_masks, your_event_mask, do_not_propagate_mask;
            public int override_redirect;
            public IntPtr screen;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct XSetWindowAttributes
        {
            public nint background_pixmap;
            public nuint background_pixel;
            public nint border_pixmap;
            public nuint border_pixel;
            public int bit_gravity, win_gravity, backing_store;
            public nuint backing_planes, backing_pixel;
            public int save_under;
            public nint event_mask, do_not_propagate_mask;
            public int override_redirect;
            public nint colormap, cursor;
        }

        /// <summary>The leading (public) part of XImage; instances are only read through pointers Xlib hands out.</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct XImage
        {
            public int width, height, xoffset, format;
            public byte* data;
            public int byte_order, bitmap_unit, bitmap_bit_order, bitmap_pad, depth, bytes_per_line, bits_per_pixel;
            public nuint red_mask, green_mask, blue_mask;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct XShmSegmentInfo
        {
            public nuint shmseg;
            public int shmid;
            public IntPtr shmaddr;
            public int readOnly;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct XErrorEvent
        {
            public int type;
            public IntPtr display;
            public nint resourceid;
            public nuint serial;
            public byte error_code, request_code, minor_code;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct XKeyEvent
        {
            public int type;
            public nuint serial;
            public int send_event;
            public IntPtr display;
            public nint window, root, subwindow;
            public nuint time;
            public int x, y, x_root, y_root;
            public uint state, keycode;
            public int same_screen;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct XClientMessageEvent
        {
            public int type;
            public nuint serial;
            public int send_event;
            public IntPtr display;
            public nint window, message_type;
            public int format;
            public nint l0, l1, l2, l3, l4;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct XSelectionEvent
        {
            public int type;
            public nuint serial;
            public int send_event;
            public IntPtr display;
            public nint requestor, selection, target, property;
            public nuint time;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct XSelectionRequestEvent
        {
            public int type;
            public nuint serial;
            public int send_event;
            public IntPtr display;
            public nint owner, requestor, selection, target, property;
            public nuint time;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct XPropertyEvent
        {
            public int type;
            public nuint serial;
            public int send_event;
            public IntPtr display;
            public nint window, atom;
            public nuint time;
            public int state;
        }

        /// <summary>XEvent is a union padded to 24 longs.</summary>
        [StructLayout(LayoutKind.Explicit, Size = 192)]
        public struct XEvent
        {
            [FieldOffset(0)] public int type;
            [FieldOffset(0)] public XKeyEvent key;
            [FieldOffset(0)] public XClientMessageEvent client;
            [FieldOffset(0)] public XSelectionEvent selection;
            [FieldOffset(0)] public XSelectionRequestEvent selectionRequest;
            [FieldOffset(0)] public XPropertyEvent property;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct XModifierKeymap
        {
            public int max_keypermod;
            public byte* modifiermap;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct XSizeHints
        {
            public nint flags;
            public int x, y, width, height, min_width, min_height, max_width, max_height, width_inc, height_inc;
            public int min_aspect_x, min_aspect_y, max_aspect_x, max_aspect_y, base_width, base_height, win_gravity;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct XFixesCursorImage
        {
            public short x, y;
            public ushort width, height, xhot, yhot;
            public nuint cursor_serial;
            public nuint* pixels;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct XRRMonitorInfo
        {
            public nint name;
            public int primary, automatic, noutput, x, y, width, height, mwidth, mheight;
            public nint* outputs;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct XRRScreenResources
        {
            public nuint timestamp, configTimestamp;
            public int ncrtc;
            public nint* crtcs;
            public int noutput;
            public nint* outputs;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct XRRCrtcInfo
        {
            public nuint timestamp;
            public int x, y;
            public uint width, height;
            public nint mode;
            public ushort rotation;
            public int noutput;
            public nint* outputs;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PollFd
        {
            public int fd;
            public short events, revents;
        }

        // ---- core ----
        [DllImport(X11)] public static extern int XInitThreads();
        [DllImport(X11)] public static extern IntPtr XOpenDisplay(IntPtr name);
        [DllImport(X11)] public static extern int XCloseDisplay(IntPtr dpy);
        [DllImport(X11)] public static extern int XDefaultScreen(IntPtr dpy);
        [DllImport(X11)] public static extern nint XRootWindow(IntPtr dpy, int screen);
        [DllImport(X11)] public static extern IntPtr XDefaultVisual(IntPtr dpy, int screen);
        [DllImport(X11)] public static extern int XDefaultDepth(IntPtr dpy, int screen);
        [DllImport(X11)] public static extern int XConnectionNumber(IntPtr dpy);
        [DllImport(X11)] public static extern int XFlush(IntPtr dpy);
        [DllImport(X11)] public static extern int XSync(IntPtr dpy, int discard);
        [DllImport(X11)] public static extern int XPending(IntPtr dpy);
        [DllImport(X11)] public static extern int XNextEvent(IntPtr dpy, XEvent* ev);
        [DllImport(X11)] public static extern int XFree(IntPtr data);
        [DllImport(X11)] public static extern IntPtr XSetErrorHandler(IntPtr handler);
        [DllImport(X11)] public static extern nint XInternAtom(IntPtr dpy, [MarshalAs(UnmanagedType.LPStr)] string name, int onlyIfExists);
        [DllImport(X11)] public static extern IntPtr XResourceManagerString(IntPtr dpy);

        [DllImport(X11)]
        public static extern int XGetWindowProperty(IntPtr dpy, nint w, nint property, nint offset, nint length, int delete, nint reqType,
            out nint actualType, out int actualFormat, out nuint nitems, out nuint bytesAfter, out IntPtr prop);

        [DllImport(X11)]
        public static extern int XChangeProperty(IntPtr dpy, nint w, nint property, nint type, int format, int mode, byte* data, int nelements);

        [DllImport(X11)] public static extern int XDeleteProperty(IntPtr dpy, nint w, nint property);
        [DllImport(X11)] public static extern int XGetWindowAttributes(IntPtr dpy, nint w, out XWindowAttributes attrs);
        [DllImport(X11)] public static extern int XChangeWindowAttributes(IntPtr dpy, nint w, nuint mask, ref XSetWindowAttributes attrs);
        [DllImport(X11)] public static extern int XTranslateCoordinates(IntPtr dpy, nint src, nint dst, int sx, int sy, out int dx, out int dy, out nint child);
        [DllImport(X11)] public static extern int XQueryTree(IntPtr dpy, nint w, out nint root, out nint parent, out IntPtr children, out uint nchildren);
        [DllImport(X11)] public static extern int XQueryPointer(IntPtr dpy, nint w, out nint root, out nint child, out int rootX, out int rootY, out int winX, out int winY, out uint mask);
        [DllImport(X11)] public static extern int XWarpPointer(IntPtr dpy, nint src, nint dst, int sx, int sy, uint sw, uint sh, int dx, int dy);
        [DllImport(X11)] public static extern int XGetInputFocus(IntPtr dpy, out nint focus, out int revertTo);
        [DllImport(X11)] public static extern int XSetInputFocus(IntPtr dpy, nint focus, int revertTo, nuint time);
        [DllImport(X11)] public static extern int XSendEvent(IntPtr dpy, nint w, int propagate, nint eventMask, XEvent* ev);
        [DllImport(X11)] public static extern int XMoveResizeWindow(IntPtr dpy, nint w, int x, int y, uint width, uint height);
        [DllImport(X11)] public static extern int XRaiseWindow(IntPtr dpy, nint w);
        [DllImport(X11)] public static extern int XMapRaised(IntPtr dpy, nint w);
        [DllImport(X11)] public static extern int XMapWindow(IntPtr dpy, nint w);
        [DllImport(X11)] public static extern int XWithdrawWindow(IntPtr dpy, nint w, int screen);
        [DllImport(X11)] public static extern int XGetWMNormalHints(IntPtr dpy, nint w, out XSizeHints hints, out nint supplied);
        [DllImport(X11)] public static extern void XSetWMNormalHints(IntPtr dpy, nint w, ref XSizeHints hints);

        [DllImport(X11)] public static extern XImage* XGetImage(IntPtr dpy, nint d, int x, int y, uint width, uint height, nuint planeMask, int format);
        [DllImport(X11)] public static extern int XDestroyImage(XImage* image);

        // ---- selections ----
        [DllImport(X11)] public static extern nint XCreateSimpleWindow(IntPtr dpy, nint parent, int x, int y, uint width, uint height, uint borderWidth, nuint border, nuint background);
        [DllImport(X11)] public static extern int XDestroyWindow(IntPtr dpy, nint w);
        [DllImport(X11)] public static extern int XSelectInput(IntPtr dpy, nint w, nint eventMask);
        [DllImport(X11)] public static extern int XConvertSelection(IntPtr dpy, nint selection, nint target, nint property, nint requestor, nuint time);
        [DllImport(X11)] public static extern int XSetSelectionOwner(IntPtr dpy, nint selection, nint owner, nuint time);
        [DllImport(X11)] public static extern nint XGetSelectionOwner(IntPtr dpy, nint selection);
        [DllImport(X11)] public static extern IntPtr XGetAtomName(IntPtr dpy, nint atom);
        [DllImport(X11)] public static extern nint XMaxRequestSize(IntPtr dpy);
        [DllImport(X11)] public static extern nint XExtendedMaxRequestSize(IntPtr dpy);

        // ---- keyboard ----
        [DllImport(X11)] public static extern byte XKeysymToKeycode(IntPtr dpy, nuint keysym);
        [DllImport(X11)] public static extern int XGrabKey(IntPtr dpy, int keycode, uint modifiers, nint grabWindow, int ownerEvents, int pointerMode, int keyboardMode);
        [DllImport(X11)] public static extern int XUngrabKey(IntPtr dpy, int keycode, uint modifiers, nint grabWindow);
        [DllImport(X11)] public static extern XModifierKeymap* XGetModifierMapping(IntPtr dpy);
        [DllImport(X11)] public static extern int XFreeModifiermap(XModifierKeymap* map);
        [DllImport(X11)] public static extern int XRefreshKeyboardMapping(XEvent* ev);
        [DllImport(X11)] public static extern int XkbSetDetectableAutoRepeat(IntPtr dpy, int detectable, out int supported);

        // ---- MIT-SHM / Shape (libXext) ----
        [DllImport(Xext)] public static extern int XShmQueryExtension(IntPtr dpy);
        [DllImport(Xext)] public static extern XImage* XShmCreateImage(IntPtr dpy, IntPtr visual, uint depth, int format, IntPtr data, XShmSegmentInfo* info, uint width, uint height);
        [DllImport(Xext)] public static extern int XShmAttach(IntPtr dpy, XShmSegmentInfo* info);
        [DllImport(Xext)] public static extern int XShmDetach(IntPtr dpy, XShmSegmentInfo* info);
        [DllImport(Xext)] public static extern int XShmGetImage(IntPtr dpy, nint d, XImage* image, int x, int y, nuint planeMask);
        [DllImport(Xext)] public static extern IntPtr XShapeGetRectangles(IntPtr dpy, nint w, int kind, out int count, out int ordering);
        [DllImport(Xext)] public static extern int XShapeQueryExtension(IntPtr dpy, out int eventBase, out int errorBase);

        // ---- XFixes ----
        [DllImport(Xfixes)] public static extern int XFixesQueryExtension(IntPtr dpy, out int eventBase, out int errorBase);
        [DllImport(Xfixes)] public static extern int XFixesQueryVersion(IntPtr dpy, ref int major, ref int minor);
        [DllImport(Xfixes)] public static extern XFixesCursorImage* XFixesGetCursorImage(IntPtr dpy);
        [DllImport(Xfixes)] public static extern nint XFixesCreateRegion(IntPtr dpy, IntPtr rectangles, int nrectangles);
        [DllImport(Xfixes)] public static extern void XFixesDestroyRegion(IntPtr dpy, nint region);
        [DllImport(Xfixes)] public static extern void XFixesSetWindowShapeRegion(IntPtr dpy, nint win, int shapeKind, int xOff, int yOff, nint region);

        // ---- XRandR ----
        [DllImport(Xrandr)] public static extern int XRRQueryExtension(IntPtr dpy, out int eventBase, out int errorBase);
        [DllImport(Xrandr)] public static extern int XRRQueryVersion(IntPtr dpy, out int major, out int minor);
        [DllImport(Xrandr)] public static extern XRRMonitorInfo* XRRGetMonitors(IntPtr dpy, nint window, int getActive, out int nmonitors);
        [DllImport(Xrandr)] public static extern void XRRFreeMonitors(XRRMonitorInfo* monitors);
        [DllImport(Xrandr)] public static extern XRRScreenResources* XRRGetScreenResourcesCurrent(IntPtr dpy, nint window);
        [DllImport(Xrandr)] public static extern void XRRFreeScreenResources(XRRScreenResources* res);
        [DllImport(Xrandr)] public static extern XRRCrtcInfo* XRRGetCrtcInfo(IntPtr dpy, XRRScreenResources* res, nint crtc);
        [DllImport(Xrandr)] public static extern void XRRFreeCrtcInfo(XRRCrtcInfo* info);
        [DllImport(Xrandr)] public static extern nint XRRGetOutputPrimary(IntPtr dpy, nint window);

        // ---- XTest ----
        [DllImport(Xtst)] public static extern int XTestQueryExtension(IntPtr dpy, out int eventBase, out int errorBase, out int major, out int minor);
        [DllImport(Xtst)] public static extern int XTestFakeButtonEvent(IntPtr dpy, uint button, int isPress, nuint delay);

        // ---- libc ----
        [DllImport(Libc, SetLastError = true)] public static extern int shmget(int key, nuint size, int flags);
        [DllImport(Libc, SetLastError = true)] public static extern IntPtr shmat(int shmid, IntPtr addr, int flags);
        [DllImport(Libc, SetLastError = true)] public static extern int shmdt(IntPtr addr);
        [DllImport(Libc, SetLastError = true)] public static extern int shmctl(int shmid, int cmd, IntPtr buf);
        [DllImport(Libc, SetLastError = true)] public static extern int poll(PollFd* fds, nuint nfds, int timeout);
    }
}
