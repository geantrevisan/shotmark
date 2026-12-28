using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Rendering;
using Avalonia.Threading;
using ShotMark.Core;
using ShotMark.Platform;
using ShotMark.UI;

namespace ShotMark.Capture
{
    /// <summary>What to do with the selected area (chosen in the action bar).</summary>
    public enum CaptureAction
    {
        Edit,
        Copy,
        Save,
        Pin,
        RecordMp4,
        RecordGif,
        Scroll,
        /// <summary>Recognise the text (OCR) and copy it.</summary>
        CopyText,
    }

    /// <summary>
    /// Full-screen window showing a frozen screenshot. The user drags a region, or clicks to take
    /// the element / window / monitor under the cursor (mouse wheel walks between them).
    /// Result is in screenshot pixel coordinates.
    /// </summary>
    public sealed class CaptureOverlay : Window
    {
        private readonly PixelRect _area;          // what the window covers, in screen pixels
        private readonly PixelPoint _offset;       // top-left of that area inside the screenshot
        private readonly Bitmap? _ownedShot;
        private readonly OverlaySurface _surface;

        public CaptureOverlay(Bitmap screenshot, PixelRect virtualScreen, List<SnapRegion> snapRegions, bool actionBar = false, string? prompt = null)
        {
            var platform = PlatformServices.Current;
            var shot = screenshot;
            var regions = snapRegions;
            _area = virtualScreen;

            if (!platform.SingleOverlaySpansMonitors)
            {
                // A window cannot span displays here: work on the monitor under the cursor only. The
                // screenshot and the regions are cut down to it and the result is translated back.
                var monitor = WindowFit.MonitorAt(platform.GetCursorPosition()).Bounds.Intersect(virtualScreen);
                if (monitor.Width > 0 && monitor.Height > 0 && monitor != virtualScreen)
                {
                    _area = monitor;
                    _offset = new PixelPoint(monitor.X - virtualScreen.X, monitor.Y - virtualScreen.Y);
                    shot = _ownedShot = ImageUtil.Crop(screenshot, new PixelRect(_offset.X, _offset.Y, monitor.Width, monitor.Height));
                    regions = new List<SnapRegion>();
                    foreach (var r in snapRegions)
                    {
                        var cut = new PixelRect(r.Rect.X - _offset.X, r.Rect.Y - _offset.Y, r.Rect.Width, r.Rect.Height)
                            .Intersect(new PixelRect(0, 0, monitor.Width, monitor.Height));
                        if (cut.Width > 0 && cut.Height > 0) regions.Add(r with { Rect = cut });
                    }
                }
            }

            // Empty title: the platform backends recognise our own helper windows by it and leave them out of the snap regions.
            Title = "";
            Icon = AppIcon.Window;
            SystemDecorations = SystemDecorations.None;
            CanResize = false;
            ShowInTaskbar = false;
            Topmost = true;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Background = Brushes.Black;

            // Close to the final geometry from the first frame; the platform then sets it in exact pixels.
            double scale = WindowFit.MonitorAt(_area.Position).Scale;
            if (!(scale > 0)) scale = 1;
            Position = _area.Position;
            Width = _area.Width / scale;
            Height = _area.Height / scale;

            _surface = new OverlaySurface(shot, _area, regions, Finish, Cancel, actionBar, prompt);
            Content = _surface;

            if (OperatingSystem.IsWindows())
            {
                // Mixed-DPI setups: Windows would resize the window when it spans monitors with
                // different scaling. Swallow WM_DPICHANGED so it keeps covering everything 1:1.
                Win32Properties.AddWndProcHookCallback(this, (IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                {
                    if (msg == 0x02E0) handled = true; // WM_DPICHANGED
                    return IntPtr.Zero;
                });
            }

            Opened += (_, _) =>
            {
                // Cover every monitor, in physical pixels. Started from a key press in another app:
                // take the foreground so Esc/Enter reach us.
                platform.SetPixelBounds(this, _area, topmost: true, activate: true);
                platform.ForceForeground(this);
                _surface.Focus();
                KeepFocus();
            };
            Activated += (_, _) => _surface.Focus();
            Closed += (_, _) =>
            {
                _surface.Stop();
                _ownedShot?.Dispose();
            };
        }

        /// <summary>
        /// X11: the window manager may give the focus back to the previous program a moment after the overlay
        /// took it (it reacts late to the window leaving its care), and then Esc/Enter would go there. Asks again
        /// for a short while; does nothing once the overlay is active.
        /// </summary>
        private void KeepFocus()
        {
            int attempts = 0;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
            timer.Tick += (_, _) =>
            {
                if (!IsVisible || ++attempts > 10)
                {
                    timer.Stop();
                    return;
                }
                if (IsActive) return;
                PlatformServices.Current.ForceForeground(this);
                _surface.Focus();
            };
            timer.Start();
        }

        /// <summary>The selected area relative to the screenshot given to the constructor; null when cancelled.</summary>
        public PixelRect? Result { get; private set; }

        public CaptureAction Action { get; private set; } = CaptureAction.Edit;

        private readonly long _createdAt = Environment.TickCount64;

        /// <summary>How long the overlay has been open.</summary>
        public TimeSpan Age => TimeSpan.FromMilliseconds(Environment.TickCount64 - _createdAt);

        /// <summary>Closes the overlay without a result, as Esc does.</summary>
        public void Dismiss() => Cancel();

        /// <summary>Shows the overlay; the task completes when it closes (then read <see cref="Result"/> and <see cref="Action"/>).</summary>
        public Task ShowAsync()
        {
            var done = new TaskCompletionSource();
            Closed += (_, _) => done.TrySetResult();
            Show();
            return done.Task;
        }

        private void Finish(PixelRect rect, CaptureAction action)
        {
            Result = new PixelRect(rect.X + _offset.X, rect.Y + _offset.Y, rect.Width, rect.Height);
            Action = action;
            Close();
        }

        private void Cancel()
        {
            Result = null;
            Close();
        }
    }

    internal sealed class OverlaySurface : Control, ICustomHitTest
    {
        private const double MagnifierSize = 132;
        private const int MagnifierPixels = 15;      // odd, so the cursor pixel is centred
        private const double DragThreshold = 4;

