using FlyBox.Parsers;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FlyBox;

public partial class MediaWindow : Window
{
    readonly App app;
    void OpenPreferences(object sender,RoutedEventArgs e) => app.ShowPreferences();
    readonly MediaEngine engine;
    readonly MediaOptions options;
    readonly ObservableCollection<MediaItem> items=[];
    readonly CancellationTokenSource lifetime=new();
    readonly SemaphoreSlim slots=new(2);
    readonly List<Job> jobs=[];
    readonly List<string> diagnostics=[];
    readonly List<Saved> saved=[];
    CancellationTokenSource? parsing;
    readonly Queue<(Uri[] Links,bool Quick)> pendingLinks=new();
    bool updating;
    internal bool BlocksRestart=>updating || parsing!=null || pendingLinks.Count>0 || jobs.Any(j=>!j.Ended || !j.Running.IsCompleted);
    string HistoryFile => Path.Combine(app.Root,"media-history.json");
    sealed record Saved(string Id,string File,string Label,DateTime Time);
    sealed class Job(MediaRequest request,MediaEngine engine)
    {
        public readonly MediaRequest Request=request;
        public readonly MediaDownload Worker=new(engine,request);
        public readonly TextBlock Status=new() { TextWrapping=TextWrapping.Wrap };
        public readonly ProgressBar Bar=new() { Height=5,Margin=new Thickness(0,8,0,1),BorderThickness=new Thickness(0) };
        public readonly Button Action=new() { Content="暂停" };
        public readonly Button Cancel=new() { Content="取消",Margin=new Thickness(8,0,0,0) };
        public CancellationTokenSource? Stop;
        public Task Running=Task.CompletedTask;
        public bool Pausing,Ended;
        public string? File;
    }

    internal MediaWindow(App owner,MediaEngine? tools=null)
    {
        app=owner;
        options=app.Settings.Media;
        engine=tools??new(app.Root,options);
        InitializeComponent();
        PreviewKeyDown+=(_,e)=>
        {
            if(e.Key==Key.Escape && Platforms.IsVisible) { ClosePlatforms(this,e); e.Handled=true; }
        };
        PromptForLinks.IsChecked=app.ListeningForLinks;
        DataObject.AddPastingHandler(Input,(_,_)=>app.DismissLinkPrompt());
        Home.IsChecked=true;
        Route.SelectedIndex=options.Route;
        Port.Text=options.Port.ToString();
        Results.ItemsSource=items;
        try { saved.AddRange((JsonSerializer.Deserialize<List<Saved>>(File.ReadAllText(HistoryFile))??[]).Where(s=>s!=null && !string.IsNullOrWhiteSpace(s.File)).Take(200)); }
        catch(Exception e) when(e is IOException or JsonException or UnauthorizedAccessException) { }
        RefreshTools();
        RefreshQueue();
        Closing+=(_,e)=>{ if(!lifetime.IsCancellationRequested) { e.Cancel=true; Hide(); } };
    }

    internal void Reveal()
    {
        RefreshTools();
        Show();
        if(WindowState==WindowState.Minimized) WindowState=WindowState.Normal;
        Activate();
        Desktop.SetForegroundWindow(this.Handle());
    }

    internal void Terminate()
    {
        pendingLinks.Clear();
        lifetime.Cancel();
        foreach(var job in jobs) if(job.Stop==null) job.Worker.Clean();
    }

    internal async Task StopTasks()
    {
        Terminate();
        await Task.WhenAll(jobs.Select(j=>j.Running));
    }

