using System.Text.RegularExpressions;

namespace FlyBox.Parsers;

public static class MediaLinks
{
    public static Uri? Web(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var u) && u.Scheme is "http" or "https"
        && u.UserInfo.Length == 0 && u.HostNameType != UriHostNameType.Unknown ? u : null;

    public static Uri[] Extract(string text) => Regex.Matches(text, @"(?:https?://|(?<![\w./@-])(?:t\.me|telegram\.me)/)[^\s""'<>，。！？、；：【】（）《》“”‘’\u4e00-\u9fff]+", RegexOptions.IgnoreCase)
        .Select(m=>Web((m.Value.StartsWith('t') || m.Value.StartsWith('T') ? "https://" : "")+
            m.Value.TrimEnd('.',',',';',')',']','!','?'))).OfType<Uri>()
        .Select(Normalize).DistinctBy(u=>u.AbsoluteUri).ToArray();

    public static string Site(Uri url)=>ParserRegistry.Find(url)?.Name??url.IdnHost;
    public static Uri Normalize(Uri url)=>url.IsDefaultPort ? ParserRegistry.Find(url)?.Normalize(url)??url : url;
    public static bool PrivateSite(Uri url)=>ParserRegistry.Find(url)?.Discreet==true;
    public static void Validate(Uri url)=>ParserRegistry.Find(url)?.Validate(url);
    public static bool IncludePlaylist(Uri url)=>ParserRegistry.Find(url)?.IncludePlaylist(url)??false;
    public static string MissingMedia(Uri url)=>ParserRegistry.Find(url)?.MissingMedia??"没有解析到可下载的视频。";
    public static PageRequest? Request(Uri url)=>ParserRegistry.Find(url)?.Request(url);

    public static bool IsPost(Uri url)
    {
        if(!url.IsDefaultPort || url.IsLoopback || url.HostNameType!=UriHostNameType.Dns || !url.IdnHost.Contains('.')) return false;
        return ParserRegistry.Find(url)?.IsPost(url) ??
            Regex.IsMatch(url.AbsolutePath,@"\.(?:mp4|webm|mov|m4v|m3u8)$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    }

    public static List<MediaItem> Native(Uri original,Uri final,string html)
    {
        var parser=ParserRegistry.Find(original);
        if(parser==null || parser!=ParserRegistry.Find(final)) return [];
        return parser.Parse(original,final,html);
    }
}
