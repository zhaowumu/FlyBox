using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace FlyBox;

public partial class NetworkWindow : Window
{
    readonly App app;
    void OpenPreferences(object sender,RoutedEventArgs e) => app.ShowPreferences();
    readonly CancellationTokenSource lifetime = new();
    Sample? sample;
    NetworkReport? report;
    string? detected;
    static bool installing;
    internal static bool Installing=>installing;
    bool showingInstall;
    long last;
    sealed record FlowVisit(RadioButton Source, string AppName, double Offset, string Query, bool Unknown, bool Hosts);
    FlowVisit? visit;

    internal NetworkWindow(App owner)
    {
        app = owner;
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        UpdatePath();
        ShowOptions();
        Overview.IsChecked = true;
        PreviewKeyDown += (_, e) =>
        {
            if (visit == null || e.Key != Key.Escape) return;
            e.Handled = true;
            visit.Source.IsChecked = true;
        };
        Loaded += async (_, _) =>
        {
            app.Monitor.Updated += Updated;
            app.Monitor.SystemMeter.Changed += ShowOptions;
            if (app.Monitor.Latest is Sample previous) Present(previous);
            app.Monitor.SetWindow(true);
            await Discover();
        };
        Closed += (_, _) => Stop();
    }
    internal void Stop()
    {
        if (lifetime.IsCancellationRequested) return;
        lifetime.Cancel();
        app.Monitor.Updated -= Updated;
        app.Monitor.SystemMeter.Changed -= ShowOptions;
        app.Monitor.SetWindow(false);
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
        var previous = visit;
        if (sender != Apps && previous != null) LeaveAppView(false);
        TitleLabel.Text = ((RadioButton)sender).Content.ToString();
        OverviewPage.Visibility = sender == Overview ? Visibility.Visible : Visibility.Collapsed;
        TrafficPage.Visibility = sender == Traffic ? Visibility.Visible : Visibility.Collapsed;
        HistoryPage.Visibility = sender == History ? Visibility.Visible : Visibility.Collapsed;
        FlowPage.Visibility = sender == Apps ? Visibility.Visible : Visibility.Collapsed;
        SitePage.Visibility = sender == Sites ? Visibility.Visible : Visibility.Collapsed;
        Notice.Visibility = RefreshButton.Visibility = sender == Sites ? Visibility.Collapsed : Visibility.Visible;
        IssuePage.Visibility = sender == Diagnostics ? Visibility.Visible : Visibility.Collapsed;
        PathPage.Visibility = sender == Settings ? Visibility.Visible : Visibility.Collapsed;
        if (previous != null && sender == previous.Source)
            RestoreRatePosition(sender == Traffic ? AllRates : Ranking, previous.AppName, previous.Offset);
    }
    void Diagnose(object sender, RoutedEventArgs e) => Diagnostics.IsChecked = true;
    void ShowSites(object sender, RoutedEventArgs e) => Sites.IsChecked = true;
    CancellationTokenSource? siteRun;
    void SiteKey(object sender, KeyEventArgs e)
    {
        if(e.Key!=Key.Enter || SiteName.IsDropDownOpen || siteRun!=null) return;
        e.Handled=true;
        RunSite(sender,e);
    }
    async void RunSite(object sender,RoutedEventArgs e) => await StartSite();
    internal async Task StartSite()
    {
        if(siteRun!=null) { siteRun.Cancel(); return; }
        SiteTarget[] targets;
        try { targets=SiteTarget.Targets(SiteName.Text); }
        catch(UriFormatException) { targets=[]; }
        if(targets.Length==0)
        {
            SiteStatus.Text="请输入公网域名或普通网页链接，不支持 IP、内网名称、账号和自定义端口。";
            return;
        }
        bool compare=ComparePaths.IsChecked==true;
        using var run=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(run.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(38));
        siteRun=run;
        SiteResults.ItemsSource=null;
        SiteScroll.ScrollToTop();
        SiteIntro.Visibility=Visibility.Collapsed;
        SiteName.IsEnabled=ComparePaths.IsEnabled=CopySite.IsEnabled=false;
        SiteBusy.IsIndeterminate=true;
        SiteBusy.Visibility=Visibility.Visible;
        ProbeButton.Content="取消";
        SiteStatus.Text=$"正在检查 {targets[0].Url.IdnHost} 等 {targets.Length} 个域名…";
        try
        {
            var partial=new Dictionary<SiteTarget,SiteResult>();
            var progress=new Progress<SiteResult>(row=>
            {
                if(siteRun!=run || deadline.IsCancellationRequested) return;
                partial[row.Target]=row;
                SiteResults.ItemsSource=targets.Where(partial.ContainsKey).Select(t=>partial[t]).ToArray();
                SiteStatus.Text=$"已完成 {partial.Values.Count(r=>!r.Pending)}/{targets.Length}  ·  正在核对网络路径…";
            });
            var rows=await Task.Run(()=>SiteProbe.Batch(targets,compare,deadline.Token,progress),deadline.Token);
            run.Token.ThrowIfCancellationRequested();
            ShowSiteResults(rows);
        }
        catch(OperationCanceledException)
        {
            SiteResults.ItemsSource=null;
            SiteStatus.Text=run.IsCancellationRequested ? "诊断已取消。" : "诊断超时，未取得完整结果，请稍后重试。";
        }
        catch(Exception) { SiteResults.ItemsSource=null; SiteStatus.Text="无法完成诊断，请检查 Windows 代理配置及网络接口。"; }
        finally
        {
            siteRun=null;
            SiteBusy.IsIndeterminate=false;
            SiteBusy.Visibility=Visibility.Collapsed;
            SiteName.IsEnabled=ComparePaths.IsEnabled=true;
            ProbeButton.Content="开始诊断";
            if(SiteResults.ItemsSource==null) SiteIntro.Visibility=Visibility.Visible;
        }
    }
    internal void ShowSiteResults(SiteResult[] rows)
    {
        var key=rows.OrderByDescending(r=>r.Verdict.Severity).First();
        int ok=rows.Count(r=>r.SystemHit.Responded);
        string title=key.Verdict.Severity>0?key.Verdict.Title:
            rows.Any(r=>r.Verdict.Kind=="路径差异")?"系统路径可用，部分直连失败":"当前均可连通";
        SiteStatus.Text=$"{title}    ·    {ok}/{rows.Length} 个域名有响应    ·    {DateTime.Now:HH:mm:ss}";
        SiteResults.ItemsSource=rows;
        SiteIntro.Visibility=Visibility.Collapsed;
        SiteScroll.ScrollToTop();
        CopySite.IsEnabled=true;
        CopySite.Content="复制摘要";
    }
    void CopySiteResult(object sender,RoutedEventArgs e)
    {
        if(SiteResults.ItemsSource is not SiteResult[] rows) return;
        try
        {
            Clipboard.SetText("FlyBox 网站诊断\n"+string.Join("\n",rows.Select(r=>r.Summary)));
            CopySite.Content="已复制";
        }
        catch { CopySite.Content="重试复制"; }
    }
    async void RefreshNow(object sender, RoutedEventArgs e) => await Task.WhenAll(Discover(), app.Monitor.Refresh());

