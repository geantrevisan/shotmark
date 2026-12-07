using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace ShotMark.Platform.Mac
{
    // CGFloat is a double on every 64-bit Apple platform (arm64 and x86_64).
    [StructLayout(LayoutKind.Sequential)]
    internal struct CGPoint
    {
        public double X, Y;
        public CGPoint(double x, double y) { X = x; Y = y; }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CGSize
    {
        public double Width, Height;
        public CGSize(double w, double h) { Width = w; Height = h; }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CGRect
    {
        public double X, Y, Width, Height;
        public CGRect(double x, double y, double w, double h) { X = x; Y = y; Width = w; Height = h; }
        public double Right => X + Width;
        public double Bottom => Y + Height;
        public override string ToString() => FormattableString.Invariant($"{X:0.#},{Y:0.#} {Width:0.#}x{Height:0.#}");
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CFRange
    {
        public nint Location, Length;
        public CFRange(nint location, nint length) { Location = location; Length = length; }
    }

    /// <summary>CoreFoundation, CoreGraphics and Accessibility (plain C APIs).</summary>
    internal static unsafe class CF
    {
        public const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        public const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
        public const string AppServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";

        // ---- CoreFoundation ----
        [DllImport(CoreFoundation)] public static extern void CFRelease(IntPtr cf);
        [DllImport(CoreFoundation)] public static extern IntPtr CFRetain(IntPtr cf);
        [DllImport(CoreFoundation)] public static extern nuint CFGetTypeID(IntPtr cf);
        [DllImport(CoreFoundation)] public static extern nuint CFStringGetTypeID();
        [DllImport(CoreFoundation)] public static extern nuint CFNumberGetTypeID();
        [DllImport(CoreFoundation)] public static extern nuint CFDictionaryGetTypeID();
        [DllImport(CoreFoundation)] public static extern nuint CFArrayGetTypeID();
        [DllImport(CoreFoundation)] public static extern IntPtr CFStringCreateWithCharacters(IntPtr alloc, char* chars, nint numChars);
        [DllImport(CoreFoundation)] public static extern nint CFStringGetLength(IntPtr str);
        [DllImport(CoreFoundation)] public static extern void CFStringGetCharacters(IntPtr str, CFRange range, char* buffer);
        [DllImport(CoreFoundation)] public static extern nint CFArrayGetCount(IntPtr array);
        [DllImport(CoreFoundation)] public static extern IntPtr CFArrayGetValueAtIndex(IntPtr array, nint index);
        [DllImport(CoreFoundation)] public static extern IntPtr CFDictionaryGetValue(IntPtr dict, IntPtr key);
        [DllImport(CoreFoundation)] public static extern IntPtr CFDataCreate(IntPtr alloc, byte* bytes, nint length);

        // kCFNumberSInt64Type = 4, kCFNumberFloat64Type = 6
        [DllImport(CoreFoundation)] [return: MarshalAs(UnmanagedType.I1)]
        public static extern bool CFNumberGetValue(IntPtr number, nint type, out long value);
        [DllImport(CoreFoundation)] [return: MarshalAs(UnmanagedType.I1)]
        public static extern bool CFNumberGetValue(IntPtr number, nint type, out double value);

        public static void Release(IntPtr cf)
        {
            if (cf != IntPtr.Zero) CFRelease(cf);
        }

        /// <summary>Creates a CFString (toll-free bridged with NSString). The caller releases it.</summary>
        public static IntPtr Str(string s)
        {
            fixed (char* p = s) return CFStringCreateWithCharacters(IntPtr.Zero, p, s.Length);
        }

        /// <summary>Reads a CFString / NSString; null when the reference is null or of another type.</summary>
        public static string? ToString(IntPtr str)
        {
            if (str == IntPtr.Zero || CFGetTypeID(str) != CFStringGetTypeID()) return null;
            nint len = CFStringGetLength(str);
            if (len <= 0) return "";
            var buf = new char[(int)len];
            fixed (char* p = buf) CFStringGetCharacters(str, new CFRange(0, len), p);
            return new string(buf);
        }

        public static bool TryLong(IntPtr number, out long value)
        {
            value = 0;
            return number != IntPtr.Zero && CFGetTypeID(number) == CFNumberGetTypeID() && CFNumberGetValue(number, 4, out value);
        }

        public static bool TryDouble(IntPtr number, out double value)
        {
            value = 0;
            return number != IntPtr.Zero && CFGetTypeID(number) == CFNumberGetTypeID() && CFNumberGetValue(number, 6, out value);
        }

        // ---- displays ----
        [DllImport(CoreGraphics)] public static extern int CGGetActiveDisplayList(uint maxDisplays, [Out] uint[] displays, out uint count);
        [DllImport(CoreGraphics)] public static extern uint CGMainDisplayID();
        [DllImport(CoreGraphics)] public static extern CGRect CGDisplayBounds(uint display);
        [DllImport(CoreGraphics)] public static extern IntPtr CGDisplayCopyDisplayMode(uint display);
        [DllImport(CoreGraphics)] public static extern nuint CGDisplayModeGetPixelWidth(IntPtr mode);
        [DllImport(CoreGraphics)] public static extern nuint CGDisplayModeGetWidth(IntPtr mode);
        [DllImport(CoreGraphics)] public static extern void CGDisplayModeRelease(IntPtr mode);

        // ---- window list / capture ----
        public const uint kCGWindowListOptionOnScreenOnly = 1;
        public const uint kCGWindowListOptionIncludingWindow = 8;
        public const uint kCGWindowListExcludeDesktopElements = 16;
        public const uint kCGWindowImageBestResolution = 8;

        [DllImport(CoreGraphics)] public static extern IntPtr CGWindowListCopyWindowInfo(uint option, uint relativeToWindow);
        [DllImport(CoreGraphics)] public static extern IntPtr CGWindowListCreateImage(CGRect screenBounds, uint listOption, uint windowId, uint imageOption);
        [DllImport(CoreGraphics)] [return: MarshalAs(UnmanagedType.I1)]
        public static extern bool CGRectMakeWithDictionaryRepresentation(IntPtr dict, out CGRect rect);
        [DllImport(CoreGraphics)] [return: MarshalAs(UnmanagedType.I1)]
        public static extern bool CGPreflightScreenCaptureAccess();
        [DllImport(CoreGraphics)] [return: MarshalAs(UnmanagedType.I1)]
        public static extern bool CGRequestScreenCaptureAccess();

        // ---- images ----
        public const uint kCGImageAlphaNoneSkipFirst = 6;
        public const uint kCGBitmapByteOrder32Little = 2 << 12;
        /// <summary>BGRX in memory.</summary>
        public const uint BgraOpaque = kCGImageAlphaNoneSkipFirst | kCGBitmapByteOrder32Little;

        [DllImport(CoreGraphics)] public static extern nuint CGImageGetWidth(IntPtr image);
        [DllImport(CoreGraphics)] public static extern nuint CGImageGetHeight(IntPtr image);
        [DllImport(CoreGraphics)] public static extern void CGImageRelease(IntPtr image);
        [DllImport(CoreGraphics)] public static extern IntPtr CGColorSpaceCreateDeviceRGB();
        [DllImport(CoreGraphics)] public static extern void CGColorSpaceRelease(IntPtr space);
        [DllImport(CoreGraphics)]
        public static extern IntPtr CGBitmapContextCreate(void* data, nuint width, nuint height, nuint bitsPerComponent,
            nuint bytesPerRow, IntPtr colorSpace, uint bitmapInfo);
        [DllImport(CoreGraphics)] public static extern void CGContextRelease(IntPtr context);
        [DllImport(CoreGraphics)] public static extern void CGContextDrawImage(IntPtr context, CGRect rect, IntPtr image);
        /// <summary>kCGInterpolationNone = 1, kCGInterpolationHigh = 3.</summary>
        [DllImport(CoreGraphics)] public static extern void CGContextSetInterpolationQuality(IntPtr context, int quality);
        [DllImport(CoreGraphics)] public static extern IntPtr CGDataProviderCreateWithCFData(IntPtr data);
        [DllImport(CoreGraphics)] public static extern void CGDataProviderRelease(IntPtr provider);
        [DllImport(CoreGraphics)]
        public static extern IntPtr CGImageCreate(nuint width, nuint height, nuint bitsPerComponent, nuint bitsPerPixel,
            nuint bytesPerRow, IntPtr colorSpace, uint bitmapInfo, IntPtr provider, IntPtr decode,
            [MarshalAs(UnmanagedType.I1)] bool shouldInterpolate, int intent);

        // ---- events ----
        [DllImport(CoreGraphics)] public static extern IntPtr CGEventCreate(IntPtr source);
        [DllImport(CoreGraphics)] public static extern CGPoint CGEventGetLocation(IntPtr evt);
        [DllImport(CoreGraphics)] public static extern int CGWarpMouseCursorPosition(CGPoint point);
        [DllImport(CoreGraphics)] public static extern int CGAssociateMouseAndMouseCursorPosition(int connected);
        // The classic CGEventCreateScrollWheelEvent is variadic (unsafe to P/Invoke on arm64); this one (10.13+) is not.
        [DllImport(CoreGraphics)]
        public static extern IntPtr CGEventCreateScrollWheelEvent2(IntPtr source, uint units, uint wheelCount, int wheel1, int wheel2, int wheel3);
        [DllImport(CoreGraphics)] public static extern void CGEventPost(uint tap, IntPtr evt);

        // ---- accessibility (HIServices, re-exported by ApplicationServices) ----
        public const uint kAXValueCGPointType = 1;
        public const uint kAXValueCGSizeType = 2;

        [DllImport(AppServices)] [return: MarshalAs(UnmanagedType.I1)]
        public static extern bool AXIsProcessTrusted();
        [DllImport(AppServices)] [return: MarshalAs(UnmanagedType.I1)]
        public static extern bool AXIsProcessTrustedWithOptions(IntPtr options);
        [DllImport(AppServices)] public static extern IntPtr AXUIElementCreateSystemWide();
        [DllImport(AppServices)] public static extern IntPtr AXUIElementCreateApplication(int pid);
        [DllImport(AppServices)] public static extern int AXUIElementCopyElementAtPosition(IntPtr application, float x, float y, out IntPtr element);
        [DllImport(AppServices)] public static extern int AXUIElementCopyAttributeValue(IntPtr element, IntPtr attribute, out IntPtr value);
        [DllImport(AppServices)] public static extern int AXUIElementSetMessagingTimeout(IntPtr element, float seconds);
        [DllImport(AppServices)] public static extern int AXUIElementGetPid(IntPtr element, out int pid);
        [DllImport(AppServices)] public static extern nuint AXValueGetTypeID();
        [DllImport(AppServices)] [return: MarshalAs(UnmanagedType.I1)]
        public static extern bool AXValueGetValue(IntPtr value, uint type, void* result);
    }

    /// <summary>
    /// Objective-C runtime. objc_msgSend has no prototype of its own: every call shape needs a P/Invoke
    /// declaration matching the method being called, so the overloads below are named after their shape.
    /// </summary>
    internal static unsafe class ObjC
    {
        private const string Lib = "/usr/lib/libobjc.A.dylib";

        [DllImport(Lib, CharSet = CharSet.Ansi, BestFitMapping = false)] private static extern IntPtr objc_getClass(string name);
        [DllImport(Lib, CharSet = CharSet.Ansi, BestFitMapping = false)] private static extern IntPtr sel_registerName(string name);
        [DllImport(Lib)] private static extern IntPtr objc_autoreleasePoolPush();
        [DllImport(Lib)] private static extern void objc_autoreleasePoolPop(IntPtr pool);

        // id f(void)
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr Send(IntPtr self, IntPtr sel);
        // id f(id)
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr Send(IntPtr self, IntPtr sel, IntPtr a);
        // id f(id, id)
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr Send(IntPtr self, IntPtr sel, IntPtr a, IntPtr b);
        // id f(ptr, ptr, ptr)
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr Send(IntPtr self, IntPtr sel, IntPtr a, IntPtr b, IntPtr c);
        // id f(NSInteger / NSUInteger)
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr SendInt(IntPtr self, IntPtr sel, nint a);
        // id f(ptr, NSUInteger)
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr SendPtrInt(IntPtr self, IntPtr sel, IntPtr a, nint b);
        // id f(NSUInteger, id)
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr SendIntPtr(IntPtr self, IntPtr sel, nint a, IntPtr b);
        // void f(BOOL)
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern void SendBool(IntPtr self, IntPtr sel, byte a);
        // id f(BOOL)
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr SendBoolArg(IntPtr self, IntPtr sel, byte a);
        // NSInteger f(void)
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern nint GetInt(IntPtr self, IntPtr sel);
        // int / unsigned int f(void)
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern int GetInt32(IntPtr self, IntPtr sel);
        // BOOL f(id)
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern byte GetBool(IntPtr self, IntPtr sel, IntPtr a);
        // BOOL f(id, id)
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern byte GetBool(IntPtr self, IntPtr sel, IntPtr a, IntPtr b);
        // BOOL f(id, NSError **)
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern byte GetBoolError(IntPtr self, IntPtr sel, IntPtr a, out IntPtr error);
        // CGPoint / CGSize f(void): 16 bytes of doubles come back in registers on both architectures.
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern CGPoint GetPoint(IntPtr self, IntPtr sel);
        // void f(CGRect, BOOL)
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern void SendRectBool(IntPtr self, IntPtr sel, CGRect rect, byte flag);

        // CGRect f(void): arm64 returns the four doubles in registers through plain objc_msgSend;
        // x86_64 returns structs larger than 16 bytes through a hidden pointer and needs objc_msgSend_stret.
        [DllImport(Lib, EntryPoint = "objc_msgSend")] private static extern CGRect GetRectRegs(IntPtr self, IntPtr sel);
        [DllImport(Lib, EntryPoint = "objc_msgSend_stret")] private static extern void GetRectStret(out CGRect result, IntPtr self, IntPtr sel);

        public static CGRect GetRect(IntPtr self, IntPtr sel)
        {
            if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
            {
                GetRectStret(out CGRect r, self, sel);
                return r;
            }
            return GetRectRegs(self, sel);
        }

        private static readonly ConcurrentDictionary<string, IntPtr> Selectors = new ConcurrentDictionary<string, IntPtr>();
        private static readonly ConcurrentDictionary<string, IntPtr> Classes = new ConcurrentDictionary<string, IntPtr>();
        private static bool _frameworksLoaded;

        public static IntPtr Sel(string name) => Selectors.GetOrAdd(name, n => sel_registerName(n));

        /// <summary>Zero when the class does not exist (older macOS / framework not loaded).</summary>
        public static IntPtr Class(string name)
        {
            EnsureFrameworks();
            if (Classes.TryGetValue(name, out var c)) return c;
            c = objc_getClass(name);
            if (c != IntPtr.Zero) Classes[name] = c;
            return c;
        }

        /// <summary>AppKit is already loaded by Avalonia; Vision is not. Loading twice is harmless.</summary>
        public static void EnsureFrameworks()
        {
            if (_frameworksLoaded) return;
            _frameworksLoaded = true;
            TryLoad("/System/Library/Frameworks/AppKit.framework/AppKit");
            TryLoad("/System/Library/Frameworks/Vision.framework/Vision");
        }

        private static void TryLoad(string path)
        {
            try { NativeLibrary.Load(path); }
            catch (Exception) { /* missing on this macOS version: the classes simply will not exist */ }
        }

        /// <summary>[[cls alloc] init]: owned, release with <see cref="Release"/>.</summary>
        public static IntPtr New(IntPtr cls) => cls == IntPtr.Zero ? IntPtr.Zero : Send(Send(cls, Sel("alloc")), Sel("init"));

        public static void Release(IntPtr obj)
        {
            if (obj != IntPtr.Zero) Send(obj, Sel("release"));
        }

        /// <summary>Autorelease pool for the current scope (needed on threads that are not the AppKit main thread).</summary>
        public readonly struct Pool : IDisposable
        {
            private readonly IntPtr _pool;
            private Pool(IntPtr pool) { _pool = pool; }
            public static Pool Create() => new Pool(objc_autoreleasePoolPush());
            public void Dispose()
            {
                if (_pool != IntPtr.Zero) objc_autoreleasePoolPop(_pool);
            }
        }
    }

    /// <summary>Finds command line tools: GUI apps on macOS get a minimal PATH without Homebrew.</summary>
    internal static class MacTools
    {
        private static readonly string[] ExtraDirs = { "/opt/homebrew/bin", "/usr/local/bin", "/opt/local/bin", "/usr/bin" };

        public static string? Find(string name)
        {
            var dirs = new System.Collections.Generic.List<string>();
            string? path = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(path)) dirs.AddRange(path.Split(':', StringSplitOptions.RemoveEmptyEntries));
            dirs.AddRange(ExtraDirs);
            foreach (var dir in dirs)
            {
                try
                {
                    string candidate = System.IO.Path.Combine(dir, name);
                    if (System.IO.File.Exists(candidate)) return candidate;
                }
                catch (Exception)
                {
                    // malformed PATH entry
                }
            }
            return null;
        }
    }
}
