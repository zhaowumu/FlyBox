using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;

namespace FlyBox;

sealed class Snip : Form
{
    readonly Bitmap frame;
    readonly bool regionOnly;
    public Rectangle? SelectedRegion { get; private set; }
    Point? anchor;
    Point current;
    Rectangle selection;
    public Bitmap? Result { get; private set; }
    public bool SaveFile { get; private set; }

    public Snip(Rectangle desktop, Bitmap image, bool regionOnly = false)
    {
        frame = image;
        this.regionOnly = regionOnly;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.None;
        Cursor = Cursors.Cross;
        Shown += (_, _) =>
        {
            Bounds = desktop;
            current = PointToClient(Cursor.Position);
            Activate();
            Invalidate();
        };
        Bounds = desktop;
        Deactivate += (_, _) => { if (Visible) Close(); };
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

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) Close();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right) { Close(); return; }
        if (e.Button == MouseButtons.Left) { anchor = e.Location; Capture = true; }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        current = e.Location;
        if (anchor is Point p) selection = Crop(p, current, frame.Size);
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (anchor is not Point p || e.Button != MouseButtons.Left) return;
        selection = Crop(p, e.Location, frame.Size);
        anchor = null;
        Capture = false;
        if (selection.Width < 2 || selection.Height < 2) { Invalidate(); return; }
        if (regionOnly) SelectedRegion = RectangleToScreen(selection);
        else Result = frame.Clone(selection, frame.PixelFormat);
        SaveFile = ModifierKeys.HasFlag(Keys.Shift);
        Close();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.DrawImageUnscaled(frame, 0, 0);
        using var shade = new SolidBrush(Color.FromArgb(108, 15, 20, 34));
        using var border = new Pen(Color.FromArgb(56, 235, 201), 2);
        using var ink = new SolidBrush(Color.FromArgb(245, 30, 36, 47));
        using var label = new Font("Microsoft YaHei UI", 10);
        g.ExcludeClip(selection);
        g.FillRectangle(shade, ClientRectangle);
        g.ResetClip();
        if (anchor != null) g.DrawRectangle(border, selection);
        string hint = anchor == null ? "拖动截图   ·   Esc 取消" :
            $"{selection.Width} × {selection.Height}     松开复制   ·   Shift 另存 PNG";
        if (regionOnly) hint = anchor == null ? "拖选录制区域   ·   Esc 取消" :
            $"{selection.Width} × {selection.Height}     松开开始录制";
        var size = TextRenderer.MeasureText(hint, label) + new Size(20, 12);
        var screen = Screen.FromPoint(PointToScreen(current)).Bounds;
        var area = RectangleToClient(screen);
        var pos = Desktop.Clamp(new Point(current.X + 18, current.Y + 20), area, size.Width, size.Height);
        g.FillRectangle(ink, new Rectangle(pos, size));
        TextRenderer.DrawText(g, hint, label, new Point(pos.X + 10, pos.Y + 6), Color.White);
    }

    public static string SavePng(Bitmap image, string dir)
    {
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, $"FlyBox-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png");
        image.Save(file, ImageFormat.Png);
        return file;
    }
}
