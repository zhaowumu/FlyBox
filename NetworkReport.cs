using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static FlyBox.WindowsNetwork;

namespace FlyBox;

internal record Flow(string App, string Entry, string Chain, string Evidence, int Count, bool Known, string Host = "")
{
    public string PathText => $"{App}  →  {Entry}  →  {Chain}" + (Host == "" ? "" : $"  →  {Host}");
    public string Confidence => !Known ? "仅观察到 TCP，无法确定出口" :
        Evidence == "本机端口" ? "只确认了本地入口，无法确定后续节点" :
        App == "进程未知" ? "已确认内核出口，进程无法确认" : "内核连接记录 · " + Evidence;
    public string Label => Host.Length == 0 ? App : $"{App}  ·  {Host}";
}
internal record Finding(string Level, string Title, string Detail);

internal record NetworkReport(Controller? Api, string SystemProxy, string[] Clients, Flow[] Flows, Flow[] Details, Finding[] Issues)
{
    public Dictionary<string, string> OwnersById { get; init; } = [];
    public int Warnings => Issues.Count(i => i.Level is "异常" or "留意");
    public static async Task<NetworkReport> Capture(CancellationToken ct, Dictionary<string,string>? cache = null)
    {
        var controller = !IsVergeRunning() ? null :
            await VergeClient.Read(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var os = WindowsNetwork.Read(controller?.Device);
        controller ??= await VergeClient.ReadClassic(os,ct).ConfigureAwait(false);
        return Analyze(os, controller, cache);
    }
    static bool IsVergeRunning()
    {
        var cores = System.Diagnostics.Process.GetProcessesByName("verge-mihomo");
        foreach (var core in cores) core.Dispose();
        return cores.Length > 0 || System.IO.File.Exists(@"\\.\pipe\verge-mihomo");
    }
    static bool Accepts(SocketRow listener, string host)
    {
        if (host == "localhost") return Loop(listener.Local) || listener.Local is "::" or "0.0.0.0";
        return listener.Local == host || listener.Local == (host.Contains(':') ? "::" : "0.0.0.0");
    }

    public static NetworkReport Analyze(SystemView os, Controller? api, Dictionary<string,string>? cache = null)
    {
        string source = api?.ShortName ?? "Verge Rev";
        var listeners = os.Rows.Where(r => r.Listener).ToLookup(r => r.Port);
        var established = os.Rows.Where(r => !r.Listener && !r.Udp && r.Established).ToArray();
        var bySource = os.Rows.Where(r => !r.Listener).ToLookup(r => (r.Port, r.Udp));
        var used = new HashSet<SocketRow>();
        List<Flow> flows = [];
        List<Finding> issues = [];
        string Owner(SocketRow r) => Client(r.App) ?? r.App;
        string[] Owners(Endpoint ep) => listeners[ep.Port].Where(r => Accepts(r, ep.Host)).Select(Owner).Distinct().ToArray();
        bool DataPort(string owner, int port) =>
            os.Proxies.Any(e => e.Local && e.Port == port) || os.EnvironmentProxies.Values.Any(e => e.Local && e.Port == port) ||
            (owner == VergeClient.Name && api?.Ports.Contains(port) == true) ||
            (owner == "Clash for Windows" && os.CfwPorts.Contains(port)) ||
            (owner is "Xray" or "V2Ray" or "sing-box" && port is 10808 or 10809);

        // Cache names only while the same controller connection ID remains present.
        Dictionary<string,string> current = [];
        List<(string Client, string Exit)> tunnelClients = [];
        foreach (var session in api?.Sessions ?? [])
        {
            if (session.Type.Equals("Inner", StringComparison.OrdinalIgnoreCase))
            {
                flows.Add(new("内核内部", "内核连接", session.Chain, session.Rule, 1, true, session.Host));
                continue;
            }
            bool udp = session.Network.Equals("udp", StringComparison.OrdinalIgnoreCase);
            bool tun = session.Type.Contains("tun", StringComparison.OrdinalIgnoreCase);
            var candidates = bySource[(session.Port, udp)].Where(r =>
                (r.Local == session.Address || r.Local is "::" or "0.0.0.0" || session.Address == "") &&
                (udp || (tun ? r.Target == session.DestinationPort :
                    Loop(r.Remote) && api!.Ports.Contains(r.Target)))).ToArray();
            // A source port alone is insufficient when Windows reuses it or several UDP apps bind it.
            if (udp && candidates.Any(c => c.Local == session.Address))
                candidates = candidates.Where(c => c.Local == session.Address).ToArray();
            if (tun && !udp && session.Destination.Length > 0)
            {
                var exact = candidates.Where(c => c.Remote == session.Destination).ToArray();
                // TUN fake-IP may differ from the resolved address; never assign an unrelated socket.
                candidates = exact.Length > 0 ? exact : candidates.Where(c =>
                    c.Remote.StartsWith("198.18.") || c.Remote.StartsWith("198.19.")).ToArray();
            }
            var owner = candidates.Select(r => r.Pid).Distinct().Count() == 1 ? candidates.First() : null;
            string app = session.Process.Length > 0 ? session.Process : owner?.App ?? "进程未知";
            if (app.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) app = app[..^4];
            if (session.Id.Length > 0)
            {
                if (session.Process.Length == 0 && cache?.TryGetValue(source+"|"+session.Id, out var previous) == true) app = previous;
                if (app != "进程未知") current[session.Id] = app;
            }
            if (tun && Client(app) is string proxy && proxy != api!.Name)
                tunnelClients.Add((proxy, session.Chain.Split(" → ")[^1]));
            if (owner != null && candidates.Length == 1) used.Add(owner);
            string entry = tun ? "TUN" : owner is { Udp: false } ? $":{owner.Target}" : session.Type;
            flows.Add(new(app, $"{source} · {entry}", session.Chain, session.Rule == "" ? "内核记录" : session.Rule, 1, true, session.Host));
        }
        if (cache != null)
        {
            cache.Clear();
            foreach (var entry in current) cache.Add(source+"|"+entry.Key, entry.Value);
        }
        foreach (var row in established)
        {
            if (used.Contains(row)) continue;
            if (Loop(row.Remote))
            {
                var owners = listeners[row.Target].Where(r => Accepts(r, row.Remote)).Select(Owner).Distinct().ToArray();
                if (owners.Length == 1 && DataPort(owners[0], row.Target))
                    flows.Add(new(row.App, $"{owners[0]} · :{row.Target}", "节点未知", "本机端口", 1, true));
                continue;
            }
            if (row.Remote == row.Local || listeners[row.Port].Any(l => l.Pid == row.Pid)) continue;
            flows.Add(new(row.App, "未匹配代理", "无法确认是否直连", "TCP 连接", 1, false));
        }
        Flow[] Group(bool details) => flows.GroupBy(f => f with { Host = details ? f.Host : "", App = f.App.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ?
            f.App[..^4] : f.App }).Select(g => g.Key with { Count = g.Count() })
            .OrderByDescending(f => f.Known).ThenBy(f => f.App).ThenBy(f => f.Entry).ThenBy(f => f.Chain).ToArray();

        var groups = Group(false);
        List<string> system = [];
        foreach (var ep in os.Proxies)
        {
            if (!ep.Local) { system.Add(ep.Label); continue; }
            var owners = Owners(ep);
            system.Add((owners.Length == 0 ? "本机" : string.Join(" / ", owners)) + $" :{ep.Port}");
            if (owners.Length == 0 && !os.Partial)
                issues.Add(new("异常", $"系统代理 :{ep.Port} 无监听", "使用此代理的应用可能断网。请启动对应客户端，或在 Windows 设置中核对代理端口。"));
            if (owners.Length > 1)
                issues.Add(new("留意", $"系统代理 :{ep.Port} 有多个监听进程", "请检查本机 IPv4 和 IPv6 的监听地址是否指向不同客户端。"));
        }
        if (os.Enabled && os.Proxies.Length == 0)
            issues.Add(new("留意", "无法识别手动代理地址", "请检查 Windows 系统代理的地址和端口。"));
        if (os.Pac)
        {
            system.Add("PAC");
            issues.Add(new("提示", "检测到自动配置脚本", "使用 PAC 的应用可能按网址选择不同出口，请以实际连接为准。"));
        }
        foreach (var g in os.EnvironmentProxies.GroupBy(kv => kv.Value))
        {
            string names = string.Join("、", g.Select(kv => kv.Key));
            var ep = g.Key;
            if (ep.Local && Owners(ep).Length == 0 && !os.Partial)
                issues.Add(new("留意", $"环境变量指向闲置端口 :{ep.Port}", $"FlyBox 继承的 {names} 指向未监听的端口。使用相同设置的程序可能连接失败。"));
            else if (os.Proxies.Length > 0 && !os.Proxies.Any(p => p == ep || (p.Local && ep.Local && p.Port == ep.Port)))
                issues.Add(new("留意", "环境变量与系统代理不一致", $"FlyBox 继承的 {names} 指向{ep.Label}。使用相同变量的工具可能与浏览器走不同代理。"));
        }
        if (api != null)
        {
            if (!api.HasSessions) issues.Add(new("留意", "无法读取连接列表", "已读取运行配置，目前只能根据 Windows 端口判断部分流向。"));
            if (api.Tun && !os.Partial && api.Device.Length > 0)
            {
                var adapter = os.Tunnels.FirstOrDefault(a => a.Name.Equals(api.Device, StringComparison.OrdinalIgnoreCase));
                if (adapter == null) issues.Add(new("留意", "TUN 已开启，未找到对应活动网卡", $"请在 {source} 中检查服务及虚拟网卡状态。"));
                else if (adapter.Tests > 0 && adapter.Hits == 0)
                    issues.Add(new("留意", $"{source} TUN 未命中抽样路由", "可能配置了排除路由或手动路由，请核对 TUN 设置。"));
            }
            foreach (int port in api.Ports)
            {
                var other = listeners[port].Where(r => Loop(r.Local) || r.Local is "::" or "0.0.0.0").Select(Owner).Distinct().ToArray();
                if (other.Length > 0 && !other.Contains(api.Name))
                    issues.Add(new("留意", $"{source} 配置端口 :{port} 由其他进程监听", "请核对监听地址及端口占用情况。"));
            }
        }
        else issues.Add(new("提示", "未连接代理控制接口", "请确认代理客户端正在运行。此时仅显示 Windows 能识别的连接，不推测节点或直连状态。"));
        if (os.Tunnels.Length > 1)
            issues.Add(new("留意", "多个疑似隧道网卡同时启用", "路由可能重叠。请核对各客户端接管范围，避免重复开启全局 TUN。"));
        if (os.Tunnels.Length > 0)
            issues.Add(new("信息", "活动隧道与 IPv4 路由抽样", string.Join("   ·   ", os.Tunnels.Select(a => $"{a.Name}   {a.Hits}/{a.Tests} 条")) + "。仅查询本机路由表，不能代表所有目的地。"));
        if (os.Clients.Length > 1)
            issues.Add(new("信息", "多个代理程序或内核正在运行", string.Join("、", os.Clients) + "。同一客户端可能包含独立内核，端口不同可以共存。"));
        var entries = groups.Where(g => g.Known && g.Entry.Contains(" · :")).Select(g => g.Entry).Distinct().ToArray();
        foreach (var client in tunnelClients.GroupBy(c => c.Client))
        {
            int direct = client.Count(c => c.Exit.Equals("DIRECT", StringComparison.OrdinalIgnoreCase));
            int nodes = client.Count(c => c.Exit.ToUpperInvariant() is not
                ("" or "DIRECT" or "REJECT" or "REJECT-DROP" or "PASS" or "COMPATIBLE" or "出口未知"));
            int other = client.Count() - direct - nodes;
            issues.Add(new(nodes == 0 ? "信息" : "留意", $"其他代理进程的连接进入 {source} TUN",
                $"{client.Key} 共 {client.Count()} 条，直连 {direct} 条，选择代理节点 {nodes} 条，其他或未知 {other} 条。" +
                (nodes == 0 ? "当前未观察到二次代理。" :
                    "可能形成代理串联。请核对应用的代理入口和进程分流规则。")));
        }
        if (entries.Select(e => e.Split(" · ")[0]).Distinct().Count() > 1) issues.Add(new("留意", "应用正在使用多个本地代理入口", string.Join("，", entries) + "。若希望统一出口，请核对应用自身的代理设置和启动环境。"));
        if (os.Partial) issues.Add(new("留意", "部分系统数据读取失败", "连接、代理或网卡信息可能不完整。"));
        return new(api, system.Count == 0 ? (os.Enabled || os.Partial ? "未知" : "未开启") : string.Join(" / ", system),
            os.Clients, groups, Group(true), issues.OrderBy(i => i.Level switch { "异常" => 0, "留意" => 1, _ => 2 }).ToArray()) { OwnersById = current };
    }
}
