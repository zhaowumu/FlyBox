namespace FlyBox.Parsers;

internal sealed class XHamsterParser() : SiteParser("xHamster", "xhamster.com")
{
    internal override bool Discreet=>true;
    internal override bool IsPost(Uri url)=>
        Path(url,@"^/(?:videos/[^/]+-[a-z0-9]+|movies/[a-z0-9]+/[^/]+\.html)/?$") ||
        Path(url,@"^/xembed\.php$") && Query(url,@"[?&]video=\d+(?:&|$)");
}
