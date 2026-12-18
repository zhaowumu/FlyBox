using System;
using System.Linq;
using System.Text.Json;
using FlyBox.Parsers;

namespace FlyBox.Tests;

internal static partial class ParserChecks
{
    static void Telegram()
    {
        var tg=VideoClipboard.Find("t.me/TestChannel/21 https://t.me/s/testchannel/21?embed=1 https://telegram.me/testchannel/8/21?t=12 https://testchannel.t.me/21").Single();
        var tgSingle=VideoClipboard.Find("t.me/testchannel/22?single&thread=8").Single();
        Check(tg.AbsoluteUri=="https://t.me/testchannel/21" && tgSingle.AbsoluteUri=="https://t.me/testchannel/22?single","Telegram public links");
        foreach(var link in new[]{"https://t.me/c/12345/88","https://t.me/c/1/2/3","https://t.me/+invite",
            "https://t.me/login/12345","https://t.me/joinchat/12345","https://t.me/testchannel/21?comment=22",
            "https://t.me/testchannel","https://t.me/testchannel/0","https://t.me.invalid/testchannel/21","not.me/testchannel/21"})
            Check(VideoClipboard.Find(link).Length==0,"Telegram non-post filtering");
        using var album=JsonDocument.Parse("""{"extractor_key":"TelegramEmbed","id":"22","playlist_index":2}""");
        using var direct=JsonDocument.Parse("""{"extractor_key":"TelegramEmbed","id":"22"}""");
        var part=YtDlpMetadata.ReadEntry(tg,album.RootElement);
        Check(part.Index==2 && part.Identity==YtDlpMetadata.ReadEntry(tgSingle,direct.RootElement).Identity &&
            part.Identity!=YtDlpMetadata.ReadEntry(new("https://t.me/other/22"),direct.RootElement).Identity,"Telegram album and channel identity");
        try { YtDlpMetadata.ReadEntry(new("https://t.me/testchannel/21?single"),direct.RootElement); throw new InvalidOperationException("Telegram wrong message"); }
        catch(MediaError) { }
        Check(part.ScaleAtExport && part.PlaylistIndex==0 && part.DownloadPage==tgSingle && MediaLinks.IncludePlaylist(tg) &&
            !MediaLinks.IncludePlaylist(tgSingle),"Telegram selection");
        try { MediaLinks.Validate(new("https://t.me/c/1/2")); throw new InvalidOperationException("private link"); }
        catch(MediaError) { }
    }
}
