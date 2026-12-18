using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FlyBox;

// A single, user-initiated run. No cookies, redirects, DNS changes or proxy selection changes.
internal sealed class SiteProbe
{
    readonly SystemView os = WindowsNetwork.Read(null);
    readonly IWebProxy system = WebRequest.GetSystemWebProxy();

    internal static bool PublicAddress(IPAddress ip)
    {
        if(ip.IsIPv4MappedToIPv6) ip=ip.MapToIPv4();
        var b=ip.GetAddressBytes();
        if(b.Length==16) return (b[0]&0xe0)==0x20 && !(b[0]==32 && b[1]==1 && b[2]==13 && b[3]==184);
        return b[0] is not (0 or 10 or 127) && b[0]<224 &&
            !(b[0]==100 && b[1] is >=64 and <=127) && !(b[0]==169 && b[1]==254) &&
            !(b[0]==172 && b[1] is >=16 and <=31) && !(b[0]==192 && (b[1]==168 || b[1]==0 && b[2] is 0 or 2)) &&
            !(b[0]==198 && (b[1] is 18 or 19 || b[1]==51 && b[2]==100)) && !(b[0]==203 && b[1]==0 && b[2]==113);
    }
    static bool Fake(IPAddress ip) => ip.ToString().StartsWith("198.18.") || ip.ToString().StartsWith("198.19.");

