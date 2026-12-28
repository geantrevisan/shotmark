using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ShotMark.Core;

namespace ShotMark.Editor
{
    public enum EditorTool
    {
        Select,
        Arrow,
        Line,
        Rectangle,
        Ellipse,
        Pen,
        Highlighter,
        Text,
        Callout,
        Step,
        Stamp,
        Magnify,
        Redact,
        Pixelate,
        Blur,
        Spotlight,
        Crop,
    }

    /// <summary>Asks the host to show an in-place text editor for a text/callout layer.</summary>
    public sealed class TextEditRequest : EventArgs
    {
        public TextEditRequest(TextAnnotation annotation, bool isNew)
        {
            Annotation = annotation;
            IsNew = isNew;
        }

        public TextAnnotation Annotation { get; }
        public bool IsNew { get; }
    }

    /// <summary>
    /// Draws the capture and its annotations and turns mouse gestures into annotations.
    /// One device-independent unit == one image pixel (images are normalised to 96 DPI); zoom is applied outside.
    /// </summary>
    public sealed class EditorCanvas : Control
    {
        private static readonly Color AccentColor = Color.FromRgb(0x3B, 0x82, 0xF6);
        private static readonly IImmutableBrush AccentBrush = new ImmutableSolidColorBrush(AccentColor);
        private static readonly IImmutableBrush MarqueeFill = new ImmutableSolidColorBrush(Color.FromArgb(0x22, 0x3B, 0x82, 0xF6));
        private static readonly IImmutableBrush CropDim = new ImmutableSolidColorBrush(Color.FromArgb(0x99, 0, 0, 0));

        private static readonly Cursor CrossCursor = new Cursor(StandardCursorType.Cross);
        private static readonly Cursor ArrowCursor = new Cursor(StandardCursorType.Arrow);
        private static readonly Cursor MoveCursor = new Cursor(StandardCursorType.SizeAll);
        private static readonly Cursor WidthCursor = new Cursor(StandardCursorType.SizeWestEast);
        private static readonly Cursor HeightCursor = new Cursor(StandardCursorType.SizeNorthSouth);
        private static readonly Cursor DiagonalCursor = new Cursor(StandardCursorType.TopLeftCorner);
        private static readonly Cursor AntiDiagonalCursor = new Cursor(StandardCursorType.TopRightCorner);

        /// <summary>The mouse must travel this far (screen pixels) before a click becomes a drag.</summary>
        private const double DragThreshold = 3;

        /// <summary>Smaller crops (screen pixels) are slips of the hand, not crops.</summary>
        private const double MinCropOnScreen = 16;

        private readonly List<Annotation> _selection = new List<Annotation>();
        private EditorTool _tool = EditorTool.Arrow;
        private Annotation? _drawing;
        private Point _start;
        private Point _last;
        private bool _moving;
        private bool _moveSnapshotTaken;
        private Annotation? _reduceTo;
        private Rect? _cropRect;
        private Rect? _cropBefore;
        private CropDrag _cropDrag;
        private Point _cropAnchor;
        private int _cropHandle;
        private Rect? _marquee;
        private bool _marqueeAdditive;
        private int _handle = -1;
        private bool _handleSnapshotTaken;
        private Point _handleOrigin;
        private double _curveOrigin;
        private bool _textJustEnded;
        private int? _restartAfter;
        private DateTime _lastNudge;
        private string? _lastPaste;
        private int _pasteCount;

        private enum CropDrag { None, New, Move, Resize }

        public EditorCanvas()
        {
            Focusable = true;
            FocusAdorner = null;
            ClipToBounds = true;
            Cursor = CrossCursor;
            Width = 0;
            Height = 0;
        }

        public CaptureDocument? Document { get; private set; }

        // ---- current style for new layers ----
        public Color CurrentColor { get; set; } = Color.FromRgb(0xE5, 0x39, 0x35);

        /// <summary>Colour of new "tarjas": black until another one is picked with that tool active.</summary>
        public Color RedactColor { get; set; } = ColorUtil.Parse(RedactAnnotation.DefaultColorHex);
        public double CurrentThickness { get; set; } = 4;
        public double CurrentFontSize { get; set; } = 24;
        public bool CurrentFilled { get; set; }
        public double CurrentOpacity { get; set; } = 1.0;
        public bool CurrentDashed { get; set; }
        public bool CurrentDoubleHead { get; set; }
        public string CurrentFontFamily { get; set; } = Fonts.DefaultFamilyName;
        public bool CurrentBold { get; set; } = true;
        public bool CurrentItalic { get; set; }
        public string CurrentStamp { get; set; } = "check";

        /// <summary>Current zoom of the host (keeps handles a constant size on screen).</summary>
        public double Zoom { get; set; } = 1.0;

        /// <summary>Text layer currently being edited in place (hidden while editing).</summary>
        public TextAnnotation? EditingText { get; set; }

        /// <summary>Raised right before the document changes so the host can record an undo step.</summary>
        public event EventHandler? BeforeChange;

        /// <summary>Raised after the document changed.</summary>
        public event EventHandler? Changed;

        public event EventHandler? SelectionChanged;

        public event EventHandler<TextEditRequest>? TextEditRequested;

        /// <summary>The user double-clicked a step badge to change its number.</summary>
        public event EventHandler<StepAnnotation>? StepEditRequested;

