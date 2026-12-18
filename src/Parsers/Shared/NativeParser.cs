using System.Text.Json;
using System.Text.RegularExpressions;

namespace FlyBox.Parsers;

// Shared JSON traversal is bounded. Only a provider can decide which entry belongs to the post.
internal abstract class NativeParser(string name,params string[] domains) : SiteParser(name,domains)
{
    internal override PageRequest Request(Uri url)=>new(url);
    protected abstract List<MediaItem>? Read(Uri original,Uri final,string expected,JsonElement node);

    internal sealed override List<MediaItem> Parse(Uri original,Uri final,string html)
    {
        var expected=Regex.Match(final.AbsolutePath,@"/(?:explore|discovery/item|video|note|short-video|photo)/([\w-]+)").Groups[1].Value;
        foreach(var node in SharePage.Entries(html))
        {
            var items=Read(original,final,expected,node);
            if(items is {Count:>0}) return items;
        }
        return SharePage.OpenGraph(original,Name,html);
    }

    protected List<MediaItem> Items(Uri page,string id,JsonElement entry,Uri? file,JsonElement images,
        string authorKey="author",IEnumerable<Uri?>? album=null)
    {
        string title=entry.Str("title","caption","desc","description").Trim();
        if(title.Length==0) title=Name+" "+id;
        var author=entry.Get(authorKey).Str("nickname","name");
        if(author.Length==0) author=entry.Str("userName","authorName");
        var cover=SharePage.Url(entry.Get("video").Get("cover")) ?? SharePage.Url(entry.Get("coverUrls")) ??
            SharePage.Url(entry.Get("coverUrl")) ?? SharePage.Url(images);
        if(file!=null) return [new(page,title,author,"内置解析",file,cover)];
        return (album??images.ArrayItems().Select(SharePage.Url)).OfType<Uri>()
            .DistinctBy(x=>x.AbsoluteUri).Take(100)
            .Select((url,i)=>new MediaItem(page,title,author,"内置解析",url,url,true,i+1)).ToList();
    }
}
