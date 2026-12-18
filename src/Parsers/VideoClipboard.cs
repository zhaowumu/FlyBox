namespace FlyBox.Parsers;

public static class VideoClipboard
{
    public const int MaxChars=30000;

    // Keep the clipboard allowlist narrower than manual parsing. A platform's
    // home page, search, user profile or an arbitrary web link is not a post.
    public static Uri[] Find(string text)
    {
        if(text.Length>MaxChars || (!text.Contains("http",StringComparison.OrdinalIgnoreCase)
            && !text.Contains("t.me/",StringComparison.OrdinalIgnoreCase)
            && !text.Contains("telegram.me/",StringComparison.OrdinalIgnoreCase))) return [];
        var links=MediaLinks.Extract(text).Where(MediaLinks.IsPost).Take(21).ToArray();
        return links.Length<=20?links:[];
    }
}
