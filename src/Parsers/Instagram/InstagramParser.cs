namespace FlyBox.Parsers;

internal sealed class InstagramParser() : SiteParser("Instagram", "instagram.com")
{
    internal override bool IsPost(Uri url)=>
        Path(url,@"^/(?:[^/]+/)?(?:reel|p|tv)/[\w-]+/?$");
}
