using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Point = System.Drawing.Point;
using Forms = System.Windows.Forms;

namespace FlyBox;

public partial class Toolbox : Window
{
    readonly App app;
    Point anchor;

    internal Toolbox(App owner)
    {
        InitializeComponent();
        app = owner;
        Deactivated += (_, _) => Hide();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Hide(); };
        SizeChanged += (_, _) => { if (IsVisible) Place(); };
    }

    void Media(object sender, RoutedEventArgs e) => app.ShowMedia();
    void Civitai(object sender, RoutedEventArgs e) => app.ShowCivitai();
    void Cutout(object sender, RoutedEventArgs e) => app.ShowCutout();
    void Record(object sender, RoutedEventArgs e) => app.ShowRecorder();
    void Network(object sender, RoutedEventArgs e)
    {
        Hide();
        app.ShowNetwork();
    }

    void Place()
    {
        var area = Forms.Screen.FromPoint(anchor).WorkingArea;
        Card.MaxHeight = Math.Max(200, area.Height / VisualTreeHelper.GetDpi(this).DpiScaleY - 36);
        var box = this.Bounds();
        int y = anchor.Y - box.Height + 6;
        if (y < area.Top) y = anchor.Y + 84;
        this.MoveTo(Desktop.Clamp(new Point(anchor.X - box.Width / 2, y), area, box.Width, box.Height));
    }

    internal void SetScreenshotKey(bool active)
    {
        var key=app.Settings.ScreenshotKey;
        var display=key=="Alt+A"?"Alt + A":key;
        KeysLabel.Text = string.IsNullOrEmpty(key) ? "未设置" : active ? display : display+" 未接管";
        KeysLabel.ToolTip = string.IsNullOrEmpty(key) ? "在偏好设置中设置截图快捷键" : active ? key+" 由 FlyBox 截图" :
            key+" 暂不可用，可能已被微信等程序占用。释放后 FlyBox 将自动接管，仍可点击此处截图。";
    }

    internal void Reveal(Point p)
    {
        RecordKeys.Text = app.RecordKeyLabel;
        anchor = p;
        PetLabel.Text = app.Settings.Hidden ? "显示桌宠" : "隐藏桌宠";
        Opacity = 0;
        Show();
        UpdateLayout();
        Place();
        Opacity = 1;
        Activate();
        Desktop.SetForegroundWindow(this.Handle());
    }

    void Navigate(object sender,RoutedEventArgs e) => app.ShowPreferences();
    void Quit(object sender, RoutedEventArgs e) => app.Quit();
    void CaptureRegion(object sender, RoutedEventArgs e) => app.Capture();
    void TogglePet(object sender, RoutedEventArgs e) { Hide(); app.TogglePet(); }
}
