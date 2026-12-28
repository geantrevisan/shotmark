using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using ShotMark.Services;
using static ShotMark.Platform.Linux.X11Native;

namespace ShotMark.Platform.Linux
{
    /// <summary>
    /// The X11 CLIPBOARD selection, spoken directly.
    ///
    /// Avalonia 11.3 has a clipboard, but on X11 it cannot receive large data (it does not follow
    /// the INCR protocol, which every toolkit uses for images above a few hundred kilobytes), does
    /// not deliver the file lists it offers, and its calls are asynchronous on the UI thread. So the
    /// selection is read here with INCR support, and owned here by a small background connection
    /// that can offer several formats at once and answers even while the UI thread is busy.
    /// </summary>
    internal sealed unsafe class X11Selection : IDisposable
    {
        private const int IncrChunkWaitMs = 5000;

        private readonly object _gate = new object();
        private IntPtr _display;
        private nint _window, _clipboard, _targets, _incr, _property;
        private int _fd;

        // Owner side.
        private readonly object _ownerGate = new object();
        private IntPtr _ownerDisplay;
        private nint _ownerWindow;
        private Dictionary<nint, byte[]>? _offered;
        private long _offers;
        private long _foreign;
        private Thread? _ownerThread;
        private volatile bool _stop;

        /// <summary>
        /// A copy too large for one request, being handed over in pieces (INCR): the requestor deletes the property
        /// to ask for the next one. Owner thread only.
        /// </summary>
        private sealed class Transfer
        {
            public nint Requestor, Property, Target;
            public byte[] Data = Array.Empty<byte>();
            public int Sent;
            public long LastStep;
        }

        private const int IncrChunkBytes = 1 << 20;
        /// <summary>A program that stopped asking for the rest (closed, hung) must not hold the picture in memory.</summary>
        private const int IncrIdleMs = 20000;
        private readonly List<Transfer> _transfers = new List<Transfer>();
        private long _requestLimit;

