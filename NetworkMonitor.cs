using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace FlyBox;

internal record Incident(DateTimeOffset When, string Level, string Title)
{
    public string Time => When.LocalDateTime.ToString("MM-dd  HH:mm:ss");
}

internal sealed class IncidentLog(string path)
{
    readonly Dictionary<string,int> streaks = [];
    readonly HashSet<string> open = [];
    public List<Incident> Items { get; private set; } = Load(path);
    public bool SaveFailed { get; private set; }
    static List<Incident> Load(string file)
    {
        try { return (JsonSerializer.Deserialize<List<Incident>>(File.ReadAllText(file)) ?? []).Where(x => x != null).Take(100).ToList(); }
        catch { return []; }
    }
    public void Observe(IEnumerable<Finding> issues, DateTimeOffset now)
    {
        var current = issues.Where(i=>i.Level is "留意" or "异常").DistinctBy(i=>i.Title).ToDictionary(i=>i.Title);
        bool changed = false;
        foreach (var key in current.Keys.Union(streaks.Keys).ToArray())
        {
            bool present = current.ContainsKey(key);
            int count = streaks.GetValueOrDefault(key);
            count = present ? Math.Max(0,count)+1 : Math.Min(0,count)-1;
            streaks[key] = Math.Clamp(count,-2,2);
            if (count >= 2 && open.Add(key))
            {
                Items.Insert(0,new(now,current[key].Level,key));
                changed = true;
            }
            if (count <= -2)
            {
                streaks.Remove(key);
                if (!open.Remove(key)) continue;
                Items.Insert(0,new(now,"恢复",key));
                changed = true;
            }
        }
        if (changed) Save();
    }
    public void Clear()
    {
        Items.Clear();
        Save();
    }
    void Save()
    {
        if (Items.Count > 100) Items.RemoveRange(100,Items.Count-100);
        try
        {
            if (Items.Count == 0) File.Delete(path);
            else
            {
                File.WriteAllText(path+".tmp",JsonSerializer.Serialize(Items));
                File.Move(path+".tmp",path,true);
            }
            SaveFailed = false;
        }
        catch { SaveFailed = true; }
    }
}

internal sealed class NetworkMonitor : IDisposable
{
    readonly DispatcherTimer timer = new();
    readonly CancellationTokenSource stop = new();
    readonly Dictionary<string,string> owners = [];
    TrafficMeter meter = new();
    readonly App app;
    bool busy;
    public IncidentLog History { get; }
    public SystemTraffic SystemMeter { get; } = new();
    public Sample? Latest { get; private set; }
    public event Action<Sample?>? Updated;
    public NetworkMonitor(App owner)
    {
        app = owner;
        History = new(Path.Combine(app.Root,"network-events.json"));
        timer.Tick += async (_,_) => await Refresh();
        SystemMeter.Changed += MeterChanged;
    }
    async void MeterChanged()
    {
        if (!stop.IsCancellationRequested) await Refresh();
    }
    public void SetWindow(bool opened)
    {
        timer.Stop();
        if (stop.IsCancellationRequested) return;
        if (!opened && !app.Settings.BackgroundMonitor)
        {
            SystemMeter.Dispose();
            Latest = null;
            if (!busy) owners.Clear();
            meter = new();
            Updated?.Invoke(null);
            return;
        }
        timer.Interval = TimeSpan.FromSeconds(opened ? 2 : 10);
        timer.Start();
        if (opened || Latest == null) _ = Refresh();
    }
    public async Task Refresh()
    {
        if (busy || stop.IsCancellationRequested || !timer.IsEnabled) return;
        busy = true;
        try
        {
            var data = await Task.Run(async () =>
            {
                var report = await NetworkReport.Capture(stop.Token,owners);
                return (report, counters: TrafficMeter.ReadAdapters());
            });
            if (!timer.IsEnabled) { owners.Clear(); return; }
            var report = data.report;
            if (data.counters.Count == 0)
                report = report with {Issues = [new("留意","未发现活动的网关网卡","请检查有线或无线网络连接。"), ..report.Issues]};
            var events = SystemMeter.Running ? SystemMeter.Drain() : null;
            Latest = meter.Next(report,data.counters,DateTimeOffset.Now,events);
            History.Observe(report.Issues,Latest.At);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        catch
        {
            Latest = null;
            if (timer.IsEnabled) History.Observe([new("异常","网络采样失败","")],DateTimeOffset.Now);
        }
        finally { busy = false; }
        if (timer.IsEnabled) Updated?.Invoke(Latest);
    }
    public void Dispose()
    {
        timer.Stop();
        stop.Cancel();
        SystemMeter.Changed -= MeterChanged;
        SystemMeter.Dispose();
    }
}
