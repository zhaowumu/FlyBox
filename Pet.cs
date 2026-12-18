using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;

namespace FlyBox;

public partial class Fox : UserControl
{
    public Fox() => InitializeComponent();

    public void Pose(double t, double bounce)
    {
        bool blink = t % 4.7 < .15 || bounce > .2;
        Smile.Visibility = blink ? Visibility.Visible : Visibility.Hidden;
        Eyes.Visibility = blink ? Visibility.Hidden : Visibility.Visible;
        Breathe.Y = Math.Sin(t * 2.5) * 2;
        Wag.Angle = Math.Sin(t * 3) * 4 - bounce * 8;
        Jump.Y = -bounce * 9;
    }
}

static class Desktop
{
    [DllImport("user32.dll")]
    static extern bool SetWindowPos(nint hwnd, nint order, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")]
    internal static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")]
    static extern bool GetWindowRect(nint hwnd, out RectI rect);
    [StructLayout(LayoutKind.Sequential)]
    struct RectI { public int L, T, R, B; }
    public static nint Handle(this Window w) => new WindowInteropHelper(w).Handle;
    public static Rectangle Bounds(this Window w)
    {
        GetWindowRect(w.Handle(), out var r);
        return Rectangle.FromLTRB(r.L, r.T, r.R, r.B);
    }

    public static Point Clamp(Point p, Rectangle work, int width, int height) =>
        new(Math.Clamp(p.X, work.Left, Math.Max(work.Left, work.Right - width)),
            Math.Clamp(p.Y, work.Top, Math.Max(work.Top, work.Bottom - height)));

    public static void MoveTo(this Window w, Point p) =>
        SetWindowPos(w.Handle(), 0, p.X, p.Y, 0, 0, 0x15);
}

sealed class Pet : Window
{
    readonly Fox fox = new();
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(80) };
    readonly Stopwatch clock = Stopwatch.StartNew();
    double clicked = -1;
    Point down, origin;
    bool moved;
    public event Action<Point>? Open;
    public event Action<Point>? Dropped;

    readonly System.Windows.Shapes.Ellipse light = new() {
        Width = 14, Height = 14, StrokeThickness = 2, Stroke = System.Windows.Media.Brushes.White,
        Fill = System.Windows.Media.Brushes.SlateGray, IsHitTestVisible = false,
        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
        Margin = new Thickness(0,0,8,10) };
    readonly TextBlock status = new() { Margin = new Thickness(7), LineHeight = 21 };
    public void ShowNetwork(Sample? sample, bool background)
    {
        var state = sample?.Status ?? (background ? "等待采样" : "监测已暂停");
        light.Fill = state switch {
            "异常" => System.Windows.Media.Brushes.Crimson,
            "需留意" => System.Windows.Media.Brushes.DarkOrange,
            "未发现冲突" => System.Windows.Media.Brushes.MediumSeaGreen,
            _ => System.Windows.Media.Brushes.SlateGray };
        status.Text = sample == null ? state : $"网络 · {state}   {sample.At:HH:mm:ss}\n{sample.Summary}\n系统代理 · {sample.Report.SystemProxy}" +
            (sample.Report.Warnings == 0 ? "" : "\n" + sample.Report.Issues[0].Title);
    }

    public Pet()
    {
        Width = Height = 102;
        Title = "FlyBox";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = ShowActivated = false;
        Topmost = AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        Cursor = Cursors.Hand;
        Content = new Grid { Children = { fox, light } };
        ToolTip = new ToolTip { Content = status, Placement = System.Windows.Controls.Primitives.PlacementMode.Left };
        ToolTipService.SetShowDuration(this, 30000);
        timer.Tick += (_, _) =>
        {
            double t = clock.Elapsed.TotalSeconds;
            fox.Pose(t, Math.Sin(Math.Clamp((t - clicked) * 2.3, 0, 1) * Math.PI));
        };
        IsVisibleChanged += (_, _) => timer.IsEnabled = IsVisible;
        MouseLeftButtonDown += (_, _) =>
        {
            down = Forms.Cursor.Position;
            origin = this.Bounds().Location;
            moved = false;
            CaptureMouse();
        };
        MouseMove += (_, _) =>
        {
            if (!IsMouseCaptured) return;
            var p = Forms.Cursor.Position;
            int dx = p.X - down.X, dy = p.Y - down.Y;
            if (!moved && Math.Abs(dx) + Math.Abs(dy) < 5) return;
            moved = true;
            Place(new Point(origin.X + dx, origin.Y + dy), Forms.Screen.FromPoint(p).WorkingArea);
        };
        MouseLeftButtonUp += (_, _) =>
        {
            if (!IsMouseCaptured) return;
            ReleaseMouseCapture();
            if (moved) Dropped?.Invoke(this.Bounds().Location);
            else Reveal();
        };
        MouseRightButtonUp += (_, _) => Reveal();
    }

    void Reveal()
    {
        clicked = clock.Elapsed.TotalSeconds;
        var rect = this.Bounds();
        Open?.Invoke(new Point(rect.Left + rect.Width / 2, rect.Top + 8));
    }

    void Place(Point p, Rectangle work)
    {
        var b = this.Bounds();
        this.MoveTo(Desktop.Clamp(p, work, b.Width, b.Height));
    }

    public void Display(Point? location)
    {
        var work = (location is Point saved ? Forms.Screen.FromPoint(saved) : Forms.Screen.PrimaryScreen!).WorkingArea;
        Opacity = 0;
        Show();
        var p = location ?? new Point(work.Right - this.Bounds().Width - 30, work.Bottom - this.Bounds().Height - 22);
        Place(p, work);
        Place(p, work);
        Opacity = 1;
    }
}
