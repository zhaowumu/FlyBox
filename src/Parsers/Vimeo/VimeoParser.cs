namespace FlyBox.Parsers;

internal sealed class VimeoParser() : SiteParser("Vimeo", "vimeo.com")
{
    internal override bool IsPost(Uri url)=>
        Path(url,@"^/(?:video/)?[0-9]+(?:/[a-z0-9]+)?/?$");
}
