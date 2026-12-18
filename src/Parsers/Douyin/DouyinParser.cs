using System.Text.Json;
using System.Text.RegularExpressions;
using static FlyBox.Parsers.SharePage;

namespace FlyBox.Parsers;

internal sealed class DouyinParser() : NativeParser("抖音", "douyin.com", "iesdouyin.com")
{
    internal override bool IsPost(Uri url)=>
        url.IdnHost=="v.douyin.com" ? Path(url,@"^/[\w-]+/?$") :
        Path(url,@"^/(?:share/)?(?:video|note)/\d+(?:/|$)") || Query(url,@"[?&]modal_id=\d+(?:&|$)");

    internal override PageRequest Request(Uri url)
    {
        var id=Regex.Match(url.AbsolutePath,@"/(?:video|note)/(\d{8,24})(?:/|$)");
        var target=id.Success ? new Uri($"https://www.iesdouyin.com/share/video/{id.Groups[1].Value}/") : url;
        return new(target,Mobile:true);
    }

    protected override List<MediaItem>? Read(Uri original,Uri final,string expected,JsonElement node)
    {
        string id=node.Str("aweme_id","awemeId");
        if(id.Length==0 || expected!="" && id!=expected) return null;
        var video=node.Get("video");
        var file=Url(video.Get("play_addr")) ?? Url(video.Get("playAddr"));
        return Items(original,id,node,file,node.Get("images"));
    }
}
