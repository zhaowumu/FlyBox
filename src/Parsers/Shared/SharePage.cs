using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static FlyBox.Parsers.MediaLinks;

namespace FlyBox.Parsers;

internal static class SharePage
{
    // Parse embedded data as JSON only. Never execute scripts from a share page.
    static readonly Regex State = new(@"(?:window\.)?(?:__INITIAL_STATE__|__APOLLO_STATE__|_ROUTER_DATA|__INITIAL_DATA__|__INIT_STATE__|INIT_STATE)\s*=\s*|<script\b[^>]*\bid=[""'](?:RENDER_DATA|__NEXT_DATA__)[""'][^>]*>\s*", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static IEnumerable<JsonElement> Documents(string page)
    {
        foreach (Match match in State.Matches(page).Cast<Match>().Take(10))
        {
            var start = match.Index + match.Length;
            var end = page.IndexOf("</script", start, StringComparison.OrdinalIgnoreCase);
            var raw = page[start..(end<0?page.Length:end)].TrimStart();
            if (raw.StartsWith("%7B", StringComparison.OrdinalIgnoreCase)) raw = Uri.UnescapeDataString(raw);
            if (!raw.StartsWith('{')) continue;
            JsonElement data;
            try { data = Parse(raw); }
            catch (JsonException) { continue; }
            yield return data;
        }

        static JsonElement Parse(string raw)
        {
            // Some notes contain bare undefined values outside quoted strings.
            if (raw.Contains("undefined",StringComparison.Ordinal))
                raw = Regex.Replace(raw, @"""(?:[^""\\]|\\.)*""|\bundefined\b", m=>m.Value=="undefined"?"null":m.Value, RegexOptions.None, TimeSpan.FromSeconds(1));
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(raw));
            return JsonElement.ParseValue(ref reader);
        }
    }

    internal static JsonElement Get(this JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) ? v : default;
    internal static string Str(this JsonElement el, params string[] names)
    {
        foreach (var name in names)
        {
            var value = el.Get(name);
            if (value.ValueKind is JsonValueKind.String or JsonValueKind.Number && value.ToString().Length>0)
                return value.ToString();
        }
        return "";
    }
    internal static IEnumerable<JsonElement> ArrayItems(this JsonElement el) =>
        el.ValueKind == JsonValueKind.Array ? el.EnumerateArray() : [];
    private static IEnumerable<JsonElement> Nodes(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Object)
        {
            yield return el;
            foreach (var child in el.EnumerateObject())
                foreach (var node in Nodes(child.Value)) yield return node;
        }
        else foreach (var child in el.ArrayItems())
            foreach (var node in Nodes(child)) yield return node;
    }

    internal static Uri? Url(JsonElement o)
    {
        if (o.ValueKind == JsonValueKind.String) return Web(o.GetString());
        if (o.ValueKind == JsonValueKind.Array) return o.ArrayItems().Select(Url).FirstOrDefault(u=>u!=null);
        if (o.ValueKind != JsonValueKind.Object) return null;
        return Web(o.Str("masterUrl","urlDefault","url","src","playUrl")) ?? Url(o.Get("url_list")) ?? Url(o.Get("urlList"));
    }

    internal static IEnumerable<JsonElement> Entries(string html) =>
        Documents(html).SelectMany(doc=>Nodes(doc).Take(18000));

    internal static List<MediaItem> OpenGraph(Uri original,string site,string html)
    {
        var fields = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match tag in Regex.Matches(html, @"<meta\s[^>]{1,4096}>", RegexOptions.IgnoreCase))
        {
            var attributes = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match a in Regex.Matches(tag.Value, @"(\w+)\s*=\s*([""'])(.*?)\2"))
                attributes[a.Groups[1].Value] = WebUtility.HtmlDecode(a.Groups[3].Value);
            if (attributes.TryGetValue("property",out var key) && attributes.TryGetValue("content",out var value))
                fields.TryAdd(key,value);
        }
        var direct = Web(fields.GetValueOrDefault("og:video:secure_url") ?? fields.GetValueOrDefault("og:video:url") ?? fields.GetValueOrDefault("og:video"));
        if (direct==null) return [];
        return [new(original,fields.GetValueOrDefault("og:title") ?? site,"","公开页面",direct,Web(fields.GetValueOrDefault("og:image")))];
    }
}
