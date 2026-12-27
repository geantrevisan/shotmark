using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ShotMark.Services;
using static ShotMark.Platform.Linux.X11Native;

namespace ShotMark.Platform.Linux
{
    /// <summary>
    /// Drags a file to another program with the XDND protocol: Avalonia 11.3 can only drag inside its own
    /// windows on X11.
    ///
    /// The mouse is polled instead of grabbed. The button is already down, so the server keeps sending its
    /// events to our window until it is released and no other program sees them; a grab of our own would be
    /// refused for the same reason. Everything runs on a thread and an X connection of its own.
    /// </summary>
    internal sealed unsafe class X11DragSource
    {
        private const int Version = 5;
        private const uint Button1Mask = 1 << 8;
        private const int FinishTimeoutMs = 10000;

        [DllImport("libX11.so.6")] private static extern int XQueryKeymap(IntPtr dpy, byte* keys);

        private IntPtr _display;
        private nint _root, _window;
        private nint _aware, _proxy, _enter, _position, _status, _leave, _drop, _finished, _selection, _copy, _uriList, _targets;
        private byte[] _data = Array.Empty<byte>();
        private nuint _time;

        // The window under the mouse that speaks XDND, and where its messages go (usually itself).
        private nint _target, _sendTo;
        private int _targetVersion;
        private bool _accepted, _waitingStatus;
        private int _sentX, _sentY;
        private long _sentAt;

