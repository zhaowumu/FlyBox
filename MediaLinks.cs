using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FlyBox;

internal sealed record MediaItem(Uri Page, string Title, string Author, string Source, Uri? File = null,
    Uri? Cover = null, bool Photo = false, int Index = 0, int Seconds = 0, int Height = 0, string VideoId = "")
{
    public bool Selected { get; set; } = true;
    public string TitleText => !Photo && Index>0 ? $"第 {Index} 条  ·  {Title}" : Title;
    internal bool Telegram => MediaLinks.Site(Page)=="Telegram";
    internal string Identity => VideoId=="" ? $"{Page.AbsoluteUri}|{Index}" :
        Telegram ? $"Telegram|{Page.Segments[1]}{VideoId}" : $"X|{VideoId}";
    public string Info => string.Join("   ·   ", new[] { MediaLinks.Site(Page), Source, Author,
        Photo ? $"图片 {Index}" : Height > 0 ? $"{Height}p" : "视频",
        Seconds > 0 ? TimeSpan.FromSeconds(Seconds).ToString("g") : "" }.Where(s=>s.Length>0));
}

internal static class MediaLinks
{
    public static Uri? Web(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var u) && u.Scheme is "http" or "https"
        && u.UserInfo.Length == 0 && u.HostNameType != UriHostNameType.Unknown ? u : null;

    public static Uri[] Extract(string text) => Regex.Matches(text, @"(?:https?://|(?<![\w./@-])(?:t\.me|telegram\.me)/)[^\s""'<>，。！？、；：【】（）《》“”‘’\u4e00-\u9fff]+", RegexOptions.IgnoreCase)
        .Select(m=>Web((m.Value.StartsWith('t') || m.Value.StartsWith('T') ? "https://" : "")+
            m.Value.TrimEnd('.',',',';',')',']','!','?'))).OfType<Uri>()
        .Select(Normalize).DistinctBy(u=>u.AbsoluteUri).ToArray();

    // Accept only public message permalinks. In particular, /login/<code> and
    // /c/<private channel>/<id> must never be forwarded to the extractor.
    static Uri? TelegramPost(Uri url)
    {
        if(!url.IsDefaultPort || url.UserInfo.Length>0) return null;
        var path=url.AbsolutePath;
        if(url.IdnHost is not ("t.me" or "www.t.me" or "telegram.me" or "www.telegram.me" or "telegram.dog" or "www.telegram.dog"))
        {
            if(!url.IdnHost.EndsWith(".t.me",StringComparison.Ordinal)) return null;
            path="/"+url.IdnHost[..^5]+path;
        }
        var match=Regex.Match(path,@"^/(?:s/)?([a-zA-Z][a-zA-Z0-9_]{1,31})/(?:[1-9][0-9]{0,9}/)?([1-9][0-9]{0,9})/?$");
        if(!match.Success) return null;
        string channel=match.Groups[1].Value.ToLowerInvariant();
        if(channel is "www" or "login" or "joinchat" or "proxy" or "socks" or "share" or "msg" or "contact" or "boost"
            or "confirmphone" or "invoice" or "addlist" or "addstickers" or "addemoji" or "addtheme" or "addstyle"
            or "setlanguage" or "giftcode" or "auction" or "auth" or "web" or "nft" or "bg" or "iv" or "msg_url") return null;
        var keys=url.Query.TrimStart('?').Split('&').Select(q=>Uri.UnescapeDataString(q.Split('=',2)[0]).ToLowerInvariant()).ToArray();
        if(keys.Any(k=>k is "comment" or "direct")) return null;
        string single=keys.Contains("single") ? "?single" : "";
        return new Uri($"https://t.me/{channel}/{match.Groups[2].Value}{single}");
    }

