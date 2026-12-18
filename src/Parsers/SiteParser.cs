using System.Text.RegularExpressions;

namespace FlyBox.Parsers;

// Describes a public page request. The desktop host owns networking, proxy and cancellation.
public sealed record PageRequest(Uri Target,bool Mobile=false,bool AllowFallback=true);

internal abstract class SiteParser(string name,params string[] domains)
{
    internal string Name=>name;
    internal string[] Domains=>domains;
    internal virtual bool Discreet=>false;
    internal virtual Uri Normalize(Uri url)=>url;
    internal abstract bool IsPost(Uri url);
    internal virtual void Validate(Uri url)
    {
        if(Discreet && !MediaLinks.IsPost(url))
            throw new MediaError("请粘贴单个视频的播放页或嵌入链接，暂不支持搜索、主页和合集。");
    }

    internal virtual bool IncludePlaylist(Uri url)=>false;
    internal virtual string? MissingMedia=>null;
    internal virtual MediaItem ReadMetadata(MediaItem item,string extractor,string id)=>item;

    internal virtual PageRequest? Request(Uri url)=>null;
    internal virtual List<MediaItem> Parse(Uri original,Uri final,string html)=>[];

    const RegexOptions Options=RegexOptions.IgnoreCase|RegexOptions.CultureInvariant;
    protected static bool Path(Uri url,string pattern)=>Regex.IsMatch(url.AbsolutePath,pattern,Options);
    protected static bool Query(Uri url,string pattern)=>Regex.IsMatch(url.Query,pattern,Options);
}