        /// <summary>Runs until the button is released. True when another program took the file.</summary>
        public static Task<bool> DragFileAsync(string path)
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try { done.SetResult(new X11DragSource().Run(path)); }
                catch (Exception ex)
                {
                    Log.Error("Arrastar arquivo (X11)", ex);
                    done.SetResult(false);
                }
            })
            { IsBackground = true, Name = "ShotMark X11 drag" };
            thread.Start();
            return done.Task;
        }

        private nint Atom(string name) => XInternAtom(_display, name, 0);

        private bool Run(string path)
        {
            XInitThreads();
            _display = XOpenDisplay(IntPtr.Zero);
            if (_display == IntPtr.Zero) return false;
            X11Errors.Register(_display);
            try
            {
                X11Errors.Install(); // windows come and go under the mouse
                _root = XRootWindow(_display, XDefaultScreen(_display));
                _window = XCreateSimpleWindow(_display, _root, -10, -10, 1, 1, 0, 0, 0);
                _aware = Atom("XdndAware");
                _proxy = Atom("XdndProxy");
                _enter = Atom("XdndEnter");
                _position = Atom("XdndPosition");
                _status = Atom("XdndStatus");
                _leave = Atom("XdndLeave");
                _drop = Atom("XdndDrop");
                _finished = Atom("XdndFinished");
                _selection = Atom("XdndSelection");
                _copy = Atom("XdndActionCopy");
                _uriList = Atom("text/uri-list");
                _targets = Atom("TARGETS");
                _data = Encoding.ASCII.GetBytes(new Uri(path).AbsoluteUri + "\r\n");

                _time = ServerTime();
                XSetSelectionOwner(_display, _selection, _window, _time);
                XSync(_display, 0);
                if (XGetSelectionOwner(_display, _selection) != _window) return false;
                return Follow();
            }
            finally
            {
                XDestroyWindow(_display, _window);
                XSync(_display, 0);
                X11Errors.Unregister(_display);
                XCloseDisplay(_display);
            }
        }

        private bool Follow()
        {
            byte escape = XKeysymToKeycode(_display, 0xFF1B);
            byte* keys = stackalloc byte[32];
            while (true)
            {
                Pump(null, 12);
                if (XQueryPointer(_display, _root, out _, out _, out int x, out int y, out _, out _, out uint mask) == 0) return false;

                XQueryKeymap(_display, keys);
                if (escape != 0 && (keys[escape >> 3] & (1 << (escape & 7))) != 0)
                {
                    Leave();
                    return false;
                }

                if ((mask & Button1Mask) == 0) return Drop();

                nint target = FindTarget(x, y, out nint sendTo, out int version);
                if (target != _target)
                {
                    Leave();
                    _target = target;
                    _sendTo = sendTo;
                    _targetVersion = version;
                    if (target != 0) Send(_enter, (nint)Math.Min(version, Version) << 24, _uriList);
                    _sentX = int.MinValue;
                }
                if (_target == 0 || (x == _sentX && y == _sentY)) continue;
                // One position at a time: the next one waits for the answer (or for a program that never gives it).
                if (_waitingStatus && Environment.TickCount64 - _sentAt < 500) continue;
                SendPosition(x, y);
            }
        }

        private void SendPosition(int x, int y)
        {
            _sentX = x;
            _sentY = y;
            _sentAt = Environment.TickCount64;
            _waitingStatus = true;
            Send(_position, 0, (nint)((x << 16) | (y & 0xFFFF)), (nint)_time, _copy);
        }

        private bool Drop()
        {
            if (_target == 0) return false;
            // A quick release can come before the answer to the last position.
            var clock = Stopwatch.StartNew();
            while (_waitingStatus && clock.ElapsedMilliseconds < 600) Pump(null, 10);
            if (!_accepted)
            {
                Leave();
                return false;
            }

            Send(_drop, 0, (nint)_time);
            if (_targetVersion < 2)
            {
                Pump(null, 1500); // no "finished" message that far back: just hand over the data
                return true;
            }
            // The program asks for the data and then says it is done.
            var result = new FinishResult();
            clock.Restart();
            while (!result.Done && clock.ElapsedMilliseconds < FinishTimeoutMs) Pump(result, 50);
            return !result.Done || result.Accepted;
        }

        private sealed class FinishResult
        {
            public bool Done, Accepted;
        }

        private void Leave()
        {
            if (_target != 0) Send(_leave);
            _target = 0;
            _accepted = _waitingStatus = false;
        }

        /// <summary>The XDND window under a point: usually the program's main window, inside the frame of the window manager.</summary>
        private nint FindTarget(int x, int y, out nint sendTo, out int version)
        {
            sendTo = 0;
            version = 0;
            X11Errors.Clear();
            nint window = _root;
            for (int depth = 0; depth < 32; depth++)
            {
                if (XTranslateCoordinates(_display, _root, window, x, y, out _, out _, out nint child) == 0 || child == 0) return 0;
                window = child;

                nint receiver = window;
                nint proxy = ReadLong(window, _proxy);
                if (proxy != 0 && ReadLong(proxy, _proxy) == proxy) receiver = proxy;
                int v = (int)ReadLong(receiver, _aware);
                if (v <= 0) continue;
                sendTo = receiver;
                version = v;
                return window;
            }
            return 0;
        }

        private nint ReadLong(nint window, nint property)
        {
            if (XGetWindowProperty(_display, window, property, 0, 1, 0, 0, out _, out int format, out nuint count, out _, out IntPtr data) != 0
                || data == IntPtr.Zero)
                return 0;
            nint value = format == 32 && count > 0 ? *(nint*)data : 0;
            XFree(data);
            return value;
        }

        private void Send(nint message, nint l1 = 0, nint l2 = 0, nint l3 = 0, nint l4 = 0)
        {
            XEvent ev = default;
            ev.client.type = ClientMessage;
            ev.client.send_event = 1;
            ev.client.display = _display;
            ev.client.window = _target;
            ev.client.message_type = message;
            ev.client.format = 32;
            ev.client.l0 = _window;
            ev.client.l1 = l1;
            ev.client.l2 = l2;
            ev.client.l3 = l3;
            ev.client.l4 = l4;
            XSendEvent(_display, _sendTo, 0, 0, &ev);
            XFlush(_display);
        }

        /// <summary>Handles what arrives, waiting up to <paramref name="waitMs"/> for something.</summary>
        private void Pump(FinishResult? finish, int waitMs)
        {
            if (XPending(_display) == 0)
            {
                var pfd = new PollFd { fd = XConnectionNumber(_display), events = 1 };
                poll(&pfd, 1, waitMs);
            }
            XEvent ev;
            while (XPending(_display) > 0)
            {
                XNextEvent(_display, &ev);
                if (ev.type == SelectionRequest)
                {
                    Answer(ref ev.selectionRequest);
                }
                else if (ev.type == ClientMessage && ev.client.message_type == _status && ev.client.l0 == _target)
                {
                    _waitingStatus = false;
                    _accepted = (ev.client.l1 & 1) != 0;
                }
                else if (ev.type == ClientMessage && ev.client.message_type == _finished && finish != null)
                {
                    finish.Done = true;
                    finish.Accepted = _targetVersion < 5 || (ev.client.l1 & 1) != 0;
                }
            }
        }

        private void Answer(ref XSelectionRequestEvent request)
        {
            nint property = request.property != 0 ? request.property : request.target;
            bool ok = true;
            if (request.target == _targets)
            {
                nint* atoms = stackalloc nint[2] { _targets, _uriList };
                XChangeProperty(_display, request.requestor, property, 4 /* XA_ATOM */, 32, PropModeReplace, (byte*)atoms, 2);
            }
            else if (request.target == _uriList)
            {
                fixed (byte* p = _data)
                    XChangeProperty(_display, request.requestor, property, _uriList, 8, PropModeReplace, p, _data.Length);
            }
            else
            {
                ok = false;
            }

            XEvent reply = default;
            reply.selection.type = SelectionNotify;
            reply.selection.display = _display;
            reply.selection.requestor = request.requestor;
            reply.selection.selection = request.selection;
            reply.selection.target = request.target;
            reply.selection.property = ok ? property : 0;
            reply.selection.time = request.time;
            XSendEvent(_display, request.requestor, 0, 0, &reply);
            XFlush(_display);
        }

        /// <summary>The server's clock, needed to own the selection: it stamps every property change.</summary>
        private nuint ServerTime()
        {
            XSelectInput(_display, _window, (nint)PropertyChangeMask);
            byte zero = 0;
            XChangeProperty(_display, _window, Atom("SHOTMARK_TIME"), 31 /* XA_STRING */, 8, PropModeReplace, &zero, 0);
            XFlush(_display);
            var clock = Stopwatch.StartNew();
            XEvent ev;
            while (clock.ElapsedMilliseconds < 1000)
            {
                var pfd = new PollFd { fd = XConnectionNumber(_display), events = 1 };
                if (XPending(_display) == 0) poll(&pfd, 1, 50);
                while (XPending(_display) > 0)
                {
                    XNextEvent(_display, &ev);
                    if (ev.type != PropertyNotify) continue;
                    XSelectInput(_display, _window, 0);
                    return ev.property.time;
                }
            }
            return 0;
        }
    }
}