    // Canonicalize known post formats only. Keep all arguments on generic or signed CDN URLs.
    public static Uri Normalize(Uri url)
    {
        if(!url.IsDefaultPort) return url;
        if(Site(url)=="Telegram") return TelegramPost(url) ?? url;
        if(Site(url)=="X" && url.IdnHost!="t.co")
        {
            var match=Regex.Match(url.AbsolutePath,
                @"^/(?:(?:(?<user>[a-zA-Z0-9_]+)|i/web)/status(?:es)?|statuses|i/videos(?:/tweet)?|i/cards/tfw/v1)/(?<post>[0-9]{1,22})(?<part>/video/[1-9][0-9]?)?/?$");
            if(match.Success)
            {
                string account=match.Groups["user"].Success?match.Groups["user"].Value:"i";
                return new Uri($"https://x.com/{account}/status/{match.Groups["post"].Value}{match.Groups["part"].Value}");
            }
        }
        if(Site(url)=="Pornhub")
        {
            string key=url.AbsolutePath switch
            {
                "/view_video.php" or "/video/show" => Regex.Match(url.Query,@"(?:[?&])viewkey=([a-z0-9]{1,64})(?:&|$)").Groups[1].Value,
                _=>Regex.Match(url.AbsolutePath,@"^/embed/([a-z0-9]{1,64})/?$").Groups[1].Value
            };
            if(key.Length>0) return new Uri($"https://{url.IdnHost}/view_video.php?viewkey={key}");
        }
        return url;
    }

    internal static bool PrivateSite(Uri url) => Site(url) is "Pornhub" or "XVideos" or "XNXX" or "xHamster";

