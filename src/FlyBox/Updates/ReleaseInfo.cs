using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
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
