using System;
using System.Linq;
using System.Text.Json;
using FlyBox.Parsers;

namespace FlyBox.Tests;

internal static partial class ParserChecks
{
    static void Douyin()
    {
        var dy=new Uri("https://www.douyin.com/video/123");
        var dyJson="""{"list":[{"aweme_id":"124","video":{"play_addr":{"url_list":["https://cdn.example/wrong"]}}},{"aweme_id":"123","desc":"test","video":{"play_addr":{"url_list":["https://cdn.example/video"]}}}]}""";
        var movie=MediaLinks.Native(dy,dy,"<script id='RENDER_DATA'>"+Uri.EscapeDataString(dyJson)+"</script>").Single();
        Check(movie.File?.AbsolutePath=="/video","Douyin / correct ID");
        var request=MediaLinks.Request(new Uri("https://www.douyin.com/video/12345678"));
        Check(request is {Mobile:true,AllowFallback:true} && request.Target.Host=="www.iesdouyin.com","Douyin request");
        Check(MediaLinks.Native(dy,new Uri("https://www.kuaishou.com/video/123"),"<meta property='og:video' content='https://example.org/file'/>").Count==0,"reject cross-platform redirect");
    }
}
