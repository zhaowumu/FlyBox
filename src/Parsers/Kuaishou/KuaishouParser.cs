using System.Text.Json;
using static FlyBox.Parsers.SharePage;

namespace FlyBox.Parsers;

internal sealed class KuaishouParser() : NativeParser("快手", "kuaishou.com", "gifshow.com", "chenzhongtech.com")
{
    internal override bool IsPost(Uri url)=>
        url.IdnHost=="v.kuaishou.com" ? Path(url,@"^/[\w-]+/?$") :
        Path(url,@"^/(?:short-video|fw/photo|photo|s)/[\w-]+(?:/|$)");

    internal override PageRequest Request(Uri url)=>new(url,Mobile:url.IdnHost=="v.kuaishou.com",AllowFallback:false);

    protected override List<MediaItem>? Read(Uri original,Uri final,string expected,JsonElement node)
    {
        // A mobile share token is not the numeric photoId inside its wrapped entry.
        bool share=final.AbsolutePath.StartsWith("/fw/photo/",StringComparison.Ordinal) &&
            node.Str("result")=="1" && node.Get("photo").ValueKind==JsonValueKind.Object;
        var entry=share?node.Get("photo"):node;
        var id=entry.Str("photoId","photo_id");
        if(id.Length==0 || !share && expected!="" && id!=expected) return null;
        var file=Url(entry.Get("mainMvUrls")) ?? MediaLinks.Web(entry.Str("photoUrl","playUrl","play_url")) ??
            Url(entry.Get("videoResource").Get("h264").Get("adaptationSet").ArrayItems().FirstOrDefault().Get("representation"));
        IEnumerable<Uri?>? album=null;
        if(share && file==null)
        {
            var atlas=node.Get("atlas");
            var cdn=atlas.Get("cdn").ArrayItems().FirstOrDefault().ToString();
            if(Uri.CheckHostName(cdn)==UriHostNameType.Dns)
                album=atlas.Get("list").ArrayItems().Select(v=>v.ToString()).Where(p=>p.StartsWith('/'))
                    .Select(p=>MediaLinks.Web("https://"+cdn+p));
        }
        return Items(original,id,entry,file,entry.Get("images"),album:album);
    }
}
