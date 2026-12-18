using System.Text.RegularExpressions;

namespace FlyBox.Parsers;

internal sealed class PornhubParser() : SiteParser("Pornhub", "pornhub.com", "pornhub.net", "pornhub.org")
{
    internal override bool Discreet=>true;
    internal override bool IsPost(Uri url)=>
        Path(url,@"^/view_video\.php$") && Query(url,@"^\?viewkey=[a-z0-9]{1,64}$");

    internal override Uri Normalize(Uri url)
    {
        string key=url.AbsolutePath switch
        {
            "/view_video.php" or "/video/show" => Regex.Match(url.Query,@"(?:[?&])viewkey=([a-z0-9]{1,64})(?:&|$)").Groups[1].Value,
            _=>Regex.Match(url.AbsolutePath,@"^/embed/([a-z0-9]{1,64})/?$").Groups[1].Value
        };
        if(key.Length>0) return new Uri($"https://{url.IdnHost}/view_video.php?viewkey={key}");
        return url;
    }
}