        private static readonly IImmutableBrush DimBrush = new ImmutableSolidColorBrush(Color.FromArgb(0x8C, 0, 0, 0));
        private static readonly IImmutableBrush LabelBrush = new ImmutableSolidColorBrush(Color.FromArgb(0xEE, 0x1F, 0x21, 0x25));
        private static readonly IImmutableBrush AccentBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6));
        private static readonly IImmutableBrush HoverFill = new ImmutableSolidColorBrush(Color.FromArgb(0x22, 0x3B, 0x82, 0xF6));
        private static readonly IImmutableBrush MutedText = new ImmutableSolidColorBrush(Color.FromRgb(0xA8, 0xAC, 0xB4));
        private static readonly IImmutableBrush ButtonHover = new ImmutableSolidColorBrush(Color.FromArgb(0xFF, 0x35, 0x38, 0x40));
        private static readonly IBrush HandleFill = Brushes.White;
        private static readonly IPen SelectionPen = new ImmutablePen(AccentBrush, 2);
        private static readonly IPen CenterPen = new ImmutablePen(AccentBrush, 1.5);
        private static readonly IPen CrosshairPen = new ImmutablePen(
            new ImmutableSolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF)), 1, new ImmutableDashStyle(new double[] { 4, 4 }, 0));
        private static readonly IPen WhitePen = new ImmutablePen(Brushes.White, 2);
        private static readonly IPen IconPen = new ImmutablePen(Brushes.White, 1.7 * 24 / 16, null, PenLineCap.Round, PenLineJoin.Round);
        private static readonly Geometry CloseIcon = StreamGeometry.Parse("M6,6 L18,18 M18,6 L6,18");

        private static readonly Cursor CrossCursor = new Cursor(StandardCursorType.Cross);
        private static readonly Cursor ArrowCursor = new Cursor(StandardCursorType.Arrow);
        private static readonly Cursor HandCursor = new Cursor(StandardCursorType.Hand);
        private static readonly Cursor SizeNwseCursor = new Cursor(StandardCursorType.TopLeftCorner);
        private static readonly Cursor SizeNeswCursor = new Cursor(StandardCursorType.TopRightCorner);
        private static readonly Cursor SizeNsCursor = new Cursor(StandardCursorType.SizeNorthSouth);
        private static readonly Cursor SizeWeCursor = new Cursor(StandardCursorType.SizeWestEast);
        private static readonly Cursor SizeAllCursor = new Cursor(StandardCursorType.SizeAll);

        private readonly Bitmap _shot;
        private readonly int _shotW, _shotH;
        private readonly PixelRect _virtual;
        private readonly List<SnapRegion> _regions;
        private readonly IReadOnlyList<MonitorInfo> _monitors;
        private readonly Action<PixelRect, CaptureAction> _finish;
        private readonly bool _actionBar;
        private readonly string? _prompt;

        // Adjust mode (after a selection, when the action bar is enabled).
        private bool _adjusting;
        private PixelRect _sel;
        private PixelRect _adjOrig;
        private int _adjHandle = -1;
        private bool _adjMoving;
        private int _adjStartX, _adjStartY;
        private int _hoverButton = -1;
        private int _pressedButton = -1;
        private bool _doubleClicked;
        private readonly List<(Rect Rect, CaptureAction? Action)> _buttons = new();
        private readonly Action _cancel;
        private readonly DispatcherTimer _elementTimer;
        private readonly DispatcherTimer _flashTimer;

        // Snap candidates under the cursor, smallest first (elements…, window, monitor).
        private List<SnapRegion> _levels = new List<SnapRegion>();
        private int _level;
        private IntPtr _levelsWindow;
        private SnapRegion? _hoverWindow;
        private int _requestId;
        private bool _stopped;
        private bool _lookupRunning, _lookupAgain;

        private PixelRect _drag;
        private bool _isDown;
        private bool _dragging;
        private int _downX, _downY, _curX, _curY;
        private int _endX, _endY;            // the corner being dragged: the cursor, unless Space moved the area
        private bool _spaceHeld, _shiftHeld;
        private string? _flash;
        private DateTime _flashUntil;

        public OverlaySurface(Bitmap shot, PixelRect virtualScreen, List<SnapRegion> regions,
            Action<PixelRect, CaptureAction> finish, Action cancel, bool actionBar, string? prompt)
        {
            _shot = shot;
            _shotW = shot.PixelSize.Width;
            _shotH = shot.PixelSize.Height;
            _virtual = virtualScreen;
            _regions = regions;
            _monitors = PlatformServices.Current.Monitors;
            _finish = finish;
            _actionBar = actionBar;
            _prompt = prompt;
            _cancel = cancel;
            Focusable = true;
            FocusAdorner = null;
            Cursor = CrossCursor;
            RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.None);

            _elementTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(60) };
            _elementTimer.Tick += (_, _) => RequestElements();
            _flashTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.7) };
            _flashTimer.Tick += (_, _) =>
            {
                _flashTimer.Stop();
                InvalidateVisual();
            };

            // Until the first mouse event tells us more, the cursor is where the system says it is.
            var p = PlatformServices.Current.GetCursorPosition();
            SetCursor(p.X - _virtual.X, p.Y - _virtual.Y);
            UpdateHover();
        }

        /// <summary>Called when the window closes: no timer or pending lookup may touch the surface afterwards.</summary>
        public void Stop()
        {
            _stopped = true;
            _elementTimer.Stop();
            _flashTimer.Stop();
            _requestId++;
        }

        // The whole surface takes the mouse.
        public bool HitTest(Point point) => true;

        // ---- coordinate helpers -------------------------------------------------

        /// <summary>
        /// Units per screenshot pixel (the window covers the whole virtual screen). All the selection
        /// maths is done in screenshot pixels; only drawing uses units, so monitors with different
        /// scaling need no special case.
        /// </summary>
        private double ScaleX => Bounds.Width > 0 ? Bounds.Width / _shotW : 1;
        private double ScaleY => Bounds.Height > 0 ? Bounds.Height / _shotH : 1;

        private Rect ToDip(PixelRect r) => new Rect(r.X * ScaleX, r.Y * ScaleY, r.Width * ScaleX, r.Height * ScaleY);

        private static bool Contains(PixelRect r, int x, int y) => x >= r.X && y >= r.Y && x < r.X + r.Width && y < r.Y + r.Height;

        private void SetCursor(int x, int y)
        {
            _curX = Math.Max(0, Math.Min(_shotW - 1, x));
            _curY = Math.Max(0, Math.Min(_shotH - 1, y));
        }

        /// <summary>Pointer position in screenshot pixels: exact whatever the scaling of the window is.</summary>
        private void UpdateCursor(PointerEventArgs e)
        {
            var p = e.GetPosition(this);
            // The position is a whole pixel divided by the scaling: undo it without falling one pixel short.
            SetCursor((int)Math.Floor(p.X / ScaleX + 0.001), (int)Math.Floor(p.Y / ScaleY + 0.001));
        }

        private MonitorInfo MonitorInfoAt(int x, int y)
        {
            int sx = x + _virtual.X, sy = y + _virtual.Y;
            foreach (var m in _monitors)
            {
                if (Contains(m.Bounds, sx, sy)) return m;
            }
            foreach (var m in _monitors)
            {
                if (m.IsPrimary) return m;
            }
            return _monitors.Count > 0 ? _monitors[0] : new MonitorInfo(_virtual, _virtual, 1.0, true);
        }

        /// <summary>A screen rectangle relative to the screenshot, limited to it.</summary>
        private PixelRect Relative(PixelRect screen)
        {
            var r = new PixelRect(screen.X - _virtual.X, screen.Y - _virtual.Y, screen.Width, screen.Height)
                .Intersect(new PixelRect(0, 0, _shotW, _shotH));
            return r.Width > 0 && r.Height > 0 ? r : new PixelRect(0, 0, _shotW, _shotH);
        }

        /// <summary>The monitor containing a screenshot pixel.</summary>
        private PixelRect MonitorAt(int x, int y) => Relative(MonitorInfoAt(x, y).Bounds);

        /// <summary>Work area (monitor minus taskbar) of the monitor containing a screenshot pixel.</summary>
        private PixelRect WorkAreaAt(int x, int y) => Relative(MonitorInfoAt(x, y).WorkArea);

        /// <summary>The primary monitor (the help banner goes there), or the whole overlay when it does not show it.</summary>
        private PixelRect PrimaryMonitor()
        {
            var all = new PixelRect(0, 0, _shotW, _shotH);
            foreach (var m in _monitors)
            {
                if (!m.IsPrimary) continue;
                var r = new PixelRect(m.Bounds.X - _virtual.X, m.Bounds.Y - _virtual.Y, m.Bounds.Width, m.Bounds.Height).Intersect(all);
                if (r.Width > 0 && r.Height > 0) return r;
            }
            return all;
        }

        private SnapRegion? FindRegion(int x, int y)
        {
            foreach (var r in _regions)
            {
                if (Contains(r.Rect, x, y)) return r;
            }
            return null;
        }

        private List<SnapRegion> BaseLevels(SnapRegion? window)
        {
            var list = new List<SnapRegion>();
            if (window is SnapRegion w && w.Window != IntPtr.Zero) list.Add(w);
            var monitor = MonitorAt(_curX, _curY);
            if (list.Count == 0 || !list[^1].Rect.Equals(monitor)) list.Add(new SnapRegion(monitor, IntPtr.Zero, "Tela"));
            return list;
        }

        private SnapRegion? Current => _levels.Count > 0 ? _levels[Math.Min(_level, _levels.Count - 1)] : (SnapRegion?)null;

        /// <summary>Recomputes what is under the cursor; asks the platform for finer elements after a short pause.</summary>
        private void UpdateHover()
        {
            var window = FindRegion(_curX, _curY);
            IntPtr handle = window?.Window ?? IntPtr.Zero;

            // Keep showing the current element while the cursor stays inside it (avoids flicker).
            bool keep = Current is SnapRegion cur && handle == _levelsWindow && Contains(cur.Rect, _curX, _curY);
            if (!keep)
            {
                _levels = BaseLevels(window);
                _level = 0;
                _levelsWindow = handle;
            }

            _hoverWindow = window;
            _requestId++;
            _elementTimer.Stop();
            if (handle != IntPtr.Zero && AppSettings.Current.SmartDetection) _elementTimer.Start();
        }

        private void RequestElements()
        {
            _elementTimer.Stop();
            if (_isDown || _adjusting || _hoverWindow is not SnapRegion window || window.Window == IntPtr.Zero) return;

            // One lookup at a time: a program that is slow (or frozen) would otherwise pile up blocked
            // threads at every pause of the mouse, until nothing else could run in the background.
            if (_lookupRunning)
            {
                _lookupAgain = true;
                return;
            }
            _lookupRunning = true;
            _lookupAgain = false;

            int id = ++_requestId;
            int sx = _curX + _virtual.X, sy = _curY + _virtual.Y;
            var virt = _virtual;
            Task.Run(() => ScreenCapturer.ElementChain(window.Window, sx, sy, virt, window.Rect))
                .ContinueWith(t =>
                {
                    _ = t.Exception; // observed: a failed lookup just means no finer elements
                    var chain = t.IsCompletedSuccessfully ? t.Result : null;
                    Dispatcher.UIThread.Post(() =>
                    {
                        _lookupRunning = false;
                        if (_stopped) return;
                        if (chain != null) ApplyElements(id, window, chain);
                        if (_lookupAgain) RequestElements();
                    });
                }, TaskScheduler.Default);
        }

        private void ApplyElements(int id, SnapRegion window, List<SnapRegion> chain)
        {
            if (id != _requestId || _isDown) return;
            var elements = chain.Where(e => Contains(e.Rect, _curX, _curY)).ToList();
            var levels = new List<SnapRegion>(elements);
            levels.AddRange(BaseLevels(window));
            _levels = levels;
            _level = 0;
            _levelsWindow = window.Window;
            InvalidateVisual();
        }

        /// <summary>Follows the cursor while the button is down: the corner moves, or the whole area while Space is held.</summary>
        private void ContinueDrag(int fromX, int fromY)
        {
            if (!_dragging && (Math.Abs(_curX - _downX) > DragThreshold || Math.Abs(_curY - _downY) > DragThreshold))
            {
                _dragging = true;
                UpdateDrag(); // Space may already be held: what it moves is this area, not the previous one
            }

            int dx = _curX - fromX, dy = _curY - fromY;
            if (_spaceHeld && _dragging)
            {
                var moved = SelectionMath.Move(_drag, dx, dy, _shotW, _shotH);
                dx = moved.X - _drag.X;
                dy = moved.Y - _drag.Y;
                _downX += dx;
                _downY += dy;
            }
            _endX = Math.Max(0, Math.Min(_shotW - 1, _endX + dx));
            _endY = Math.Max(0, Math.Min(_shotH - 1, _endY + dy));
            UpdateDrag();
        }

        private void UpdateDrag()
        {
            if (_dragging)
                _drag = _shiftHeld
                    ? SelectionMath.Square(_downX, _downY, _endX, _endY, _shotW, _shotH)
                    : SelectionMath.Span(_downX, _downY, _endX, _endY);
        }

        // ---- input ---------------------------------------------------------------

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            Focus();
            if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
            {
                e.Handled = true; // the right button acts on release
                return;
            }

            UpdateCursor(e);
            if (_adjusting && AdjustMouseDown(e)) return;
            _isDown = true;
            _dragging = false;
            _downX = _endX = _curX;
            _downY = _endY = _curY;
            _spaceHeld = false;
            _shiftHeld = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            _elementTimer.Stop();
            e.Pointer.Capture(this);
            e.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            int fromX = _curX, fromY = _curY;
            UpdateCursor(e);
            // A second button going up while another is held arrives as a move.
            if (e.GetCurrentPoint(this).Properties.PointerUpdateKind == PointerUpdateKind.RightButtonReleased)
            {
                RightButtonUp(e);
                return;
            }
            if (_adjusting)
            {
                AdjustMouseMove(e);
                return;
            }
            if (_isDown)
            {
                _shiftHeld = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
                ContinueDrag(fromX, fromY);
            }
            else
            {
                UpdateHover();
            }
            InvalidateVisual();
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            if (_adjusting || _isDown || _levels.Count < 2 || e.Delta.Y == 0) return;
            _requestId++;          // a pending lookup must not undo the user's choice
            _elementTimer.Stop();
            _level = e.Delta.Y > 0
                ? Math.Min(_level + 1, _levels.Count - 1)   // wheel up: bigger
                : Math.Max(_level - 1, 0);                   // wheel down: smaller
            InvalidateVisual();
            e.Handled = true;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            // Which button went up (InitialPressMouseButton is the one that started the gesture, not this one).
            var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
            if (kind == PointerUpdateKind.RightButtonReleased)
            {
                RightButtonUp(e);
                return;
            }
            if (kind != PointerUpdateKind.LeftButtonReleased) return;

            if (_adjusting)
            {
                int pressed = _pressedButton;
                bool edit = _doubleClicked;
                EndAdjustGesture();
                e.Pointer.Capture(null);
                e.Handled = true;
                // Closing on the press would leave the release without a window: on X11 the next click in any
                // ShotMark window was then lost. So the buttons act here, if the mouse is still over them.
                if (pressed >= 0)
                {
                    if (ButtonAt(e.GetPosition(this)) != pressed) InvalidateVisual();
                    else if (_buttons[pressed].Action is CaptureAction action) _finish(_sel, action);
                    else _cancel();
                }
                else if (edit)
                {
                    _finish(_sel, CaptureAction.Edit);
                }
                return;
            }
            if (!_isDown) return;
            _isDown = false;
            e.Pointer.Capture(null);
            UpdateCursor(e);

            if (_dragging)
            {
                _dragging = false;
                Complete(_drag);
            }
            else
            {
                var r = Current?.Rect ?? MonitorAt(_curX, _curY);
                Complete(r);
            }
            e.Handled = true;
        }

        private void RightButtonUp(PointerEventArgs e)
        {
            if (_adjHandle >= 0 || _adjMoving || _pressedButton >= 0 || _doubleClicked)
            {
                // Same as below, for a handle being dragged or a button held down.
                if (_adjHandle >= 0 || _adjMoving) _sel = _adjOrig;
                EndAdjustGesture();
                e.Pointer.Capture(null);
                InvalidateVisual();
            }
            else if (_isDown)
            {
                // Right click while dragging only cancels the drag.
                _isDown = false;
                _dragging = false;
                e.Pointer.Capture(null);
                InvalidateVisual();
            }
            else
            {
                _cancel();
            }
            e.Handled = true;
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            base.OnPointerCaptureLost(e);
            // The system took the mouse away mid-drag (another window came up): drop the drag.
            if (_isDown)
            {
                _isDown = false;
                _dragging = false;
                InvalidateVisual();
            }
            EndAdjustGesture();
        }

        private void EndAdjustGesture()
        {
            _adjHandle = -1;
            _adjMoving = false;
            _pressedButton = -1;
            _doubleClicked = false;
        }

        /// <summary>Ctrl alone (Command alone on macOS, where it plays the same role).</summary>
        private static bool IsControl(KeyModifiers m) =>
            m == KeyModifiers.Control || (OperatingSystem.IsMacOS() && m == KeyModifiers.Meta);

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            var mods = e.KeyModifiers;
            if (_adjusting ? AdjustKey(e.Key, mods) : DragKey(e.Key, down: true))
            {
                e.Handled = true;
                return;
            }
            switch (e.Key)
            {
                case Key.Escape:
                    _cancel();
                    e.Handled = true;
                    break;
                case Key.Enter:
                    Complete(MonitorAt(_curX, _curY));
                    e.Handled = true;
                    break;
                case Key.C when mods == KeyModifiers.None:
                    string hex = PixelHex(_curX, _curY);
                    CopyText(hex);
                    _flash = $"Cor {hex} copiada";
                    _flashUntil = DateTime.Now.AddSeconds(1.6);
                    _flashTimer.Stop();
                    _flashTimer.Start();
                    InvalidateVisual();
                    e.Handled = true;
                    break;
                case Key.A when IsControl(mods):
                    Complete(new PixelRect(0, 0, _shotW, _shotH));
                    e.Handled = true;
                    break;
                case Key.Up:
                case Key.PageUp:
                    if (_levels.Count > 1) { _requestId++; _level = Math.Min(_level + 1, _levels.Count - 1); InvalidateVisual(); }
                    e.Handled = true;
                    break;
                case Key.Down:
                case Key.PageDown:
                    if (_levels.Count > 1) { _requestId++; _level = Math.Max(_level - 1, 0); InvalidateVisual(); }
                    e.Handled = true;
                    break;
            }
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            base.OnKeyUp(e);
            if (!_adjusting && DragKey(e.Key, down: false)) e.Handled = true;
        }

        /// <summary>Space and Shift while dragging: move the area, keep it square.</summary>
        private bool DragKey(Key key, bool down)
        {
            if (key is Key.LeftShift or Key.RightShift)
            {
                _shiftHeld = down;
                if (_dragging)
                {
                    UpdateDrag();
                    InvalidateVisual();
                }
                return _isDown;
            }
            if (key != Key.Space) return false;
            _spaceHeld = down && _isDown;
            return true;
        }

        /// <summary>The keys of the action bar: arrows adjust the selection, letters run the buttons.</summary>
        private bool AdjustKey(Key key, KeyModifiers mods)
        {
            int dx = key == Key.Left ? -1 : key == Key.Right ? 1 : 0;
            int dy = key == Key.Up ? -1 : key == Key.Down ? 1 : 0;
            if (dx != 0 || dy != 0)
            {
                if (_adjHandle >= 0 || _adjMoving) return true; // the mouse is already at it
                bool resize = mods.HasFlag(KeyModifiers.Shift);
                int step = IsControl(mods & ~KeyModifiers.Shift) ? 10 : 1;
                _sel = resize
                    ? SelectionMath.Grow(_sel, dx * step, dy * step, _shotW, _shotH)
                    : SelectionMath.Move(_sel, dx * step, dy * step, _shotW, _shotH);
                InvalidateVisual();
                return true;
            }

            bool plain = mods == KeyModifiers.None;
            CaptureAction? action = key switch
            {
                Key.Enter => CaptureAction.Edit,
                Key.C when plain || IsControl(mods) => CaptureAction.Copy,
                Key.S when plain || IsControl(mods) => CaptureAction.Save,
                Key.E when plain => CaptureAction.Edit,
                Key.F when plain => CaptureAction.Pin,
                Key.T when plain => CaptureAction.CopyText,
                Key.V when plain => CaptureAction.RecordMp4,
                Key.G when plain => CaptureAction.RecordGif,
                Key.R when plain => CaptureAction.Scroll,
                _ => null,
            };
            if (action.HasValue)
            {
                _finish(_sel, action.Value);
                return true;
            }
            if (key == Key.A && IsControl(mods))
            {
                _sel = new PixelRect(0, 0, _shotW, _shotH);
                InvalidateVisual();
                return true;
            }
            return key is Key.PageUp or Key.PageDown; // they choose the element, and that is done
        }

        private async void CopyText(string text)
        {
            try
            {
                await ShotMark.Services.TextClipboard.SetAsync(TopLevel.GetTopLevel(this), text);
            }
            catch (Exception)
            {
                // clipboard busy
            }
        }

        // ---- adjust mode + action bar ------------------------------------------------

        /// <summary>Selection done: either finish right away or let the user adjust and pick an action.</summary>
        private void Complete(PixelRect r)
        {
            if (!_actionBar)
            {
                _finish(r, CaptureAction.Edit);
                return;
            }
            _adjusting = true;
            _sel = r;
            _elementTimer.Stop();
            _requestId++;
            _hoverButton = -1;
            Cursor = ArrowCursor;
            InvalidateVisual();
        }

        private Point[] HandlePoints()
        {
            int l = _sel.X, t = _sel.Y, r = _sel.X + _sel.Width, b = _sel.Y + _sel.Height;
            int cx = (l + r) / 2, cy = (t + b) / 2;
            return new[]
            {
                new Point(l, t), new Point(cx, t), new Point(r, t), new Point(r, cy),
                new Point(r, b), new Point(cx, b), new Point(l, b), new Point(l, cy),
            };
        }

        private int AdjustHandleAt(int x, int y)
        {
            double tol = 8 / Math.Max(0.1, ScaleX);
            var pts = HandlePoints();
            for (int i = 0; i < pts.Length; i++)
            {
                if (Math.Abs(pts[i].X - x) <= tol && Math.Abs(pts[i].Y - y) <= tol) return i;
            }
            return -1;
        }

        private int ButtonAt(Point dip)
        {
            for (int i = 0; i < _buttons.Count; i++)
            {
                if (_buttons[i].Rect.Contains(dip)) return i;
            }
            return -1;
        }

        /// <returns>true when the click was consumed by adjust mode.</returns>
        private bool AdjustMouseDown(PointerPressedEventArgs e)
        {
            int b = ButtonAt(e.GetPosition(this));
            if (b >= 0)
            {
                _pressedButton = b;
                e.Pointer.Capture(this);
                e.Handled = true;
                return true;
            }

            bool inside = Contains(_sel, _curX, _curY);
            if (e.ClickCount == 2 && inside)
            {
                _doubleClicked = true;
                e.Pointer.Capture(this);
                e.Handled = true;
                return true;
            }

            int h = AdjustHandleAt(_curX, _curY);
            if (h >= 0 || inside)
            {
                _adjHandle = h;
                _adjMoving = h < 0;
                _adjOrig = _sel;
                _adjStartX = _curX;
                _adjStartY = _curY;
                e.Pointer.Capture(this);
                e.Handled = true;
                return true;
            }

            // Click outside: start a brand-new selection.
            _adjusting = false;
            Cursor = CrossCursor;
            // What was under the mouse is from the previous selection: a plain click must take what is here now.
            _levels.Clear();
            UpdateHover();
            return false;
        }

        private void AdjustMouseMove(PointerEventArgs e)
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && (_adjHandle >= 0 || _adjMoving))
            {
                int dx = _curX - _adjStartX, dy = _curY - _adjStartY;
                _sel = _adjMoving
                    ? SelectionMath.Move(_adjOrig, dx, dy, _shotW, _shotH)
                    : SelectionMath.DragHandle(_adjOrig, _adjHandle, dx, dy, _curX, _curY, _shotW, _shotH);
                InvalidateVisual();
                return;
            }

            if (_pressedButton >= 0 || _doubleClicked) return;
            int hover = ButtonAt(e.GetPosition(this));
            if (hover != _hoverButton)
            {
                _hoverButton = hover;
                InvalidateVisual();
            }
            int h = AdjustHandleAt(_curX, _curY);
            Cursor = hover >= 0 ? HandCursor
                : h is 0 or 4 ? SizeNwseCursor
                : h is 2 or 6 ? SizeNeswCursor
                : h is 1 or 5 ? SizeNsCursor
                : h is 3 or 7 ? SizeWeCursor
                : Contains(_sel, _curX, _curY) ? SizeAllCursor : CrossCursor;
        }

        /// <summary>Darkens everything but the hole: four plain rectangles, much cheaper to draw than a cut-out shape.</summary>
        private static void DrawDim(DrawingContext dc, Rect full, Rect hole)
        {
            hole = hole.Intersect(full);
            if (hole.Width <= 0 || hole.Height <= 0)
            {
                dc.DrawRectangle(DimBrush, null, full);
                return;
            }
            // The edges fall on whole pixels; without smoothing no seam can show between the pieces.
            using (dc.PushRenderOptions(new RenderOptions { EdgeMode = EdgeMode.Aliased }))
            {
                dc.DrawRectangle(DimBrush, null, new Rect(full.X, full.Y, full.Width, hole.Y - full.Y));
                dc.DrawRectangle(DimBrush, null, new Rect(full.X, hole.Bottom, full.Width, full.Bottom - hole.Bottom));
                dc.DrawRectangle(DimBrush, null, new Rect(full.X, hole.Y, hole.X - full.X, hole.Height));
                dc.DrawRectangle(DimBrush, null, new Rect(hole.Right, hole.Y, full.Right - hole.Right, hole.Height));
            }
        }

        private static readonly (CaptureAction? Action, string Label, Geometry Icon, bool GapBefore, string Tip)[] BarButtons =
        {
            (CaptureAction.Edit, "Editar", Icons.Pen, false, "Abrir no editor  ·  tecla E ou Enter"),
            (CaptureAction.Copy, "Copiar", Icons.Copy, false, "Copiar a imagem  ·  tecla C ou Ctrl+C"),
            (CaptureAction.Save, "Salvar", Icons.Save, false, "Salvar em um arquivo  ·  tecla S ou Ctrl+S"),
            (CaptureAction.Pin, "Fixar", Icons.Pin, false, "Fixar na tela, por cima das outras janelas  ·  tecla F"),
            (CaptureAction.CopyText, "Texto", Icons.Ocr, false, "Reconhecer e copiar o texto da área  ·  tecla T"),
            (CaptureAction.RecordMp4, "Vídeo", Icons.Video, true, "Gravar vídeo (MP4) da área  ·  tecla V"),
            (CaptureAction.RecordGif, "GIF", Icons.Video, false, "Gravar GIF animado da área  ·  tecla G"),
            (CaptureAction.Scroll, "Rolagem", Icons.Scroll, false, "Captura com rolagem da área  ·  tecla R"),
            (null, "", CloseIcon, true, "Cancelar  ·  Esc"),
        };

        private const string AdjustTip = "Setas: mover 1 px (Ctrl: 10 px)  ·  Shift+setas: redimensionar  ·  Enter: editar  ·  Esc: cancelar" +
                                         "  ·  Para ir direto ao editor: Configurações › Geral";

        private void RenderAdjust(DrawingContext dc, Rect full)
        {
            var r = ToDip(_sel);
            DrawDim(dc, full, r);
            dc.DrawRectangle(null, SelectionPen, r);

            foreach (var hp in HandlePoints())
            {
                var c = new Point(hp.X * ScaleX, hp.Y * ScaleY);
                dc.DrawRectangle(HandleFill, SelectionPen, new Rect(c.X - 4.5, c.Y - 4.5, 9, 9));
            }

            // ---- action bar ----
            // Everything is placed inside the work area of the monitor that holds the selection: the
            // overlay spans the whole virtual screen, which can include areas no monitor shows
            // (monitors of different sizes) and the taskbar.
            var mon = WorkAreaDip(_sel);
            const double margin = 8;
            var specs = BarButtons;
            const double h = 34, pad = 6, gap = 2, sep = 12;

            List<FormattedText?> MakeLabels(bool withText) =>
                specs.Select(sp => !withText || sp.Label.Length == 0 ? null : MakeText(sp.Label, 12.5, Brushes.White, FontWeight.Normal)).ToList();
            double Measure(List<FormattedText?> t)
            {
                double w = pad * 2;
                for (int i = 0; i < specs.Length; i++)
                    w += 12 + 16 + (t[i] != null ? 7 + t[i]!.Width : 0) + 12 + gap + (specs[i].GapBefore ? sep : 0);
                return w;
            }

            var texts = MakeLabels(true);
            double width = Measure(texts);
            if (width > mon.Width - margin * 2)
            {
                // Small screen (or high display scaling): show the buttons as icons only.
                texts = MakeLabels(false);
                width = Measure(texts);
            }
            double barH = h + pad * 2;

            // The hint gives way to the description of the button under the mouse.
            int hovered = _hoverButton >= 0 && _hoverButton < specs.Length ? _hoverButton : -1;
            var tipText = CreateText(hovered >= 0 ? specs[hovered].Tip : AdjustTip, 11.5, hovered >= 0 ? Brushes.White : MutedText, FontWeight.Normal);
            tipText.MaxTextWidth = Math.Max(60, mon.Width - margin * 2 - 16);
            tipText.MaxLineCount = 1;
            tipText.Trimming = TextTrimming.CharacterEllipsis;
            double tipH = tipText.Height + 10;

            // Below the selection, else above it, else (selection fills the screen) inside its bottom edge.
            double y;
            bool tipBelow = true;
            if (r.Bottom + 10 + barH + tipH <= mon.Bottom - margin)
            {
                y = r.Bottom + 10;
            }
            else if (r.Top - 10 - barH - tipH >= mon.Top + margin)
            {
                y = r.Top - 10 - barH;
                tipBelow = false;
            }
            else
            {
                double insideBottom = Math.Min(r.Bottom, mon.Bottom);
                y = insideBottom - margin - 8 - barH - tipH;
            }
            y = Math.Max(mon.Top + margin, Math.Min(mon.Bottom - margin - barH, y));
            double x = Math.Max(mon.Left + margin, Math.Min(r.X, mon.Right - width - margin));
            var bar = new Rect(x, y, width, barH);
            dc.DrawRectangle(LabelBrush, null, bar, 10, 10);

            _buttons.Clear();
            double bx = bar.X + pad;
            for (int i = 0; i < specs.Length; i++)
            {
                if (specs[i].GapBefore)
                {
                    dc.DrawRectangle(Brushes.Gray, null, new Rect(bx + sep / 2 - 0.5, bar.Y + pad + 7, 1, h - 14));
                    bx += sep;
                }
                double bw = 12 + 16 + (texts[i] != null ? 7 + texts[i]!.Width : 0) + 12;
                var br = new Rect(bx, bar.Y + pad, bw, h);
                bool primary = specs[i].Action == CaptureAction.Edit;
                if (primary) dc.DrawRectangle(AccentBrush, null, br, 7, 7);
                else if (i == _hoverButton || i == _pressedButton) dc.DrawRectangle(ButtonHover, null, br, 7, 7);

                using (dc.PushTransform(Matrix.CreateScale(16 / 24.0, 16 / 24.0) * Matrix.CreateTranslation(br.X + 12, br.Y + (h - 16) / 2)))
                {
                    dc.DrawGeometry(null, IconPen, specs[i].Icon);
                }
                if (texts[i] != null) dc.DrawText(texts[i]!, new Point(br.X + 12 + 16 + 7, br.Y + (h - texts[i]!.Height) / 2));

                _buttons.Add((br, specs[i].Action));
                bx += bw + gap;
            }

            var taken = new List<Rect> { bar };
            // Hint on a small backdrop so it stays readable over any screenshot.
            double ty = tipBelow ? bar.Bottom + 6 : bar.Top - tipH;
            if (ty >= mon.Top && ty + tipH <= mon.Bottom)
            {
                double tx = hovered >= 0 ? _buttons[hovered].Rect.X : bar.X;
                tx = Math.Max(mon.Left + margin, Math.Min(tx, mon.Right - margin - tipText.Width - 16));
                var tipRect = new Rect(tx, ty, tipText.Width + 16, tipH - 4);
                dc.DrawRectangle(LabelBrush, null, tipRect, 6, 6);
                dc.DrawText(tipText, new Point(tx + 8, ty + 3));
                // The whole line, whatever is written in it now: the size label must not jump about.
                taken.Add(new Rect(mon.X, ty, mon.Width, tipH - 4));
            }
            DrawSizeLabel(dc, $"{_sel.Width} × {_sel.Height}", r, mon, taken);
        }

        /// <summary>Work area (without the taskbar) of the monitor holding the centre of a selection, in units.</summary>
        private Rect WorkAreaDip(PixelRect sel)
        {
            int cx = Math.Max(0, Math.Min(_shotW - 1, sel.X + sel.Width / 2));
            int cy = Math.Max(0, Math.Min(_shotH - 1, sel.Y + sel.Height / 2));
            return ToDip(WorkAreaAt(cx, cy));
        }

        /// <summary>The size of the selection, next to it and never under something else.</summary>
        private void DrawSizeLabel(DrawingContext dc, string text, Rect sel, Rect monitor, IReadOnlyList<Rect> avoid)
        {
            var ft = MakeText(text, 12, Brushes.White, FontWeight.SemiBold);
            DrawLabel(dc, text, SelectionMath.PlaceLabel(sel, monitor, new Size(ft.Width + 18, ft.Height + 10), avoid));
        }

        // ---- rendering -----------------------------------------------------------

        public override void Render(DrawingContext dc)
        {
            var full = new Rect(0, 0, Bounds.Width, Bounds.Height);
            if (full.Width <= 0 || full.Height <= 0) return;

            dc.DrawImage(_shot, new Rect(0, 0, _shotW, _shotH), full);

            if (_adjusting)
            {
                RenderAdjust(dc, full);
                return;
            }

            PixelRect? sel = _dragging ? _drag : Current?.Rect;
            (string Text, Rect Sel, Rect Monitor)? sizeLabel = null;
            if (sel is PixelRect s)
            {
                var r = ToDip(s);
                DrawDim(dc, full, r);
                if (!_dragging) dc.DrawRectangle(HoverFill, null, r);
                dc.DrawRectangle(null, SelectionPen, r);

                string label = _dragging || Current == null
                    ? $"{s.Width} × {s.Height}"
                    : $"{Current.Value.Kind}  ·  {s.Width} × {s.Height}" + (_levels.Count > 1 ? $"   ({_level + 1}/{_levels.Count})" : "");
                sizeLabel = (label, r, WorkAreaDip(s));
            }
            else
            {
                dc.DrawRectangle(DimBrush, null, full);
            }

            var cursor = new Point((_curX + 0.5) * ScaleX, (_curY + 0.5) * ScaleY);
            if (!_dragging)
            {
                dc.DrawLine(CrosshairPen, new Point(0, cursor.Y), new Point(full.Width, cursor.Y));
                dc.DrawLine(CrosshairPen, new Point(cursor.X, 0), new Point(cursor.X, full.Height));
            }

            var nearCursor = AppSettings.Current.ShowMagnifier
                ? DrawMagnifier(dc, cursor)
                : DrawLabel(dc, InfoText(), new Point(cursor.X + 18, cursor.Y + 18));
            var help = DrawHelp(dc);
            // Last, clear of the rest: it is what the user is looking at.
            if (sizeLabel is { } l) DrawSizeLabel(dc, l.Text, l.Sel, l.Monitor, new[] { nearCursor, help });
        }

        /// <returns>The area it takes, with its label.</returns>
        private Rect DrawMagnifier(DrawingContext dc, Point cursor)
        {
            // Keep the magnifier on the monitor under the cursor (not just inside the virtual screen).
            var mon = ToDip(MonitorAt(_curX, _curY));
            double x = cursor.X + 24, y = cursor.Y + 24;
            if (x + MagnifierSize > mon.Right) x = cursor.X - 24 - MagnifierSize;
            if (y + MagnifierSize + 30 > mon.Bottom) y = cursor.Y - 24 - MagnifierSize - 30;
            var box = new Rect(x, y, MagnifierSize, MagnifierSize);

            int half = MagnifierPixels / 2;
            int sx = _curX - half, sy = _curY - half;
            int cx = Math.Max(0, sx), cy = Math.Max(0, sy);
            int cw = Math.Min(_shotW, sx + MagnifierPixels) - cx;
            int ch = Math.Min(_shotH, sy + MagnifierPixels) - cy;
            double cell = MagnifierSize / MagnifierPixels;

            using (dc.PushClip(new RoundedRect(box, 10)))
            {
                dc.DrawRectangle(Brushes.Black, null, box);
                if (cw > 0 && ch > 0)
                {
                    var dest = new Rect(box.X + (cx - sx) * cell, box.Y + (cy - sy) * cell, cw * cell, ch * cell);
                    using (dc.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.None }))
                    {
                        dc.DrawImage(_shot, new Rect(cx, cy, cw, ch), dest);
                    }
                }
                dc.DrawRectangle(null, CenterPen, new Rect(box.X + half * cell, box.Y + half * cell, cell, cell));
            }
            dc.DrawRectangle(null, WhitePen, box, 10, 10);

            string info = InfoText();
            var labelAt = new Point(box.X, box.Bottom + 6);
            var label = DrawLabel(dc, info, labelAt);

            // Colour swatch of the pixel under the cursor (after the text when that is wider than the magnifier).
            if (!_dragging && _flash == null)
            {
                var swatch = new Rect(Math.Max(box.Right - 18, label.Right + 6), box.Bottom + 10, 14, 14);
                dc.DrawRectangle(PixelBrush(_curX, _curY), WhitePen, swatch, 3, 3);
            }
            return box.Union(label);
        }

        private string InfoText()
        {
            if (_flash != null && DateTime.Now < _flashUntil) return _flash;
            _flash = null;
            return _dragging
                ? $"{_drag.Width} × {_drag.Height}"
                : $"X {_curX + _virtual.X}  Y {_curY + _virtual.Y}  ·  {PixelHex(_curX, _curY)}";
        }

        private byte[] Pixel(int x, int y)
        {
            try
            {
                var px = ImageUtil.ToBgra(_shot, new PixelRect(x, y, 1, 1));
                if (px.Length >= 4) return px;
            }
            catch (Exception)
            {
            }
            return new byte[4]; // B, G, R, A
        }

        private string PixelHex(int x, int y)
        {
            var p = Pixel(x, y);
            return $"#{p[2]:X2}{p[1]:X2}{p[0]:X2}";
        }

        private IBrush PixelBrush(int x, int y)
        {
            var p = Pixel(x, y);
            return new ImmutableSolidColorBrush(Color.FromRgb(p[2], p[1], p[0]));
        }

        private static readonly (string, string)[] HoverHelp =
        {
            ("Arraste", "seleciona região"),
            ("Clique", "captura o destaque"),
            ("Roda do mouse", "elemento maior/menor"),
            ("Enter", "monitor"),
            ("C", "copia a cor"),
            ("Esc", "cancelar"),
        };

        private static readonly (string, string)[] DragHelp =
        {
            ("Espaço", "move a área"),
            ("Shift", "quadrado"),
            ("Botão direito", "desfaz a seleção"),
        };

        /// <returns>The area it takes.</returns>
        private Rect DrawHelp(DrawingContext dc)
        {
            if (_prompt != null) return DrawPrompt(dc, _prompt);
            var parts = _dragging ? DragHelp : HoverHelp;
            var texts = parts.Select(p => (Key: MakeText(p.Item1, 12.5, Brushes.White, FontWeight.SemiBold),
                                           Desc: MakeText(p.Item2, 12.5, MutedText, FontWeight.Normal))).ToList();
            const double gap = 22, inner = 6, padX = 16, padY = 9;
            double width = texts.Sum(t => t.Key.Width + inner + t.Desc.Width) + gap * (texts.Count - 1) + padX * 2;
            double height = texts.Max(t => t.Key.Height) + padY * 2;

            var primary = ToDip(PrimaryMonitor());
            var rect = new Rect(primary.X + (primary.Width - width) / 2, primary.Y + 18, width, height);
            dc.DrawRectangle(LabelBrush, null, rect, height / 2, height / 2);

            double x = rect.X + padX;
            foreach (var t in texts)
            {
                dc.DrawText(t.Key, new Point(x, rect.Y + padY));
                x += t.Key.Width + inner;
                dc.DrawText(t.Desc, new Point(x, rect.Y + padY));
                x += t.Desc.Width + gap;
            }
            return rect;
        }

        private Rect DrawPrompt(DrawingContext dc, string text)
        {
            var ft = MakeText(text, 13.5, Brushes.White, FontWeight.SemiBold);
            var primary = ToDip(PrimaryMonitor());
            var rect = new Rect(primary.X + (primary.Width - ft.Width - 36) / 2, primary.Y + 18, ft.Width + 36, ft.Height + 18);
            dc.DrawRectangle(AccentBrush, null, rect, rect.Height / 2, rect.Height / 2);
            dc.DrawText(ft, new Point(rect.X + 18, rect.Y + 9));
            return rect;
        }

        private Rect DrawLabel(DrawingContext dc, string text, Point at)
        {
            var ft = MakeText(text, 12, Brushes.White, FontWeight.SemiBold);
            var rect = new Rect(at.X, at.Y, ft.Width + 18, ft.Height + 10);
            dc.DrawRectangle(LabelBrush, null, rect, 6, 6);
            dc.DrawText(ft, new Point(rect.X + 9, rect.Y + 5));
            return rect;
        }

        // The same few texts (help line, buttons) are drawn at every mouse move: laying them out once is enough.
        private readonly Dictionary<(string, double, IBrush, FontWeight), FormattedText> _textCache = new();

        private FormattedText MakeText(string text, double size, IBrush brush, FontWeight weight)
        {
            var key = (text, size, brush, weight);
            if (_textCache.TryGetValue(key, out var cached)) return cached;
            if (_textCache.Count > 200) _textCache.Clear(); // sizes and coordinates change all the time
            return _textCache[key] = CreateText(text, size, brush, weight);
        }

        private static FormattedText CreateText(string text, double size, IBrush brush, FontWeight weight) =>
            new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Fonts.Typeface("Segoe UI", weight), size, brush);
    }
}
