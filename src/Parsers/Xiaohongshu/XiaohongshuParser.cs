using System.Text.Json;
using static FlyBox.Parsers.SharePage;

namespace FlyBox.Parsers;

internal sealed class XiaohongshuParser() : NativeParser("小红书", "xiaohongshu.com", "xhslink.com")
{
    internal override bool IsPost(Uri url)=>
        url.IdnHost is "xhslink.com" or "www.xhslink.com" ? Path(url,@"^/(?:[a-z]/)?[\w-]+/?$") :
        Path(url,@"^/(?:explore|discovery/item|search_result)/[a-f0-9]{16,32}(?:/|$)");

    protected override List<MediaItem>? Read(Uri original,Uri final,string expected,JsonElement node)
    {
        var id=node.Str("noteId","note_id");
        if(id.Length==0 || expected!="" && id!=expected) return null;
        var video=node.Get("video");
        var streams=video.Get("media").Get("stream");
        var file=Url(streams.Get("h264")) ?? Url(streams.Get("h265"));
        if(file==null && (node.Str("type")=="video" || video.ValueKind==JsonValueKind.Object)) return null;
        return Items(original,id,node,file,node.Get("imageList"),"user");
    }
}
