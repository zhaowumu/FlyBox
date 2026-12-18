namespace FlyBox.Parsers;

internal sealed class XVideosParser() : SiteParser("XVideos", "xvideos.com", "xvideos.es")
{
    internal override bool Discreet=>true;
    internal override bool IsPost(Uri url)=>
        Path(url,@"^/(?:video\.?[a-z0-9]+/[^/]+|embedframe/[a-z0-9]+)/?$");
}
