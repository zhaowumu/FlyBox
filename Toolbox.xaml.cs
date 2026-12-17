using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Point = System.Drawing.Point;
using Forms = System.Windows.Forms;

namespace FlyBox;

public partial class Toolbox : Window
{
    readonly App app;
    readonly Geometry settingsIcon;
    Point anchor;

    internal Toolbox(App owner)
    {
        InitializeComponent();
        app = owner;
        settingsIcon = HeadIcon.Data;
        AutoSave.IsChecked = app.Settings.AutoSave;
        KeysLabel.Text = app.HotkeyLabel ?? "快捷键占用";
        Deactivated += (_, _) => Hide();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Hide(); };
        SizeChanged += (_, _) => { if (IsVisible) Place(); };
    }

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

    internal void Reveal(Point p)
    {
        anchor = p;
        ShowPage(Home);
        PetLabel.Text = app.Settings.Hidden ? "显示桌宠" : "隐藏桌宠";
        Opacity = 0;
        Show();
        UpdateLayout();
        Place();
        Opacity = 1;
        Activate();
        Desktop.SetForegroundWindow(this.Handle());
    }

    internal void ShowPage(StackPanel page)
    {
        foreach (var child in new[] { Home, Preferences })
            child.Visibility = child == page ? Visibility.Visible : Visibility.Collapsed;
        HeadIcon.Data = page == Home ? settingsIcon : Geometry.Parse("M16 8H0 M7 1L0 8L7 15");
        HeadAction.ToolTip = page == Home ? "偏好设置" : "返回";
    }

    void Navigate(object sender, RoutedEventArgs e)
    {
        ShowPage(Home.IsVisible ? Preferences : Home);
    }
    void Quit(object sender, RoutedEventArgs e) => app.Shutdown();
    void CaptureRegion(object sender, RoutedEventArgs e) => app.Capture();
    void TogglePet(object sender, RoutedEventArgs e) { Hide(); app.TogglePet(); }
    void ChangeSave(object sender, RoutedEventArgs e)
    {
        app.Settings.AutoSave = AutoSave.IsChecked == true;
        app.Save();
    }

    void OpenFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(App.Pictures);
            Process.Start(new ProcessStartInfo(App.Pictures) { UseShellExecute = true });
        }
        catch { app.Notify("无法打开截图文件夹。"); }
    }
}