    internal static bool IsPost(Uri url)
    {
        if(!url.IsDefaultPort || url.IsLoopback || url.HostNameType!=UriHostNameType.Dns || !url.IdnHost.Contains('.')) return false;
        bool Path(string pattern)=>Regex.IsMatch(url.AbsolutePath,pattern,RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        bool Query(string pattern)=>Regex.IsMatch(url.Query,pattern,RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        string host=url.IdnHost;
        return Site(url) switch
        {
            "YouTube" => host is "youtu.be" or "www.youtu.be" ? Path(@"^/[\w-]{11}/?$") :
                Path(@"^/(?:shorts|embed|live)/[\w-]{11}(?:/|$)") || Path(@"^/watch/?$") && Query(@"[?&]v=[\w-]{11}(?:&|$)"),
            "X" => host=="x.com" && Path(@"^/\w+/status/[0-9]+(?:/video/[1-9][0-9]?)?/?$"),
            "Telegram" => TelegramPost(url)!=null,
            "Pornhub" => Path(@"^/view_video\.php$") && Query(@"^\?viewkey=[a-z0-9]{1,64}$"),
            "XVideos" => Path(@"^/(?:video\.?[a-z0-9]+/[^/]+|embedframe/[a-z0-9]+)/?$"),
            "XNXX" => Path(@"^/video-?[a-z0-9]+/[^/]+/?$"),
            "xHamster" => Path(@"^/(?:videos/[^/]+-[a-z0-9]+|movies/[a-z0-9]+/[^/]+\.html)/?$") ||
                Path(@"^/xembed\.php$") && Query(@"[?&]video=\d+(?:&|$)"),
            "TikTok" => Path(@"^/(?:@[^/]+/video/\d+|t/[\w-]+)/?$") ||
                host is "vm.tiktok.com" or "vt.tiktok.com" && Path(@"^/[\w-]+/?$"),
            "Instagram" => Path(@"^/(?:[^/]+/)?(?:reel|p|tv)/[\w-]+/?$"),
            "Reddit" => Path(@"^/(?:r/[^/]+/)?comments/[a-z0-9]+(?:/|$)") ||
                host is "v.redd.it" or "redd.it" && Path(@"^/[a-z0-9]+/?$"),
            "Vimeo" => Path(@"^/(?:video/)?[0-9]+(?:/[a-z0-9]+)?/?$"),
            "哔哩哔哩" => host=="b23.tv" ? Path(@"^/[\w-]+/?$") : Path(@"^/(?:video/(?:BV[\w]+|av\d+)|bangumi/play/(?:ep|ss)\d+)(?:/|$)"),
            "抖音" => host=="v.douyin.com" ? Path(@"^/[\w-]+/?$") :
                Path(@"^/(?:share/)?(?:video|note)/\d+(?:/|$)") || Query(@"[?&]modal_id=\d+(?:&|$)"),
            "快手" => host=="v.kuaishou.com" ? Path(@"^/[\w-]+/?$") :
                Path(@"^/(?:short-video|fw/photo|photo|s)/[\w-]+(?:/|$)"),
            "小红书" => host is "xhslink.com" or "www.xhslink.com" ? Path(@"^/(?:[a-z]/)?[\w-]+/?$") :
                Path(@"^/(?:explore|discovery/item|search_result)/[a-f0-9]{16,32}(?:/|$)"),
            _ => Path(@"\.(?:mp4|webm|mov|m4v|m3u8)$")
        };
    }

    public static string Site(Uri url)
    {
        bool Is(string host) => url.IdnHost == host || url.IdnHost.EndsWith("." + host, StringComparison.OrdinalIgnoreCase);
        if (Is("douyin.com") || Is("iesdouyin.com")) return "抖音";
        if (Is("kuaishou.com") || Is("gifshow.com") || Is("chenzhongtech.com")) return "快手";
        if (Is("xiaohongshu.com") || Is("xhslink.com")) return "小红书";
        if (Is("x.com") || Is("twitter.com") || Is("t.co")) return "X";
        if (Is("t.me") || Is("telegram.me") || Is("telegram.dog")) return "Telegram";
        if (Is("bilibili.com") || Is("b23.tv")) return "哔哩哔哩";
        if (Is("youtube.com") || Is("youtu.be")) return "YouTube";
        if (Is("pornhub.com") || Is("pornhub.net") || Is("pornhub.org")) return "Pornhub";
        if (Is("xvideos.com") || Is("xvideos.es")) return "XVideos";
        if (Is("xnxx.com")) return "XNXX";
        if (Is("xhamster.com")) return "xHamster";
        if (Is("tiktok.com")) return "TikTok";
        if (Is("instagram.com")) return "Instagram";
        if (Is("reddit.com") || Is("redd.it")) return "Reddit";
        if (Is("vimeo.com")) return "Vimeo";
        return url.IdnHost;
    }

    // Parse embedded data as JSON only. Never execute scripts from a share page.
    static readonly Regex State = new(@"(?:window\.)?(?:__INITIAL_STATE__|__APOLLO_STATE__|_ROUTER_DATA|__INITIAL_DATA__|__INIT_STATE__|INIT_STATE)\s*=\s*|<script\b[^>]*\bid=[""'](?:RENDER_DATA|__NEXT_DATA__)[""'][^>]*>\s*", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    static IEnumerable<JsonElement> Documents(string page)
    {
        foreach (Match match in State.Matches(page).Cast<Match>().Take(10))
        {
            var start = match.Index + match.Length;
            var end = page.IndexOf("</script", start, StringComparison.OrdinalIgnoreCase);
            var raw = page[start..(end<0?page.Length:end)].TrimStart();
            if (raw.StartsWith("%7B", StringComparison.OrdinalIgnoreCase)) raw = Uri.UnescapeDataString(raw);
            if (!raw.StartsWith('{')) continue;
            JsonElement data;
            try { data = Parse(raw); }
            catch (JsonException) { continue; }
            yield return data;
        }

        static JsonElement Parse(string raw)
        {
            // Some notes contain bare undefined values outside quoted strings.
            if (raw.Contains("undefined",StringComparison.Ordinal))
                raw = Regex.Replace(raw, @"""(?:[^""\\]|\\.)*""|\bundefined\b", m=>m.Value=="undefined"?"null":m.Value, RegexOptions.None, TimeSpan.FromSeconds(1));
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(raw));
            return JsonElement.ParseValue(ref reader);
        }
    }

    internal static JsonElement Get(this JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) ? v : default;
    internal static string Str(this JsonElement el, params string[] names)
    {
        foreach (var name in names)
        {
            var value = el.Get(name);
            if (value.ValueKind is JsonValueKind.String or JsonValueKind.Number && value.ToString().Length>0)
                return value.ToString();
        }
        return "";
    }
    internal static IEnumerable<JsonElement> ArrayItems(this JsonElement el) =>
        el.ValueKind == JsonValueKind.Array ? el.EnumerateArray() : [];
    static IEnumerable<JsonElement> Nodes(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Object)
        {
            yield return el;
            foreach (var child in el.EnumerateObject())
                foreach (var node in Nodes(child.Value)) yield return node;
        }
        else foreach (var child in el.ArrayItems())
            foreach (var node in Nodes(child)) yield return node;
    }

    static Uri? Url(JsonElement o)
    {
        if (o.ValueKind == JsonValueKind.String) return Web(o.GetString());
        if (o.ValueKind == JsonValueKind.Array) return o.ArrayItems().Select(Url).FirstOrDefault(u=>u!=null);
        if (o.ValueKind != JsonValueKind.Object) return null;
        return Web(o.Str("masterUrl","urlDefault","url","src","playUrl")) ?? Url(o.Get("url_list")) ?? Url(o.Get("urlList"));
    }

    public static List<MediaItem> Native(Uri original, Uri final, string html)
    {
        var site = Site(original);
        if (site != Site(final) || site is not ("快手" or "抖音" or "小红书")) return [];
        var expected = Regex.Match(final.AbsolutePath, @"/(?:explore|discovery/item|video|note|short-video|photo)/([\w-]+)").Groups[1].Value;
        foreach (var doc in Documents(html))
        foreach (var node in Nodes(doc).Take(18000))
        {
            // A mobile Kuaishou share wraps one photo and its album together.
            // Its numeric photoId is distinct from the public share token.
            bool share=site=="快手" && final.AbsolutePath.StartsWith("/fw/photo/",StringComparison.Ordinal)
                && node.Str("result")=="1" && node.Get("photo").ValueKind==JsonValueKind.Object;
            var entry=share?node.Get("photo"):node;
            var id = site switch
            {
                "小红书" => entry.Str("noteId","note_id"),
                "快手" => entry.Str("photoId","photo_id"),
                _ => entry.Str("aweme_id","awemeId")
            };
            if (id.Length == 0 || (!share && expected.Length>0 && expected!=id)) continue;
            var video = entry.Get("video");
            var images = entry.Get(site=="小红书" ? "imageList" : "images");
            Uri? file = site switch
            {
                "小红书" => Url(video.Get("media").Get("stream").Get("h264")) ?? Url(video.Get("media").Get("stream").Get("h265")),
                "快手" => Url(entry.Get("mainMvUrls")) ?? Web(entry.Str("photoUrl","playUrl","play_url")) ??
                    Url(entry.Get("videoResource").Get("h264").Get("adaptationSet").ArrayItems().FirstOrDefault().Get("representation")),
                _ => Url(video.Get("play_addr")) ?? Url(video.Get("playAddr"))
            };
            string title = entry.Str("title","caption","desc","description").Trim();
            if (title.Length==0) title = site + " " + id;
            var author = entry.Get(site=="小红书"?"user":"author").Str("nickname","name");
            if(author.Length==0) author = entry.Str("userName","authorName");
            var cover = Url(video.Get("cover")) ?? Url(entry.Get("coverUrls")) ?? Url(entry.Get("coverUrl")) ?? Url(images);
            if (file!=null)
                return [new(original,title,author,"内置解析",file,cover)];
            if (site=="小红书" && (entry.Str("type")=="video" || video.ValueKind==JsonValueKind.Object)) continue;
            var urls=images.ArrayItems().Select(Url);
            if(share)
            {
                var atlas=node.Get("atlas");
                var cdn=atlas.Get("cdn").ArrayItems().FirstOrDefault().ToString();
                if(Uri.CheckHostName(cdn)==UriHostNameType.Dns)
                    urls=atlas.Get("list").ArrayItems().Select(v=>v.ToString()).Where(p=>p.StartsWith('/'))
                        .Select(p=>Web("https://"+cdn+p));
            }
            var photos = urls.OfType<Uri>().DistinctBy(x=>x.AbsoluteUri).Take(100)
                .Select((url,i)=>new MediaItem(original,title,author,"内置解析",url,url,true,i+1)).ToList();
            if(photos.Count>0) return photos;
        }
        var fields = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match tag in Regex.Matches(html, @"<meta\s[^>]{1,4096}>", RegexOptions.IgnoreCase))
        {
            var attributes = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match a in Regex.Matches(tag.Value, @"(\w+)\s*=\s*([""'])(.*?)\2"))
                attributes[a.Groups[1].Value] = WebUtility.HtmlDecode(a.Groups[3].Value);
            if (attributes.TryGetValue("property",out var key) && attributes.TryGetValue("content",out var value))
                fields.TryAdd(key,value);
        }
        var direct = Web(fields.GetValueOrDefault("og:video:secure_url") ?? fields.GetValueOrDefault("og:video:url") ?? fields.GetValueOrDefault("og:video"));
        if (direct==null) return [];
        return [new(original,fields.GetValueOrDefault("og:title") ?? site,"","公开页面",direct,Web(fields.GetValueOrDefault("og:image")))];
    }
}
