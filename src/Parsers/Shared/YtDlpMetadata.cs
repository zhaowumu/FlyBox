using System.Text.Json;
using System.Text.RegularExpressions;

namespace FlyBox.Parsers;

public static class YtDlpMetadata
{
    public static MediaItem ReadEntry(Uri page,JsonElement entry)
    {
        if(entry.Str("live_status") is "is_live" or "is_upcoming") throw new MediaError("暂不支持直播或预约作品。");
        int Number(string name)=>int.TryParse(entry.Str(name).Split('.')[0],out var n)?n:0;
        string title=entry.Str("title","id");
        var item=new MediaItem(page,title.Length>0?title:MediaLinks.Site(page),entry.Str("uploader","channel"),"yt-dlp",
            Cover:MediaLinks.Web(entry.Str("thumbnail")),Index:Number("playlist_index"),Seconds:Number("duration"),Height:Number("height"));
        string extractor=entry.Str("extractor_key");
        string id=entry.Str("id");
        if(!Regex.IsMatch(id,@"^[0-9]{1,24}$")) id="";
        var parser=ParserRegistry.ForMetadata(page,extractor);
        return parser?.ReadMetadata(item,extractor,id)??item;
    }
}