        /// <summary>The canvas is done with the current tool and wants another one (after a crop).</summary>
        public event EventHandler<EditorTool>? ToolRequested;

        /// <summary>The crop being adjusted appeared, changed or went away.</summary>
        public event EventHandler? CropChanged;

        /// <summary>A gesture was cancelled: the change announced by the last <see cref="BeforeChange"/> was reverted.</summary>
        public event EventHandler? ChangeCancelled;

        /// <summary>Nothing was changed because every layer involved is locked.</summary>
        public event EventHandler? LockedLayersSkipped;

        public EditorTool Tool
        {
            get => _tool;
            set
            {
                CommitGesture(); // a shortcut can change the tool with the button still down
                _tool = value;
                _drawing = null;
                _marquee = null;
                LastCreated = null;
                SetCrop(null);
                if (value != EditorTool.Select) ClearSelection();
                Cursor = value == EditorTool.Select ? ArrowCursor : CrossCursor;
                InvalidateVisual();
            }
        }

        /// <summary>True while the user is drawing, moving or reshaping something with the mouse.</summary>
        public bool IsDragging => _drawing != null || _moving || _handle >= 0 || _cropDrag != CropDrag.None;

        /// <summary>Primary (last picked) selected layer.</summary>
        public Annotation? Selected => _selection.Count > 0 ? _selection[^1] : null;

        public IReadOnlyList<Annotation> SelectedItems => _selection;

        /// <summary>
        /// The layer just created, until the next click, tool change or undo: with nothing selected, a new colour,
        /// thickness or opacity still applies to it.
        /// </summary>
        public Annotation? LastCreated { get; private set; }

        /// <summary>The area waiting to be cropped, in whole image pixels.</summary>
        public PixelRect? PendingCrop => _cropRect is Rect r && r.Width >= 1 && r.Height >= 1 ? Geo.ToPixelRect(r) : null;

        public void SetDocument(CaptureDocument? doc)
        {
            if (!ReferenceEquals(doc, Document))
            {
                // Undo and redo come through here with the same document, and must not forget these.
                _restartAfter = null;
                _pasteCount = 0;
            }
            Document = doc;
            _drawing = null;
            _marquee = null;
            _moving = false;
            _handle = -1;
            _lastNudge = default;
            LastCreated = null;
            EditingText = null;
            SetCrop(null);
            ClearSelection();
            UpdateSize();
            InvalidateVisual();
        }

        public void UpdateSize()
        {
            Width = Document?.Image.PixelSize.Width ?? 0;
            Height = Document?.Image.PixelSize.Height ?? 0;
        }

        /// <summary>Redraws after the host changed layers by itself.</summary>
        public void Refresh()
        {
            _lastNudge = default;
            InvalidateVisual();
        }

        // ---- selection ----------------------------------------------------------------

        public void Select(Annotation? a)
        {
            if (_selection.Count == 1 && ReferenceEquals(_selection[0], a)) return;
            if (a == null && _selection.Count == 0) return;
            _selection.Clear();
            if (a != null) _selection.Add(a);
            OnSelectionChanged();
        }

        public void SetSelection(IEnumerable<Annotation> items)
        {
            var list = items.Distinct().ToList();
            if (list.SequenceEqual(_selection)) return;
            _selection.Clear();
            _selection.AddRange(list);
            OnSelectionChanged();
        }

        public void ClearSelection() => Select(null);

        public void SelectAll()
        {
            if (Document == null) return;
            SetSelection(Document.Annotations.Where(a => a.Visible && !a.Locked));
        }

        private void ToggleSelection(Annotation a)
        {
            if (_selection.Contains(a)) _selection.Remove(a); else _selection.Add(a);
            OnSelectionChanged();
        }

        private void OnSelectionChanged()
        {
            _lastNudge = default;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            InvalidateVisual();
        }

        // ---- editing operations used by the window ------------------------------

        public void DeleteSelected() => DeleteLayers(_selection.ToList());

        public void Delete(Annotation a) => DeleteLayers(new List<Annotation> { a });

        private void DeleteLayers(List<Annotation> layers)
        {
            if (Document == null || layers.Count == 0) return;
            var doomed = Unlocked(layers);
            if (doomed.Count == 0) return;
            int steps = StepCount;
            RaiseBefore();
            foreach (var a in doomed) Document.Annotations.Remove(a);
            // "Restart at 1" still waiting for its first badge keeps waiting; once used, it is over.
            if (_restartAfter != null) _restartAfter = _restartAfter == steps ? StepCount : null;
            if (_selection.RemoveAll(doomed.Contains) > 0) OnSelectionChanged();
            RaiseChanged();
        }

        /// <summary>The layers that may be changed; tells the host when that leaves nothing.</summary>
        private List<Annotation> Unlocked(IEnumerable<Annotation> layers)
        {
            var free = layers.Where(a => !a.Locked).ToList();
            if (free.Count == 0) LockedLayersSkipped?.Invoke(this, EventArgs.Empty);
            return free;
        }

        /// <summary>
        /// The layers a toolbar change applies to: the selected ones that are not locked or, for the style
        /// properties that allow it, the layer just created.
        /// </summary>
        public IReadOnlyList<Annotation> StyleTargets(bool orLastCreated)
        {
            bool fresh = orLastCreated && LastCreated != null && Document?.Annotations.Contains(LastCreated) == true;
            if (_selection.Count == 0) return fresh ? new[] { LastCreated! } : Array.Empty<Annotation>();
            // A whole-image effect is born locked and selected, and its strength is still to be chosen.
            if (fresh && _selection.Count == 1 && ReferenceEquals(_selection[0], LastCreated)) return _selection.ToList();
            return Unlocked(_selection);
        }

