using System;
using System.Linq;
using System.Text.Json;
using FlyBox.Parsers;

namespace FlyBox.Tests;

internal static partial class ParserChecks
{
    static void Links()
    {
        var links=MediaLinks.Extract("复制 https://v.douyin.com/abc/，抖音！ https://v.douyin.com/abc/ https://x.com/u/status/123。 https://user:pass@example.org/ file:///test");
        Check(links.Length==2 && MediaLinks.Site(links[0])=="抖音" && MediaLinks.Site(links[1])=="X" &&
            MediaLinks.Site(new("https://x.com.example.org"))!="X","share detection");
        var ph=VideoClipboard.Find("https://www.pornhub.com/view_video.php?src=test&viewkey=phabc123#t=10 https://www.pornhub.com/embed/phabc123").Single();
        Check(ph.AbsoluteUri=="https://www.pornhub.com/view_video.php?viewkey=phabc123" && MediaLinks.PrivateSite(ph),"Pornhub canonicalization");
        foreach(var (url,site) in new (string,string)[]{
            ("https://fr.pornhub.com/video/show?viewkey=abcdef","Pornhub"),
            ("https://www.pornhub.net/view_video.php?viewkey=abc123","Pornhub"),
            ("https://www.xvideos.com/video.abc123/sample","XVideos"),
            ("https://www.xnxx.com/video-abc123/sample","XNXX"),
            ("https://xhamster.com/videos/sample-abc123","xHamster"),
            ("https://www.tiktok.com/@sample/video/12345","TikTok"),
            ("https://www.instagram.com/reel/abc123/","Instagram"),
            ("https://www.reddit.com/r/videos/comments/a123/test/","Reddit"),
            ("https://www.youtube.com/watch?v=aqz-KE-bpKQ","YouTube"),
            ("https://b23.tv/xyz","哔哩哔哩"),
            ("https://vimeo.com/12345","Vimeo")})
            Check(MediaLinks.Site(VideoClipboard.Find(url).Single())==site,"recognize "+site);
        foreach(var url in new[]{"https://pornhub.com/","https://www.pornhub.com/video/search?search=test",
            "https://www.pornhub.com/view_video.php?viewkey=","https://www.pornhub.com.fake.example/view_video.php?viewkey=abc123",
            "https://x.com/user/status/123/photo/1","https://x.com/user/status/123/video/0","https://instagram.com/user/",
            "https://www.xvideos.com/","https://www.xnxx.com/search/sample","https://xhamster.com/users/sample"})
            Check(VideoClipboard.Find(url).Length==0,"reject non-post");
    }
}
