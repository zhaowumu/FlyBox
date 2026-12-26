using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FlyBox;

internal sealed record SyncProgress(double Percent, string Text);

internal sealed class CivitaiSync(CivitaiDb db, string dataFolder, MediaOptions network)
{
    const string BaseHost = "https://civitai.red";
    const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    HttpClient CreateHttp(string apiKey, TimeSpan timeout)
    {
        var target = new Uri(BaseHost);
        IWebProxy? proxy = null;
        bool useProxy = false;
        if (network.Route == 2)
        {
            useProxy = true;
            proxy = new WebProxy($"http://127.0.0.1:{network.Port}");
        }
        else if (network.Route == 0)
        {
            var sys = HttpClient.DefaultProxy;
            if (!sys.IsBypassed(target) && sys.GetProxy(target) is Uri u && u != target &&
                u.Scheme is ("http" or "https" or "socks5") && u.UserInfo.Length == 0)
            {
                useProxy = true;
                proxy = new WebProxy(u.GetLeftPart(UriPartial.Authority));
            }
        }
        var handler = new HttpClientHandler
        {
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            UseProxy = useProxy,
            Proxy = proxy,
            MaxAutomaticRedirections = 8,
            MaxConnectionsPerServer = 8
        };
        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        if (!string.IsNullOrWhiteSpace(apiKey))
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        return client;
    }