        public void NudgeSelected(double dx, double dy)
        {
            if (_selection.Count == 0) return;
            var movable = Unlocked(_selection);
            if (movable.Count == 0) return;
            // A held arrow key repeats: the whole move is one undo step.
            var now = DateTime.UtcNow;
            if ((now - _lastNudge).TotalMilliseconds > 800 || now < _lastNudge) RaiseBefore();
            foreach (var a in movable) a.Offset(dx, dy);
            RaiseChanged();
            _lastNudge = now;
        }

        /// <summary>Moves the selected layers up (+1, towards the front) or down (-1).</summary>
        public void MoveSelection(int delta)
        {
            if (Document == null || _selection.Count == 0) return;
            var list = Document.Annotations;
            var ordered = _selection.OrderBy(a => list.IndexOf(a)).ToList();
            if (delta > 0) ordered.Reverse();
            bool any = ordered.Any(a =>
            {
                int j = list.IndexOf(a) + delta;
                return j >= 0 && j < list.Count && !_selection.Contains(list[j]);
            });
            if (!any) return;
            RaiseBefore();
            foreach (var a in ordered)
            {
                int i = list.IndexOf(a), j = i + delta;
                if (j < 0 || j >= list.Count || _selection.Contains(list[j])) continue;
                list.RemoveAt(i);
                list.Insert(j, a);
            }
            RaiseChanged();
        }

        public void DuplicateSelection()
        {
            if (Document == null || _selection.Count == 0) return;
            var copies = AnnotationSerializer.Clone(_selection.ToList());
            RaiseBefore();
            foreach (var c in copies)
            {
                c.Offset(14, 14);
                c.Locked = false;
                c.Visible = true;
                if (!string.IsNullOrWhiteSpace(c.Name)) c.Name += " (cópia)";
                Document.Annotations.Add(c);
            }
            _selection.Clear();
            _selection.AddRange(copies);
            OnSelectionChanged();
            RaiseChanged();
        }

        /// <summary>Serialised copy of the selected layers (for the clipboard).</summary>
        public string? CopySelection() => _selection.Count == 0 ? null : AnnotationSerializer.Serialize(_selection.ToList());

        /// <summary>Pastes layers copied with <see cref="CopySelection"/>.</summary>
        public bool PasteLayers(string json)
        {
            if (Document == null) return false;
            List<Annotation> items;
            try { items = AnnotationSerializer.Deserialize(json); }
            catch (Exception) { return false; }
            if (items.Count == 0) return false;

            // Each paste of the same layers lands a little further, never exactly on top of the last one.
            _pasteCount = json == _lastPaste ? _pasteCount + 1 : 1;
            _lastPaste = json;
            double shift = 16 * _pasteCount;
            var bounds = items.Select(a => a.GetBounds()).Aggregate((a, b) => a.Union(b)).Translate(new Vector(shift, shift));
            var move = new Vector(shift, shift);
            var view = VisibleArea();
            if (!Touches(view, bounds) || !new Rect(Document.Image.PixelSize.ToSize(1)).Contains(bounds.Center))
            {
                // They came from a larger capture or another part of it: show them in the middle of what is visible.
                double cascade = 16 * ((_pasteCount - 1) % 8);
                move += Geo.Diff(view.Center, bounds.Center) + new Vector(cascade, cascade);
            }

            RaiseBefore();
            foreach (var a in items)
            {
                a.Offset(move.X, move.Y);
                a.Locked = false;
                a.Visible = true;
                Document.Annotations.Add(a);
            }
            _selection.Clear();
            _selection.AddRange(items);
            OnSelectionChanged();
            RaiseChanged();
            return true;
        }

        /// <summary>The part of the image on screen (the whole image when it is not being shown).</summary>
        private Rect VisibleArea()
        {
            var full = new Rect(Document!.Image.PixelSize.ToSize(1));
            if (this.FindAncestorOfType<ScrollViewer>() is ScrollViewer scroller && scroller.TransformToVisual(this) is Matrix toCanvas)
            {
                var part = full.Intersect(new Rect(scroller.Bounds.Size).TransformToAABB(toCanvas));
                if (part.Width >= 1 && part.Height >= 1) return part;
            }
            return full;
        }

        /// <summary>Adds a layer (optionally at the bottom, under the other annotations) as one undo step.</summary>
        public void AddLayer(Annotation a, bool atBottom = false)
        {
            if (Document == null) return;
            RaiseBefore();
            if (atBottom) Document.Annotations.Insert(0, a); else Document.Annotations.Add(a);
            _selection.Clear();
            _selection.Add(a);
            LastCreated = a;
            OnSelectionChanged();
            RaiseChanged();
        }

        /// <summary>Applies a property change to the given layers as one undo step.</summary>
        public void ChangeLayers(IEnumerable<Annotation> layers, Action<Annotation> change)
        {
            var list = layers.ToList();
            if (Document == null || list.Count == 0) return;
            RaiseBefore();
            foreach (var a in list) change(a);
            RaiseChanged();
        }

        public void ChangeLayer(Annotation a, Action<Annotation> change) => ChangeLayers(new[] { a }, change);

