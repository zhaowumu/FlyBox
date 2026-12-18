using System;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using static FlyBox.ReleasePackage;

namespace FlyBox;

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
