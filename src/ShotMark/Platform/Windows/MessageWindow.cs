using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using ShotMark.Services;

namespace ShotMark.Platform.Windows
{
    /// <summary>
    /// A hidden message-only window. It belongs to the thread that creates it: created on the UI
    /// thread, its messages are dispatched by the application's own message loop.
    /// </summary>
    internal sealed class MessageWindow : IDisposable
    {
        /// <summary>Returns true when the message was handled.</summary>
        public delegate bool Handler(uint msg, IntPtr wParam, IntPtr lParam);

        private static int _counter;

        private readonly NativeMethods.WndProc _proc; // keep a reference: the GC must not collect the callback
        private readonly Handler _handler;
        private readonly string _className;
        private readonly IntPtr _classNamePtr;
        private readonly IntPtr _instance;
        private bool _disposed;

        public IntPtr Handle { get; private set; }

        public MessageWindow(string name, Handler handler)
        {
            _handler = handler;
            _proc = WndProc;
            _instance = NativeMethods.GetModuleHandle(null);
            // Window classes are per process: every instance gets its own name.
            _className = name + "_" + Interlocked.Increment(ref _counter);
            _classNamePtr = Marshal.StringToHGlobalUni(_className);

            var wc = new NativeMethods.WNDCLASSEX
            {
                cbSize = Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
                hInstance = _instance,
                lpszClassName = _classNamePtr,
            };
            if (NativeMethods.RegisterClassEx(ref wc) == 0)
            {
                int error = Marshal.GetLastWin32Error();
                Marshal.FreeHGlobal(_classNamePtr);
                throw new Win32Exception(error);
            }

            Handle = NativeMethods.CreateWindowEx(0, _className, name, 0, 0, 0, 0, 0,
                NativeMethods.HWND_MESSAGE, IntPtr.Zero, _instance, IntPtr.Zero);
            if (Handle == IntPtr.Zero)
            {
                int error = Marshal.GetLastWin32Error();
                NativeMethods.UnregisterClass(_className, _instance);
                Marshal.FreeHGlobal(_classNamePtr);
                throw new Win32Exception(error);
            }
        }

        private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (_handler(msg, wParam, lParam)) return IntPtr.Zero;
            }
            catch (Exception ex)
            {
                // An exception must never cross back into native code.
                Log.Error("Janela de mensagens", ex);
                return IntPtr.Zero;
            }
            return NativeMethods.DefWindowProc(hWnd, msg, wParam, lParam);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (Handle != IntPtr.Zero)
            {
                NativeMethods.DestroyWindow(Handle);
                Handle = IntPtr.Zero;
            }
            NativeMethods.UnregisterClass(_className, _instance);
            Marshal.FreeHGlobal(_classNamePtr);
            GC.KeepAlive(_proc);
        }
    }
}