        private int StepCount => Document?.Annotations.Count(a => a is StepAnnotation) ?? 0;

        /// <summary>Next step badge restarts from 1.</summary>
        public void RestartNumbering() => _restartAfter = StepCount;

        /// <summary>
        /// One more than the last badge, or 1 right after a restart. Derived from the document instead of counted,
        /// so it follows undo and redo.
        /// </summary>
        private int NextStep()
        {
            if (_restartAfter == StepCount) return 1;
            return (Document?.Annotations.OfType<StepAnnotation>().LastOrDefault()?.Number ?? 0) + 1;
        }

        // ---- crop ----------------------------------------------------------------------

        private void SetCrop(Rect? r)
        {
            _cropDrag = CropDrag.None;
            if (_cropRect == null && r == null) return;
            _cropRect = r;
            InvalidateVisual();
            CropChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Crops to the area being adjusted.</summary>
        public void ApplyPendingCrop()
        {
            if (!(PendingCrop is PixelRect r)) return;
            SetCrop(null);
            ApplyCrop(Geo.ToRect(r));
            ToolRequested?.Invoke(this, EditorTool.Select);
        }

        /// <summary>Forgets the area being adjusted.</summary>
        public void CancelPendingCrop() => SetCrop(null);

        /// <summary>Corners and middles of the sides of the crop area.</summary>
        private static Point[] CropHandles(Rect r) => new[]
        {
            r.TopLeft, r.TopRight, r.BottomLeft, r.BottomRight,
            new Point(r.Center.X, r.Y), new Point(r.Center.X, r.Bottom), new Point(r.X, r.Center.Y), new Point(r.Right, r.Center.Y),
        };

        /// <summary>Starts drawing, moving or resizing the crop area.</summary>
        private void PressCrop(Point p, int clicks)
        {
            _cropBefore = _cropRect;
            if (_cropRect is Rect r)
            {
                int h = HandleAt(CropHandles(r), p);
                if (h >= 0)
                {
                    _handleOrigin = CropHandles(r)[h];
                    // The side(s) that stay: a corner drag has a fixed corner, a side drag also keeps its axis.
                    _cropAnchor = new Point(h is 0 or 2 or 6 ? r.Right : r.X, h is 0 or 1 or 4 ? r.Bottom : r.Y);
                    _cropHandle = h;
                    _cropDrag = CropDrag.Resize;
                    return;
                }
                if (r.Contains(p))
                {
                    if (clicks == 2) ApplyPendingCrop();
                    else _cropDrag = CropDrag.Move;
                    return;
                }
            }
            _cropDrag = CropDrag.New;
        }

        private void DragCrop(Point p)
        {
            if (_cropDrag == CropDrag.New)
            {
                // A click outside, or the beginning of a slip, keeps the area that was there.
                if (_cropBefore != null && !BeyondThreshold(p, _start)) return;
                _cropRect = WholePixels(Geo.RectFrom(_start, p));
            }
            else if (_cropBefore is Rect before)
            {
                if (_cropDrag == CropDrag.Move)
                {
                    var size = Document!.Image.PixelSize;
                    double x = Math.Round(Math.Max(0, Math.Min(size.Width - before.Width, before.X + p.X - _start.X)));
                    double y = Math.Round(Math.Max(0, Math.Min(size.Height - before.Height, before.Y + p.Y - _start.Y)));
                    _cropRect = new Rect(x, y, before.Width, before.Height);
                }
                else
                {
                    var r = Geo.RectFrom(_cropAnchor, p);
                    if (_cropHandle is 4 or 5) r = new Rect(before.X, r.Y, before.Width, r.Height);
                    else if (_cropHandle is 6 or 7) r = new Rect(r.X, before.Y, r.Width, before.Height);
                    _cropRect = WholePixels(r);
                }
            }
            InvalidateVisual();
            CropChanged?.Invoke(this, EventArgs.Empty);
        }

        private void ReleaseCrop()
        {
            _cropDrag = CropDrag.None;
            double min = Math.Min(MinCropOnScreen / Math.Max(0.05, Zoom), Math.Min(Document!.Image.PixelSize.Width, Document.Image.PixelSize.Height));
            if (_cropRect is Rect r && (r.Width < min || r.Height < min)) SetCrop(_cropBefore);
        }

        private static Rect WholePixels(Rect r) =>
            Geo.RectFrom(new Point(Math.Round(r.X), Math.Round(r.Y)), new Point(Math.Round(r.Right), Math.Round(r.Bottom)));

        public void ApplyCrop(Rect r)
        {
            if (Document == null) return;
            var img = Document.Image;
            int x = (int)Math.Round(Math.Max(0, r.X));
            int y = (int)Math.Round(Math.Max(0, r.Y));
            int w = (int)Math.Round(Math.Min(img.PixelSize.Width, r.Right)) - x;
            int h = (int)Math.Round(Math.Min(img.PixelSize.Height, r.Bottom)) - y;
            if (w < 2 || h < 2 || (w == img.PixelSize.Width && h == img.PixelSize.Height)) return;

            RaiseBefore();
            Document.Image = ImageUtil.Crop(img, new PixelRect(x, y, w, h));
            foreach (var a in Document.Annotations) a.Offset(-x, -y);
            SetCrop(null);
            ClearSelection();
            UpdateSize();
            RaiseChanged();
        }

        /// <summary>
        /// Replaces the base image (rotate, flip, resize, border…) and maps every layer accordingly, as one undo step.
        /// </summary>
        public void TransformImage(Func<Bitmap, Bitmap> imageOp, Func<Point, Point>? pointMap, double sizeScale = 1.0)
        {
            if (Document == null) return;
            var newImage = imageOp(Document.Image);
            RaiseBefore();
            foreach (var a in Document.Annotations)
            {
                if (sizeScale != 1.0) (a as TwoPointAnnotation)?.GrowForScaling(sizeScale, Document.Image.PixelSize);
                if (pointMap != null) a.TransformPoints(pointMap);
                if (Math.Abs(sizeScale - 1.0) > 0.001) a.ScaleSizes(sizeScale);
                a.EndHandleDrag();
            }
            Document.Image = newImage;
            SetCrop(null);
            ClearSelection();
            UpdateSize();
            RaiseChanged();
        }

        // ---- in-place text editing ----------------------------------------------------

        public void BeginEditText(TextAnnotation ta, bool isNew)
        {
            EditingText = ta;
            InvalidateVisual();
            TextEditRequested?.Invoke(this, new TextEditRequest(ta, isNew));
        }

        /// <summary>Called by the host when the in-place editor closes.</summary>
        public void EndEditText(TextAnnotation ta, string? text, bool isNew)
        {
            EditingText = null;
            // A click on the canvas takes the focus, and so closes the editor, before the canvas hears of the click.
            _textJustEnded = true;
            Dispatcher.UIThread.Post(() => _textJustEnded = false, DispatcherPriority.Send);
            if (Document == null || text == null)
            {
                InvalidateVisual();
                return;
            }

            if (isNew)
            {
                if (!string.IsNullOrWhiteSpace(text))
                {
                    RaiseBefore();
                    ta.Text = text;
                    Document.Annotations.Add(ta);
                    LastCreated = ta;
                    RaiseChanged();
                }
            }
            else if (text != ta.Text)
            {
                RaiseBefore();
                if (string.IsNullOrWhiteSpace(text))
                {
                    Document.Annotations.Remove(ta);
                    if (_selection.Remove(ta)) OnSelectionChanged();
                }
                else
                {
                    ta.Text = text;
                }
                RaiseChanged();
            }
            InvalidateVisual();
        }

        private void RaiseBefore()
        {
            // Delete, paste, arrow keys… with the button still down: the drag ends here as a step of its own,
            // or Esc would later take back the wrong step.
            CommitGesture();
            AnnounceChange();
        }

        private void AnnounceChange()
        {
            _lastNudge = default;
            BeforeChange?.Invoke(this, EventArgs.Empty);
        }

        private void RaiseChanged()
        {
            Changed?.Invoke(this, EventArgs.Empty);
            InvalidateVisual();
        }

        // ---- mouse ---------------------------------------------------------------

        private Point Clamp(Point p)
        {
            if (Document == null) return p;
            return new Point(
                Math.Max(0, Math.Min(Document.Image.PixelSize.Width, p.X)),
                Math.Max(0, Math.Min(Document.Image.PixelSize.Height, p.Y)));
        }

        private Annotation? HitTestAnnotations(Point p)
        {
            if (Document == null) return null;
            // Topmost (last drawn) first.
            for (int i = Document.Annotations.Count - 1; i >= 0; i--)
            {
                var a = Document.Annotations[i];
                if (a.Visible && !a.Locked && a.HitTest(p)) return a;
            }
            return null;
        }

        private double HandleSize => 10 / Math.Max(0.05, Zoom);

        private int HandleAt(Point p)
        {
            if (_tool != EditorTool.Select || _selection.Count != 1) return -1;
            var a = _selection[0];
            if (a.Locked || !a.Visible) return -1;
            return HandleAt(a.GetHandles(), p);
        }

        private int HandleAt(Point[] pts, Point p)
        {
            double tol = HandleSize * 0.8;
            for (int i = pts.Length - 1; i >= 0; i--)
            {
                if (Math.Abs(pts[i].X - p.X) <= tol && Math.Abs(pts[i].Y - p.Y) <= tol) return i;
            }
            return -1;
        }

        private bool BeyondThreshold(Point a, Point b) => Geo.Diff(a, b).Length >= DragThreshold / Math.Max(0.05, Zoom);

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (Document == null) return;
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            bool finishedText = EditingText != null || _textJustEnded;
            Focus(); // closes the in-place text editor, keeping its text
            e.Handled = true;
            // As the hint says, a click outside finishes the text: it must not start another one.
            if (finishedText && _tool is EditorTool.Text or EditorTool.Callout) return;
            if (Press(e.GetPosition(this), e.KeyModifiers, e.ClickCount)) e.Pointer.Capture(this);
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            Drag(e.GetPosition(this), e.KeyModifiers, e.GetCurrentPoint(this).Properties.IsLeftButtonPressed);
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (Document == null || e.InitialPressMouseButton != MouseButton.Left) return;
            e.Pointer.Capture(null);
            Release();
            e.Handled = true;
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            base.OnPointerCaptureLost(e);
            // If capture is lost mid-gesture (e.g. Alt+Tab), commit what we have.
            Release();
        }

