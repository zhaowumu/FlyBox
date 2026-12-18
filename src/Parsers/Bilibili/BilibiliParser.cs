namespace FlyBox.Parsers;

internal sealed class BilibiliParser() : SiteParser("哔哩哔哩", "bilibili.com", "b23.tv")
{
    internal override bool IsPost(Uri url)=>
        url.IdnHost=="b23.tv" ? Path(url,@"^/[\w-]+/?$") : Path(url,@"^/(?:video/(?:BV[\w]+|av\d+)|bangumi/play/(?:ep|ss)\d+)(?:/|$)");
}
