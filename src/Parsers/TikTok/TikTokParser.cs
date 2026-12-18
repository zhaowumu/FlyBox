namespace FlyBox.Parsers;

internal sealed class TikTokParser() : SiteParser("TikTok", "tiktok.com")
{
    internal override bool IsPost(Uri url)=>
        Path(url,@"^/(?:@[^/]+/video/\d+|t/[\w-]+)/?$") ||
        url.IdnHost is "vm.tiktok.com" or "vt.tiktok.com" && Path(url,@"^/[\w-]+/?$");
}