        /// <summary>Left button down. True when a drag may follow. (These three are internal for the self-test.)</summary>
        internal bool Press(Point position, KeyModifiers modifiers = KeyModifiers.None, int clicks = 1)
        {
            if (Document == null) return false;
            var p = Clamp(position);
            _start = p;
            _last = p;
            _reduceTo = null;
            LastCreated = null;
            bool drag = false;
            bool additive = modifiers.HasFlag(KeyModifiers.Shift) || modifiers.HasFlag(KeyModifiers.Control)
                            || modifiers.HasFlag(KeyModifiers.Meta);
            // A whole-image effect stays selected after it is added: from here on the toolbar is about the new layer.
            if (_tool != EditorTool.Select) ClearSelection();

            switch (_tool)
            {
                case EditorTool.Select:
                {
                    int h = HandleAt(p);
                    if (h >= 0)
                    {
                        _handle = h;
                        _handleSnapshotTaken = false;
                        drag = true;
                        break;
                    }

                    var hit = HitTestAnnotations(p);
                    if (clicks == 2 && hit is TextAnnotation ta)
                    {
                        Select(ta);
                        BeginEditText(ta, isNew: false);
                        break;
                    }
                    if (clicks == 2 && hit is StepAnnotation step)
                    {
                        Select(step);
                        StepEditRequested?.Invoke(this, step);
                        break;
                    }

                    if (hit == null)
                    {
                        // Empty area: rubber-band selection.
                        if (!additive) ClearSelection();
                        _marquee = new Rect(p, p);
                        _marqueeAdditive = additive;
                        drag = true;
                        break;
                    }

                    if (additive)
                    {
                        ToggleSelection(hit);
                        break;
                    }

                    if (!_selection.Contains(hit)) Select(hit);
                    else _reduceTo = hit; // moves the whole selection, unless it turns out to be a plain click
                    _moving = true;
                    _moveSnapshotTaken = false;
                    drag = true;
                    break;
                }

                case EditorTool.Text:
                case EditorTool.Callout:
                {
                    // Clicking an existing text edits it instead of creating a new one.
                    if (HitTestAnnotations(p) is TextAnnotation existing)
                    {
                        BeginEditText(existing, isNew: false);
                        break;
                    }
                    bool callout = _tool == EditorTool.Callout;
                    var ta = new TextAnnotation
                    {
                        X = p.X,
                        Y = p.Y,
                        FontSize = CurrentFontSize,
                        Callout = callout,
                        FontFamilyName = CurrentFontFamily,
                        Bold = CurrentBold,
                        Italic = CurrentItalic,
                        ColorHex = ColorUtil.ToHex(CurrentColor),
                        Thickness = CurrentThickness,
                        Opacity = CurrentOpacity,
                    };
                    if (callout)
                    {
                        // Default pointer: below-left of the box.
                        ta.TailX = p.X - CurrentFontSize * 0.6;
                        ta.TailY = p.Y + CurrentFontSize * 3.4;
                    }
                    BeginEditText(ta, isNew: true);
                    break;
                }

                case EditorTool.Step:
                {
                    AddClicked(new StepAnnotation { X = p.X, Y = p.Y, Number = NextStep(), ColorHex = ColorUtil.ToHex(CurrentColor) });
                    break;
                }

                case EditorTool.Stamp:
                {
                    AddClicked(new StampAnnotation { X = p.X, Y = p.Y, Kind = CurrentStamp });
                    break;
                }

                case EditorTool.Crop:
                    PressCrop(p, clicks);
                    drag = _cropDrag != CropDrag.None;
                    break;

                default:
                    _drawing = CreateAnnotation(_tool, p);
                    drag = true;
                    break;
            }

            InvalidateVisual();
            return drag;
        }

