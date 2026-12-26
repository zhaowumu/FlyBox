using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FlyBox;

internal sealed record CivitaiCreator(long Id, string Username, string? AvatarId = null);
internal sealed record CivitaiPreviewItem(string ThumbUrl, string FullUrl);

internal sealed class CivitaiClient(MediaOptions network)
{
    public const string BaseHost = "https://civitai.red";
    const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    internal HttpClient CreateHttp(string apiKey, string? referer = null)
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
            MaxAutomaticRedirections = 5
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(apiKey))
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        if (!string.IsNullOrEmpty(referer))
            client.DefaultRequestHeaders.Referrer = new Uri(referer);
        return client;
    }

    public async Task<(bool Ok, string Username, string Message)> VerifyKeyAsync(string apiKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return (false, "", "请先输入 Civitai API Key。");
        using var client = CreateHttp(apiKey);
        try
        {
            using var resp = await client.GetAsync($"{BaseHost}/api/v1/me", ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
                return (false, "", "API Key 无效或已过期（401）。");
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            string username = root.TryGetProperty("username", out var u) ? u.GetString() ?? "" : "";
            string status = root.TryGetProperty("status", out var s) ? s.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(username))
                return (false, "", "接口返回成功，但未获取到用户名。");
            return (true, username, $"验证通过：{username}" + (status.Length > 0 ? $"（{status}）" : ""));
        }
        catch (OperationCanceledException) { throw; }
        catch (HttpRequestException ex)
        {
            return (false, "", $"连接 civitai.red 失败（{ex.StatusCode?.ToString() ?? "网络异常"}），请检查网络或代理设置。");
        }
        catch
        {
            return (false, "", "解析账号信息失败，请稍后重试。");
        }
    }

    public async Task<List<CivitaiCreator>> FetchFollowingAsync(
        string username, string apiKey,
        IProgress<(int Page, int TotalPages, int Count)>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(username))
            throw new InvalidOperationException("请先填写 Civitai 用户名或点击「验证并获取用户名」。");

        using var client = CreateHttp(apiKey, $"{BaseHost}/user/{Uri.EscapeDataString(username.Trim())}/following");
        client.DefaultRequestHeaders.Add("x-trpc-source", "react");

        Dictionary<string, CivitaiCreator> unique = new(StringComparer.OrdinalIgnoreCase);
        int page = 1;
        int totalPages = 1;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var payload = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["0"] = new
                {
                    json = new
                    {
                        username = username.Trim(),
                        type = "following",
                        page,
                        limit = 50
                    }
                }
            });
            var url = $"{BaseHost}/api/trpc/user.getList?batch=1&input={Uri.EscapeDataString(payload)}";

            string body = await GetWithRetryAsync(client, url, ct);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var entry = root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0 ? root[0] : root;

            if (!entry.TryGetProperty("result", out var res) ||
                !res.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("json", out var json))
                break;

            if (json.TryGetProperty("totalPages", out var tp) && tp.TryGetInt32(out int parsedPages) && parsedPages > 0)
                totalPages = parsedPages;

            if (!json.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0)
                break;

            foreach (var item in items.EnumerateArray())
            {
                string name = item.TryGetProperty("username", out var un) ? un.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(name)) continue;
                long id = item.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out long v) ? v : 0;
                string? avatar = null;
                if (item.TryGetProperty("profilePicture", out var pp) && pp.ValueKind == JsonValueKind.Object &&
                    pp.TryGetProperty("url", out var av))
                    avatar = av.GetString();
                unique[name] = new CivitaiCreator(id, name, avatar);
            }

            progress?.Report((page, totalPages, unique.Count));
            if (page >= totalPages) break;
            page++;
            await Task.Delay(180, ct);
        }

        return unique.Values.OrderBy(c => c.Username, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<List<CivitaiPreviewItem>> FetchCreatorPreviewUrlsAsync(
        HttpClient client, string username, int limit, CancellationToken ct)
    {
        int fetchCount = Math.Clamp(limit * 4, 12, 30);
        var url = $"{BaseHost}/api/v1/images?username={Uri.EscapeDataString(username.Trim())}&limit={fetchCount}&nsfw=X&browsingLevel=31&period=AllTime&sort=Newest";
        string body = await GetWithRetryAsync(client, url, ct);
        using var doc = JsonDocument.Parse(body);
        return ExtractDistinctPreviews(doc.RootElement, limit);
    }

    public async Task<(int NewCount, bool HasMore, List<CivitaiPreviewItem> Previews)> ProbeCreatorUpdatesAsync(
        HttpClient client, string username, HashSet<string> knownIds, int previewLimit, CancellationToken ct)
    {
        const int probeLimit = 20;
        var url = $"{BaseHost}/api/v1/images?username={Uri.EscapeDataString(username.Trim())}&limit={probeLimit}&nsfw=X&browsingLevel=31&period=AllTime&sort=Newest";
        string body = await GetWithRetryAsync(client, url, ct);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var previews = ExtractDistinctPreviews(root, previewLimit);

        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return (0, false, previews);

        int newCount = 0;
        bool hitKnown = false;
        int total = 0;
        foreach (var item in items.EnumerateArray())
        {
            string id = item.TryGetProperty("id", out var idEl) ? idEl.ToString() : "";
            if (string.IsNullOrWhiteSpace(id)) continue;
            total++;
            if (knownIds.Contains(id))
            {
                hitKnown = true;
                break;
            }
            newCount++;
        }
        bool hasMore = !hitKnown && total >= probeLimit;
        return (newCount, hasMore, previews);
    }

    static List<CivitaiPreviewItem> ExtractDistinctPreviews(JsonElement root, int limit)
    {
        List<CivitaiPreviewItem> picked = [];
        List<CivitaiPreviewItem> fallback = [];
        HashSet<long> seenPosts = [];
        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return picked;

        foreach (var item in items.EnumerateArray())
        {
            string type = item.TryGetProperty("type", out var tEl) ? tEl.GetString() ?? "image" : "image";
            if (type.Equals("video", StringComparison.OrdinalIgnoreCase)) continue;
            string imgUrl = item.TryGetProperty("url", out var uEl) ? uEl.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(imgUrl)) continue;
            if (imgUrl.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
                imgUrl.EndsWith(".webm", StringComparison.OrdinalIgnoreCase))
                continue;
            long postId = item.TryGetProperty("postId", out var pEl) && pEl.TryGetInt64(out long pv) ? pv : 0;
            var entry = new CivitaiPreviewItem(ToThumbnailUrl(imgUrl, 300), imgUrl);
            if (picked.Count < limit && (postId <= 0 || seenPosts.Add(postId)))
                picked.Add(entry);
            else if (fallback.Count < limit)
                fallback.Add(entry);
        }
        foreach (var entry in fallback)
        {
            if (picked.Count >= limit) break;
            picked.Add(entry);
        }
        return picked;
    }

    public async Task<(bool Ok, string Message)> UnfollowCreatorAsync(long targetUserId, string apiKey, CancellationToken ct)
    {
        if (targetUserId <= 0)
            return (false, "缺少该画师的 Civitai ID，请先点击「刷新关注列表」。");
        if (string.IsNullOrWhiteSpace(apiKey))
            return (false, "请先配置 Civitai API Key。");

        using var client = CreateHttp(apiKey, $"{BaseHost}/");
        client.DefaultRequestHeaders.Add("x-trpc-source", "react");
        var url = $"{BaseHost}/api/trpc/user.toggleFollow";
        var payload = JsonSerializer.Serialize(new { json = new { targetUserId } });

        try
        {
            for (int step = 0; step < 2; step++)
            {
                using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
                using var resp = await client.PostAsync(url, content, ct);
                if (resp.StatusCode == HttpStatusCode.Unauthorized)
                    return (false, "API Key 无效或无权限（401）。");
                resp.EnsureSuccessStatusCode();
                string body = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(body);
                bool following = doc.RootElement.TryGetProperty("result", out var res) &&
                    res.TryGetProperty("data", out var data) &&
                    data.TryGetProperty("json", out var json) &&
                    json.TryGetProperty("following", out var f) &&
                    f.ValueKind == JsonValueKind.True;
                if (!following)
                    return (true, "已取消关注。");
            }
            return (false, "取消关注未生效，请稍后重试。");
        }
        catch (OperationCanceledException) { throw; }
        catch (HttpRequestException ex)
        {
            return (false, $"请求失败（{ex.StatusCode?.ToString() ?? "网络异常"}）。");
        }
        catch (Exception ex)
        {
            return (false, "取关失败：" + ex.Message);
        }
    }

    static string ToThumbnailUrl(string url, int width)
    {
        if (Regex.IsMatch(url, @"/width=\d+/", RegexOptions.IgnoreCase))
            return Regex.Replace(url, @"/width=\d+/", $"/width={width}/", RegexOptions.IgnoreCase);
        if (Regex.IsMatch(url, @"/original=true/", RegexOptions.IgnoreCase))
            return Regex.Replace(url, @"/original=true/", $"/width={width}/", RegexOptions.IgnoreCase);
        return url;
    }

    static async Task<string> GetWithRetryAsync(HttpClient client, string url, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            using var resp = await client.GetAsync(url, ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
                throw new InvalidOperationException("认证失败（401），请检查 API Key 是否有效。");
            if ((int)resp.StatusCode is 429 or >= 500 && attempt < 2)
            {
                await Task.Delay(800 * (attempt + 1), ct);
                continue;
            }
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsStringAsync(ct);
        }
        throw new InvalidOperationException("请求 civitai.red 多次失败，请稍后重试。");
    }
}