    void ChangeBackground(object sender, RoutedEventArgs e)
    {
        app.SetBackground(BackgroundCheck.IsChecked==true);
    }
    internal void ShowOptions()
    {
        BackgroundCheck.IsChecked = app.Settings.BackgroundMonitor;
        BackgroundLabel.Text = app.Settings.BackgroundMonitor ? "后台每 10 秒采样" : "关闭窗口后暂停";
        SystemNote.Text = app.Monitor.SystemMeter.Message;
        Enhance.Content = app.Monitor.SystemMeter.Enabled ? "关闭全机统计" : "开启全机统计";
    }
    async void ToggleSystem(object sender, RoutedEventArgs e)
    {
        var meter = app.Monitor.SystemMeter;
        if (meter.Enabled) meter.Dispose();
        else await meter.Start();
    }
    void ShowLog()
    {
        var history = app.Monitor.History;
        if (LogList.ItemsSource is not Incident[] old || !old.SequenceEqual(history.Items))
            LogList.ItemsSource = history.Items.ToArray();
        LogEmpty.Text = history.SaveFailed ? "记录文件读写失败" : history.Items.Count == 0 ? "暂无持续异常" : "";
    }
    void ClearHistory(object sender, RoutedEventArgs e)
    {
        app.Monitor.History.Clear();
        ShowLog();
    }
    void SelectPath(object sender, SelectionChangedEventArgs e)
    {
        var row = FlowList.SelectedItem as Flow;
        PathDetail.Text = row?.PathText ?? "选择一条连接查看路径及判断依据";
        Evidence.Text = row?.Confidence ?? "";
    }
    void SeeRates(object sender, RoutedEventArgs e) => Traffic.IsChecked = true;
    internal static T? Descendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (Descendant<T>(child) is T nested) return nested;
        }
        return null;
    }
    static void RestoreRatePosition(ContentControl table, string? appName, double offset)
    {
        if (Descendant<ListBox>(table) is not { } list) return;
        if (appName != null)
            list.SelectedItem = list.Items.OfType<AppRate>().FirstOrDefault(a=>a.App == appName);
        Descendant<ScrollViewer>(list)?.ScrollToVerticalOffset(offset);
    }
    static void UpdateTable(ContentControl table, AppRate[] rows)
    {
        if (table.Content is AppRate[] current && current.SequenceEqual(rows)) return;
        var list = table.IsVisible ? Descendant<ListBox>(table) : null;
        var selected = (list?.SelectedItem as AppRate)?.App;
        var offset = list == null ? 0 : Descendant<ScrollViewer>(list)?.VerticalOffset ?? 0;
        table.Content = rows;
        if (list != null && (offset > 0 || selected != null))
            RestoreRatePosition(table, selected, offset);
    }
    void RateDetails(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.OriginalSource is not DependencyObject element ||
            ItemsControl.ContainerFromElement((ListBox)sender, element) is not ListBoxItem { Content: AppRate item }) return;
        e.Handled = true;
        OpenFlows(item);
    }
    void OpenFlows(AppRate item)
    {
        var source = Traffic.IsChecked == true ? Traffic : Overview;
        var table = source == Traffic ? AllRates : Ranking;
        visit = new(source, item.App, Descendant<ScrollViewer>(table)?.VerticalOffset ?? 0,
            Query.Text, Unknown.IsChecked == true, ExpandHosts.IsChecked == true);
        BackToRates.Content = $"←  返回{source.Content}";
        ScopedApp.Text = $"仅查看  ·  {item.App}";
        FlowNavigation.Visibility = Visibility.Visible;
        Unknown.IsChecked = true;
        Query.Clear();
        Apps.IsChecked = true;
        ApplyFilter();
        if (FlowList.Items.Count > 0) FlowList.SelectedIndex = 0;
        BackToRates.Focus();
    }
    void GoBack(object sender, RoutedEventArgs e)
    {
        if (visit != null) visit.Source.IsChecked = true;
    }
    void AllFlows(object sender, RoutedEventArgs e)
    {
        if (visit != null) LeaveAppView(true);
    }
    void LeaveAppView(bool showAll)
    {
        if (visit is not { } saved) return;
        visit = null;
        FlowNavigation.Visibility = Visibility.Collapsed;
        Unknown.IsChecked = saved.Unknown;
        ExpandHosts.IsChecked = saved.Hosts;
        Query.Text = showAll ? "" : saved.Query;
        FlowList.SelectedItem = null;
        ApplyFilter();
    }
    void ClearFlowQuery(object sender, RoutedEventArgs e)
    {
        Query.Clear();
        Query.Focus();
    }
    void SortChanged(object sender, SelectionChangedEventArgs e) => ShowRates();
    void RateFilter(object sender, RoutedEventArgs e) => ShowRates();
    void ShowRates()
    {
        if (sample == null) return;
        var rows = sample.Apps.Where(a=>a.App.Contains(AppSearch.Text.Trim(),StringComparison.OrdinalIgnoreCase));
        UpdateTable(AllRates, SortRates.SelectedIndex switch
        {
            1 => rows.OrderByDescending(r=>r.Speed.Down).ToArray(),
            2 => rows.OrderByDescending(r=>r.Speed.Up).ToArray(),
            3 => rows.OrderByDescending(r=>r.Sum.Total).ToArray(),
            _ => rows.ToArray()
        });
    }
    void PlotChanged(object sender, SizeChangedEventArgs e) => DrawTrend();
    void DrawTrend()
    {
        var points = sample?.Trend ?? [];
        WaitGraph.Visibility = points.Length < 2 ? Visibility.Visible : Visibility.Collapsed;
        long peak = points.Length == 0 ? 0 : points.Max(v=>Math.Max(v.Down,v.Up));
        Peak.Text = $"峰值  {Volume.Format(peak)}/s";
        PointCollection Line(Func<Volume,long> value) => new(points.Select((v,i) =>
            new Point(Plot.ActualWidth*i/Math.Max(1,points.Length-1),
                Math.Max(0,Plot.ActualHeight-6)*(1-value(v)/(double)Math.Max(1,peak))+3)));
        DownloadLine.Points = Line(v=>v.Down);
        UploadLine.Points = Line(v=>v.Up);
    }
    async void Updated(Sample? next)
    {
        if (lifetime.IsCancellationRequested) return;
        Present(next);
        if (showingInstall != installing || (detected == null && report?.Clients.Contains(VergeClient.Name) == true))
            await Discover();
    }
    internal void Present(Sample? next)
    {
        sample = next;
        DrawTrend();
        ShowLog();
        NetDown.Text = "↓  " + (next?.Rate?.Download ?? "—");
        NetUp.Text = "↑  " + (next?.Rate?.Upload ?? "—");
        NetScope.Text = $"以太网及 WLAN  ·  {next?.Adapters ?? 0} 个网关接口";
        if (next == null)
        {
            report = null;
            RankingTitle.Text = MeterSource.Text = "等待有效采样";
            ControllerName.Text = "代理控制接口";
            FlowList.ItemsSource = IssueList.ItemsSource = null;
            Ranking.Content = AllRates.Content = Array.Empty<AppRate>();
            Empty.Text = "本次读取失败，等待下一次刷新。";
            Mode.Text = Tun.Text = Proxy.Text = Totals.Text = Rates.Text = ClientList.Text = "未知";
            Stamp.Text = "读取失败";
            NoticeLabel.Text = "网络快照不可用，请稍后刷新。";
            Notice.SetResourceReference(Border.BackgroundProperty,"WarningSoftBrush");
            NoticeLabel.SetResourceReference(TextBlock.ForegroundProperty,"WarningBrush");
            return;
        }
        Display(next.Report);
        Stamp.Text = $"更新于 {next.At.LocalDateTime:HH:mm:ss}";
        MeterSource.Text = next.Enhanced ? "全机 · TCP / UDP" : next.Report.Api?.HasSessions == true ? next.Report.Api.ShortName + " 估算" : "仅端口识别";
        RankingTitle.Text = "应用速率排行    ·    " + MeterSource.Text;
        UpdateTable(Ranking, next.Apps.Where(a=>a.Measured || a.Route!="出口未确认").Take(8).ToArray());
        TrafficNote.Text = (next.Enhanced ? "全机统计排除本地回环。代理进程可能重复转发，请勿与网卡总量相加。" :
            "仅估算采样可见的代理流量，短连接可能漏计。可在“监测与设置”开启全机统计。") +
            "  — 表示未测得。本次累计从启动、恢复或切换来源后计算。";
        ShowRates();
    }

    static string Speed(double bytes) => bytes >= 1048576 ? $"{bytes / 1048576:0.0} MB/s" : $"{bytes / 1024:0.0} KB/s";
    internal void Display(NetworkReport data)
    {
        var api = data.Api;
        long now = Stopwatch.GetTimestamp();
        double seconds = Stopwatch.GetElapsedTime(last, now).TotalSeconds;
        Rates.Text = api is { HasSessions: true } && report?.Api is { HasSessions: true } before &&
            api.Name == before.Name && seconds > 0 && api.Download >= before.Download && api.Upload >= before.Upload ?
            $"{api.ShortName}   ↓ {Speed((api.Download - before.Download) / seconds)}    ↑ {Speed((api.Upload - before.Upload) / seconds)}" :
            api?.HasSessions == true ? $"{api.ShortName} · 正在采样速率" : "Windows 端口监测";
        last = now;
        bool same = report != null && report.Details.SequenceEqual(data.Details);
        report = data;
        Stamp.Text = $"更新于 {DateTime.Now:HH:mm:ss}";
        ControllerName.Text = api?.Name ?? "代理控制接口";
        Mode.Text = api == null ? "未接入" : $"已接入 · {api.Mode}";
        Tun.Text = api?.TunKnown != true ? "状态未知" : !api.Tun ? "未开启" :
            api.Device.Length == 0 ? "已开启" : $"已开启  ·  {api.Device}";
        Tun.ToolTip = Tun.Text;
        Proxy.Text = data.SystemProxy;
        Proxy.ToolTip = Proxy.Text;
        bool warn = data.Warnings > 0;
        NoticeLabel.Text = warn ? $"{data.Warnings} 项需关注    ·    {data.Issues[0].Title}" :
            api?.HasSessions == true ? "当前未发现明确的代理冲突" : "仅部分数据可用    ·    无法确认所有应用出口";
        Notice.SetResourceReference(Border.BackgroundProperty,warn?"WarningSoftBrush":"AccentSoftBrush");
        NoticeLabel.SetResourceReference(TextBlock.ForegroundProperty,warn?"WarningBrush":"AccentInkBrush");
        ClientList.Text = data.Clients.Length > 0 ? "运行中    " + string.Join("   /   ", data.Clients) : "未识别到常见代理客户端";
        Finding[] findings = data.Issues.Length > 0 ? data.Issues :
            [new("正常", "未发现明显冲突", "当前检测范围内没有异常。")];
        if (IssueList.ItemsSource is not Finding[] old || !old.SequenceEqual(findings)) IssueList.ItemsSource = findings;
        if (!same) ApplyFilter(true);
    }
    void Filter(object sender, RoutedEventArgs e) => ApplyFilter();
    void ApplyFilter(bool preserveScroll = false)
    {
        Hint.Visibility = Query.Text.Length > 0 ? Visibility.Hidden : Visibility.Visible;
        ClearQuery.Visibility = Query.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (report == null) return;
        var query = Query.Text.Trim();
        bool details = ExpandHosts.IsChecked == true;
        AppHeader.Text = details ? "应用 / 域名" : "应用";
        var rows = (details ? report.Details : report.Flows).Where(f => (f.Known || Unknown.IsChecked == true) &&
            (visit == null || f.App.Equals(visit.AppName, StringComparison.OrdinalIgnoreCase)) &&
            $"{f.Label} {f.Entry} {f.Chain} {f.Evidence}".Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        Totals.Text = $"{rows.Where(r => r.App is not ("进程未知" or "内核内部")).Select(r => r.App).Distinct(StringComparer.OrdinalIgnoreCase).Count()} 个应用   ·   {rows.Sum(r => r.Count)} 条连接";
        var scroll = Descendant<ScrollViewer>(FlowList);
        double offset = preserveScroll ? scroll?.VerticalOffset ?? 0 : 0;
        var previous = FlowList.SelectedItem as Flow;
        FlowList.ItemsSource = rows;
        if (previous != null) FlowList.SelectedItem = rows.FirstOrDefault(r=> r with { Count = previous.Count } == previous);
        scroll?.ScrollToVerticalOffset(offset);
        Empty.Text = rows.Length > 0 ? "" : query.Length > 0 ? "未找到匹配项" :
            visit != null ? "该应用暂无活动连接，可返回列表或查看全部流向。" : "暂无可识别的连接，请打开应用并发起访问。";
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