        /// <summary>Adds a layer placed with a single click.</summary>
        private void AddClicked(Annotation a)
        {
            a.ApplyThickness(CurrentThickness);
            a.Opacity = CurrentOpacity;
            RaiseBefore();
            Document!.Annotations.Add(a);
            LastCreated = a;
            RaiseChanged();
        }

        /// <summary>The mouse moved, with or without the left button.</summary>
        internal void Drag(Point position, KeyModifiers modifiers = KeyModifiers.None, bool pressed = true)
        {
            if (Document == null) return;
            var p = Clamp(position);
            bool shift = modifiers.HasFlag(KeyModifiers.Shift);

            if (_handle >= 0 && pressed && Selected is Annotation resizing)
            {
                if (!_handleSnapshotTaken)
                {
                    if (!BeyondThreshold(p, _start)) return;
                    AnnounceChange();
                    _handleSnapshotTaken = true;
                    // The handles are those of the normalised box: make the corners agree with them (files of
                    // older versions hold boxes drawn from right to left).
                    resizing.EndHandleDrag();
                    _handleOrigin = resizing.GetHandles()[_handle];
                    _curveOrigin = (resizing as ArrowAnnotation)?.Curve ?? 0;
                }
                resizing.DragHandle(_handle, p);
                InvalidateVisual();
            }
            else if (_moving && pressed && _selection.Count > 0)
            {
                if (!_moveSnapshotTaken)
                {
                    if (!BeyondThreshold(p, _start)) return;
                    AnnounceChange();
                    _moveSnapshotTaken = true;
                }
                MoveSelected(p.X - _last.X, p.Y - _last.Y);
                _last = p;
                InvalidateVisual();
            }
            else if (_marquee != null && pressed)
            {
                _marquee = Geo.RectFrom(_start, p);
                InvalidateVisual();
            }
            else if (_drawing is TwoPointAnnotation tp)
            {
                tp.SetEnd(shift || tp is MagnifyAnnotation ? Constrain(tp, p) : p);
                InvalidateVisual();
            }
            else if (_drawing is FreehandAnnotation fh)
            {
                if (Geo.Diff(p, _last).Length >= 1.5)
                {
                    fh.AddPoint(p);
                    _last = p;
                    InvalidateVisual();
                }
            }
            else if (_cropDrag != CropDrag.None && pressed)
            {
                DragCrop(p);
            }
            else if (_tool == EditorTool.Crop)
            {
                Cursor = CropCursor(p);
            }
            else if (_tool == EditorTool.Select)
            {
                int h = HandleAt(p);
                if (h >= 0) Cursor = CrossCursor;
                else Cursor = HitTestAnnotations(p) != null ? MoveCursor : ArrowCursor;
            }
        }

