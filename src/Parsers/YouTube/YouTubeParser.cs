namespace FlyBox.Parsers;

internal sealed class YouTubeParser() : SiteParser("YouTube", "youtube.com", "youtu.be")
{
    internal override bool IsPost(Uri url)=>
        url.IdnHost is "youtu.be" or "www.youtu.be" ? Path(url,@"^/[\w-]{11}/?$") :
        Path(url,@"^/(?:shorts|embed|live)/[\w-]{11}(?:/|$)") || Path(url,@"^/watch/?$") && Query(url,@"[?&]v=[\w-]{11}(?:&|$)");
}
