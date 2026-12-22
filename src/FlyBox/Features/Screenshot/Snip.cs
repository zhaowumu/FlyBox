using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace FlyBox;

sealed class Snip : Form
{
    enum Tool { None, Rect, Ellipse, Arrow, Brush, Mosaic, Text }
    enum DragMode { None, Create, Move, Resize, Draw }

    sealed class Annotation
    {
        public Tool Kind;
        public Color Color;
        public int SizeIndex; // 0, 1, 2
        public Point Start;
        public Point End;
        public List<Point> Points = [];
        public string Text = "";
    }

    sealed record ToolButton(string Id, string Tip, Rectangle Bounds, bool Active = false, bool Primary = false, bool Danger = false);

    static readonly Color[] Palette =
    [
        Color.FromArgb(255, 77, 79),   // 红
        Color.FromArgb(250, 173, 20),  // 黄
        Color.FromArgb(25, 184, 150),  // 绿
        Color.FromArgb(24, 144, 255),  // 蓝
        Color.FromArgb(255, 255, 255), // 白
        Color.FromArgb(28, 32, 38)     // 黑
    ];
    static readonly int[] StrokeWidths = [2, 4, 7];
    static readonly int[] FontSizes = [13, 18, 26];
    static readonly int[] MosaicBlocks = [8, 14, 22];