    public async Task<(int NewRecords, int Downloaded, int Failed, int Skipped)> SyncCreatorAsync(
        string creator, string apiKey, bool fullSync, string? baseModelFilter,
        IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        using var apiClient = CreateHttp(apiKey, TimeSpan.FromSeconds(30));
        var knownIds = db.GetCreatorKnownIds(creator);

        string? nextUrl;
        if (fullSync)
        {
            var savedCursor = db.GetSyncCursor(creator);
            nextUrl = !string.IsNullOrWhiteSpace(savedCursor) && savedCursor.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? savedCursor
                : $"{BaseHost}/api/v1/images?username={Uri.EscapeDataString(creator)}&limit=100&nsfw=X&browsingLevel=31&period=AllTime&sort=Oldest";
        }
        else
        {
            nextUrl = $"{BaseHost}/api/v1/images?username={Uri.EscapeDataString(creator)}&limit=100&nsfw=X&browsingLevel=31&period=AllTime&sort=Newest";
        }

        int page = 0;
        int addedTotal = 0;
        List<CivitaiImageRecord> batch = [];

        while (!string.IsNullOrWhiteSpace(nextUrl))
        {
            ct.ThrowIfCancellationRequested();
            page++;
            progress?.Report(new(0, $"[{creator}] 同步元数据第 {page} 页（已发现新记录 {addedTotal} 条）…"));

            string body = await GetJsonWithRetryAsync(apiClient, nextUrl, ct);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0)
                break;

            int newInPage = 0;
            foreach (var item in items.EnumerateArray())
            {
                string id = item.TryGetProperty("id", out var idEl) ? idEl.ToString() : "";
                string url = item.TryGetProperty("url", out var uEl) ? uEl.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(url)) continue;
                string nsfw = item.TryGetProperty("nsfwLevel", out var nEl) ? nEl.ToString() : "Normal";
                int browsing = item.TryGetProperty("browsingLevel", out var bEl) && bEl.TryGetInt32(out int bv) ? bv : CivitaiDb.InferBrowsingLevel(nsfw);
                long postId = item.TryGetProperty("postId", out var pidEl) && pidEl.TryGetInt64(out long pv) ? pv : 0;
                int width = item.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out int wv) ? wv : 0;
                int height = item.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out int hv) ? hv : 0;
                string baseModel = item.TryGetProperty("baseModel", out var bmEl) && bmEl.ValueKind == JsonValueKind.String ? bmEl.GetString() ?? "" : "";
                string type = item.TryGetProperty("type", out var tEl) ? tEl.GetString() ?? "image" : "image";
                string created = item.TryGetProperty("createdAt", out var cEl) ? cEl.GetString() ?? "" : "";
                string? prompt = null;
                if (item.TryGetProperty("meta", out var metaEl) && metaEl.ValueKind == JsonValueKind.Object &&
                    metaEl.TryGetProperty("prompt", out var pEl) && pEl.ValueKind == JsonValueKind.String)
                    prompt = pEl.GetString();

                batch.Add(new(id, creator, url, SanitizeFolder(nsfw), type, created, prompt, postId, browsing, width, height, baseModel));
                if (knownIds.Add(id))
                {
                    newInPage++;
                    addedTotal++;
                }
            }

            string? nextPageUrl = null;
            if (root.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object)
            {
                if (meta.TryGetProperty("nextPage", out var np) && np.ValueKind == JsonValueKind.String)
                    nextPageUrl = np.GetString();
                else if (meta.TryGetProperty("nextCursor", out var nc) && nc.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                {
                    string cval = nc.ToString();
                    if (!string.IsNullOrWhiteSpace(cval))
                        nextPageUrl = $"{BaseHost}/api/v1/images?username={Uri.EscapeDataString(creator)}&limit=100&nsfw=X&browsingLevel=31&period=AllTime&sort={(fullSync ? "Oldest" : "Newest")}&cursor={Uri.EscapeDataString(cval)}";
                }
            }

            if (fullSync && page % 3 == 0)
            {
                FlushBatch(creator, batch);
                db.SetSyncState(creator, nextPageUrl, false);
            }

            // 快速追更：如果这一页已经全是本地已知记录，直接停止翻页！
            if (!fullSync && newInPage == 0)
                break;

            nextUrl = nextPageUrl;
            if (!string.IsNullOrWhiteSpace(nextUrl))
                await Task.Delay(260, ct);
        }

        FlushBatch(creator, batch);
        db.SetSyncState(creator, null, true);

        // 下载所有缺失且未忽略的媒体（按底模过滤）
        var allPending = db.GetPendingDownloads(creator);
        var pending = string.IsNullOrWhiteSpace(baseModelFilter)
            ? allPending
            : allPending.Where(item => MatchesBaseModel(item.BaseModel, baseModelFilter)).ToList();
        int skipped = allPending.Count - pending.Count;

        if (pending.Count == 0)
        {
            string skipNote = skipped > 0 ? $"，底模过滤跳过 {skipped} 份" : "";
            progress?.Report(new(100, $"[{creator}] 已是最新（新增 {addedTotal} 条{skipNote}，无需下载）。"));
            return (addedTotal, 0, 0, skipped);
        }

        var (downloaded, failed) = await DownloadPendingAsync(creator, pending, apiKey, progress, ct);
        return (addedTotal, downloaded, failed, skipped);
    }

    internal static bool MatchesBaseModel(string? baseModel, string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return true;
        string bm = (baseModel ?? "").Trim();
        string f = filter.Trim();
        if (f.StartsWith('!'))
        {
            var excludes = f[1..].Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (bm.Length == 0) return true;
            return !excludes.Any(ex => bm.Contains(ex, StringComparison.OrdinalIgnoreCase));
        }
        var includes = f.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (includes.Length == 0) return true;
        return bm.Length > 0 && includes.Any(inc => bm.Contains(inc, StringComparison.OrdinalIgnoreCase));
    }

    void FlushBatch(string creator, List<CivitaiImageRecord> batch)
    {
        if (batch.Count == 0) return;
        db.UpsertMediaBatch(creator, batch);
        batch.Clear();
    }

    async Task<(int Downloaded, int Failed)> DownloadPendingAsync(
        string creator, List<CivitaiImageRecord> pending, string apiKey,
        IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        using var dlClient = CreateHttp("", TimeSpan.FromSeconds(60));
        using var sem = new SemaphoreSlim(6);
        int total = pending.Count;
        int done = 0, ok = 0, fail = 0;

        var tasks = pending.Select(async item =>
        {
            await sem.WaitAsync(ct);
            try
            {
                bool saved = await DownloadOneAsync(dlClient, item, ct);
                if (saved) Interlocked.Increment(ref ok);
                else Interlocked.Increment(ref fail);
            }
            catch (OperationCanceledException) { throw; }
            catch { Interlocked.Increment(ref fail); }
            finally
            {
                sem.Release();
                int cur = Interlocked.Increment(ref done);
                progress?.Report(new(cur * 100.0 / total, $"[{creator}] 下载中：{cur} / {total}（成功 {Volatile.Read(ref ok)}，失败 {Volatile.Read(ref fail)}）"));
            }
        }).ToArray();

        await Task.WhenAll(tasks);
        return (ok, fail);
    }

    async Task<bool> DownloadOneAsync(HttpClient client, CivitaiImageRecord item, CancellationToken ct)
    {
        string ext = ExtractExtension(item.Url, item.MediaType);
        string folder = Path.Combine(dataFolder, SanitizeFolder(item.Creator), SanitizeFolder(item.NsfwLevel));
        Directory.CreateDirectory(folder);
        string dest = Path.Combine(folder, $"{item.Id}.{ext}");
        string part = dest + ".part";

        if (File.Exists(dest) && new FileInfo(dest).Length > 0)
        {
            db.MarkDownloaded(item.Id, dest);
            return true;
        }

        for (int attempt = 0; attempt < 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var resp = await client.GetAsync(item.Url, HttpCompletionOption.ResponseHeadersRead, ct);
                if ((int)resp.StatusCode is 429 or >= 500 && attempt < 2)
                {
                    await Task.Delay(900 * (attempt + 1), ct);
                    continue;
                }
                if (!resp.IsSuccessStatusCode) return false;

                await using (var src = await resp.Content.ReadAsStreamAsync(ct))
                await using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                    await src.CopyToAsync(dst, ct);

                if (new FileInfo(part).Length == 0) { File.Delete(part); return false; }
                File.Move(part, dest, true);
                db.MarkDownloaded(item.Id, dest);
                return true;
            }
            catch (OperationCanceledException)
            {
                try { if (File.Exists(part)) File.Delete(part); } catch { }
                throw;
            }
            catch when (attempt < 2)
            {
                try { if (File.Exists(part)) File.Delete(part); } catch { }
                await Task.Delay(700 * (attempt + 1), ct);
            }
            catch
            {
                try { if (File.Exists(part)) File.Delete(part); } catch { }
                return false;
            }
        }
        return false;
    }

    static async Task<string> GetJsonWithRetryAsync(HttpClient client, string url, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            using var resp = await client.GetAsync(url, ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
                throw new InvalidOperationException("API Key 无效或已过期（401）。");
            if ((int)resp.StatusCode is 429 or >= 500 && attempt < 3)
            {
                await Task.Delay(1200 * (attempt + 1), ct);
                continue;
            }
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsStringAsync(ct);
        }
        throw new InvalidOperationException("请求 civitai.red 多次失败，请稍后重试。");
    }

    static string ExtractExtension(string url, string mediaType)
    {
        string clean = url.Split('?')[0];
        int dot = clean.LastIndexOf('.');
        if (dot > clean.LastIndexOf('/') && dot < clean.Length - 1)
        {
            string ext = clean[(dot + 1)..].ToLowerInvariant();
            if (ext.Length is >= 2 and <= 5 && ext.All(char.IsLetterOrDigit))
                return ext;
        }
        return mediaType.Equals("video", StringComparison.OrdinalIgnoreCase) ? "mp4" : "jpeg";
    }

    static string SanitizeFolder(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Normal";
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Where(c => !invalid.Contains(c)).ToArray()).Trim();
        return clean.Length > 0 ? clean : "Normal";
    }
}