    static async Task<IPAddress[]> LocalDns(string host,CancellationToken ct)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(3500);
        try { return await Dns.GetHostAddressesAsync(host,timeout.Token); }
        catch(Exception e) when(e is SocketException or OperationCanceledException) { ct.ThrowIfCancellationRequested(); return []; }
    }

    Uri? Proxy(Uri target)
    {
        if(system.IsBypassed(target) || system.GetProxy(target) is not Uri proxy || proxy==target) return null;
        if(proxy.UserInfo.Length!=0 || proxy.Scheme is not ("http" or "https" or "socks5" or "socks4"))
            throw new InvalidOperationException("无法安全读取代理。");
        return proxy;
    }

    async Task<string[]> PublicDns(string host,CancellationToken ct)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(5000);
        try
        {
            var url=new Uri("https://dns.google/resolve?type=A&name="+Uri.EscapeDataString(host));
            var proxy=Proxy(url);
            using var handler=new HttpClientHandler { UseProxy=proxy!=null,Proxy=proxy!=null?new WebProxy(proxy):null,
                AllowAutoRedirect=false,UseCookies=false };
            using var client=new HttpClient(handler) { MaxResponseContentBufferSize=65536 };
            using var json=JsonDocument.Parse(await client.GetByteArrayAsync(url,timeout.Token));
            if(!json.RootElement.TryGetProperty("Answer",out var items) || items.ValueKind!=JsonValueKind.Array) return [];
            return items.EnumerateArray().Where(x=>x.TryGetProperty("type",out var type) && type.ToString()=="1")
                .Select(x=>x.TryGetProperty("data",out var data)?data.ToString():"")
                .Where(s=>IPAddress.TryParse(s,out var ip) && PublicAddress(ip)).Distinct().ToArray();
        }
        catch(Exception e) when(e is HttpRequestException or JsonException or OperationCanceledException or InvalidOperationException)
        { ct.ThrowIfCancellationRequested(); return []; }
    }

    static async Task<JsonDocument?> Get(HttpClient client,string path,CancellationToken ct)
    {
        try { return JsonDocument.Parse(await client.GetByteArrayAsync(path,ct)); }
        catch(Exception e) when(e is HttpRequestException or IOException or OperationCanceledException or JsonException)
        { ct.ThrowIfCancellationRequested(); return null; }
    }

    // Bind only to the exact TCP flow created by this request. A browser tab for
    // the same host, a local proxy port alone or an inferred rule is not evidence.
    internal static Session? Match(IEnumerable<Session> flows,IPEndPoint socket,string host,bool explicitProxy)
    {
        var hits=flows.Where(f=>f.Port==socket.Port && f.DestinationPort==443 &&
            f.Network.Equals("tcp",StringComparison.OrdinalIgnoreCase) &&
            f.Host.TrimEnd('.').Equals(host,StringComparison.OrdinalIgnoreCase) &&
            !f.Type.Equals("Inner",StringComparison.OrdinalIgnoreCase) &&
            (explicitProxy ? !f.Type.Contains("tun",StringComparison.OrdinalIgnoreCase) : f.Type.Contains("tun",StringComparison.OrdinalIgnoreCase)) &&
            IPAddress.TryParse(f.Address,out var addr) && addr.MapToIPv6().Equals(socket.Address.MapToIPv6())).Take(2).ToArray();
        return hits.Length==1?hits[0]:null;
    }

    static async Task<Session?> Observe(HttpClient api,Task<IPEndPoint> port,Task<HttpResponseMessage> request,
        string host,bool explicitProxy,CancellationToken ct)
    {
        await Task.WhenAny(port,request);
        if(!port.IsCompletedSuccessfully) return null;
        foreach(int delay in new[]{70,180,420,900})
        {
            await Task.Delay(delay,ct);
            using var data=await Get(api,"connections",ct);
            if(data==null) return null;
            var match=Match(VergeClient.Parse(data.RootElement,data.RootElement).Sessions,port.Result,host,explicitProxy);
            if(match!=null || request.IsCompleted) return match;
        }
        return null;
    }

    static async Task<SiteHit> Fetch(Uri target, Uri? proxy, IPAddress[] addresses, HttpClient? controller,CancellationToken ct)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(6));
        var connected=new TaskCompletionSource<IPEndPoint>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler=new SocketsHttpHandler {
            UseProxy=proxy!=null,Proxy=proxy!=null?new WebProxy(proxy):null,UseCookies=false,AllowAutoRedirect=false,
            ConnectCallback=async (context,cancel)=>
            {
                var socket=new Socket(SocketType.Stream,ProtocolType.Tcp){ NoDelay=true };
                try
                {
                    if(proxy!=null) await socket.ConnectAsync(context.DnsEndPoint,cancel);
                    else await socket.ConnectAsync(addresses,443,cancel);
                    connected.TrySetResult((IPEndPoint)socket.LocalEndPoint!);
                    return new NetworkStream(socket,true);
                }
                catch { socket.Dispose(); throw; }
            }
        };
        if(proxy==null && addresses.Length==0) return new(Error:"域名解析失败");
        using var client=new HttpClient(handler);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("FlyBox/1.0");
        var timer=Stopwatch.StartNew();
        var request=client.GetAsync(target,HttpCompletionOption.ResponseHeadersRead,limit.Token);
        var observation=controller==null ? Task.FromResult<Session?>(null) :
            Observe(controller,connected.Task,request,target.IdnHost,proxy!=null,ct);
        int code=0;
        string error="";
        HttpResponseMessage? response=null;
        try
        {
            try { response=await request; code=(int)response.StatusCode; }
            catch(OperationCanceledException) { ct.ThrowIfCancellationRequested(); error="连接超时"; }
            catch(HttpRequestException ex)
            {
                error=ex.HttpRequestError switch {
                    HttpRequestError.NameResolutionError=>"域名解析失败",
                    HttpRequestError.SecureConnectionError=>"TLS 或证书验证失败",
                    HttpRequestError.ProxyTunnelError=>"代理隧道失败",
                    _=>ex.GetBaseException() is SocketException { SocketErrorCode:SocketError.ConnectionRefused }?"连接被拒绝":"连接失败" };
            }
            timer.Stop();
            return new(code,timer.ElapsedMilliseconds,error,await observation);
        }
        finally { response?.Dispose(); }
    }

    HttpClient? ControllerFor(Uri? proxy)
    {
        var owner=proxy?.IsLoopback==true ? os.Rows.FirstOrDefault(r=>r.Listener && r.Port==proxy.Port)?.App : null;
        if(owner!=null && WindowsNetwork.Client(owner)=="Clash for Windows") return VergeClient.OpenClassic(os);
        if(os.Clients.Contains(VergeClient.Name) && (owner==null || WindowsNetwork.Client(owner)==VergeClient.Name))
            return VergeClient.OpenPipe();
        return owner==null ? VergeClient.OpenClassic(os) : null;
    }

    static async Task<int?> Delay(HttpClient api,string node,Uri url,CancellationToken ct)
    {
        if(string.IsNullOrWhiteSpace(node) || node is "." or ".." || node.Contains('/') || node.Contains('\\')) return null;
        var path=$"proxies/{Uri.EscapeDataString(node)}/delay?timeout=4500&url={Uri.EscapeDataString(url.AbsoluteUri)}";
        using var response=await api.GetAsync(path,ct);
        if(response.StatusCode is HttpStatusCode.GatewayTimeout or HttpStatusCode.RequestTimeout) return -1;
        if(!response.IsSuccessStatusCode) return null;
        using var data=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        return data.RootElement.TryGetProperty("delay",out var n) && n.TryGetInt32(out var ms) && ms>0?ms:null;
    }

    // Very short failed connections may disappear before /connections is read.
    // A domain rule is a hint only: IP/GeoSite/process rules can precede it.
    internal static SiteResult Hint(SiteResult result,JsonElement rules)
    {
        if(result.Mode!="规则" || result.SystemHit.Flow!=null || result.SystemHit.Responded ||
            rules.ValueKind!=JsonValueKind.Array) return result;
        string host=result.Target.Url.IdnHost;
        foreach(var rule in rules.EnumerateArray())
        {
            string Field(string key)=>rule.TryGetProperty(key,out var field)?field.ToString():"";
            string value=Field("payload").ToLowerInvariant().TrimEnd('.');
            string type=Field("type");
            string policy=Field("proxy");
            if(value.Length==0 || policy.Length==0) continue;
            bool hit=type.Replace("-","").ToLowerInvariant() switch {
                "domain"=>host==value,
                "domainsuffix"=>host==value || host.EndsWith("."+value,StringComparison.Ordinal),
                "domainkeyword"=>host.Contains(value,StringComparison.Ordinal),
                _=>false
            };
            if(hit) return result with { RuleHint=$"{type} · {value} → {policy}",Candidate=policy };
        }
        return result;
    }

    static async Task<SiteResult> CompareNodes(SiteResult result,HttpClient api,CancellationToken ct)
    {
        var hit=result.SystemHit;
        if(!result.Target.Preset || hit.Blocked || result.ProxyMissing) return result;
        if(hit.Responded && (!hit.Proxied || result.Target.Label is "缩略图" or "视频分发入口" or "文件服务")) return result;
        if(hit.Flow==null && (result.Candidate=="" || result.Candidate.StartsWith("REJECT",StringComparison.OrdinalIgnoreCase))) return result;
        using var json=await Get(api,"proxies",ct);
        if(json==null || !json.RootElement.TryGetProperty("proxies",out var map) || map.ValueKind!=JsonValueKind.Object) return result;
        bool Leaf(string name) => name.Length>0 && map.TryGetProperty(name,out var item) && !item.TryGetProperty("all",out _)
            && item.TryGetProperty("type",out var type) && type.ToString().ToLowerInvariant() is not ("direct" or "reject" or "rejectdrop" or "pass" or "dns" or "compatible");
        var groups=map.EnumerateObject().Where(p=>p.Name!="GLOBAL" && p.Value.TryGetProperty("all",out var list) && list.ValueKind==JsonValueKind.Array).ToArray();
        string current=hit.Flow==null?result.Candidate:hit.Exit;
        var chain=hit.Flow?.Chain.Split(" → ").ToList()??[];
        if(hit.Flow==null)
        {
            for(int depth=0;depth<6 && map.TryGetProperty(current,out var group) && group.TryGetProperty("now",out var pick);depth++)
            {
                chain.Add(current);
                current=pick.ToString();
            }
            if(current=="DIRECT") result=result with {Candidate=current};
        }
        string? alternative=null;
        if(current!="DIRECT")
        {
            if(!Leaf(current)) return result;
            foreach(var group in groups.Where(g=>chain.Contains(g.Name)))
            {
                alternative=group.Value.GetProperty("all").EnumerateArray().Select(n=>n.ToString()).FirstOrDefault(n=>n!=current && Leaf(n));
                if(alternative!=null) break;
            }
        }
        else current=groups.Select(p=>p.Value.TryGetProperty("now",out var n)?n.ToString():"").FirstOrDefault(Leaf)??"";
        if(current.Length==0) return result;
        try
        {
            int? first=await Delay(api,current,result.Target.Url,ct);
            int? second=!hit.Responded && first==-1 && alternative!=null ? await Delay(api,alternative,result.Target.Url,ct):null;
            string Status(int? n)=>n switch { >0=>$"{n} ms", -1=>"超时",_=>"未取得结果" };
            return result with { NodeInfo=$"节点对照  {current} · {Status(first)}"+(second==null?"":$" / {alternative} · {Status(second)}"),
                SelectedWorked=first>0,SameNodeFailed=first==-1,OtherNodeWorked=second>0 };
        }
        catch(Exception e) when(e is HttpRequestException or JsonException or OperationCanceledException)
        { ct.ThrowIfCancellationRequested(); return result with { NodeInfo="节点对照不可用" }; }
    }

    internal static Task<SiteResult[]> Batch(SiteTarget[] targets,bool compare,CancellationToken ct,IProgress<SiteResult>? progress=null)
    {
        var probe=new SiteProbe();
        return Task.WhenAll(targets.Select(async target=>
        {
            var row=await probe.Run(target,compare,ct,progress);
            progress?.Report(row);
            return row;
        }));
    }

    async Task<SiteResult> Run(SiteTarget target,bool compare,CancellationToken ct,IProgress<SiteResult>? progress)
    {
        var url=target.Url;
        var proxy=Proxy(url);
        var entry=proxy==null?"系统直连":proxy.IsLoopback?$"本机代理 :{proxy.Port}":"远端代理";
        using var api=ControllerFor(proxy);
        if(api!=null) api.Timeout=TimeSpan.FromSeconds(6);
        var dnsTask=LocalDns(url.IdnHost,ct);
        using var config=api==null ? null : await Get(api,"configs",ct);
        var core=config==null?null:VergeClient.Parse(config.RootElement,default);
        bool tunnel=core?.Tun==true || os.Tunnels.Length>0;
        var local=await dnsTask;
        var records=local.Select(x=>x.ToString()).ToArray();
        if(local.Any(i=>!PublicAddress(i) && !(tunnel && Fake(i))))
            return new(target,new(Error:"保留或内网地址，已跳过"),entry,records,[],Tunnel:tunnel,Compare:false);
        var publicTask=compare?PublicDns(url.IdnHost,ct):Task.FromResult(Array.Empty<string>());
        bool missing=proxy?.IsLoopback==true && !os.Partial && !os.Rows.Any(r=>r.Listener && r.Port==proxy.Port);
        var trace=core!=null && (tunnel || (proxy?.IsLoopback==true && core.Ports.Contains(proxy.Port)))?api:null;
        var firstTask=Fetch(url,proxy,local,trace,ct);
        var directTask=compare && proxy!=null && !tunnel ? Fetch(url,null,local,null,ct) : null;
        var first=await firstTask;
        progress?.Report(new(target,first,entry,records,[],Tunnel:tunnel,Compare:compare,Pending:true));
        var remote=await publicTask;
        SiteHit? direct=directTask==null ? (proxy==null && !tunnel ? first:null) : await directTask;
        ct.ThrowIfCancellationRequested();
        if(!first.Responded && !first.Blocked && !missing && (proxy!=null || local.Length!=0))
        {
            var retry=await Fetch(url,proxy,local,trace,ct);
            if(retry.Responded || retry.Flow!=null || first.Flow==null) first=retry with { Retried=true };
        }
        SiteHit? pinned=null,clash=null;
        if(compare && !tunnel && direct is { Responded:false } && remote.Length>0 && !records.Intersect(remote).Any())
            pinned=await Fetch(url,null,remote.Select(IPAddress.Parse).ToArray(),null,ct);
        if(compare && proxy==null && !tunnel && !first.Responded && config!=null)
        {
            foreach(var name in new[]{"mixed-port","port"})
                if(config.RootElement.TryGetProperty(name,out var field) && field.TryGetInt32(out int port) && port is >0 and <=65535 &&
                    os.Rows.Any(r=>r.Listener && r.Port==port && WindowsNetwork.Client(r.App) is "Clash for Windows" or VergeClient.Name))
                {
                    clash=await Fetch(url,new Uri($"http://127.0.0.1:{port}"),local,null,ct);
                    break;
                }
        }
        var result=new SiteResult(target,first,entry,records,remote,direct,pinned,clash,tunnel,core?.Mode??"",ProxyMissing:missing,Compare:compare);
        if(trace==null) return result;
        if(!first.Responded && first.Flow==null && core?.Mode=="规则" && !missing)
        {
            using var rules=await Get(trace,"rules",ct);
            if(rules!=null && rules.RootElement.TryGetProperty("rules",out var entries)) result=Hint(result,entries);
        }
        return !compare ? result : await CompareNodes(result,trace,ct);
    }
}