        private Cursor CropCursor(Point p)
        {
            if (!(_cropRect is Rect r)) return CrossCursor;
            return HandleAt(CropHandles(r), p) switch
            {
                0 or 3 => DiagonalCursor,
                1 or 2 => AntiDiagonalCursor,
                4 or 5 => HeightCursor,
                6 or 7 => WidthCursor,
                _ => r.Contains(p) ? MoveCursor : CrossCursor,
            };
        }

        private void MoveSelected(double dx, double dy)
        {
            foreach (var a in _selection)
            {
                if (!a.Locked) a.Offset(dx, dy);
            }
        }

        /// <summary>Left button up.</summary>
        internal void Release()
        {
            if (Document == null) return;
            // A click on one of several selected layers (no drag, or it was cleared by now) selects just that one.
            if (_moving && !_moveSnapshotTaken && _reduceTo != null) Select(_reduceTo);
            _reduceTo = null;
            FinishGestures();

            if (_drawing != null)
            {
                var d = _drawing;
                _drawing = null;
                if (IsMeaningful(d))
                {
                    d.EndHandleDrag(); // drawn in any direction, kept as top-left to bottom-right
                    RaiseBefore();
                    Document.Annotations.Add(d);
                    LastCreated = d;
                    RaiseChanged();
                }
            }

            if (_marquee is Rect m)
            {
                _marquee = null;
                if (m.Width > 2 || m.Height > 2)
                {
                    var hits = Document.Annotations.Where(a => a.Visible && !a.Locked && Touches(m, a.GetBounds())).ToList();
                    SetSelection(_marqueeAdditive ? _selection.Concat(hits).ToList() : hits);
                }
            }

            if (_cropDrag != CropDrag.None) ReleaseCrop();
            InvalidateVisual();
        }

        /// <summary>
        /// Esc: abandons the drawing, move, resize, rubber band or crop in progress, as if it had never started.
        /// False when there was nothing to cancel.
        /// </summary>
        public bool CancelGesture()
        {
            if (_drawing != null || _marquee != null)
            {
                _drawing = null;
                _marquee = null;
                InvalidateVisual();
                return true;
            }
            if (_handle >= 0 || _moving)
            {
                bool changed = _handleSnapshotTaken || _moveSnapshotTaken;
                if (_handleSnapshotTaken && Selected is Annotation a)
                {
                    a.DragHandle(_handle, _handleOrigin);
                    if (a is ArrowAnnotation arrow) arrow.Curve = _curveOrigin; // moving an end changes the bend for good
                    a.EndHandleDrag();
                }
                if (_moveSnapshotTaken) MoveSelected(_start.X - _last.X, _start.Y - _last.Y);
                _handle = -1;
                _moving = _handleSnapshotTaken = _moveSnapshotTaken = false;
                _reduceTo = null;
                InvalidateVisual();
                if (changed) ChangeCancelled?.Invoke(this, EventArgs.Empty);
                return true;
            }
            if (_cropRect != null || _cropDrag != CropDrag.None)
            {
                SetCrop(null);
                return true;
            }
            return false;
        }

        /// <summary>Rectangle overlap that also counts touching edges and zero-width boxes (a straight line has one).</summary>
        private static bool Touches(Rect a, Rect b) =>
            a.X <= b.Right && b.X <= a.Right && a.Y <= b.Bottom && b.Y <= a.Bottom;

        private void CommitGesture()
        {
            FinishGestures();
            _reduceTo = null;
        }

        private void FinishGestures()
        {
            if (_handle >= 0)
            {
                _handle = -1;
                if (_handleSnapshotTaken)
                {
                    Selected?.EndHandleDrag();
                    _handleSnapshotTaken = false;
                    RaiseChanged();
                }
            }
            if (_moving)
            {
                _moving = false;
                if (_moveSnapshotTaken)
                {
                    _moveSnapshotTaken = false;
                    RaiseChanged();
                }
            }
        }

