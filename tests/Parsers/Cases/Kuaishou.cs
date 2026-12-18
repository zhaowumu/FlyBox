using System;
using System.Linq;
using System.Text.Json;
using FlyBox.Parsers;

namespace FlyBox.Tests;

internal static partial class ParserChecks
{
    static void Kuaishou()
    {
        var ks=new Uri("https://www.kuaishou.com/short-video/abc");
        var clip=MediaLinks.Native(ks,ks,"""<script>window.__APOLLO_STATE__={"defaultClient":{"photo":{"photoId":"abc","caption":"短片","mainMvUrls":[{"url":"https://example.org/ks.mp4"}]}}};</script>""").Single();
        Check(clip.Title=="短片" && clip.File?.AbsolutePath=="/ks.mp4","Kuaishou");
        var atlas=MediaLinks.Native(new("https://v.kuaishou.com/abc"),new("https://v.m.chenzhongtech.com/fw/photo/abc"),
            """window.INIT_STATE = {"share":{"result":1,"atlas":{"cdn":["cdn.example.org"],"list":["/a","/b"]},"photo":{"photoId":123,"mainMvUrls":[]}}}""");
        Check(atlas.Count==2 && atlas[0].File?.Host=="cdn.example.org","Kuaishou mobile album");
        Check(MediaLinks.Native(ks,ks,"<meta property='og:video' content='file:///a'/>").Count==0,"reject local URL");
        Check(MediaLinks.Native(ks,ks,"<meta content='https://cdn.example/a?b=1&amp;c=2' property='og:video'>").Single().File?.Query=="?b=1&c=2","OpenGraph");
        Check(MediaLinks.Request(new Uri("https://v.kuaishou.com/share")) is {Mobile:true,AllowFallback:false},"Kuaishou request");
    }
}
