using System;
using System.Linq;
using System.Text.Json;
using FlyBox.Parsers;

namespace FlyBox.Tests;

internal static partial class ParserChecks
{
    static void Twitter()
    {
        var post=VideoClipboard.Find("https://mobile.twitter.com/demo/status/123?s=20 https://x.com/demo/status/123#ref").Single();
        Check(post.AbsoluteUri=="https://x.com/demo/status/123","canonical X post");
        var second=VideoClipboard.Find("https://twitter.com/demo/status/123/video/2?ref=share").Single();
        Check(second.AbsolutePath.EndsWith("/video/2"),"X specific clip");
        foreach(string link in new[]{"https://x.com/i/web/status/123","https://twitter.com/statuses/123","https://twitter.com/i/videos/tweet/123"})
            Check(VideoClipboard.Find(link).Single().AbsoluteUri=="https://x.com/i/status/123","X alias");
        const string clip="""{"extractor_key":"Twitter","title":"Sample","id":"9876","playlist_index":2,"height":720,"duration":2.1}""";
        using var video=JsonDocument.Parse(clip);
        var grouped=YtDlpMetadata.ReadEntry(post,video.RootElement);
        var single=YtDlpMetadata.ReadEntry(second,video.RootElement);
        var redirect=YtDlpMetadata.ReadEntry(new Uri("https://example.org/redirect"),video.RootElement);
        Check(redirect.Identity==single.Identity && single.VideoId=="9876","X redirect identity");
        Check(!grouped.ScaleAtExport && grouped.PlaylistIndex==2 && grouped.Index==2 && grouped.TitleText.Contains("第 2 条") && single.Index==0 &&
            grouped.Identity==single.Identity,"X media identity");
    }
}