        private Annotation CreateAnnotation(EditorTool tool, Point p)
        {
            string color = ColorUtil.ToHex(CurrentColor);
            Annotation a = tool switch
            {
                EditorTool.Arrow => new ArrowAnnotation { DoubleHead = CurrentDoubleHead },
                EditorTool.Line => new LineAnnotation(),
                EditorTool.Rectangle => new RectangleAnnotation { Filled = CurrentFilled },
                EditorTool.Ellipse => new EllipseAnnotation { Filled = CurrentFilled },
                EditorTool.Redact => new RedactAnnotation(),
                EditorTool.Pixelate => new PixelateAnnotation { Seed = PixelateAnnotation.NewSeed() },
                EditorTool.Blur => new BlurAnnotation(),
                EditorTool.Spotlight => new SpotlightAnnotation(),
                EditorTool.Magnify => new MagnifyAnnotation(),
                EditorTool.Highlighter => new FreehandAnnotation { Highlighter = true },
                _ => new FreehandAnnotation(),
            };
            if (tool == EditorTool.Redact) color = ColorUtil.ToHex(RedactColor);
            a.ColorHex = tool == EditorTool.Highlighter && CurrentColor == Color.FromRgb(0xE5, 0x39, 0x35)
                ? "#FFFFEB3B" // highlighter defaults to yellow when the default red is selected
                : color;
            a.ApplyThickness(CurrentThickness);
            if (a is LineAnnotation || a is ArrowAnnotation || a is RectangleAnnotation || a is EllipseAnnotation) a.Dashed = CurrentDashed;
            if (!(a is SpotlightAnnotation) && !a.AlwaysOpaque) a.Opacity = CurrentOpacity;

            if (a is TwoPointAnnotation tp) tp.SetStart(p);
            else if (a is FreehandAnnotation fh) fh.AddPoint(p);
            return a;
        }

        private static bool IsMeaningful(Annotation a) => a switch
        {
            TwoPointAnnotation tp when tp is LineAnnotation || tp is ArrowAnnotation => tp.Length >= 4,
            TwoPointAnnotation tp => tp.Area.Width >= 3 && tp.Area.Height >= 3,
            FreehandAnnotation fh => fh.Points.Count >= 1,
            _ => true,
        };

        /// <summary>Shift: lines snap to 45°, boxes become squares/circles.</summary>
        private static Point Constrain(TwoPointAnnotation tp, Point p)
        {
            Vector v = Geo.Diff(p, tp.P1);
            if (tp is LineAnnotation || tp is ArrowAnnotation)
            {
                double angle = Math.Atan2(v.Y, v.X);
                double snapped = Math.Round(angle / (Math.PI / 4)) * (Math.PI / 4);
                double len = v.Length;
                return tp.P1 + new Vector(Math.Cos(snapped) * len, Math.Sin(snapped) * len);
            }
            double size = Math.Max(Math.Abs(v.X), Math.Abs(v.Y));
            return tp.P1 + new Vector(Math.Sign(v.X == 0 ? 1 : v.X) * size, Math.Sign(v.Y == 0 ? 1 : v.Y) * size);
        }

        // ---- rendering -----------------------------------------------------------

        public override void Render(DrawingContext dc)
        {
            if (Document == null) return;
            // The layer being drawn goes through the same path as the finished ones, so the preview is the result.
            var layers = Document.Annotations.Where(a => !ReferenceEquals(a, EditingText));
            if (_drawing != null) layers = layers.Append(_drawing);
            var ctx = new RenderContext(Document.Image, layers);
            var full = ctx.ImageRect;
            ctx.DrawAll(dc);

            double z = Math.Max(0.05, Zoom);
            var selPen = CreateDashedPen(AccentColor, 1.5 / z);
            foreach (var a in _selection)
            {
                if (ReferenceEquals(a, EditingText)) continue;
                var b = a.GetBounds();
                if (b == default) continue;
                dc.DrawRectangle(null, selPen, b.Inflate(4 / z));
            }

            if (_tool == EditorTool.Select && _selection.Count == 1 && !_selection[0].Locked && EditingText == null)
            {
                double hs = HandleSize;
                var border = new ImmutablePen(AccentBrush, 1.5 / z);
                var whitePen = new ImmutablePen(Brushes.White, 1.5 / z);
                var pts = _selection[0].GetHandles();
                for (int i = 0; i < pts.Length; i++)
                {
                    var hp = pts[i];
                    // Arrow bend handle and callout pointer are round, corners are square.
                    bool round = (_selection[0] is ArrowAnnotation && i == 2) || _selection[0] is TextAnnotation;
                    if (round) dc.DrawEllipse(AccentBrush, whitePen, hp, hs / 2, hs / 2);
                    else dc.DrawRectangle(Brushes.White, border, new Rect(hp.X - hs / 2, hp.Y - hs / 2, hs, hs));
                }
            }

            if (_marquee is Rect m)
            {
                dc.DrawRectangle(MarqueeFill, new ImmutablePen(AccentBrush, 1 / z), m);
            }

            if (_cropRect is Rect cr)
            {
                var dim = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(full), new RectangleGeometry(cr));
                dc.DrawGeometry(CropDim, null, dim);
                dc.DrawRectangle(null, CreateDashedPen(Colors.White, 1.5 / z), cr);
                if (_cropDrag != CropDrag.New)
                {
                    double hs = HandleSize;
                    var border = new ImmutablePen(AccentBrush, 1.5 / z);
                    foreach (var hp in CropHandles(cr))
                        dc.DrawRectangle(Brushes.White, border, new Rect(hp.X - hs / 2, hp.Y - hs / 2, hs, hs));
                }
            }
        }

        private static IPen CreateDashedPen(Color c, double thickness) =>
            new ImmutablePen(new ImmutableSolidColorBrush(c), thickness, new ImmutableDashStyle(new double[] { 4, 3 }, 0));
    }
}
