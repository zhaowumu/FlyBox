using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;

namespace FlyBox;

internal record SiteTarget(string Label, Uri Url, bool Preset = true, bool EndpointOnly = false)
{
    public static SiteTarget[] Targets(string input)
    {
        string text = input.Trim();
        switch (text.ToLowerInvariant())
        {
            case "youtube": return [
                new("首页",new("https://www.youtube.com/")),
                new("缩略图",new("https://i.ytimg.com/vi/aqz-KE-bpKQ/default.jpg")),
                new("视频分发入口",new("https://redirector.googlevideo.com/"),EndpointOnly:true)];
            case "google": return [new("Google",new("https://www.google.com/generate_204"))];
            case "chatgpt": return [new("ChatGPT",new("https://chatgpt.com/"))];
            case "github": return [new("GitHub",new("https://github.com/")),new("文件服务",new("https://raw.githubusercontent.com/"))];
        }
        if (!text.Contains("://")) text = "https://" + text;
        if (text.Length>4096 || text.Contains('\\') || !Uri.TryCreate(text,UriKind.Absolute,out var url) ||
            url.Scheme is not ("http" or "https") || url.UserInfo.Length!=0 || !url.IsDefaultPort ||
            url.HostNameType!=UriHostNameType.Dns) return [];
        string host=url.IdnHost.TrimEnd('.');
        if (!Regex.IsMatch(host,@"^(?=.{1,253}$)(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+(?:[a-z]{2,63}|xn--[a-z0-9-]{1,59})$") ||
            Regex.IsMatch(host,@"\.(?:local|lan|localhost|home|internal|corp|test|invalid|example|onion|arpa|localdomain)$")) return [];
        return [new("网站首页",new("https://"+host+"/"),false)];
    }
}

internal record SiteHit(int Code=0, long Ms=0, string Error="", Session? Flow=null, bool Retried=false)
{
    public bool Responded => Code>0;
    public string Text => (Responded ? $"HTTP {Code} · {Ms} ms" : Error) + (Retried?"（复测）":"");
    public string Exit => Flow?.Chain.Split(" → ")[^1] ?? "";
    public bool Blocked => Exit.StartsWith("REJECT", StringComparison.OrdinalIgnoreCase);
    public bool Proxied => Exit is not ("" or "DIRECT" or "出口未知" or "PASS") && !Blocked;
}

internal record SiteVerdict(string Kind,string Title,string Advice,int Severity);

