using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;

namespace FlyBox;

sealed class Pet : Window
{
    readonly Fox fox = new();
    readonly System.Windows.Shapes.Ellipse avatarCircle = new()
    {
        Width = 84, Height = 84,
        StrokeThickness = 2.5,
        Stroke = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 235, 201)),
        Visibility = Visibility.Collapsed,
        RenderTransform = new System.Windows.Media.TranslateTransform()
    };
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(80) };
    readonly Stopwatch clock = Stopwatch.StartNew();
    double clicked = -1;
    Point down, origin;
    bool moved;
    string? characterLabel;
    public event Action<Point>? Open;
    public event Action<Point>? OpenCompanion;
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
        status.Text = (string.IsNullOrEmpty(characterLabel) ? "" : $"角色 · {characterLabel}\n") +
            (sample == null ? state : $"网络 · {state}   {sample.At:HH:mm:ss}\n{sample.Summary}\n系统代理 · {sample.Report.SystemProxy}" +
            (sample.Report.Warnings == 0 ? "" : "\n" + sample.Report.Issues[0].Title)) +
            "\n左键工具箱   ·   右键角色互动";
    }

    public void SetCharacterAvatar(string? imagePath, string? name)
    {
        characterLabel = name;
        if (!string.IsNullOrWhiteSpace(imagePath) && System.IO.File.Exists(imagePath))
        {
            try
            {
                var bmp = new System.Windows.Media.Imaging.BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 180;
                bmp.UriSource = new Uri(imagePath);
                bmp.EndInit();
                bmp.Freeze();
                avatarCircle.Fill = new System.Windows.Media.ImageBrush(bmp) { Stretch = System.Windows.Media.Stretch.UniformToFill };
                avatarCircle.Visibility = Visibility.Visible;
                fox.Visibility = Visibility.Collapsed;
                return;
            }
            catch { }
        }
        avatarCircle.Fill = null;
        avatarCircle.Visibility = Visibility.Collapsed;
        fox.Visibility = Visibility.Visible;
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
        Content = new Grid { Children = { fox, avatarCircle, light } };
        ToolTip = new ToolTip { Content = status, Placement = System.Windows.Controls.Primitives.PlacementMode.Left };
        ToolTipService.SetShowDuration(this, 30000);
        timer.Tick += (_, _) =>
        {
            double t = clock.Elapsed.TotalSeconds;
            double hop = Math.Sin(Math.Clamp((t - clicked) * 2.3, 0, 1) * Math.PI);
            if (fox.Visibility == Visibility.Visible)
                fox.Pose(t, hop);
            else if (avatarCircle.RenderTransform is System.Windows.Media.TranslateTransform tf)
                tf.Y = Math.Sin(t * 2.4) * 2.5 - hop * 7;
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
        MouseRightButtonUp += (_, _) =>
        {
            clicked = clock.Elapsed.TotalSeconds;
            var rect = this.Bounds();
            OpenCompanion?.Invoke(new Point(rect.Left + rect.Width / 2, rect.Top + 8));
        };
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
