using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FlyBox;

internal sealed record AutoSyncSummary(int Creators, int Added, int Downloaded, int Skipped, int Failed, string FinishedAt);

internal sealed class CivitaiAutoSync : IDisposable
{
    readonly App app;
    readonly CancellationTokenSource lifetime = new();
    int runningFlag;

    internal bool Running => Volatile.Read(ref runningFlag) != 0;
    internal event Action<AutoSyncSummary>? Completed;

    internal CivitaiAutoSync(App owner) => app = owner;

    internal void Start()
    {
        _ = LoopAsync(lifetime.Token);
    }

    async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            // 启动后先等待 90 秒，避开开机高峰再检查是否到期
            await Task.Delay(TimeSpan.FromSeconds(90), ct);
            while (!ct.IsCancellationRequested)
            {
                if (IsDue())
                    await RunOnceAsync(manual: false, ct);
                await Task.Delay(TimeSpan.FromMinutes(5), ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    bool IsDue()
    {
        var opts = app.Settings.Civitai;
        if (!opts.AutoSyncEnabled) return false;
        if (string.IsNullOrWhiteSpace(opts.DataFolder) || !Directory.Exists(opts.DataFolder)) return false;
        if (string.IsNullOrWhiteSpace(opts.ApiKey)) return false;
        int interval = Math.Clamp(opts.AutoSyncIntervalMinutes, 30, 1440);
        if (string.IsNullOrWhiteSpace(opts.LastAutoSyncAt)) return true;
        if (!DateTime.TryParseExact(opts.LastAutoSyncAt, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var last))
            return true;
        return DateTime.Now - last >= TimeSpan.FromMinutes(interval);
    }

    internal async Task<AutoSyncSummary?> RunOnceAsync(bool manual, CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref runningFlag, 1, 0) != 0) return null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, ct);
        try
        {
            var opts = app.Settings.Civitai;
            if (!manual && !opts.AutoSyncEnabled) return null;
            if (string.IsNullOrWhiteSpace(opts.DataFolder) || !Directory.Exists(opts.DataFolder)) return null;
            if (string.IsNullOrWhiteSpace(opts.ApiKey)) return null;
            if (app.IsCivitaiBusy) return null;

            int minRating = Math.Clamp(opts.AutoSyncMinRating, 1, 5);
            string baseModelFilter = opts.BaseModelFilter ?? "";
            string dataFolder = opts.DataFolder;
            string apiKey = opts.ApiKey;

            var db = new CivitaiDb(dataFolder);
            List<string> targets = await Task.Run(() => db.GetAutoSyncCreators(minRating), linked.Token);
            if (targets.Count == 0)
            {
                string now = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                opts.LastAutoSyncAt = now;
                app.Dispatcher.Invoke(app.Save);
                var empty = new AutoSyncSummary(0, 0, 0, 0, 0, now);
                Completed?.Invoke(empty);
                return empty;
            }

            var engine = new CivitaiSync(db, dataFolder, app.Settings.Media);
            int totalAdded = 0, totalDl = 0, totalFail = 0, totalSkipped = 0, done = 0;

            foreach (var creator in targets)
            {
                linked.Token.ThrowIfCancellationRequested();
                if (app.IsCivitaiBusy) break;
                try
                {
                    var (added, dl, fail, skipped) = await engine.SyncCreatorAsync(
                        creator, apiKey, fullSync: false, baseModelFilter, progress: null, linked.Token);
                    totalAdded += added;
                    totalDl += dl;
                    totalFail += fail;
                    totalSkipped += skipped;
                    done++;
                }
                catch (OperationCanceledException) { throw; }
                catch { }
                if (done < targets.Count)
                    await Task.Delay(800, linked.Token);
            }

            string finished = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            opts.LastAutoSyncAt = finished;
            app.Dispatcher.Invoke(app.Save);

            var summary = new AutoSyncSummary(done, totalAdded, totalDl, totalSkipped, totalFail, finished);
            if (totalDl > 0)
            {
                app.Dispatcher.Invoke(() =>
                    app.Notify($"Civitai 自动追更完成：{done} 位 {minRating}★ 画师共下载 {totalDl} 份新作品。"));
            }
            Completed?.Invoke(summary);
            return summary;
        }
        catch (OperationCanceledException) { return null; }
        catch { return null; }
        finally
        {
            Interlocked.Exchange(ref runningFlag, 0);
        }
    }

    public void Dispose()
    {
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
