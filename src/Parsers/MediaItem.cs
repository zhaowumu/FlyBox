namespace FlyBox.Parsers;

public sealed class MediaError(string text) : Exception(text);

public sealed record MediaItem(Uri Page, string Title, string Author, string Source, Uri? File = null,
    Uri? Cover = null, bool Photo = false, int Index = 0, int Seconds = 0, int Height = 0, string VideoId = "")
{
    public bool Selected { get; set; } = true;
    public string TitleText => !Photo && Index>0 ? $"第 {Index} 条  ·  {Title}" : Title;
    internal Uri? SinglePage { get; init; }
    internal string? MediaKey { get; init; }
    public Uri DownloadPage=>SinglePage??Page;
    public int PlaylistIndex=>SinglePage!=null ? 0 : Index;
    public bool ScaleAtExport=>File!=null || SinglePage!=null;
    public string Identity=>MediaKey??$"{Page.AbsoluteUri}|{Index}";
    public string Info => string.Join("   ·   ", new[] { MediaLinks.Site(Page), Source, Author,
        Photo ? $"图片 {Index}" : Height > 0 ? $"{Height}p" : "视频",
        Seconds > 0 ? TimeSpan.FromSeconds(Seconds).ToString("g") : "" }.Where(s=>s.Length>0));
}
