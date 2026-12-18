namespace FlyBox.Parsers;

internal static class ParserRegistry
{
    static readonly TwitterParser Twitter=new();
    static readonly SiteParser[] Providers=
    [
        new DouyinParser(),
        new KuaishouParser(),
        new XiaohongshuParser(),
        Twitter,
        new TelegramParser(),
        new BilibiliParser(),
        new YouTubeParser(),
        new PornhubParser(),
        new XVideosParser(),
        new XNXXParser(),
        new XHamsterParser(),
        new TikTokParser(),
        new InstagramParser(),
        new RedditParser(),
        new VimeoParser(),
    ];

    static readonly Dictionary<string,SiteParser> ByDomain=Providers
        .SelectMany(p=>p.Domains.Select(domain=>(domain,parser:p)))
        .ToDictionary(pair=>pair.domain,pair=>pair.parser,StringComparer.OrdinalIgnoreCase);

    // yt-dlp may resolve a shared redirect to X even when the original URL was on another host.
    internal static SiteParser? ForMetadata(Uri page,string extractor)
    {
        var parser=Find(page);
        return extractor=="Twitter" && parser is not TelegramParser ? Twitter : parser;
    }

    internal static SiteParser? Find(Uri url)
    {
        var host=url.IdnHost;
        while(true)
        {
            if(ByDomain.TryGetValue(host,out var parser)) return parser;
            int dot=host.IndexOf('.');
            if(dot<0) return null;
            host=host[(dot+1)..];
        }
    }
}