    internal void RefreshTools()
    {
        var status=Components.Check(engine);
        bool cookiesActive=options.UseCookies && CookieStore.ValidFile(options.CookieFile);
        Tools.Text=$"yt-dlp   {(status.HasYtDlp?status.YtDlpVersion:"未安装")}\nFFmpeg   {(status.HasFFmpeg?"可用":"未安装")}"+(cookiesActive?"\nCookie   已启用":"");
        EngineInfo.Text=$"yt-dlp   {(status.HasYtDlp?status.YtDlpVersion:"未安装")}       ·       FFmpeg   {(status.HasFFmpeg?"可用":"未安装")}";
        Location.Text=options.Folder;
        RollbackButton.IsEnabled=engine.CanRollback;
        bool missing=!status.Ready;
        ComponentBanner.Visibility=missing?Visibility.Visible:Visibility.Collapsed;
        InstallMissingButton.Visibility=missing?Visibility.Visible:Visibility.Collapsed;
        if(missing) ComponentBannerText.Text=$"缺少必需组件：{string.Join("、",status.Missing)}，安装后即可正常解析和导出媒体。";
        RefreshCookies();
    }
    void RefreshCookies()
    {
        bool hasFile=CookieStore.ValidFile(options.CookieFile);
        if(!hasFile && options.UseCookies) options.UseCookies=false;
        UseCookiesCheck.IsChecked=options.UseCookies && hasFile;
        CookieInfo.Text=hasFile ? CookieStore.Describe(options.CookieFile) : "未导入 Cookie，当前以游客模式解析公开作品。";
        ClearCookiesButton.IsEnabled=hasFile;
    }

    void Navigate(object sender,RoutedEventArgs e)
    {
        if(OptionsPage==null) return;
        Platforms.Visibility=Visibility.Collapsed;
        ParsePage.Visibility=sender==Home ? Visibility.Visible : Visibility.Collapsed;
        QueuePage.Visibility=sender==Queue ? Visibility.Visible : Visibility.Collapsed;
        HistoryPage.Visibility=sender==History ? Visibility.Visible : Visibility.Collapsed;
        OptionsPage.Visibility=sender==Settings ? Visibility.Visible : Visibility.Collapsed;
        Heading.Text=sender==Queue?"下载队列":((RadioButton)sender).Content.ToString();
        if(sender==History) RefreshHistory();
        if(sender==Settings) RefreshTools();
    }

    void TogglePrompts(object sender,RoutedEventArgs e)
    {
        bool enabled=PromptForLinks.IsChecked==true;
        if(app.SetLinkPrompts(enabled))
            Status.Text=enabled?"已开启复制链接提示。":"已停止监听剪贴板，仍可手动粘贴。";
        else
        {
            PromptForLinks.IsChecked=app.ListeningForLinks;
            Status.Text="无法启动剪贴板提示，请稍后重试。";
        }
    }

    void Paste(object sender,RoutedEventArgs e)
    {
        app.DismissLinkPrompt();
        try
        {
            string text=Clipboard.GetText();
            if(text.Length>Input.MaxLength) { Status.Text="剪贴板内容过长，请分批粘贴。"; return; }
            Input.Text=text;
            Input.Focus();
        }
        catch { Status.Text="剪贴板正忙，请直接按 Ctrl + V。"; }
    }

    void Clear(object sender,RoutedEventArgs e)
    {
        if(parsing!=null) { parsing.Cancel(); return; }
        Input.Clear();
        items.Clear();
        EmptyTitle.Text="等待解析";
        EmptyHint.Text="确认作品和画质后再下载，也可以逐张选择图片。";
        UpdateResults();
        Status.Text="已清空输入和解析结果。";
    }

