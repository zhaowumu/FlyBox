using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace FlyBox;

sealed class PinWindow : Form
{
    readonly Bitmap image;
    double scale = 1.0;
    Point? dragOrigin;

    public PinWindow(Bitmap source, Point screenLocation)
    {
        image = (Bitmap)source.Clone();
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.None;
        Location = screenLocation;
        ClientSize = image.Size;
        Cursor = Cursors.SizeAll;

        var menu = new ContextMenuStrip();
        menu.Items.Add("复制图片", null, (_, _) =>
        {
            try { Clipboard.SetDataObject(new DataObject(DataFormats.Bitmap, image), true, 5, 60); }
            catch { }
        });
        menu.Items.Add("另存为 PNG…", null, (_, _) =>
        {
            using var dlg = new SaveFileDialog
            {
                Title = "保存贴图",
                Filter = "PNG 图片 (*.png)|*.png",
                FileName = $"FlyBox-{DateTime.Now:yyyyMMdd-HHmmss}.png"
            };
            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                try { image.Save(dlg.FileName, System.Drawing.Imaging.ImageFormat.Png); }
                catch { }
            }
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("关闭贴图 (Esc)", null, (_, _) => Close());
        ContextMenuStrip = menu;

        FormClosed += (_, _) => image.Dispose();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) Close();
        else if (e.Control && e.KeyCode == Keys.C)
        {
            try { Clipboard.SetDataObject(new DataObject(DataFormats.Bitmap, image), true, 5, 60); }
            catch { }
        }
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) Close();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) { dragOrigin = e.Location; Capture = true; }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (dragOrigin is Point p)
            Location = new Point(Location.X + e.X - p.X, Location.Y + e.Y - p.Y);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) { dragOrigin = null; Capture = false; }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        double next = Math.Clamp(scale + (e.Delta > 0 ? 0.1 : -0.1), 0.3, 3.0);
        if (Math.Abs(next - scale) < 0.001) return;
        scale = next;
        int w = Math.Max(40, (int)Math.Round(image.Width * scale));
        int h = Math.Max(40, (int)Math.Round(image.Height * scale));
        var center = new Point(Location.X + Width / 2, Location.Y + Height / 2);
        ClientSize = new Size(w, h);
        Location = new Point(center.X - w / 2, center.Y - h / 2);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.DrawImage(image, new Rectangle(Point.Empty, ClientSize));
        using var pen = new Pen(Color.FromArgb(190, 56, 235, 201), 2);
        g.DrawRectangle(pen, 1, 1, Width - 2, Height - 2);
    }
}