    delegate bool EnumWindowsProc(nint hwnd, nint lParam);
    [StructLayout(LayoutKind.Sequential)]
    struct RectI { public int L, T, R, B; }
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc proc, nint lParam);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint hwnd, out RectI rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint hwnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint hwnd, int attr, out RectI rect, int size);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint hwnd, int attr, out int value, int size);

    readonly Bitmap frame;
    readonly bool regionOnly;
    readonly List<Rectangle> windows;
    readonly List<Annotation> annotations = [];
    readonly List<ToolButton> buttons = [];
    readonly List<(string Id, Rectangle Bounds)> subControls = [];

    Point? anchor;
    Point current;
    Point moveOffset;
    Rectangle selection;
    Rectangle hoverWindow;
    Rectangle clickedWindow;
    Rectangle resizeStart;
    int resizeHandle = -1; // 0..7: TL, T, TR, R, BR, B, BL, L
    DragMode drag = DragMode.None;
    bool editing;
    bool dialogOpen;
    Tool activeTool = Tool.None;
    Color activeColor = Palette[0];
    int activeSize = 1;
    Annotation? draft;
    string? hoverId;
    TextBox? textEditor;
    Point textOrigin;

    public Rectangle? SelectedRegion { get; private set; }
    public Bitmap? Result { get; private set; }
    public bool SaveFile { get; private set; }
    public bool PinToScreen { get; private set; }
    public Point PinLocation { get; private set; }
    public bool SavedDirectly { get; private set; }

    public Snip(Rectangle desktop, Bitmap image, bool regionOnly = false)
    {
        frame = image;
        this.regionOnly = regionOnly;
        windows = CaptureWindows(desktop);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.None;
        KeyPreview = true;
        Cursor = Cursors.Cross;
        Shown += (_, _) =>
        {
            Bounds = desktop;
            current = PointToClient(Cursor.Position);
            hoverWindow = FindWindowAt(current);
            Activate();
            Invalidate();
        };
        Bounds = desktop;
        Deactivate += (_, _) =>
        {
            if (Visible && !dialogOpen && (!editing || regionOnly)) Close();
        };
    }

    static List<Rectangle> CaptureWindows(Rectangle desktop)
    {
        List<Rectangle> list = [];
        var cls = new StringBuilder(64);
        const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        const int DWMWA_CLOAKED = 14;
        const int GWL_EXSTYLE = -20;
        const long WS_EX_TOOLWINDOW = 0x00000080L;
        const long WS_EX_TRANSPARENT = 0x00000020L;

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
            if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            cls.Clear();
            GetClassName(hwnd, cls, cls.Capacity);
            string className = cls.ToString();
            if (className is "Progman" or "WorkerW" or "Windows.UI.Core.CoreWindow" or "ApplicationFrameInputSinkWindow")
                return true;

            long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            bool isTaskbar = className is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
            if (!isTaskbar && ((ex & WS_EX_TRANSPARENT) != 0 || (ex & WS_EX_TOOLWINDOW) != 0))
                return true;

            RectI r;
            if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out r, Marshal.SizeOf<RectI>()) != 0)
                if (!GetWindowRect(hwnd, out r)) return true;

            var rect = Rectangle.Intersect(desktop, Rectangle.FromLTRB(r.L, r.T, r.R, r.B));
            if (rect.Width < 20 || rect.Height < 20) return true;
            rect.Offset(-desktop.X, -desktop.Y);
            list.Add(rect);
            return true;
        }, 0);

        foreach (var screen in Screen.AllScreens)
        {
            var r = Rectangle.Intersect(desktop, screen.Bounds);
            if (r.Width > 0 && r.Height > 0)
            {
                r.Offset(-desktop.X, -desktop.Y);
                list.Add(r);
            }
        }
        return list;
    }

    Rectangle FindWindowAt(Point pt)
    {
        foreach (var r in windows)
            if (r.Contains(pt)) return r;
        return Rectangle.Empty;
    }

    public static Bitmap CaptureFrame(Rectangle area)
    {
        var bmp = new Bitmap(area.Width, area.Height, PixelFormat.Format24bppRgb);
        try
        {
            using var g = Graphics.FromImage(bmp);
            g.CopyFromScreen(area.Location, Point.Empty, area.Size, CopyPixelOperation.SourceCopy);
            return bmp;
        }
        catch { bmp.Dispose(); throw; }
    }

    public static Rectangle Crop(Point a, Point b, Size size) =>
        Rectangle.Intersect(new Rectangle(Point.Empty, size),
            Rectangle.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y),
                               Math.Max(a.X, b.X), Math.Max(a.Y, b.Y)));

    public static string SavePng(Bitmap image, string dir)
    {
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, $"FlyBox-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png");
        image.Save(file, ImageFormat.Png);
        return file;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (textEditor != null)
        {
            if (e.KeyCode == Keys.Escape) { CancelTextEditor(); e.Handled = e.SuppressKeyPress = true; }
            else if (e.Control && e.KeyCode == Keys.Enter) { CommitTextEditor(); e.Handled = e.SuppressKeyPress = true; }
            return;
        }
        if (e.KeyCode == Keys.Escape) { Close(); e.Handled = true; }
        else if (editing && e.KeyCode == Keys.Enter) { FinishCopy(); e.Handled = true; }
        else if (editing && e.Control && e.KeyCode == Keys.Z) { Undo(); e.Handled = true; }
        else if (editing && e.Control && e.KeyCode == Keys.S) { SaveAs(); e.Handled = true; }
        else if (editing && e.Control && e.KeyCode == Keys.C) { FinishCopy(); e.Handled = true; }
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && editing && activeTool == Tool.None &&
            selection.Contains(e.Location) && HitToolbar(e.Location) == null && HitSubbar(e.Location) == null)
        {
            FinishCopy();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (textEditor != null && !textEditor.Bounds.Contains(e.Location))
            CommitTextEditor();

        if (e.Button == MouseButtons.Right)
        {
            if (editing && activeTool != Tool.None)
            {
                activeTool = Tool.None;
                Cursor = Cursors.Default;
                Invalidate();
                return;
            }
            Close();
            return;
        }
        if (e.Button != MouseButtons.Left) return;

        if (!editing)
        {
            anchor = e.Location;
            clickedWindow = hoverWindow;
            drag = DragMode.Create;
            Capture = true;
            return;
        }

        if (HitToolbar(e.Location) is string btn)
        {
            HandleToolbarClick(btn);
            return;
        }
        if (HitSubbar(e.Location) is string sub)
        {
            HandleSubbarClick(sub);
            return;
        }

        if (activeTool == Tool.None)
        {
            int handle = HitHandle(e.Location);
            if (handle >= 0)
            {
                resizeHandle = handle;
                resizeStart = selection;
                drag = DragMode.Resize;
                Capture = true;
                return;
            }
            if (selection.Contains(e.Location))
            {
                moveOffset = new Point(e.X - selection.X, e.Y - selection.Y);
                drag = DragMode.Move;
                Capture = true;
                return;
            }
            return;
        }

        if (!selection.Contains(e.Location)) return;

        if (activeTool == Tool.Text)
        {
            BeginTextEditor(e.Location);
            return;
        }

        draft = new Annotation
        {
            Kind = activeTool,
            Color = activeColor,
            SizeIndex = activeSize,
            Start = e.Location,
            End = e.Location
        };
        if (activeTool is Tool.Brush or Tool.Mosaic) draft.Points.Add(e.Location);
        drag = DragMode.Draw;
        Capture = true;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        current = e.Location;
        if (drag == DragMode.Create && anchor is Point p)
        {
            if (Math.Abs(current.X - p.X) >= 4 || Math.Abs(current.Y - p.Y) >= 4)
            {
                clickedWindow = Rectangle.Empty;
                selection = Crop(p, current, frame.Size);
            }
            Invalidate();
            return;
        }
        if (drag == DragMode.Move)
        {
            int x = Math.Clamp(e.X - moveOffset.X, 0, Math.Max(0, frame.Width - selection.Width));
            int y = Math.Clamp(e.Y - moveOffset.Y, 0, Math.Max(0, frame.Height - selection.Height));
            selection = new Rectangle(x, y, selection.Width, selection.Height);
            Invalidate();
            return;
        }
        if (drag == DragMode.Resize)
        {
            selection = ResizeSelection(resizeStart, resizeHandle, e.Location, frame.Size);
            Invalidate();
            return;
        }
        if (drag == DragMode.Draw && draft != null)
        {
            var pt = new Point(
                Math.Clamp(e.X, selection.Left, selection.Right),
                Math.Clamp(e.Y, selection.Top, selection.Bottom));
            draft.End = pt;
            if (draft.Kind is Tool.Brush or Tool.Mosaic)
            {
                var last = draft.Points[^1];
                if (Math.Abs(pt.X - last.X) + Math.Abs(pt.Y - last.Y) >= 2)
                    draft.Points.Add(pt);
            }
            Invalidate();
            return;
        }

        if (editing)
        {
            string? nextHover = HitToolbar(e.Location) ?? HitSubbar(e.Location);
            bool changed = nextHover != hoverId;
            hoverId = nextHover;
            UpdateCursor(e.Location);
            if (changed) Invalidate();
        }
        else
        {
            hoverWindow = FindWindowAt(e.Location);
            Invalidate();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        if (drag == DragMode.Create && anchor is Point p)
        {
            bool isClick = Math.Abs(e.X - p.X) < 4 && Math.Abs(e.Y - p.Y) < 4;
            selection = isClick && !clickedWindow.IsEmpty ? clickedWindow : Crop(p, e.Location, frame.Size);
            anchor = null;
            clickedWindow = Rectangle.Empty;
            drag = DragMode.None;
            Capture = false;
            if (selection.Width < 4 || selection.Height < 4) { selection = Rectangle.Empty; Invalidate(); return; }
            if (regionOnly)
            {
                SelectedRegion = RectangleToScreen(selection);
                Close();
                return;
            }
            editing = true;
            UpdateCursor(e.Location);
            Invalidate();
            return;
        }
        if (drag is DragMode.Move or DragMode.Resize)
        {
            drag = DragMode.None;
            resizeHandle = -1;
            Capture = false;
            Invalidate();
            return;
        }
        if (drag == DragMode.Draw && draft != null)
        {
            drag = DragMode.None;
            Capture = false;
            bool valid = draft.Kind is Tool.Brush or Tool.Mosaic
                ? draft.Points.Count > 1
                : Math.Abs(draft.End.X - draft.Start.X) + Math.Abs(draft.End.Y - draft.Start.Y) >= 4;
            if (valid) annotations.Add(draft);
            draft = null;
            Invalidate();
        }
    }

    void UpdateCursor(Point pt)
    {
        if (HitToolbar(pt) != null || HitSubbar(pt) != null) { Cursor = Cursors.Hand; return; }
        if (activeTool == Tool.None)
        {
            int h = HitHandle(pt);
            Cursor = h switch
            {
                0 or 4 => Cursors.SizeNWSE,
                2 or 6 => Cursors.SizeNESW,
                1 or 5 => Cursors.SizeNS,
                3 or 7 => Cursors.SizeWE,
                _ => selection.Contains(pt) ? Cursors.SizeAll : Cursors.Default
            };
        }
        else if (selection.Contains(pt))
        {
            Cursor = activeTool == Tool.Text ? Cursors.IBeam : Cursors.Cross;
        }
        else
        {
            Cursor = Cursors.Default;
        }
    }

    void BeginTextEditor(Point location)
    {
        CommitTextEditor();
        textOrigin = location;
        int maxW = Math.Max(100, selection.Right - location.X - 4);
        int maxH = Math.Max(36, selection.Bottom - location.Y - 4);
        var box = new TextBox
        {
            Location = location,
            Size = new Size(Math.Min(240, maxW), Math.Min(42, maxH)),
            Multiline = true,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = activeColor.GetBrightness() > 0.65f ? Color.FromArgb(30, 35, 44) : Color.White,
            ForeColor = activeColor,
            Font = new Font("Microsoft YaHei UI", FontSizes[activeSize], FontStyle.Bold),
            AcceptsReturn = true
        };
        box.TextChanged += (_, _) =>
        {
            var measured = TextRenderer.MeasureText(box.Text + " ", box.Font, new Size(maxW, maxH), TextFormatFlags.WordBreak);
            box.Size = new Size(
                Math.Clamp(measured.Width + 18, Math.Min(140, maxW), maxW),
                Math.Clamp(measured.Height + 12, 34, maxH));
        };
        textEditor = box;
        Controls.Add(box);
        box.Focus();
    }

    void CommitTextEditor()
    {
        if (textEditor == null) return;
        var text = textEditor.Text.TrimEnd();
        var box = textEditor;
        textEditor = null;
        Controls.Remove(box);
        box.Dispose();
        if (!string.IsNullOrWhiteSpace(text))
        {
            annotations.Add(new Annotation
            {
                Kind = Tool.Text,
                Color = activeColor,
                SizeIndex = activeSize,
                Start = textOrigin,
                Text = text
            });
        }
        Focus();
        Invalidate();
    }

    void CancelTextEditor()
    {
        if (textEditor == null) return;
        var box = textEditor;
        textEditor = null;
        Controls.Remove(box);
        box.Dispose();
        Focus();
        Invalidate();
    }

    void HandleToolbarClick(string id)
    {
        CommitTextEditor();
        switch (id)
        {
            case "rect": ToggleTool(Tool.Rect); break;
            case "ellipse": ToggleTool(Tool.Ellipse); break;
            case "arrow": ToggleTool(Tool.Arrow); break;
            case "brush": ToggleTool(Tool.Brush); break;
            case "mosaic": ToggleTool(Tool.Mosaic); break;
            case "text": ToggleTool(Tool.Text); break;
            case "undo": Undo(); break;
            case "pin": FinishPin(); break;
            case "save": SaveAs(); break;
            case "cancel": Close(); break;
            case "ok": FinishCopy(); break;
        }
    }

    void HandleSubbarClick(string id)
    {
        if (id.StartsWith("size:", StringComparison.Ordinal))
        {
            activeSize = int.Parse(id[5..]);
            if (textEditor != null)
                textEditor.Font = new Font("Microsoft YaHei UI", FontSizes[activeSize], FontStyle.Bold);
            Invalidate();
        }
        else if (id.StartsWith("color:", StringComparison.Ordinal))
        {
            activeColor = Palette[int.Parse(id[6..])];
            if (textEditor != null)
            {
                textEditor.ForeColor = activeColor;
                textEditor.BackColor = activeColor.GetBrightness() > 0.65f ? Color.FromArgb(30, 35, 44) : Color.White;
            }
            Invalidate();
        }
    }

    void ToggleTool(Tool tool)
    {
        activeTool = activeTool == tool ? Tool.None : tool;
        Invalidate();
    }

    void Undo()
    {
        CommitTextEditor();
        if (annotations.Count > 0)
        {
            annotations.RemoveAt(annotations.Count - 1);
            Invalidate();
        }
    }

    Bitmap RenderResult()
    {
        CommitTextEditor();
        var bmp = frame.Clone(selection, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        foreach (var ann in annotations)
            DrawAnnotation(g, ann, selection.Location);
        return bmp;
    }

    void FinishCopy()
    {
        Result = RenderResult();
        SaveFile = ModifierKeys.HasFlag(Keys.Shift);
        Close();
    }

    void FinishPin()
    {
        Result = RenderResult();
        PinToScreen = true;
        PinLocation = PointToScreen(selection.Location);
        Close();
    }

    void SaveAs()
    {
        using var bmp = RenderResult();
        dialogOpen = true;
        try
        {
            using var dlg = new SaveFileDialog
            {
                Title = "保存截图",
                Filter = "PNG 图片 (*.png)|*.png",
                InitialDirectory = Directory.Exists(App.Pictures) ? App.Pictures : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                FileName = $"FlyBox-{DateTime.Now:yyyyMMdd-HHmmss}.png"
            };
            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                bmp.Save(dlg.FileName, ImageFormat.Png);
                SavedDirectly = true;
                Close();
            }
        }
        finally
        {
            dialogOpen = false;
        }
    }

    Point[] HandlePoints() =>
    [
        new(selection.Left, selection.Top),
        new(selection.Left + selection.Width / 2, selection.Top),
        new(selection.Right, selection.Top),
        new(selection.Right, selection.Top + selection.Height / 2),
        new(selection.Right, selection.Bottom),
        new(selection.Left + selection.Width / 2, selection.Bottom),
        new(selection.Left, selection.Bottom),
        new(selection.Left, selection.Top + selection.Height / 2)
    ];

    int HitHandle(Point pt)
    {
        var pts = HandlePoints();
        for (int i = 0; i < pts.Length; i++)
            if (Math.Abs(pt.X - pts[i].X) <= 7 && Math.Abs(pt.Y - pts[i].Y) <= 7)
                return i;
        return -1;
    }

    static Rectangle ResizeSelection(Rectangle start, int handle, Point pt, Size bounds)
    {
        int l = start.Left, t = start.Top, r = start.Right, b = start.Bottom;
        int x = Math.Clamp(pt.X, 0, bounds.Width);
        int y = Math.Clamp(pt.Y, 0, bounds.Height);
        if (handle is 0 or 6 or 7) l = x;
        if (handle is 2 or 3 or 4) r = x;
        if (handle is 0 or 1 or 2) t = y;
        if (handle is 4 or 5 or 6) b = y;
        int x1 = Math.Min(l, r), x2 = Math.Max(l, r);
        int y1 = Math.Min(t, b), y2 = Math.Max(t, b);
        if (x2 - x1 < 8) x2 = Math.Min(bounds.Width, x1 + 8);
        if (y2 - y1 < 8) y2 = Math.Min(bounds.Height, y1 + 8);
        return Rectangle.FromLTRB(x1, y1, x2, y2);
    }

    string? HitToolbar(Point pt) => buttons.FirstOrDefault(b => b.Bounds.Contains(pt))?.Id;
    string? HitSubbar(Point pt)
    {
        foreach (var (id, rect) in subControls)
            if (rect.Contains(pt)) return id;
        return null;
    }

    void LayoutToolbar(out Rectangle barRect, out Rectangle subRect)
    {
        buttons.Clear();
        subControls.Clear();
        subRect = Rectangle.Empty;

        const int btnW = 32, btnH = 30, pad = 6, sep = 9;
        string[] left = ["rect", "ellipse", "arrow", "brush", "mosaic", "text"];
        string[] leftTips = ["矩形", "椭圆", "箭头", "画笔", "马赛克", "文字"];
        Tool[] leftTools = [Tool.Rect, Tool.Ellipse, Tool.Arrow, Tool.Brush, Tool.Mosaic, Tool.Text];
        string[] right = ["undo", "pin", "save", "cancel", "ok"];
        string[] rightTips = ["撤销 (Ctrl+Z)", "贴图到屏幕", "另存为 (Ctrl+S)", "取消 (Esc)", "完成并复制 (Enter)"];

        int totalW = pad * 2 + (left.Length + right.Length) * btnW + sep;
        int totalH = btnH + pad * 2;
        var screen = RectangleToClient(Screen.FromPoint(PointToScreen(new Point(selection.Right, selection.Bottom))).WorkingArea);

        int bx = Math.Clamp(selection.Right - totalW, screen.Left + 6, Math.Max(screen.Left + 6, screen.Right - totalW - 6));
        bool placeBelow = selection.Bottom + 8 + totalH <= screen.Bottom;
        bool placeAbove = !placeBelow && selection.Top - 8 - totalH >= screen.Top;
        int by = placeBelow ? selection.Bottom + 8 : placeAbove ? selection.Top - 8 - totalH : Math.Max(screen.Top + 6, selection.Bottom - totalH - 8);
        barRect = new Rectangle(bx, by, totalW, totalH);

        int x = bx + pad;
        int y = by + pad;
        for (int i = 0; i < left.Length; i++)
        {
            buttons.Add(new(left[i], leftTips[i], new Rectangle(x, y, btnW, btnH), Active: activeTool == leftTools[i]));
            x += btnW;
        }
        x += sep;
        for (int i = 0; i < right.Length; i++)
        {
            buttons.Add(new(right[i], rightTips[i], new Rectangle(x, y, btnW, btnH),
                Primary: right[i] == "ok", Danger: right[i] == "cancel"));
            x += btnW;
        }

        if (activeTool != Tool.None)
        {
            bool showColors = activeTool != Tool.Mosaic;
            int subW = 12 + 3 * 26 + (showColors ? 12 + Palette.Length * 24 : 0) + 8;
            int subH = 34;
            int sx = Math.Clamp(bx, screen.Left + 6, Math.Max(screen.Left + 6, screen.Right - subW - 6));
            int sy = placeBelow && barRect.Bottom + 6 + subH <= screen.Bottom
                ? barRect.Bottom + 6
                : Math.Max(screen.Top + 6, barRect.Top - 6 - subH);
            subRect = new Rectangle(sx, sy, subW, subH);
            int cx = sx + 10;
            for (int i = 0; i < 3; i++)
            {
                subControls.Add(($"size:{i}", new Rectangle(cx, sy + 5, 24, 24)));
                cx += 26;
            }
            if (showColors)
            {
                cx += 10;
                for (int i = 0; i < Palette.Length; i++)
                {
                    subControls.Add(($"color:{i}", new Rectangle(cx, sy + 6, 22, 22)));
                    cx += 24;
                }
            }
        }
    }

    void DrawAnnotation(Graphics g, Annotation ann, Point offset)
    {
        Point Shift(Point p) => new(p.X - offset.X, p.Y - offset.Y);
        int width = StrokeWidths[ann.SizeIndex];
        switch (ann.Kind)
        {
            case Tool.Rect:
            {
                var r = Crop(Shift(ann.Start), Shift(ann.End), new Size(int.MaxValue / 2, int.MaxValue / 2));
                if (r.Width > 0 && r.Height > 0)
                {
                    using var pen = new Pen(ann.Color, width);
                    g.DrawRectangle(pen, r);
                }
                break;
            }
            case Tool.Ellipse:
            {
                var r = Crop(Shift(ann.Start), Shift(ann.End), new Size(int.MaxValue / 2, int.MaxValue / 2));
                if (r.Width > 0 && r.Height > 0)
                {
                    using var pen = new Pen(ann.Color, width);
                    g.DrawEllipse(pen, r);
                }
                break;
            }
            case Tool.Arrow:
            {
                var a = Shift(ann.Start);
                var b = Shift(ann.End);
                double dx = b.X - a.X, dy = b.Y - a.Y;
                double len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 3) break;
                double ux = dx / len, uy = dy / len;
                double headLen = Math.Max(10, width * 3.8);
                double headW = headLen * 0.55;
                var basePt = new PointF((float)(b.X - ux * headLen * 0.72), (float)(b.Y - uy * headLen * 0.72));
                using (var pen = new Pen(ann.Color, width) { StartCap = LineCap.Round })
                    g.DrawLine(pen, a, basePt);
                PointF[] head =
                [
                    new(b.X, b.Y),
                    new((float)(b.X - ux * headLen - uy * headW), (float)(b.Y - uy * headLen + ux * headW)),
                    new((float)(b.X - ux * headLen + uy * headW), (float)(b.Y - uy * headLen - ux * headW))
                ];
                using var brush = new SolidBrush(ann.Color);
                g.FillPolygon(brush, head);
                break;
            }
            case Tool.Brush:
            {
                if (ann.Points.Count < 2) break;
                var pts = ann.Points.Select(Shift).ToArray();
                using var pen = new Pen(ann.Color, width) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                g.DrawLines(pen, pts);
                break;
            }
            case Tool.Mosaic:
            {
                int block = MosaicBlocks[ann.SizeIndex];
                var seen = new HashSet<(int, int)>();
                foreach (var pt in ann.Points)
                {
                    int gx = pt.X / block;
                    int gy = pt.Y / block;
                    for (int ox = -1; ox <= 1; ox++)
                    for (int oy = -1; oy <= 1; oy++)
                    {
                        int bx = (gx + ox) * block;
                        int by = (gy + oy) * block;
                        if (!seen.Add((bx, by))) continue;
                        int sx = Math.Clamp(bx + block / 2, 0, frame.Width - 1);
                        int sy = Math.Clamp(by + block / 2, 0, frame.Height - 1);
                        var sample = frame.GetPixel(sx, sy);
                        using var brush = new SolidBrush(sample);
                        g.FillRectangle(brush, bx - offset.X, by - offset.Y, block, block);
                    }
                }
                break;
            }
            case Tool.Text:
            {
                using var font = new Font("Microsoft YaHei UI", FontSizes[ann.SizeIndex], FontStyle.Bold);
                using var brush = new SolidBrush(ann.Color);
                g.DrawString(ann.Text, font, brush, Shift(ann.Start));
                break;
            }
        }
    }

    static GraphicsPath RoundedRect(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        int d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    static void DrawToolIcon(Graphics g, ToolButton b, bool hovered)
    {
        var cx = b.Bounds.X + b.Bounds.Width / 2f;
        var cy = b.Bounds.Y + b.Bounds.Height / 2f;
        var color = b.Primary ? Color.FromArgb(46, 224, 184)
            : b.Active ? Color.FromArgb(56, 235, 201)
            : b.Danger && hovered ? Color.FromArgb(255, 108, 108)
            : Color.FromArgb(232, 238, 246);
        using var pen = new Pen(color, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var brush = new SolidBrush(color);

        switch (b.Id)
        {
            case "rect":
                g.DrawRectangle(pen, cx - 7, cy - 5.5f, 14, 11);
                break;
            case "ellipse":
                g.DrawEllipse(pen, cx - 7, cy - 5.5f, 14, 11);
                break;
            case "arrow":
                g.DrawLine(pen, cx - 6, cy + 6, cx + 6, cy - 6);
                g.DrawLine(pen, cx + 1, cy - 6, cx + 6, cy - 6);
                g.DrawLine(pen, cx + 6, cy - 1, cx + 6, cy - 6);
                break;
            case "brush":
                g.DrawBezier(pen, cx - 7, cy + 4, cx - 2, cy - 7, cx + 2, cy + 7, cx + 7, cy - 4);
                break;
            case "mosaic":
                for (int r = 0; r < 3; r++)
                for (int c = 0; c < 3; c++)
                    if ((r + c) % 2 == 0)
                        g.FillRectangle(brush, cx - 6 + c * 4.2f, cy - 6 + r * 4.2f, 3.8f, 3.8f);
                break;
            case "text":
                using (var f = new Font("Segoe UI", 11, FontStyle.Bold))
                    TextRenderer.DrawText(g, "T", f, b.Bounds, color, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                break;
            case "undo":
                g.DrawArc(pen, cx - 6, cy - 3, 12, 10, 210, 200);
                g.DrawLine(pen, cx - 6, cy - 1, cx - 2, cy - 5);
                g.DrawLine(pen, cx - 6, cy - 1, cx - 1, cy + 1);
                break;
            case "pin":
                g.DrawLine(pen, cx - 4, cy - 6, cx + 4, cy - 6);
                g.DrawLine(pen, cx - 3, cy - 6, cx - 4, cy + 1);
                g.DrawLine(pen, cx + 3, cy - 6, cx + 4, cy + 1);
                g.DrawLine(pen, cx - 6, cy + 1, cx + 6, cy + 1);
                g.DrawLine(pen, cx, cy + 1, cx, cy + 7);
                break;
            case "save":
                g.DrawLine(pen, cx, cy - 6, cx, cy + 3);
                g.DrawLine(pen, cx - 4, cy - 1, cx, cy + 3);
                g.DrawLine(pen, cx + 4, cy - 1, cx, cy + 3);
                g.DrawLine(pen, cx - 6, cy + 6, cx + 6, cy + 6);
                break;
            case "cancel":
                g.DrawLine(pen, cx - 5, cy - 5, cx + 5, cy + 5);
                g.DrawLine(pen, cx + 5, cy - 5, cx - 5, cy + 5);
                break;
            case "ok":
                using (var okPen = new Pen(color, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                {
                    g.DrawLine(okPen, cx - 6, cy, cx - 1.5f, cy + 5);
                    g.DrawLine(okPen, cx - 1.5f, cy + 5, cx + 7, cy - 5);
                }
                break;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.DrawImageUnscaled(frame, 0, 0);

        if (editing && (annotations.Count > 0 || draft != null))
        {
            var saved = g.Save();
            g.SetClip(selection);
            foreach (var ann in annotations) DrawAnnotation(g, ann, Point.Empty);
            if (draft != null) DrawAnnotation(g, draft, Point.Empty);
            g.Restore(saved);
        }

        using var shade = new SolidBrush(Color.FromArgb(108, 15, 20, 34));
        using var border = new Pen(Color.FromArgb(56, 235, 201), 2);
        using var ink = new SolidBrush(Color.FromArgb(238, 24, 29, 38));
        using var labelFont = new Font("Microsoft YaHei UI", 9.5f);

        var activeBox = !selection.IsEmpty ? selection : (!editing && anchor == null ? hoverWindow : Rectangle.Empty);
        g.ExcludeClip(activeBox);
        g.FillRectangle(shade, ClientRectangle);
        g.ResetClip();

        if (!activeBox.IsEmpty)
        {
            g.DrawRectangle(border, activeBox);
            if (editing && activeTool == Tool.None)
            {
                using var handleFill = new SolidBrush(Color.FromArgb(56, 235, 201));
                using var handleEdge = new Pen(Color.White, 1.2f);
                foreach (var pt in HandlePoints())
                {
                    g.FillEllipse(handleFill, pt.X - 4, pt.Y - 4, 8, 8);
                    g.DrawEllipse(handleEdge, pt.X - 4, pt.Y - 4, 8, 8);
                }
            }

            // 选区左上角尺寸标签
            string dims = $"{activeBox.Width} × {activeBox.Height}";
            var dSize = TextRenderer.MeasureText(dims, labelFont) + new Size(14, 8);
            var screen = RectangleToClient(Screen.FromPoint(PointToScreen(activeBox.Location)).Bounds);
            int dx = Math.Clamp(activeBox.Left, screen.Left + 4, Math.Max(screen.Left + 4, screen.Right - dSize.Width - 4));
            int dy = activeBox.Top - dSize.Height - 6 >= screen.Top ? activeBox.Top - dSize.Height - 6 : activeBox.Top + 6;
            using (var pill = RoundedRect(new Rectangle(dx, dy, dSize.Width, dSize.Height), 5))
                g.FillPath(ink, pill);
            TextRenderer.DrawText(g, dims, labelFont, new Point(dx + 7, dy + 4), Color.White);
        }

        if (!editing)
        {
            string hint = anchor == null
                ? (hoverWindow.IsEmpty ? "拖动截图   ·   Esc 取消" : "单击选中窗口   ·   拖动自定义区域   ·   Esc 取消")
                : $"{selection.Width} × {selection.Height}     松开进入编辑";
            if (regionOnly) hint = anchor == null
                ? (hoverWindow.IsEmpty ? "拖选录制区域   ·   Esc 取消" : "单击选中窗口   ·   拖动自定义区域   ·   Esc 取消")
                : $"{selection.Width} × {selection.Height}     松开开始录制";
            var size = TextRenderer.MeasureText(hint, labelFont) + new Size(20, 12);
            var screen = RectangleToClient(Screen.FromPoint(PointToScreen(current)).Bounds);
            var pos = Desktop.Clamp(new Point(current.X + 18, current.Y + 20), screen, size.Width, size.Height);
            using (var pill = RoundedRect(new Rectangle(pos, size), 7))
                g.FillPath(ink, pill);
            TextRenderer.DrawText(g, hint, labelFont, new Point(pos.X + 10, pos.Y + 6), Color.White);
            return;
        }

        LayoutToolbar(out var barRect, out var subRect);

        // 主工具栏
        using (var path = RoundedRect(barRect, 10))
        using (var outline = new Pen(Color.FromArgb(65, 255, 255, 255), 1))
        {
            g.FillPath(ink, path);
            g.DrawPath(outline, path);
        }
        // 分割线
        if (buttons.Count > 6)
        {
            int sx = buttons[5].Bounds.Right + 4;
            using var sepPen = new Pen(Color.FromArgb(55, 255, 255, 255), 1);
            g.DrawLine(sepPen, sx, barRect.Top + 9, sx, barRect.Bottom - 9);
        }
        foreach (var b in buttons)
        {
            bool hov = hoverId == b.Id;
            if (b.Active || hov)
            {
                using var bg = new SolidBrush(b.Active ? Color.FromArgb(52, 25, 184, 150) : Color.FromArgb(35, 255, 255, 255));
                using var bp = RoundedRect(b.Bounds, 6);
                g.FillPath(bg, bp);
            }
            DrawToolIcon(g, b, hov);
        }

        // 子选项栏（粗细 + 颜色）
        if (!subRect.IsEmpty)
        {
            using var path = RoundedRect(subRect, 9);
            using var outline = new Pen(Color.FromArgb(65, 255, 255, 255), 1);
            g.FillPath(ink, path);
            g.DrawPath(outline, path);

            foreach (var (id, rect) in subControls)
            {
                if (id.StartsWith("size:", StringComparison.Ordinal))
                {
                    int idx = int.Parse(id[5..]);
                    if (activeSize == idx || hoverId == id)
                    {
                        using var bg = new SolidBrush(activeSize == idx ? Color.FromArgb(58, 25, 184, 150) : Color.FromArgb(32, 255, 255, 255));
                        using var rp = RoundedRect(rect, 6);
                        g.FillPath(bg, rp);
                    }
                    int r = idx switch { 0 => 3, 1 => 5, _ => 7 };
                    using var dot = new SolidBrush(activeSize == idx ? Color.FromArgb(56, 235, 201) : Color.FromArgb(220, 226, 234));
                    g.FillEllipse(dot, rect.X + rect.Width / 2 - r, rect.Y + rect.Height / 2 - r, r * 2, r * 2);
                }
                else if (id.StartsWith("color:", StringComparison.Ordinal))
                {
                    int idx = int.Parse(id[6..]);
                    var c = Palette[idx];
                    bool selected = c.ToArgb() == activeColor.ToArgb();
                    var swatch = new Rectangle(rect.X + 3, rect.Y + 3, rect.Width - 6, rect.Height - 6);
                    using var cb = new SolidBrush(c);
                    g.FillEllipse(cb, swatch);
                    using var ring = new Pen(selected ? Color.FromArgb(56, 235, 201) : Color.FromArgb(90, 255, 255, 255), selected ? 2.2f : 1f);
                    g.DrawEllipse(ring, selected ? new Rectangle(rect.X + 1, rect.Y + 1, rect.Width - 2, rect.Height - 2) : swatch);
                }
            }
        }

        // 工具栏按钮提示
        if (hoverId != null && buttons.FirstOrDefault(b => b.Id == hoverId) is { } tipBtn)
        {
            var tSize = TextRenderer.MeasureText(tipBtn.Tip, labelFont) + new Size(14, 8);
            var screen = RectangleToClient(Screen.FromPoint(PointToScreen(barRect.Location)).WorkingArea);
            int tx = Math.Clamp(tipBtn.Bounds.X + tipBtn.Bounds.Width / 2 - tSize.Width / 2, screen.Left + 4, Math.Max(screen.Left + 4, screen.Right - tSize.Width - 4));
            int ty = barRect.Top - tSize.Height - 6 >= screen.Top ? barRect.Top - tSize.Height - 6 : barRect.Bottom + 6;
            using var tp = RoundedRect(new Rectangle(tx, ty, tSize.Width, tSize.Height), 5);
            g.FillPath(ink, tp);
            TextRenderer.DrawText(g, tipBtn.Tip, labelFont, new Point(tx + 7, ty + 4), Color.White);
        }
    }
}
