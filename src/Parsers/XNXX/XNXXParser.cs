namespace FlyBox.Parsers;

internal sealed class XNXXParser() : SiteParser("XNXX", "xnxx.com")
{
    internal override bool Discreet=>true;
    internal override bool IsPost(Uri url)=>
        Path(url,@"^/video-?[a-z0-9]+/[^/]+/?$");
}
