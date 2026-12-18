using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using static FlyBox.ReleasePackage;

namespace FlyBox;

internal sealed record ReleaseInfo(string Product,string Version,long Size,string Digest)
{
    internal const string Releases="https://github.com/zhaowumu/FlyBox/releases";
    public bool Newer=>System.Version.Parse(Version)>System.Version.Parse(Installed);
    public static ReleaseInfo Parse(byte[] data)
    {
        var info=JsonSerializer.Deserialize<ReleaseInfo>(data)??throw new UpdateError("缺少版本信息。");
        Require(info.Product=="FlyBox-win-x64" && ValidVersion(info.Version) && info.Size is >0 and <=MaxZip &&
            Regex.IsMatch(info.Digest,@"\Asha256:[a-fA-F0-9]{64}\z"),"发布信息无效。");
        return info;
    }
    internal static bool Trusted(Uri uri)=>uri.Scheme=="https" && uri.IsDefaultPort && uri.UserInfo=="" &&
        uri.IdnHost is "github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com";

    static async Task<byte[]> Fetch(string path,long limit,CancellationToken token,Action<int>? progress=null)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(progress==null?25:240));
        var ct=deadline.Token;
        using var client=new HttpClient(new HttpClientHandler {AllowAutoRedirect=false,UseCookies=false}) {Timeout=Timeout.InfiniteTimeSpan};
        client.DefaultRequestHeaders.UserAgent.ParseAdd("FlyBox/"+Installed);
        var url=new Uri(Releases+path);
        for(int i=0;i<6;i++)
        {
            Require(Trusted(url),"更新地址不受信任。");
            using var response=await client.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,ct);
            if((int)response.StatusCode is >=300 and <400 && response.Headers.Location is Uri redirect)
            {
                url=new Uri(url,redirect);
                continue;
            }
            if(response.StatusCode==HttpStatusCode.NotFound) throw new UpdateError("暂未找到正式版，请稍后再试。");
            response.EnsureSuccessStatusCode();
            Require((response.Content.Headers.ContentLength??0)<=limit);
            await using var source=await response.Content.ReadAsStreamAsync(ct);
            using var output=new MemoryStream();
            byte[] buffer=new byte[65536];
            int last=0;
            while(true)
            {
                int n=await source.ReadAsync(buffer,ct);
                if(n==0) break;
                Require(output.Length+n<=limit);
                output.Write(buffer,0,n);
                int percent=(int)(100*output.Length/limit);
                if(percent>last) { progress?.Invoke(percent); last=percent; }
            }
            return output.ToArray();
        }
        throw new UpdateError("更新地址跳转过多。");
    }
    public static async Task<ReleaseInfo> Latest(CancellationToken ct)=>
        Parse(Authenticate(await Fetch("/latest/download/FlyBox-release.json",65535,ct)));
    public async Task FetchPackage(string stage,Action<int> progress,CancellationToken token)
    {
        var data=await Fetch("/download/v"+Version+"/"+Asset,Size,token,progress);
        Require(data.LongLength==Size);
        await Task.Run(()=>Unpack(data,Digest,Version,stage),token);
    }
    public async Task Stage(Action<int> progress,CancellationToken token)
    {
        Require(Newer);
        var work=Folder(Work(Home));
        var stage=Path.Combine(work,"stage-"+Guid.NewGuid().ToString("N"));
        var pending=Path.Combine(work,"pending");
        try
        {
            await FetchPackage(stage,progress,token);
            token.ThrowIfCancellationRequested();
            RemoveStage(pending);
            Directory.Move(stage,pending);
        }
        finally { RemoveStage(stage); }
    }
}

internal sealed class UpdateOptions
{
    public bool Check {get;set;}=true;
    public bool Download {get;set;}=true;
    public bool Install {get;set;}=true;
    public DateTimeOffset? LastCheck {get;set;}
}

