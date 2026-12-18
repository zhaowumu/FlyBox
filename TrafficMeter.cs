using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;

namespace FlyBox;

internal readonly record struct Volume(long Down, long Up)
{
    public long Total => Down + Up;
    public static Volume operator +(Volume a, Volume b) => new(a.Down+b.Down,a.Up+b.Up);
    public Volume Delta(Volume baseline) => new(Math.Max(0,Down-baseline.Down), Math.Max(0,Up-baseline.Up));
    public Volume Rate(double seconds) => seconds <= 0 ? default : new((long)(Down / seconds),(long)(Up / seconds));
    public static string Format(long n) => n >= 1L<<30 ? $"{n / 1073741824d:0.00} GB" :
        n >= 1<<20 ? $"{n / 1048576d:0.0} MB" : n >= 1024 ? $"{n / 1024d:0.0} KB" : $"{n} B";
    public string Download => Format(Down) + "/s";
    public string Upload => Format(Up) + "/s";
}
internal record AppRate(string App, Volume Speed, Volume Sum, string Route, bool Measured)
{
    public string Down => Measured ? Speed.Download : "—";
    public string Up => Measured ? Speed.Upload : "—";
    public string Total => Measured ? Volume.Format(Sum.Total) : "—";
}
internal sealed record Sample(NetworkReport Report, Volume? Rate, AppRate[] Apps, Volume[] Trend,
    DateTimeOffset At, bool Enhanced, int Adapters)
{
    public string Status => Report.Issues.Any(i=>i.Level == "异常") ? "异常" :
        Report.Warnings > 0 ? "需留意" : Rate == null || Report.Api?.HasSessions != true ? "部分可见" : "未发现冲突";
    public string Summary => Rate is Volume v ? $"↓ {v.Download}   ↑ {v.Upload}" : "等待网卡采样";
}
internal sealed class TrafficMeter
{
    Dictionary<string,Volume> interfaces = [];
    Dictionary<string,Volume> sessions = [];
    readonly Dictionary<string,Volume> totals = new(StringComparer.OrdinalIgnoreCase);
    readonly Queue<Volume> trend = new();
    DateTimeOffset last;
    bool enhanced;
    bool hadApi;
    string? source;

    public static Dictionary<string,Volume> ReadAdapters()
    {
        Dictionary<string,Volume> counters = [];
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is not
                (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet)) continue;
            try
            {
                if (!nic.GetIPProperties().GatewayAddresses.Any()) continue;
                var stats = nic.GetIPStatistics();
                counters[nic.Id] = new(stats.BytesReceived, stats.BytesSent);
            }
            catch (NetworkInformationException) { }
        }
        return counters;
    }

    public Sample Next(NetworkReport report, Dictionary<string,Volume> adapters, DateTimeOffset now,
        Dictionary<string,Volume>? events = null)
    {
        double seconds = (now-last).TotalSeconds;
        bool gap = seconds <= 0 || seconds > 60;
        Volume? rate = null;
        Volume delta = default;
        if (gap) trend.Clear();
        foreach (var (id, value) in adapters)
            if (!gap && interfaces.TryGetValue(id,out var old))
            {
                delta += value.Delta(old);
                rate = delta.Rate(seconds);
            }
        if (rate.HasValue) trend.Enqueue(rate.Value);
        while (trend.Count > 60) trend.Dequeue();
        interfaces = adapters;

        bool changed = enhanced != (events != null) || (events == null && report.Api != null && source != report.Api.Name);
        if (report.Api != null) source = report.Api.Name;
        if (changed) { totals.Clear(); sessions.Clear(); }
        enhanced = events != null;
        Dictionary<string,Volume> next = [];
        var increments = new Dictionary<string,Volume>(StringComparer.OrdinalIgnoreCase);
        if (events != null)
        {
            foreach (var (name,bytes) in events) increments[name] = bytes;
        }
        else foreach (var s in report.Api?.Sessions ?? [])
        {
            if (s.Id.Length == 0 || next.ContainsKey(s.Id)) continue;
            var app = s.Type.Equals("Inner",StringComparison.OrdinalIgnoreCase) ? "内核内部" :
                report.OwnersById.GetValueOrDefault(s.Id,"进程未知");
            var value = new Volume(s.Down,s.Up);
            next[s.Id] = value;
            // Don't count lifetime bytes on the first observation of an existing connection.
            var change = sessions.TryGetValue(s.Id, out var baseline) ? value.Delta(baseline) :
                !gap && !changed && hadApi && s.Started >= last && s.Started <= now ? value : default;
            increments[app] = increments.GetValueOrDefault(app) + change;
        }
        sessions = next;
        hadApi = report.Api?.HasSessions == true;
        last = now;
        foreach (var (app,value) in increments) totals[app] = totals.GetValueOrDefault(app) + value;
        var paths = report.Flows.GroupBy(f=>f.App,StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g=>g.Key, g=>string.Join("  /  ",g.Select(f=>f.Known ? f.Entry + " → " + f.Chain : "出口未确认").Distinct()),StringComparer.OrdinalIgnoreCase);
        var rows = paths.Keys.Union(totals.Keys,StringComparer.OrdinalIgnoreCase).Select(app =>
            new AppRate(app, gap || changed ? default : increments.GetValueOrDefault(app).Rate(seconds),
            totals.GetValueOrDefault(app), paths.GetValueOrDefault(app,"暂无活动路径"), totals.ContainsKey(app)))
            .OrderByDescending(a=>a.Speed.Total).ThenByDescending(a=>a.Sum.Total).ThenBy(a=>a.App).ToArray();
        return new(report,rate,rows,trend.ToArray(),now,enhanced,adapters.Count);
    }
}
