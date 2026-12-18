using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using static FlyBox.ReleasePackage;

namespace FlyBox;

internal record UpdateState(string Previous="",string Blocked="",string Result="")
{
    public static UpdateState Read(string home)
    {
        try
        {
            Plain(Work(home));
            var state=JsonSerializer.Deserialize<UpdateState>(File.ReadAllBytes(Path.Combine(Work(home),"state.json")));
            if(state!=null && (state.Previous=="" || ValidVersion(state.Previous))) return state;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException or UpdateError) { }
        return new();
    }
    public void Save(string home)
    {
        string path=Path.Combine(Folder(Work(home)),"state.json");
        string temp=path+Guid.NewGuid().ToString("N");
        File.WriteAllBytes(temp,JsonSerializer.SerializeToUtf8Bytes(this));
        File.Move(temp,path,true);
    }
}

// A signed snapshot of the old app is both the short-lived installer and
// the backup. It can only replace its own parent installation.
internal static class UpdateInstaller
{
    static string Backup(string home,string version)=>Path.Combine(Work(home),"backup-"+version);
    static string Source(string home,string target,bool rollback)=>rollback?Backup(home,target):Path.Combine(Work(home),"pending");
    internal static bool HasBackup(string version)=>ValidVersion(version) &&
        System.Version.Parse(version)<System.Version.Parse(Installed) && File.Exists(Path.Combine(Backup(Home,version),"FlyBox.update.json"));

    static Process Start(string folder,params string[] args)
    {
        var info=new ProcessStartInfo(Path.Combine(folder,"FlyBox.exe")) {WorkingDirectory=folder,UseShellExecute=false};
        foreach(var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info)??throw new UpdateError("无法启动更新程序。");
    }
    static string EventName(string id)=>@"Local\FlyBox-release-"+id;
    internal static void Signal(string id)
    {
        if(Guid.TryParseExact(id,"N",out _) && EventWaitHandle.TryOpenExisting(EventName(id),out var ready))
            using(ready) ready.Set();
    }
    static bool AwaitStart(Process process,EventWaitHandle ready,int seconds)
    {
        for(int i=0;i<seconds*10;i++)
        {
            if(process.HasExited) return false;
            if(ready.WaitOne(100)) return true;
        }
        return false;
    }
    internal static async Task Launch(string version,bool rollback,Func<bool> safe)
    {
        Require(ValidVersion(version));
        var backup=Backup(Home,Installed);
        string id=Guid.NewGuid().ToString("N");
        using var ready=new EventWaitHandle(false,EventResetMode.ManualReset,EventName(id));
        await Task.Run(()=>
        {
            var old=Check(Home,Installed);
            Folder(Work(Home));
            Check(Source(Home,version,rollback),version);
            if(Directory.Exists(backup)) RemoveStage(backup);
            old.Snapshot(Home,backup);
        });
        Require(safe(),"当前任务尚未结束，已推迟安装。");
        using var worker=Start(backup,"--install-update",Environment.ProcessId.ToString(),version,id);
        Require(await Task.Run(()=>AwaitStart(worker,ready,15)),"无法启动更新程序，当前版本保持不变。");
        Require(safe(),"检测到新任务，已推迟安装。");
        File.WriteAllText(Path.Combine(Work(Home),id+".go"),"");
    }
    internal static void Sync(string source,string home,ReleasePackage next,ReleasePackage old)
    {
        foreach(string name in next.Names)
        {
            var dest=Path.Combine(home,name);
            Folder(Path.GetDirectoryName(dest)!);
            Plain(dest);
            var from=Path.Combine(source,name);
            if(File.Exists(dest) && File.ReadAllBytes(dest).AsSpan().SequenceEqual(File.ReadAllBytes(from))) continue;
            string tmp=dest+"."+Guid.NewGuid().ToString("N")+".tmp";
            try { File.Copy(from,tmp); File.Move(tmp,dest,true); }
            finally { File.Delete(tmp); }
        }
        foreach(string name in old.Files.Keys.Except(next.Files.Keys,StringComparer.OrdinalIgnoreCase))
        {
            var dest=Path.Combine(home,name);
            Plain(Path.GetDirectoryName(dest)!);
            Plain(dest);
            File.Delete(dest);
        }
    }
    internal static void Replace(string home,string backup,string source,ReleasePackage old,ReleasePackage next,
        Action<string,string> verify,Action start)
    {
        // Never overwrite a user-supplied extra file, including optional tools.
        foreach(var name in next.Files.Keys.Except(old.Files.Keys,StringComparer.OrdinalIgnoreCase))
            Require(!File.Exists(Path.Combine(home,name)),"更新目标包含同名文件。");
        try
        {
            Sync(source,home,next,old);
            verify(home,next.Version);
            start();
        }
        catch
        {
            Sync(backup,home,old,next);
            verify(home,old.Version);
            throw;
        }
    }
    static void StartAndConfirm(string home)
    {
        string id=Guid.NewGuid().ToString("N");
        using var ready=new EventWaitHandle(false,EventResetMode.ManualReset,EventName(id));
        using var child=Start(home,"--updated",id);
        if(AwaitStart(child,ready,30)) return;
        if(!child.HasExited) {child.Kill(); child.WaitForExit(5000);}
        throw new UpdateError("新版未能启动。");
    }
    internal static int Run(int pid,string target,string id)
    {
        string home=Path.GetFullPath(Path.Combine(Home,"..",".."));
        bool exited=false;
        var state=UpdateState.Read(home);
        bool rollback=state.Previous==target && ValidVersion(target) && System.Version.Parse(target)<System.Version.Parse(Installed);
        try
        {
            Require(Guid.TryParseExact(id,"N",out _) && ValidVersion(target) && Home.Equals(Backup(home,Installed),StringComparison.OrdinalIgnoreCase));
            Require(rollback || System.Version.Parse(target)>System.Version.Parse(Installed));
            Plain(home);
            Plain(Work(home));
            using var parent=Process.GetProcessById(pid);
            Require(string.Equals(parent.MainModule?.FileName,Path.Combine(home,"FlyBox.exe"),StringComparison.OrdinalIgnoreCase));
            var old=Check(Home,Installed);
            var source=Source(home,target,rollback);
            var next=Check(source,target);
            string cancelPath=Path.Combine(Work(home),id+".go");
            Signal(id);
            if(!parent.WaitForExit(25000) || !File.Exists(cancelPath)) return 2;
            exited=true;
            File.Delete(cancelPath);
            Check(home,Installed);
            Replace(home,Home,source,old,next,(dir,version)=>Check(dir,version),()=>
            {
                new UpdateState(rollback?"":Installed,rollback?Installed:"",rollback?$"已恢复 v{target}":$"已更新到 v{target}").Save(home);
                StartAndConfirm(home);
            });
            try
            {
                RemoveStage(source);
                if(!rollback && ValidVersion(state.Previous) && state.Previous!=Installed)
                    RemoveStage(Backup(home,state.Previous));
            }
            catch { /* The new version is running. Cleanup can wait. */ }
            return 0;
        }
        catch
        {
            if(exited)
            {
                try { (state with {Blocked=target,Result="安装失败，已保留原版本。"}).Save(home); } catch { }
                try { Check(home,Installed); using var restored=Start(home); } catch { }
            }
            return 1;
        }
    }
}
