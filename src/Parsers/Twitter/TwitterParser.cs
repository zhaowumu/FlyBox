using System.Text.RegularExpressions;

namespace FlyBox.Parsers;

internal sealed class TwitterParser() : SiteParser("X", "x.com", "twitter.com", "t.co")
{
    internal override bool IsPost(Uri url)=>
        url.IdnHost=="x.com" && Path(url,@"^/\w+/status/[0-9]+(?:/video/[1-9][0-9]?)?/?$");

    internal override MediaItem ReadMetadata(MediaItem item,string extractor,string id)
    {
        if(extractor!="Twitter") return item;
        // A /video/N permalink already selects the clip. Its ID matches the album entry.
        return item with
        {
            VideoId=id,
            Index=item.Page.AbsolutePath.Contains("/video/") ? 0 : item.Index,
            MediaKey=id.Length>0 ? $"X|{id}" : null
        };
    }

    internal override Uri Normalize(Uri url)
    {
        if(url.IdnHost=="t.co") return url;
        var match=Regex.Match(url.AbsolutePath,
            @"^/(?:(?:(?<user>[a-zA-Z0-9_]+)|i/web)/status(?:es)?|statuses|i/videos(?:/tweet)?|i/cards/tfw/v1)/(?<post>[0-9]{1,22})(?<part>/video/[1-9][0-9]?)?/?$");
        if(match.Success)
        {
            string account=match.Groups["user"].Success?match.Groups["user"].Value:"i";
            return new Uri($"https://x.com/{account}/status/{match.Groups["post"].Value}{match.Groups["part"].Value}");
        }
        return url;
    }
}
