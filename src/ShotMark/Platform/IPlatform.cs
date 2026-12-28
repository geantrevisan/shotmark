using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;

namespace ShotMark.Platform
{
    /// <summary>A rectangle the capture overlay can snap to, relative to the virtual screen's top-left corner (physical pixels).</summary>
    public readonly record struct SnapRegion(PixelRect Rect, IntPtr Window, string Kind);

    /// <summary>One monitor, in physical pixels of the virtual screen.</summary>
    public readonly record struct MonitorInfo(PixelRect Bounds, PixelRect WorkArea, double Scale, bool IsPrimary);

    public enum PrintScreenAction
    {
        Region,
        ActiveWindow,
        FullScreen,
    }

    [Flags]
    public enum WindowTraits
    {
        None = 0,
        /// <summary>Dark native title bar (Windows only; elsewhere the theme decides).</summary>
        DarkTitleBar = 1,
        /// <summary>Mouse input goes through the window to whatever is below.</summary>
        ClickThrough = 2,
        /// <summary>The window does not show up in screenshots/recordings (where the OS supports it).</summary>
        ExcludeFromCapture = 4,
        /// <summary>A click does not give the window the keyboard focus (X11 only; see UI.NoFocus for Windows).</summary>
        NoFocus = 8,
    }

    /// <summary>Global hotkeys. Modifiers are Win32 MOD_* flags and keys are Win32 virtual-key codes (see Core.KeyMap).</summary>
    public interface IHotkeyBackend : IDisposable
    {
        /// <summary>Returns false when the combination is taken by another program (or unsupported).</summary>
        bool Register(uint modifiers, uint virtualKey, Action action);
        void UnregisterAll();
    }

    /// <summary>Receives BGRA frames (width * height * 4 bytes, top-down) and writes a video file.</summary>
    public interface IVideoEncoder : IDisposable
    {
        /// <summary>Completes once frames can be taken; fails, with a user-readable message, when the encoder cannot start.</summary>
        Task Ready => Task.CompletedTask;
        /// <summary>The size of the video when it had to be made smaller than the frames.</summary>
        PixelSize? ReducedTo => null;
        void AddFrame(byte[] bgra, TimeSpan timestamp);
        /// <summary>Finishes the file. After this the encoder is done.</summary>
        void Finish();
    }

    /// <summary>
    /// Everything that differs between Windows, Linux and macOS. All coordinates are physical screen
    /// pixels with the origin at the top-left of the primary monitor (as on Windows).
    /// Actions passed to the platform are always invoked on the UI thread.
    /// </summary>
    public interface IPlatform
    {
        string Name { get; }

        // ---- screens & capture ----
        /// <summary>The bounding box of all monitors.</summary>
        PixelRect VirtualScreen { get; }
        IReadOnlyList<MonitorInfo> Monitors { get; }

        /// <summary>
        /// True when one borderless window can cover every monitor at once (Windows, X11). On macOS a
        /// window belongs to a single display, so the capture overlay opens on the monitor under the cursor.
        /// </summary>
        bool SingleOverlaySpansMonitors { get; }

        /// <summary>
        /// Grabs an area of the screen as opaque BGRA (area.Width * area.Height * 4 bytes, top-down).
        /// Throws <see cref="ScreenCaptureException"/> when there is no picture (never a black one instead), and
        /// <see cref="OperationCanceledException"/> when the user refused it in a dialog of the system.
        /// </summary>
        byte[] CaptureScreen(PixelRect area, bool includeCursor);

        /// <summary>Null when capturing works; otherwise what the user must do (e.g. grant Screen Recording on macOS).</summary>
        string? CaptureProblem { get; }

        /// <summary>Null when the screen can be recorded; otherwise why it cannot, in words for the user.</summary>
        string? RecordingProblem => null;

        /// <summary>Null when scrolling capture works; otherwise why it does not, in words for the user.</summary>
        string? ScrollCaptureProblem => null;

        /// <summary>Frames per second worth asking for (lower where every frame runs an external program).</summary>
        int MaxRecordingFps => 60;