internal sealed record SiteResult(SiteTarget Target, SiteHit SystemHit, string Entry,
    string[] Local, string[] Public, SiteHit? Direct=null, SiteHit? Pinned=null, SiteHit? Clash=null,
    bool Tunnel=false, string Mode="", string NodeInfo="", bool SameNodeFailed=false,
    bool OtherNodeWorked=false, bool SelectedWorked=false, bool ProxyMissing=false, bool Compare=true,
    string RuleHint="",string Candidate="",bool Pending=false)
{
    public string Name => Target.Label+"   ·   "+Target.Url.IdnHost;
    public bool Fake => Local.Any(s=>s.StartsWith("198.18.") || s.StartsWith("198.19."));
    public bool Different => Public.Length>0 && Local.Length>0 && !Local.Intersect(Public).Any();
    bool DnsEvidence => !Tunnel && !Fake && Public.Length>0 &&
        ((Local.Length==0 && SystemHit.Error=="域名解析失败") ||
         (Different && Direct is { Responded:false } && Pinned is { Code:>=200 and <400 }));
    public string Route => SystemHit.Flow is { } flow
        ? $"{Entry} → {flow.Chain}"+(flow.Rule.Length==0?"":$"  ·  {flow.Rule}")+
            (Regex.IsMatch(flow.RulePayload,@"^[\w.-]{1,80}$") ? " · "+flow.RulePayload : "")
        : Entry+(RuleHint.Length>0?"  ·  规则推测（未捕获连接）  "+RuleHint:"  ·  未匹配到本次请求的内核连接");
    public string DnsText => $"系统 DNS  {Show(Local)}     公共 DNS  {(Compare?(Pending?"查询中":Show(Public)):"未测试")}" +
        (Fake ? "  ·  疑似 Fake-IP" : Different ? "  ·  地址不同" : "");
    static string Show(string[] ips) => ips.Length==0 ? "无结果" : ips[0]+(ips.Length>1?$" 等 {ips.Length} 个":"");
    public string Comparison => string.Join("     ", new[] {
        Direct==null || Entry=="系统直连"?"":"无应用代理  "+Direct.Text, Pinned==null?"":"公共地址复核  "+Pinned.Text,
        Clash==null?"":"Clash 入口  "+Clash.Text, NodeInfo,
        Tunnel?"检测到隧道，无法保证物理直连":""
    }.Where(x=>x.Length>0));
    public SiteVerdict Verdict => Decide();
    public string Summary => $"{Target.Url.IdnHost}  {SystemHit.Text}  {Verdict.Title}  ·  {Verdict.Advice}";

    SiteVerdict Decide()
    {
        var h=SystemHit;
        if(Pending) return new("检测中",h.Responded?"已收到响应":"首次请求失败","正在复核网络路径…",h.Responded?0:1);
        if (h.Responded)
        {
            if(h.Code is 401 or 403 or 429 or 451)
                return new("访问限制",$"网站返回 {h.Code}","已收到网站响应。检查登录、访问频率或出口地区限制。",1);
            if(h.Code>=500) return new("服务端","网站或网关报错","稍后再试，当前证据无法定位到节点。",2);
            if(h.Code>=400 && !(Target.EndpointOnly && h.Code==404))
                return new("网站响应","网站返回错误","HTTPS 已连通，请核对网站首页或资源地址。",1);
            if(h.Retried) return new("波动","复测恢复","首次请求失败，建议在故障再次出现时复测。",1);
            if(DnsEvidence) return new("DNS 风险","当前可用，直连 DNS 可疑","系统路径正常。无代理时换用公共地址后恢复，请检查本机和路由器 DNS。",1);
            if(Target.EndpointOnly) return new("连通","入口可达","分发入口有 HTTPS 响应，未验证具体视频流。",0);
            if(Direct is { Responded:false } && !Tunnel)
                return new("路径差异","代理可用，直连失败",Pinned is { Responded:false }
                    ? "换用公共地址也未成功，无法单独归因于 DNS。" : "当前系统路径正常，建议保留代理。",0);
            return new("正常","当前可达",Different && !Fake ? "解析地址不同也可能来自 CDN 调度，未证实 DNS 故障。":"已收到 HTTPS 响应。",0);
        }
        if(ProxyMissing) return new("代理入口","本机代理未监听","启动对应代理客户端，或核对 Windows 代理端口。",2);
        if(h.Error=="保留或内网地址，已跳过")
            return new("未测试","已跳过该地址","系统 DNS 返回内网或保留地址，请检查 hosts、DNS 或 Fake-IP 设置。",1);
        if(h.Blocked) return new("分流规则","命中拒绝策略","检查该域名的 REJECT 规则及其优先级。",2);
        if(h.Flow==null && Candidate.StartsWith("REJECT",StringComparison.OrdinalIgnoreCase))
            return new("分流规则","可能命中拒绝规则","规则表包含匹配的拒绝策略，未捕获实际连接，请核对规则顺序。",1);
        if(h.Flow==null && Candidate=="DIRECT" && SelectedWorked && Mode=="规则")
            return new("分流规则","可能误走直连","域名规则指向直连，候选节点可达。请在 Clash 日志中确认命中项。",1);
        if(h.Flow==null && SameNodeFailed && OtherNodeWorked)
            return new("节点","候选节点对照异常","规则推测的节点超时，另一节点可达。实际出口未确认，请核对策略组。",1);
        if(h.Exit=="DIRECT" && Mode=="规则" && SelectedWorked)
            return new("分流规则","疑似误走直连","本次连接走 DIRECT，同一网站经候选节点可达。检查域名规则顺序。",2);
        if(h.Exit=="DIRECT" && Mode=="直连" && SelectedWorked)
            return new("代理模式","当前为直连模式","候选节点可以访问该站，检查是否应使用规则模式。",2);
        if(h.Proxied && SameNodeFailed && OtherNodeWorked)
            return new("节点","疑似当前节点线路异常","同一目标经另一个节点可达，建议更换该策略组的节点后复测。",2);
        if(h.Proxied && SameNodeFailed && Direct?.Responded==true && !Tunnel)
            return new("节点","疑似代理出口异常","同一站点无代理可达，当前节点复测仍失败。检查所选线路。",2);
        if(h.Proxied && SameNodeFailed)
            return new("证据不足","当前代理路径失败","当前节点复测也失败，尚不能区分节点与目标网站故障。",2);
        if(DnsEvidence && !h.Proxied && (Entry=="系统直连" || h.Exit=="DIRECT"))
            return new("DNS","疑似系统 DNS 异常","系统解析失败或所给地址不可用，公共解析对照成功。检查 DNS 和 hosts。",2);
        if(Clash?.Responded==true && Entry=="系统直连" && !Tunnel)
            return new("代理入口","系统未走代理","同一网站经本机 Clash 可达，请检查系统代理及例外列表。",2);
        if(h.Error.Contains("证书") || h.Error.Contains("TLS"))
            return new("TLS","安全连接失败","请核对系统时间、证书与网络环境，保留证书校验。",2);
        if(h.Exit=="DIRECT" && Mode=="规则")
            return new("证据不足","命中直连后失败","检查是否应走代理，尚无成功的节点对照。",1);
        if(Direct?.Responded==true && !Tunnel)
            return new("代理入口","代理路径异常","无应用代理时可达，请核对代理端口和策略。尚未定位到具体节点。",2);
        return new("证据不足","暂时无法定位","请检查网络、代理和目标网站，或在故障发生时重新诊断。",1);
    }
}
