namespace FlyBox.Parsers;

internal sealed class RedditParser() : SiteParser("Reddit", "reddit.com", "redd.it")
{
    internal override bool IsPost(Uri url)=>
        Path(url,@"^/(?:r/[^/]+/)?comments/[a-z0-9]+(?:/|$)") ||
        url.IdnHost is "v.redd.it" or "redd.it" && Path(url,@"^/[a-z0-9]+/?$");
}