        public static X11Selection? TryCreate()
        {
            try
            {
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))) return null;
                XInitThreads();
                IntPtr display = XOpenDisplay(IntPtr.Zero);
                if (display == IntPtr.Zero) return null;
                return new X11Selection(display);
            }
            catch (Exception ex)
            {
                Log.Error("Abrir a área de transferência (X11)", ex);
                return null;
            }
        }

        private X11Selection(IntPtr display)
        {
            _display = display;
            X11Errors.Register(display);
            _fd = XConnectionNumber(display);
            _window = XCreateSimpleWindow(display, XRootWindow(display, XDefaultScreen(display)), -10, -10, 1, 1, 0, 0, 0);
            XSelectInput(display, _window, (nint)PropertyChangeMask);
            _clipboard = XInternAtom(display, "CLIPBOARD", 0);
            _targets = XInternAtom(display, "TARGETS", 0);
            _incr = XInternAtom(display, "INCR", 0);
            _property = XInternAtom(display, "SHOTMARK_SELECTION", 0);
        }

        // ---- reading ----

        /// <summary>The X window that owns the clipboard (0 when empty).</summary>
        public nint Owner()
        {
            lock (_gate) return _display == IntPtr.Zero ? 0 : XGetSelectionOwner(_display, _clipboard);
        }

        /// <summary>True when the clipboard content is the one offered by <see cref="Offer"/>.</summary>
        public bool OwnedByUs(nint owner)
        {
            lock (_ownerGate) return owner != 0 && owner == _ownerWindow && _offered != null;
        }

        /// <summary>
        /// The number of our own last offer while it stands. A program may copy again with the same window, so for the
        /// others every call gives a new number: nothing proves that the content is still the same.
        /// </summary>
        public long Token()
        {
            nint owner = Owner();
            if (owner == 0) return 1;
            lock (_ownerGate) return owner == _ownerWindow && _offered != null ? (1L << 40) + _offers : -(++_foreign);
        }

        /// <summary>Names of the formats the clipboard owner offers.</summary>
        public List<string> Targets(int timeoutMs = 1500)
        {
            var names = new List<string>();
            lock (_gate)
            {
                byte[]? raw = Convert(_targets, timeoutMs, out int format);
                if (raw == null || format != 32) return names;
                X11Errors.Install();
                foreach (nint atom in MemoryMarshal.Cast<byte, nint>(raw))
                {
                    if (atom == 0) continue;
                    X11Errors.Clear();
                    IntPtr name = XGetAtomName(_display, atom);
                    if (name == IntPtr.Zero) continue;
                    names.Add(Marshal.PtrToStringAnsi(name) ?? "");
                    XFree(name);
                }
            }
            return names;
        }

        /// <summary>The clipboard content in one format, or null.</summary>
        public byte[]? Read(string target, int timeoutMs = 3000)
        {
            lock (_gate)
            {
                if (_display == IntPtr.Zero) return null;
                return Convert(XInternAtom(_display, target, 0), timeoutMs, out _);
            }
        }

        private byte[]? Convert(nint target, int timeoutMs, out int format)
        {
            format = 0;
            if (_display == IntPtr.Zero) return null;
            X11Errors.Install();
            XDeleteProperty(_display, _window, _property);
            XSync(_display, 0);
            Drain();
            XConvertSelection(_display, _clipboard, target, _property, _window, 0);
            XFlush(_display);

            XEvent ev;
            if (!WaitFor(SelectionNotify, timeoutMs, out ev) || ev.selection.property == 0) return null;

            byte[]? first = TakeProperty(out nint type, out format);
            if (first == null) return null;
            if (type != _incr) return first;

            // Incremental transfer: deleting the property asks for the next piece; an empty piece ends it.
            using var all = new MemoryStream();
            while (true)
            {
                bool gotPiece = false;
                var clock = Stopwatch.StartNew();
                while (clock.ElapsedMilliseconds < IncrChunkWaitMs)
                {
                    if (!WaitFor(PropertyNotify, IncrChunkWaitMs - (int)clock.ElapsedMilliseconds, out ev)) break;
                    if (ev.property.atom == _property && ev.property.state == 0 /* PropertyNewValue */)
                    {
                        gotPiece = true;
                        break;
                    }
                }
                if (!gotPiece) return null;
                byte[]? piece = TakeProperty(out _, out format);
                if (piece == null) return null;
                if (piece.Length == 0) return all.ToArray();
                all.Write(piece, 0, piece.Length);
            }
        }

        /// <summary>Reads and deletes our transfer property.</summary>
        private byte[]? TakeProperty(out nint type, out int format)
        {
            type = 0;
            format = 0;
            if (XGetWindowProperty(_display, _window, _property, 0, 0x1FFFFFFF, 1, 0,
                    out type, out format, out nuint count, out _, out IntPtr data) != 0)
                return null;
            try
            {
                int unit = format == 32 ? sizeof(nint) : format == 16 ? 2 : 1;
                long bytes = (long)count * unit;
                if (data == IntPtr.Zero || bytes <= 0) return Array.Empty<byte>();
                var result = new byte[bytes];
                Marshal.Copy(data, result, 0, result.Length);
                return result;
            }
            finally
            {
                if (data != IntPtr.Zero) XFree(data);
                XFlush(_display);
            }
        }

        private void Drain()
        {
            XEvent ev;
            while (XPending(_display) > 0) XNextEvent(_display, &ev);
        }

        private bool WaitFor(int type, int timeoutMs, out XEvent found)
        {
            var clock = Stopwatch.StartNew();
            XEvent ev;
            while (true)
            {
                while (XPending(_display) > 0)
                {
                    XNextEvent(_display, &ev);
                    if (ev.type == type)
                    {
                        found = ev;
                        return true;
                    }
                }
                int left = timeoutMs - (int)clock.ElapsedMilliseconds;
                if (left <= 0) break;
                var pfd = new PollFd { fd = _fd, events = 1 };
                poll(&pfd, 1, Math.Min(left, 50));
            }
            found = default;
            return false;
        }

        // ---- owning ----

        /// <summary>
        /// Puts data of any size on the clipboard in every given format (format name -> bytes). False when the
        /// selection could not be taken.
        /// </summary>
        public bool Offer(Dictionary<string, byte[]> formats)
        {
            lock (_ownerGate)
            {
                try
                {
                    if (_ownerDisplay == IntPtr.Zero)
                    {
                        _ownerDisplay = XOpenDisplay(IntPtr.Zero);
                        if (_ownerDisplay == IntPtr.Zero) return false;
                        X11Errors.Register(_ownerDisplay);
                        _ownerWindow = XCreateSimpleWindow(_ownerDisplay, XRootWindow(_ownerDisplay, XDefaultScreen(_ownerDisplay)), -10, -10, 1, 1, 0, 0, 0);
                        _ownerThread = new Thread(OwnerLoop) { IsBackground = true, Name = "ShotMark X11 clipboard" };
                        _ownerThread.Start();
                    }

                    long limit = (long)XExtendedMaxRequestSize(_ownerDisplay);
                    if (limit <= 0) limit = (long)XMaxRequestSize(_ownerDisplay);
                    _requestLimit = limit * 4 - 1024;

                    var offered = new Dictionary<nint, byte[]>();
                    foreach (var pair in formats)
                    {
                        offered[XInternAtom(_ownerDisplay, pair.Key, 0)] = pair.Value;
                    }

                    nint clipboard = XInternAtom(_ownerDisplay, "CLIPBOARD", 0);
                    _offered = offered;
                    _offers++;
                    XSetSelectionOwner(_ownerDisplay, clipboard, _ownerWindow, 0);
                    XSync(_ownerDisplay, 0);
                    if (XGetSelectionOwner(_ownerDisplay, clipboard) == _ownerWindow) return true;
                    _offered = null;
                    return false;
                }
                catch (Exception ex)
                {
                    Log.Error("Assumir a área de transferência (X11)", ex);
                    return false;
                }
            }
        }

        private void OwnerLoop()
        {
            int fd = XConnectionNumber(_ownerDisplay);
            XEvent ev;
            while (!_stop)
            {
                var pfd = new PollFd { fd = fd, events = 1 };
                poll(&pfd, 1, 200);
                if (_stop) break;
                lock (_ownerGate)
                {
                    if (_ownerDisplay == IntPtr.Zero) break;
                    while (XPending(_ownerDisplay) > 0)
                    {
                        XNextEvent(_ownerDisplay, &ev);
                        if (ev.type == SelectionClear) _offered = null; // someone else copied something
                        else if (ev.type == SelectionRequest) Answer(ref ev.selectionRequest);
                        else if (ev.type == PropertyNotify && ev.property.state == PropertyDelete) SendNext(ev.property.window, ev.property.atom);
                    }
                    for (int i = _transfers.Count - 1; i >= 0; i--)
                    {
                        if (Environment.TickCount64 - _transfers[i].LastStep > IncrIdleMs) EndTransfer(_transfers[i]);
                    }
                }
            }
        }

        private void Answer(ref XSelectionRequestEvent request)
        {
            nint property = request.property != 0 ? request.property : request.target; // obsolete clients send None
            nint targets = XInternAtom(_ownerDisplay, "TARGETS", 0);
            bool ok = false;
            X11Errors.Install();
            X11Errors.Clear();

            var offered = _offered;
            if (offered != null && request.target == targets)
            {
                var atoms = new nint[offered.Count + 1];
                atoms[0] = targets;
                int i = 1;
                foreach (nint atom in offered.Keys) atoms[i++] = atom;
                fixed (nint* p = atoms)
                    XChangeProperty(_ownerDisplay, request.requestor, property, 4 /* XA_ATOM */, 32, PropModeReplace, (byte*)p, atoms.Length);
                ok = true;
            }
            else if (offered != null && offered.TryGetValue(request.target, out byte[]? data))
            {
                if (data.Length > _requestLimit)
                {
                    ok = BeginTransfer(request.requestor, property, request.target, data);
                }
                else
                {
                    fixed (byte* p = data)
                        XChangeProperty(_ownerDisplay, request.requestor, property, request.target, 8, PropModeReplace, p, data.Length);
                    ok = true;
                }
            }

            XEvent reply = default;
            reply.selection.type = SelectionNotify;
            reply.selection.display = _ownerDisplay;
            reply.selection.requestor = request.requestor;
            reply.selection.selection = request.selection;
            reply.selection.target = request.target;
            reply.selection.property = ok ? property : 0;
            reply.selection.time = request.time;
            XSendEvent(_ownerDisplay, request.requestor, 0, 0, &reply);
            XFlush(_ownerDisplay);
        }

        /// <summary>Announces the size; the pieces follow as the requestor deletes the property.</summary>
        private bool BeginTransfer(nint requestor, nint property, nint target, byte[] data)
        {
            _transfers.RemoveAll(t => t.Requestor == requestor && t.Property == property);
            XSelectInput(_ownerDisplay, requestor, (nint)PropertyChangeMask); // before the property appears, or its removal could be missed
            nint size = data.Length;
            XChangeProperty(_ownerDisplay, requestor, property, XInternAtom(_ownerDisplay, "INCR", 0), 32, PropModeReplace, (byte*)&size, 1);
            XSync(_ownerDisplay, 0);
            if (X11Errors.LastError != 0) return false; // the window is gone
            _transfers.Add(new Transfer { Requestor = requestor, Property = property, Target = target, Data = data, LastStep = Environment.TickCount64 });
            return true;
        }

        private void SendNext(nint requestor, nint property)
        {
            var transfer = _transfers.Find(t => t.Requestor == requestor && t.Property == property);
            if (transfer == null) return;

            X11Errors.Install();
            X11Errors.Clear();
            int size = (int)Math.Min(Math.Min(IncrChunkBytes, _requestLimit), transfer.Data.Length - transfer.Sent);
            fixed (byte* p = transfer.Data) // an empty piece tells that it was the last one
                XChangeProperty(_ownerDisplay, requestor, property, transfer.Target, 8, PropModeReplace, p + transfer.Sent, size);
            XSync(_ownerDisplay, 0);
            transfer.Sent += size;
            transfer.LastStep = Environment.TickCount64;
            if (size == 0 || X11Errors.LastError != 0) EndTransfer(transfer);
        }

        private void EndTransfer(Transfer transfer)
        {
            _transfers.Remove(transfer);
            if (_transfers.Exists(t => t.Requestor == transfer.Requestor)) return;
            X11Errors.Install();
            XSelectInput(_ownerDisplay, transfer.Requestor, 0); // an error only means that the window is gone
            XFlush(_ownerDisplay);
        }

        public void Dispose()
        {
            _stop = true;
            _ownerThread?.Join(1000);
            lock (_ownerGate)
            {
                if (_ownerDisplay != IntPtr.Zero)
                {
                    X11Errors.Unregister(_ownerDisplay);
                    XCloseDisplay(_ownerDisplay);
                    _ownerDisplay = IntPtr.Zero;
                }
            }
            lock (_gate)
            {
                if (_display != IntPtr.Zero)
                {
                    X11Errors.Unregister(_display);
                    XCloseDisplay(_display);
                    _display = IntPtr.Zero;
                }
            }
        }
    }
}