internal sealed class AppUpdates(App app) : IDisposable
{
    readonly DispatcherTimer timer=new() {Interval=TimeSpan.FromSeconds(30)};
    readonly CancellationTokenSource lifetime=new();
    readonly UpdateState state=UpdateState.Read(Home);
    UpdateOptions Options=>app.Settings.Updates;
    DateTimeOffset retry;
    ReleaseInfo? latest;
    bool staged;
    public bool Staged=>staged;
    public bool Busy {get;private set;}
    public string Status {get;private set;}="";
    public string Previous=>UpdateInstaller.HasBackup(state.Previous)?state.Previous:"";
    string pendingVersion="";
    public string Available=>latest?.Version??pendingVersion;
    public string ActionLabel=>staged?"重启并安装":latest!=null?"下载更新":"检查更新";
    public event Action? Changed;
    internal static bool CanResume(string? version,string blocked)=>ValidVersion(version) && version!=blocked &&
        System.Version.Parse(version!)>System.Version.Parse(Installed);
    void Report(string message) { Status=message; Changed?.Invoke(); }
    public void Start()
    {
        Report(state.Result);
        try
        {
            var pending=Path.Combine(Work(Home),"pending");
            var manifest=Path.Combine(pending,"FlyBox.update.json");
            Plain(Work(Home)); Plain(pending); Plain(manifest);
            if(File.Exists(manifest) && new FileInfo(manifest).Length<65536)
            {
                var version=JsonSerializer.Deserialize<ReleasePackage>(Authenticate(File.ReadAllBytes(manifest)))?.Version;
                if(CanResume(version,state.Blocked))
                {
                    pendingVersion=version!;
                    staged=true;
                    Report($"v{version} 已下载，安装前会再次校验。");
                }
            }
        }
        catch { /* Ignore an incomplete download. A later check can replace it. */ }
        timer.Tick+=Tick;
        timer.Start();
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Input {public uint Size,Time;}
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref Input info);
    static bool Idle()
    {
        var info=new Input {Size=8};
        return GetLastInputInfo(ref info) && unchecked((uint)Environment.TickCount-info.Time)>=90000;
    }
    internal static bool Due(DateTimeOffset? last,DateTimeOffset now)=>last==null || last>now || now-last>=TimeSpan.FromDays(1);
    public void SettingsChanged()
    {
        retry=default;
        if(Options.Check && Options.Download && latest!=null && !staged) Options.LastCheck=null;
        app.Save();
        Changed?.Invoke();
    }
    async void Tick(object? sender,EventArgs e)
    {
        var now=DateTimeOffset.UtcNow;
        if(!Options.Check || Busy || now<retry || lifetime.IsCancellationRequested) return;
        if(staged && Available!=state.Blocked && Options.Download && Options.Install && Idle() && app.CanRestart(true))
            await Perform(false,install:true);
        else if(Due(Options.LastCheck,now)) await Perform(false);
    }
    public async Task Perform(bool manual,bool install=false,bool rollback=false,bool download=false)
    {
        if(Busy || lifetime.IsCancellationRequested) return;
        Busy=true;
        var ct=lifetime.Token;
        try
        {
            if(install || rollback)
            {
                bool Safe()=>!ct.IsCancellationRequested && app.CanRestart(!manual) &&
                    (manual || (Options.Check && Options.Download && Options.Install && Idle()));
                Require(Safe(),"请先结束录屏、回放、媒体任务或全机统计，并关闭其他工具窗口。");
                Report(rollback?"正在恢复上一版本…":"正在校验并准备重启…");
                await UpdateInstaller.Launch(rollback?Previous:Available,rollback,Safe);
                app.Shutdown();
                return;
            }
            if(!download)
            {
                Report("正在检查 GitHub 正式版…");
                var next=await ReleaseInfo.Latest(ct);
                ct.ThrowIfCancellationRequested();
                Options.LastCheck=DateTimeOffset.UtcNow;
                app.Save();
                retry=default;
                if(next.Version!=Available) staged=false;
                pendingVersion="";
                latest=next.Newer?next:null;
                if(latest==null) { Report("已是最新版本。");return; }
                if(next.Version==state.Blocked)
                {
                    Report($"已暂停 v{next.Version} 的自动安装，可手动重试。");
                    return;
                }
                if(!Options.Download || !Options.Check || staged)
                {
                    Report(staged?"更新已就绪。":$"发现新版 v{next.Version}。");
                    return;
                }
            }
            if(latest==null) return;
            Report("正在下载 v"+Available+"…");
            await latest.Stage(percent=>Report($"正在下载 v{Available}   {percent}%"),ct);
            staged=true;
            Report($"v{Available} 已通过签名校验。"+(Options.Check && Options.Download && Options.Install?"空闲时将自动重启。":"可手动重启安装。"));
        }
        catch(Exception ex)
        {
            retry=DateTimeOffset.UtcNow.AddHours(1);
            if(!staged && latest!=null && !manual) Options.LastCheck=null;
            Report(ex switch
            {
                UpdateError=>ex.Message,
                OperationCanceledException or HttpRequestException=>"无法连接 GitHub，请检查网络后重试。",
                IOException or UnauthorizedAccessException=>"无法写入更新文件，请检查目录权限、占用和可用空间。",
                _=>"更新校验或准备失败，当前版本未更改。"
            });
        }
        finally
        {
            Busy=false;
            if(!ct.IsCancellationRequested) Changed?.Invoke();
        }
    }
    public void Dispose()
    {
        timer.Stop();
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