        // ---- windows ----
        /// <summary>Visible top-level windows, top of the z-order first, relative to <paramref name="virtualScreen"/>. Monitors are added by the caller.</summary>
        List<SnapRegion> GetWindowRegions(PixelRect virtualScreen);
        IntPtr GetForegroundWindow();
        /// <summary>The window the user means by "active window" when the foreground one is the shell/tray/our own menu.</summary>
        IntPtr ResolveTargetWindow(IntPtr foreground);
        /// <summary>Visible bounds of a window in screen pixels (empty when unknown).</summary>
        PixelRect GetWindowBounds(IntPtr window);

        /// <summary>
        /// UI elements under a screen point, smallest first, ending before the window itself
        /// (rectangles relative to the virtual screen). Empty when accessibility is unavailable.
        /// </summary>
        List<SnapRegion> GetElementChain(IntPtr window, int screenX, int screenY, PixelRect virtualScreen, PixelRect windowRect);

        // ---- input ----
        PixelPoint GetCursorPosition();
        void SetCursorPosition(int x, int y);
        /// <summary>Scrolls the wheel at the cursor; positive = content moves up (scroll down).</summary>
        void ScrollWheel(int notchesDown);

        /// <summary>False where no program can register global hotkeys (Wayland): there the user creates a shortcut in the system settings.</summary>
        bool SupportsGlobalHotkeys => true;

        IHotkeyBackend CreateHotkeys();
        /// <summary>
        /// Takes over the Print Screen key system-wide (plain / Alt / Shift) and, where <see cref="CanTakeWinShiftS"/>,
        /// Win+Shift+S. Returns null when the platform cannot do that; the app then registers Print Screen as
        /// ordinary hotkeys.
        /// </summary>
        IDisposable? HookCaptureKeys(Action<PrintScreenAction> onPress, bool printScreen, bool winShiftS);
        /// <summary>Win+Shift+S opens the system's own capture tool, and ShotMark can take its place (Windows only).</summary>
        bool CanTakeWinShiftS => false;

        // ---- services ----
        bool OcrAvailable { get; }
        /// <summary>Text in the image ("" when nothing is found). Throws with a user-readable message when OCR is not installed.</summary>
        Task<string> RecognizeTextAsync(Bitmap image);

        /// <summary>MP4 (H.264) encoder for the recorder. Throws with a user-readable message when unavailable.</summary>
        IVideoEncoder CreateVideoEncoder(string path, int width, int height, int fps);

        bool IsStartupRegistered();
        void ApplyStartup(bool enabled);
        /// <summary>The user disabled the startup entry in the system itself (Task Manager on Windows): it is registered but does not run.</summary>
        bool StartupBlocked => false;
        /// <summary>Undoes that; only for when the user turns the option on in ShotMark.</summary>
        void UnblockStartup() { }

        /// <summary>What the user should know about the Print Screen key on this computer (shown in Configurações), or null.</summary>
        string? PrintScreenNote => null;

        bool SetClipboardImage(Bitmap image);
        /// <summary>
        /// The slow half of <see cref="SetClipboardImage"/>, safe to call on any thread: builds the clipboard
        /// formats and returns the quick half, to be called on the UI thread (false = clipboard busy, try again).
        /// </summary>
        Func<bool> PrepareClipboardImage(Bitmap image);
        Bitmap? GetClipboardImage();
        /// <summary>
        /// A number that changes whenever any program puts something on the clipboard (0 = unknown here).
        /// Comparing it with the value read after our own copy tells whether that copy is still there.
        /// On X11 it may also change by itself while another program owns the clipboard.
        /// </summary>
        long ClipboardToken { get; }
        /// <summary>Puts files on the clipboard so they can be pasted in a file manager / chat.</summary>
        bool SetClipboardFiles(IReadOnlyList<string> paths);

        // ---- native window tweaks (call after the window is opened) ----
        void ApplyTraits(Window window, WindowTraits traits);
        /// <summary>False when <see cref="WindowTraits.ExcludeFromCapture"/> has no effect: such windows must stay out of the captured area.</summary>
        bool CanExcludeFromCapture => true;
        /// <summary>Moves/resizes a window in physical pixels, keeping it topmost when asked.</summary>
        void SetPixelBounds(Window window, PixelRect bounds, bool topmost, bool activate);
        /// <summary>Brings a window to the front even when another app is active.</summary>
        void ForceForeground(Window window);
    }
}
