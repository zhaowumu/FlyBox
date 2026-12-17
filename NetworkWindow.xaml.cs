using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace FlyBox;

public partial class NetworkWindow : Window
{
    readonly App app;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(3) };
    readonly CancellationTokenSource lifetime = new();
    readonly Dictionary<string,string> cache = [];
    NetworkReport? report;
    string? detected;
    bool refreshing;
    static bool installing;
    bool showingInstall;
    long last;

    internal NetworkWindow(App owner)
    {
        app = owner;
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        UpdatePath();
        Apps.IsChecked = true;
        timer.Tick += async (_, _) => await Refresh();
        Loaded += async (_, _) =>
        {
            timer.Start();
            await Task.WhenAll(Discover(), Refresh());
        };
        Closed += (_, _) => Stop();
    }
    internal void Stop()
    {
        timer.Stop();
        lifetime.Cancel();
    }
    internal void Reveal()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Desktop.SetForegroundWindow(this.Handle());
    }
    void Navigate(object sender, RoutedEventArgs e)
    {
        TitleLabel.Text = ((RadioButton)sender).Content.ToString();
        FlowPage.Visibility = sender == Apps ? Visibility.Visible : Visibility.Collapsed;
        IssuePage.Visibility = sender == Diagnostics ? Visibility.Visible : Visibility.Collapsed;
        PathPage.Visibility = sender == Settings ? Visibility.Visible : Visibility.Collapsed;
    }
    void Diagnose(object sender, RoutedEventArgs e) => Diagnostics.IsChecked = true;
    async void RefreshNow(object sender, RoutedEventArgs e) => await Task.WhenAll(Discover(), Refresh());

    async Task Refresh()
    {
        if (refreshing || lifetime.IsCancellationRequested) return;
        refreshing = true;
        RefreshButton.IsEnabled = false;
        try
        {
            var snapshot = await Task.Run(() => NetworkReport.Capture(lifetime.Token, cache));
            if (showingInstall != installing) await Discover();
            if (!lifetime.IsCancellationRequested)
            {
                Display(snapshot);
                if (detected == null && snapshot.Clients.Contains(VergeClient.Name)) await Discover();
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch
        {
            report = null;
            FlowList.ItemsSource = IssueList.ItemsSource = null;
            Empty.Text = "本次读取失败，等待下一次刷新。";
            Mode.Text = Tun.Text = Proxy.Text = Totals.Text = Rates.Text = ClientList.Text = "未知";
            Stamp.Text = "读取失败";
            NoticeLabel.Text = "网络快照不可用，请稍后刷新。";
            Notice.Background = Brushes.LemonChiffon;
        }
        finally { refreshing = false; RefreshButton.IsEnabled = true; }
    }

    static string Speed(double bytes) => bytes >= 1048576 ? $"{bytes / 1048576:0.0} MB/s" : $"{bytes / 1024:0.0} KB/s";
    internal void Display(NetworkReport data)
    {
        var api = data.Api;
        long now = Stopwatch.GetTimestamp();
        double seconds = Stopwatch.GetElapsedTime(last, now).TotalSeconds;
        Rates.Text = api is { HasSessions: true } && report?.Api is { HasSessions: true } before &&
            seconds > 0 && api.Download >= before.Download && api.Upload >= before.Upload ?
            $"Verge   ↓ {Speed((api.Download - before.Download) / seconds)}    ↑ {Speed((api.Upload - before.Upload) / seconds)}" :
            api?.HasSessions == true ? "Verge · 正在采样速率" : "Windows 端口监测";
        last = now;
        bool same = report != null && report.Details.SequenceEqual(data.Details);
        report = data;
        Stamp.Text = $"更新于 {DateTime.Now:HH:mm:ss}";
        Mode.Text = api == null ? "未接入" : $"已接入 · {api.Mode}";
        Tun.Text = api == null ? "状态未知" : api.Tun ? $"已开启  ·  {api.Device}" : "未开启";
        Tun.ToolTip = Tun.Text;
        Proxy.Text = data.SystemProxy;
        Proxy.ToolTip = Proxy.Text;
        bool warn = data.Warnings > 0;
        NoticeLabel.Text = warn ? $"{data.Warnings} 项需关注    ·    {data.Issues[0].Title}" :
            api?.HasSessions == true ? "当前未发现明确的代理冲突" : "仅部分数据可用    ·    无法确认所有应用出口";
        Notice.Background = new SolidColorBrush(warn ? Color.FromRgb(255,242,218) : Color.FromRgb(224,241,237));
        NoticeLabel.Foreground = new SolidColorBrush(warn ? Color.FromRgb(147,84,9) : Color.FromRgb(34,96,91));
        ClientList.Text = data.Clients.Length > 0 ? "运行中    " + string.Join("   /   ", data.Clients) : "未识别到常见代理客户端";
        Finding[] findings = data.Issues.Length > 0 ? data.Issues :
            [new("正常", "未发现明显冲突", "当前检测范围内没有异常。")];
        if (IssueList.ItemsSource is not Finding[] old || !old.SequenceEqual(findings)) IssueList.ItemsSource = findings;
        if (!same) ApplyFilter(true);
    }
    void Filter(object sender, RoutedEventArgs e) => ApplyFilter();
    void ApplyFilter(bool preserveScroll = false)
    {
        if (report == null) return;
        var query = Query.Text.Trim();
        Hint.Visibility = Query.Text.Length > 0 ? Visibility.Hidden : Visibility.Visible;
        bool details = ExpandHosts.IsChecked == true;
        AppHeader.Text = details ? "应用 / 域名" : "应用";
        var rows = (details ? report.Details : report.Flows).Where(f => (f.Known || Unknown.IsChecked == true) &&
            $"{f.Label} {f.Entry} {f.Chain} {f.Evidence}".Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        Totals.Text = $"{rows.Where(r => r.App is not ("进程未知" or "Verge 内部")).Select(r => r.App).Distinct(StringComparer.OrdinalIgnoreCase).Count()} 个应用   ·   {rows.Sum(r => r.Count)} 条连接";
        var scroll = FlowList.Template?.FindName("Bd", FlowList) is Border b ? b.Child as ScrollViewer : null;
        double offset = preserveScroll ? scroll?.VerticalOffset ?? 0 : 0;
        FlowList.ItemsSource = rows;
        scroll?.ScrollToVerticalOffset(offset);
        Empty.Text = rows.Length > 0 ? "" : query.Length > 0 ? "未找到匹配项" : "暂无可识别的连接，请打开应用并发起访问。";
    }

    string? Selected => app.Settings.VergePath ?? detected;
    async Task Discover()
    {
        detected = await Task.Run(VergeClient.Discover);
        UpdatePath();
    }
    void UpdatePath()
    {
        showingInstall = installing;
        var valid = VergeClient.Valid(Selected);
        var installed = valid || VergeClient.Valid(detected);
        FilePath.Text = Selected ?? "未找到 clash-verge.exe";
        Origin.Text = app.Settings.VergePath == null ? valid ? "已自动识别本机客户端" : "请选择已有程序，或使用下方安装入口。" :
            valid ? "已使用手动指定的启动路径" : "指定的路径已失效，请重新选择或恢复自动查找。";
        Launch.Content = valid ? "打开 Clash Verge Rev" : "设置 Clash Verge Rev";
        InstallButton.IsEnabled = !installed && !installing;
        InstallState.Text = installing ? "正在运行 WinGet，请按安装窗口提示操作。" : installed ? "已识别本机客户端，无需重复安装。" :
            "使用 Windows 包管理器安装 ClashVergeRev.ClashVergeRev。请按系统提示确认安装。";
    }
    void Browse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "选择 Clash Verge Rev 程序", Filter = "Clash Verge Rev|clash-verge.exe", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        if (!VergeClient.Valid(dialog.FileName)) { MessageBox.Show(this, "请选择本机的 clash-verge.exe。"); return; }
        app.Settings.VergePath = dialog.FileName;
        app.Save();
        UpdatePath();
    }
    async void Auto(object sender, RoutedEventArgs e)
    {
        app.Settings.VergePath = null;
        app.Save();
        await Discover();
    }
    void OpenVerge(object sender, RoutedEventArgs e)
    {
        var path = Selected;
        if (VergeClient.Valid(path))
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo(path!) { UseShellExecute = false,
                    WorkingDirectory = Path.GetDirectoryName(path)! });
                return;
            }
            catch { MessageBox.Show(this, "未能打开客户端，请确认文件路径及访问权限。"); }
        }
        UpdatePath();
        Settings.IsChecked = true;
    }
    async void Install(object sender, RoutedEventArgs e)
    {
        if (installing || !InstallButton.IsEnabled) return;
        if (!File.Exists(VergeClient.Winget))
        {
            InstallState.Text = "未找到 WinGet，请安装 Windows 应用安装程序，或前往官方发布页下载。";
            return;
        }
        installing = true;
        UpdatePath();
        string result;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(VergeClient.Winget, VergeClient.InstallerArgs)
                { UseShellExecute = true }) ?? throw new InvalidOperationException();
            await process.WaitForExitAsync();
            result = process.ExitCode == 0 ? "安装完成。如未自动识别，请指定程序路径。" :
                $"WinGet 未完成安装（0x{process.ExitCode:X8}）。请重试或使用官方发布页。";
        }
        catch { result = "无法启动 WinGet，请检查应用安装程序或使用官方发布页。"; }
        finally { installing = false; }
        if (Dispatcher.HasShutdownStarted || lifetime.IsCancellationRequested) return;
        await Discover();
        if (!VergeClient.Valid(Selected)) InstallState.Text = result;
    }
    void Download(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("https://github.com/clash-verge-rev/clash-verge-rev/releases/latest") { UseShellExecute = true }); }
        catch { InstallState.Text = "系统未能打开浏览器，请检查默认浏览器设置。"; }
    }
}