    void InputKey(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.Enter && Keyboard.Modifiers==ModifierKeys.Control) { e.Handled=true; Parse(sender,e); }
    }

    void UpdateResults()
    {
        Empty.Visibility=items.Count>0 ? Visibility.Collapsed : Visibility.Visible;
        int selected=items.Count(i=>i.Selected);
        DownloadButton.IsEnabled=selected>0 && !updating;
        DownloadButton.Content=selected>0 ? $"下载所选 ({selected})" : "下载所选";
        ResultHeading.Text=items.Count>0?$"解析结果   ·   {items.Count} 项":"解析结果";
    }
    void SelectionChanged(object sender,RoutedEventArgs e) => UpdateResults();
    internal void Append(IEnumerable<MediaItem> results)
    {
        foreach(var item in results) items.Add(item);
        UpdateResults();
    }

    void Report(Uri url,string phase,string detail)
    {
        string site=MediaLinks.Site(url);
        if(site==url.IdnHost || MediaLinks.PrivateSite(url)) site="其他";
        diagnostics.Add($"{site} / {phase} / {detail}");
        if(diagnostics.Count>40) diagnostics.RemoveAt(0);
    }

    void ShowPlatforms(object sender,RoutedEventArgs e) => Platforms.Visibility=Visibility.Visible;
    void ClosePlatforms(object sender,RoutedEventArgs e) => Platforms.Visibility=Visibility.Collapsed;
    void PlatformBackdrop(object sender,MouseButtonEventArgs e)
    {
        if(e.OriginalSource==Platforms) ClosePlatforms(sender,e);
    }

    async void Parse(object sender,RoutedEventArgs e)
    {
        app.DismissLinkPrompt();
        if(parsing!=null) { parsing.Cancel(); return; }
        if(updating) { Status.Text="请等待引擎更新完成。"; return; }
        var urls=MediaLinks.Extract(Input.Text);
        if(urls.Length is 0 or >20) { Status.Text="请粘贴 1 至 20 条有效的 HTTP 或 HTTPS 分享链接。"; return; }
        await ParseLinks(urls,false,false);
        ProcessPending();
    }

    internal void AcceptLinks(Uri[] links,bool quick)
    {
        Platforms.Visibility=Visibility.Collapsed;
        if(lifetime.IsCancellationRequested || links.Length is 0 or >20) return;
        pendingLinks.Enqueue((links,quick && links.Length==1));
        if(updating || parsing!=null) Status.Text="已接收链接，当前操作结束后继续解析。";
        ProcessPending();
    }

    async void ProcessPending()
    {
        while(!updating && parsing==null && !lifetime.IsCancellationRequested && pendingLinks.TryDequeue(out var next))
            await ParseLinks(next.Links,true,next.Quick);
    }

    internal async Task ParseLinks(Uri[] urls,bool fromClipboard,bool quick)
    {
        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        parsing=cancel;
        Status.ToolTip=null;
        ParseButton.Content="停止解析";
        EmptyTitle.Text="正在解析链接…";
        EmptyHint.Text="正在获取作品信息，请稍候（点击「停止解析」可取消）。";
        items.Clear();
        UpdateResults();
        if(fromClipboard)
        {
            Input.Text=string.Join(Environment.NewLine,urls.Select(u=>u.AbsoluteUri));
            if(!quick) Home.IsChecked=true;
        }
        List<MediaItem> received=[];
        var seen=new HashSet<string>(StringComparer.Ordinal);
        var errors=new List<string>();
        int index=0;
        try
        {
            foreach(var url in urls)
            {
                if(cancel.IsCancellationRequested) break;
                var site=MediaLinks.Site(url);
                Status.Text=$"正在解析 {++index} / {urls.Length}   ·   {site}";
                EmptyHint.Text=$"正在获取 {site} 作品信息（{index} / {urls.Length}）…";
                try
                {
                    var result=await Task.Run(()=>engine.Resolve(url,cancel.Token));
                    if(cancel.IsCancellationRequested) break;
                    var unique=result.Where(item=>seen.Add(item.Identity)).ToArray();
                    received.AddRange(unique);
                    Append(unique);
                    Report(url,"解析",result.First().Source+" 成功");
                }
                catch(Exception ex)
                {
                    if(cancel.IsCancellationRequested) break;
                    var error=MediaEngine.Describe(ex);
                    Report(url,"解析",error);
                    errors.Add($"第 {index} 条 · {site}   {error}");
                }
            }
            if(errors.Count>0 && received.Count==0)
            {
                EmptyTitle.Text="解析失败";
                EmptyHint.Text=errors[0];
            }
            else
            {
                EmptyTitle.Text="等待解析";
                EmptyHint.Text="确认作品和画质后再下载，也可以逐张选择图片。";
            }
            Status.Text=(cancel.IsCancellationRequested?"已停止。":"")+$"共 {received.Count} 项，失败 {errors.Count} 条。"+(errors.Count>0?" "+errors[0]:"");
            Status.ToolTip=errors.Count>0 ? string.Join("\n",errors) : null;
            if(!fromClipboard || cancel.IsCancellationRequested || received.Count==0) return;
            if(quick && received.Count==1 && urls.Length==1 && engine.FFmpeg!=null)
            {
                EnqueueItems(received,ExportKind.Video,0);
                return;
            }
            Home.IsChecked=true;
            Results.ScrollIntoView(received[0]);
            if(quick && received.Count>1) Status.Text=$"此链接含 {received.Count} 项，请确认选择后下载。";
            else if(engine.FFmpeg==null) Status.Text="已解析，请先点击上方「一键安装」补齐 FFmpeg。";
        }
        finally
        {
            parsing=null;
            ParseButton.Content="开始解析";
            if(items.Count==0 && EmptyTitle.Text=="正在解析链接…")
            {
                EmptyTitle.Text="等待解析";
                EmptyHint.Text="确认作品和画质后再下载，也可以逐张选择图片。";
            }
        }
    }

    void SelectAll(object sender,RoutedEventArgs e)
    {
        var check=items.Any(i=>!i.Selected);
        foreach(var i in items) i.Selected=check;
        Results.Items.Refresh();
        UpdateResults();
    }

    void Enqueue(object sender,RoutedEventArgs e)
        => EnqueueItems(items.Where(i=>i.Selected),(ExportKind)Format.SelectedIndex,Quality.SelectedIndex);

    void EnqueueItems(IEnumerable<MediaItem> selected,ExportKind format,int quality)
    {
        if(updating || lifetime.IsCancellationRequested) return;
        var list=selected.ToArray();
        if(list.Length==0) { Status.Text="请先勾选要下载的项目。"; return; }
        if(engine.FFmpeg==null)
        {
            RefreshTools();
            Status.Text="缺少 FFmpeg，请先点击上方「一键安装」补齐组件。";
            return;
        }
        int added=0,resumed=0,inQueue=0,skipped=0,duplicates=0;
        foreach(var item in list)
        {
            var kind=format;
            if(item.Photo && kind==ExportKind.Video) kind=ExportKind.Photo;
            if((item.Photo && kind is ExportKind.Audio or ExportKind.Gif) || kind==ExportKind.Cover && item.Cover==null)
            { skipped++; continue; }
            int height=kind==ExportKind.Video ? quality switch {1=>1080,2=>720,_=>0} : 0;
            var request=new MediaRequest(item,kind,height,options.Folder);
            if(jobs.FirstOrDefault(j=>!j.Ended && j.Request.Id==request.Id) is { } existing)
            {
                if(existing.Stop==null) { Start(existing); resumed++; }
                else inQueue++;
                continue;
            }
            if(saved.Any(s=>s.Id==request.Id && Path.GetDirectoryName(s.File)==options.Folder && File.Exists(s.File)))
            { duplicates++; continue; }
            var job=new Job(request,engine);
            jobs.Add(job);
            job.Action.Click+=(_,_)=>
            {
                if(job.File!=null) RevealFile(job.File);
                else if(job.Stop==null) Start(job);
                else { job.Pausing=true; Cancel(job); }
            };
            job.Cancel.Click+=(_,_)=>{ job.Pausing=false; Cancel(job); };
            Start(job);
            added++;
        }
        RefreshQueue();
        if(added>0 || resumed>0 || inQueue>0)
        {
            Queue.IsChecked=true;
            List<string> parts=[];
            if(added>0) parts.Add($"加入队列 {added} 项");
            if(resumed>0) parts.Add($"继续/重试 {resumed} 项");
            if(inQueue>0) parts.Add($"已在队列中 {inQueue} 项");
            if(duplicates>0) parts.Add($"已下载跳过 {duplicates} 项");
            if(skipped>0) parts.Add($"格式不适用 {skipped} 项");
            Status.Text=string.Join("，",parts)+"。";
        }
        else if(duplicates>0)
        {
            History.IsChecked=true;
            RefreshHistory();
            Status.Text=$"所选 {duplicates} 项已下载过，已为你打开下载历史（可直接定位文件，或更换格式/画质重新下载）。";
        }
        else if(skipped>0)
        {
            Status.Text="所选格式不适用于当前作品（例如图片不能导出 MP3/GIF，或作品没有封面），请更换导出格式。";
        }
    }

    void Cancel(Job job)
    {
        if(job.Stop!=null)
        {
            job.Action.IsEnabled=job.Cancel.IsEnabled=false;
            job.Stop.Cancel();
        }
        else EndCancelled(job);
    }

    void EndCancelled(Job job)
    {
        job.Ended=true;
        job.Worker.Clean();
        job.Status.Text="已取消";
        job.Action.Visibility=job.Cancel.Visibility=Visibility.Collapsed;
        QueueLabel();
    }

    void Start(Job job)
    {
        if(updating || lifetime.IsCancellationRequested) { Status.Text="请等待引擎更新完成。"; return; }
        job.Pausing=job.Ended=false;
        job.Action.Content="暂停";
        job.Cancel.Visibility=Visibility.Visible;
        job.Status.Text="等待下载";
        job.Bar.Value=0;
        job.Stop=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        job.Running=RunJob(job,job.Stop);
        QueueLabel();
    }

    async Task RunJob(Job job,CancellationTokenSource stop)
    {
        var ct=stop.Token;
        var request=job.Request;
        try
        {
            await slots.WaitAsync(ct);
            try
            {
                job.Status.Text="正在连接";
                var progress=new Progress<MediaProgress>(p=>{
                    if(job.Stop==stop && !ct.IsCancellationRequested) { job.Status.Text=p.Message; job.Bar.Value=p.Percent; }
                });
                job.File=await Task.Run(()=>job.Worker.Save(progress,ct));
            }
            finally { slots.Release(); }
            job.Ended=true;
            job.Status.Text="下载完成   ·   "+request.Label;
            job.Bar.Value=100;
            job.Action.Content="定位文件";
            job.Cancel.Visibility=Visibility.Collapsed;
            saved.Insert(0,new(request.Id,job.File,request.Label,DateTime.Now));
            if(saved.Count>200) saved.RemoveRange(200,saved.Count-200);
            SaveHistory();
            Report(request.Item.Page,"下载",request.Label+" 成功");
        }
        catch(Exception ex)
        {
            if(ct.IsCancellationRequested)
            {
                if(job.Pausing && !lifetime.IsCancellationRequested)
                { job.Status.Text="已暂停"; job.Action.Content="继续"; }
                else EndCancelled(job);
            }
            else
            {
                var error=MediaEngine.Describe(ex);
                job.Status.Text=error;
                job.Action.Content="重试";
                Report(request.Item.Page,"下载",error);
                job.Worker.Clean();
            }
        }
        finally
        {
            if(job.Ended) job.Worker.Clean();
            job.Action.IsEnabled=job.Cancel.IsEnabled=true;
            job.Stop=null;
            stop.Dispose();
            QueueLabel();
            if(!IsVisible && !lifetime.IsCancellationRequested && jobs.All(j=>j.Stop==null))
                app.Notify(jobs.All(j=>j.Ended)?"媒体队列已处理完毕，请在下载历史查看成品。":"媒体队列有暂停或失败的任务，请在「媒体下载」查看。");
        }
    }

    static Border Row(string title,FrameworkElement detail,params Button[] actions)
    {
        var panel=new DockPanel();
        var buttons=new StackPanel { Orientation=Orientation.Horizontal, VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(12,0,0,0) };
        foreach(var b in actions) buttons.Children.Add(b);
        DockPanel.SetDock(buttons,Dock.Right);
        panel.Children.Add(buttons);
        var left=new StackPanel();
        left.Children.Add(new TextBlock { Text=title, TextTrimming=TextTrimming.CharacterEllipsis, MaxHeight=22,
            FontWeight=FontWeights.SemiBold, FontSize=14, Margin=new Thickness(0,0,0,5) });
        left.Children.Add(detail);
        panel.Children.Add(left);
        if(detail is TextBlock caption) caption.SetResourceReference(TextBlock.ForegroundProperty,"MutedBrush");
        var row=new Border { Child=panel, BorderThickness=new Thickness(0,0,0,1), Padding=new Thickness(0,14,6,14) };
        row.SetResourceReference(Border.BorderBrushProperty,"OutlineBrush");
        return row;
    }
    void QueueLabel()
    {
        var n=jobs.Count(j=>!j.Ended);
        Queue.Content=n==0?"下载队列":$"下载队列   {n}";
    }
    void RefreshQueue()
    {
        // Detach reusable controls before rebuilding rows.
        foreach(var job in jobs)
            foreach(FrameworkElement c in new FrameworkElement[]{job.Status,job.Bar,job.Action,job.Cancel})
                if(c.Parent is Panel panel) panel.Children.Remove(c);
        Rows.Children.Clear();
        if(jobs.Count==0) Rows.Children.Add(new TextBlock { Text="暂无任务，先到「解析下载」添加作品。", Margin=new Thickness(0,24,0,0) });
        foreach(var job in jobs)
        {
            var detail=new StackPanel();
            job.Status.SetResourceReference(TextBlock.ForegroundProperty,"MutedBrush");
            job.Bar.SetResourceReference(ProgressBar.ForegroundProperty,"AccentBrush");
            detail.Children.Add(job.Status);
            detail.Children.Add(job.Bar);
            Rows.Children.Add(Row(job.Request.Label+"   ·   "+job.Request.Item.TitleText,detail,job.Action,job.Cancel));
        }
        QueueLabel();
    }

    void ClearQueue(object sender,RoutedEventArgs e) { jobs.RemoveAll(j=>j.Ended); RefreshQueue(); }
    void ClearHistory(object sender,RoutedEventArgs e) { saved.Clear(); SaveHistory(); }
    void SaveHistory()
    {
        try
        {
            File.WriteAllText(HistoryFile+".tmp",JsonSerializer.Serialize(saved));
            File.Move(HistoryFile+".tmp",HistoryFile,true);
        }
        catch { Status.Text="历史记录保存失败，请检查目录权限。"; }
        if(History.IsChecked==true) RefreshHistory();
    }
    void RefreshHistory()
    {
        Past.Children.Clear();
        if(saved.Count==0) Past.Children.Add(new TextBlock { Text="还没有下载记录。", Margin=new Thickness(0,24,0,0) });
        foreach(var s in saved)
        {
            var open=new Button { Content="定位文件" };
            open.Click+=(_,_)=>RevealFile(s.File);
            Past.Children.Add(Row(Path.GetFileName(s.File),new TextBlock {
                Text=$"{s.Time:yyyy-MM-dd HH:mm}   ·   {s.Label}",ToolTip=s.File },open));
        }
    }

    void RevealFile(string path)
    {
        try
        {
            if(!File.Exists(path)) { Status.Text="文件已移动或删除。"; return; }
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe"))
                { UseShellExecute=false,ArgumentList={ "/select,",path } });
        }
        catch { Status.Text="无法打开文件所在位置。"; }
    }

    void ChangeFolder(object sender,RoutedEventArgs e)
    {
        var picker=new Microsoft.Win32.OpenFolderDialog { Title="选择媒体保存目录" };
        if(picker.ShowDialog(this)==true) { Location.Text=options.Folder=picker.FolderName; app.Save(); }
    }
    void OpenFolder(object sender,RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(options.Folder);
            Process.Start(new ProcessStartInfo(options.Folder) { UseShellExecute=true });
        }
        catch { Status.Text="保存位置不可用，请在设置中更换目录。"; }
    }

    void SaveRoute(object sender,RoutedEventArgs e)
    {
        if(!int.TryParse(Port.Text,out int port) || port is <1 or >65535) { Status.Text="端口范围为 1 至 65535。"; return; }
        options.Route=Route.SelectedIndex;
        options.Port=port;
        app.Save();
        Status.Text="网络设置已保存。";
    }
    void ToggleCookies(object sender,RoutedEventArgs e)
    {
        bool enabled=UseCookiesCheck.IsChecked==true;
        if(enabled && !CookieStore.ValidFile(options.CookieFile))
        {
            UseCookiesCheck.IsChecked=false;
            Status.Text="请先点击「从剪贴板导入」或「选择 cookies.txt」。";
            return;
        }
        options.UseCookies=enabled;
        app.Save();
        RefreshTools();
        Status.Text=enabled?"已启用本机 Cookie，后续解析和下载将自动携带。":"已关闭 Cookie，恢复游客模式。";
    }
    void ImportCookiesClipboard(object sender,RoutedEventArgs e)
    {
        string text;
        try { text=Clipboard.GetText(); }
        catch { Status.Text="剪贴板正忙，请重试。"; return; }
        var (ok,message,_)=CookieStore.ImportText(app.Root,text);
        if(!ok) { Status.Text=message; return; }
        options.CookieFile=CookieStore.FilePath(app.Root);
        options.UseCookies=true;
        app.Save();
        RefreshTools();
        Status.Text=message+" 已自动启用。";
    }
    void ImportCookiesFile(object sender,RoutedEventArgs e)
    {
        var picker=new Microsoft.Win32.OpenFileDialog
        {
            Title="选择 cookies.txt 文件",
            Filter="Cookie 文件 (*.txt)|*.txt|所有文件 (*.*)|*.*"
        };
        if(picker.ShowDialog(this)!=true) return;
        try
        {
            var (ok,message,_)=CookieStore.ImportFile(app.Root,picker.FileName);
            if(!ok) { Status.Text=message; return; }
            options.CookieFile=CookieStore.FilePath(app.Root);
            options.UseCookies=true;
            app.Save();
            RefreshTools();
            Status.Text=message+" 已自动启用。";
        }
        catch { Status.Text="无法读取所选 Cookie 文件，请检查权限或文件格式。"; }
    }
    void ClearCookies(object sender,RoutedEventArgs e)
    {
        CookieStore.Clear(app.Root,options.CookieFile);
        options.CookieFile=null;
        options.UseCookies=false;
        app.Save();
        RefreshTools();
        Status.Text="已清空本地 Cookie 并恢复游客模式。";
    }

    bool CanUpdate()
    {
        if(parsing==null && jobs.All(j=>j.Stop==null) && !updating) return true;
        Status.Text="请先停止解析并暂停正在下载的任务。";
        return false;
    }
    async void Install(object sender,RoutedEventArgs e)
    {
        if(!CanUpdate()) return;
        updating=true;
        EngineActions.IsEnabled=InstallMissingBannerButton.IsEnabled=false;
        Status.Text="正在获取官方发布信息并校验引擎…";
        bool nightly=((Button)sender).Tag as string=="nightly";
        try { Status.Text=await Task.Run(()=>engine.Update(nightly,lifetime.Token)); }
        catch(Exception ex) { Status.Text=MediaEngine.Describe(ex); }
        finally { updating=false; EngineActions.IsEnabled=InstallMissingBannerButton.IsEnabled=true; RefreshTools(); app.RefreshComponentStatus(); UpdateResults(); ProcessPending(); }
    }
    async void InstallMissing(object sender,RoutedEventArgs e)
    {
        if(!CanUpdate()) return;
        updating=true;
        EngineActions.IsEnabled=InstallMissingBannerButton.IsEnabled=false;
        var progress=new Progress<string>(msg=>Status.Text=msg);
        try
        {
            var (_,message)=await Components.InstallMissing(engine,progress,lifetime.Token);
            Status.Text=message;
        }
        catch(Exception ex) { Status.Text=MediaEngine.Describe(ex); }
        finally { updating=false; EngineActions.IsEnabled=InstallMissingBannerButton.IsEnabled=true; RefreshTools(); app.RefreshComponentStatus(); UpdateResults(); ProcessPending(); }
    }
    void RecheckComponents(object sender,RoutedEventArgs e)
    {
        RefreshTools();
        var status=Components.Check(engine);
        Status.Text="组件检测完成："+status.MissingText+"。";
    }
    void Rollback(object sender,RoutedEventArgs e)
    {
        if(!CanUpdate()) return;
        try { engine.Rollback(); Status.Text="已恢复上一版引擎。"; RefreshTools(); }
        catch { Status.Text="无法回退，请检查旧版本文件或安装稳定版。"; }
    }
    void Diagnostics(object sender,RoutedEventArgs e)
    {
        try { Clipboard.SetText(Tools.Text+"\n"+string.Join("\n",diagnostics)); Status.Text="已复制本次诊断摘要。"; }
        catch { Status.Text="剪贴板正忙，请稍后重试。"; }
    }
}
