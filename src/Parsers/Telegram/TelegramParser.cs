using System.Text.RegularExpressions;

namespace FlyBox.Parsers;

internal sealed class TelegramParser() : SiteParser("Telegram", "t.me", "telegram.me", "telegram.dog")
{
    internal override bool IsPost(Uri url)=>
        TelegramPost(url)!=null;

    internal override void Validate(Uri url)
    {
        if(!MediaLinks.IsPost(url))
            throw new MediaError("请复制 Telegram 公开消息链接（t.me/频道名/消息编号）。不支持私密消息、邀请或评论链接。");
    }

    internal override bool IncludePlaylist(Uri url)=>url.Query=="";
    internal override string MissingMedia=>"Telegram 网页未提供公开视频，可能是纯文字、图片、已删除或需要登录的消息。";

    internal override MediaItem ReadMetadata(MediaItem item,string extractor,string id)
    {
        var page=item.Page;
        if(extractor!="TelegramEmbed" || id=="" || page.Query=="?single" && page.Segments[^1]!=id)
            throw new MediaError("未能确认 Telegram 消息编号，请检查链接并更新 yt-dlp。");
        // Pin album selections to their message instead of relying on playlist order.
        return item with
        {
            VideoId=id,
            SinglePage=new Uri(page,id+"?single"),
            MediaKey=$"Telegram|{page.Segments[1]}{id}"
        };
    }

    internal override Uri Normalize(Uri url)=>TelegramPost(url)??url;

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
}
