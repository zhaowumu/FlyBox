using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FlyBox;

internal static class MediaChecks
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool PostMessage(nint hwnd,int msg,nint wParam,nint lParam);

    // Deliver the real window message to a test-only HWND. The source below is
    // synthetic, so no part of this test needs to read or replace user data.
    static async Task ClipboardMessages(CancellationToken ct)
    {
        using var window=new System.Windows.Interop.HwndSource(
            new System.Windows.Interop.HwndSourceParameters("FlyBox.ClipboardMessages")
            { ParentWindow=new IntPtr(-3),WindowStyle=0 });
        uint sequence=0;
        int reads=0;
        bool busy=false;
        string? accepted=null;
        using var listener=new ClipboardDownloads(window,()=>busy,
            (links,quick)=>accepted=quick?links.Single().AbsoluteUri:null,
            ()=>sequence,()=>true,n=>{
                Interlocked.Increment(ref reads);
                return VideoClipboard.Find($"https://t.me/s/testchannel/{n}");
            });
        void Copy()
        {
            sequence++;
            Check(PostMessage(window.Handle,0x031D,0,0),"dispatch clipboard notification");
        }
        Check(listener.Enable(),"subscribe");
        Copy();
        Copy();
        DownloadPrompt? toast=null;
        for(int i=0;i<80 && toast==null;i++)
        {
            await Task.Delay(40,ct);
            toast=System.Windows.Application.Current.Windows.OfType<DownloadPrompt>().SingleOrDefault(w=>w.IsVisible);
        }
        Check(toast!=null && !toast.IsActive && accepted==null && reads==1,"non-activating prompt, latest change only");
        toast!.SaveNow.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        Check(accepted=="https://t.me/testchannel/2" && !toast.IsVisible,"prompt confirmed");
        busy=true;
        Copy();
        await Task.Delay(300,ct);
        busy=false;
        listener.Dispose();
        Copy();
        await Task.Delay(300,ct);
        Check(reads==1,"suppressed and disabled clipboard");
    }

    static void Check(bool ok,string label)
    {
        if(!ok) throw new InvalidOperationException(label);
    }
    public static void Parser()
    {
        ExtraPlatforms();
        var links=MediaLinks.Extract("复制 https://v.douyin.com/abc/，抖音！ https://v.douyin.com/abc/ https://x.com/u/status/123。 https://user:pass@example.org/ file:///test");
        Check(links.Length==2 && MediaLinks.Site(links[0])=="抖音" && MediaLinks.Site(links[1])=="X" &&
            MediaLinks.Site(new("https://x.com.example.org"))!="X","share detection");
        var dy=new Uri("https://www.douyin.com/video/123");
        var dyJson="""{"list":[{"aweme_id":"124","video":{"play_addr":{"url_list":["https://cdn.example/wrong"]}}},{"aweme_id":"123","desc":"test","video":{"play_addr":{"url_list":["https://cdn.example/video"]}}}]}""";
        var movie=MediaLinks.Native(dy,dy,"<script id='RENDER_DATA'>"+Uri.EscapeDataString(dyJson)+"</script>").Single();
        Check(movie.File?.AbsolutePath=="/video","Douyin / correct ID");
        var ks=new Uri("https://www.kuaishou.com/short-video/abc");
        var clip=MediaLinks.Native(ks,ks,"""<script>window.__APOLLO_STATE__={"defaultClient":{"photo":{"photoId":"abc","caption":"短片","mainMvUrls":[{"url":"https://example.org/ks.mp4"}]}}};</script>""").Single();
        Check(clip.Title=="短片" && clip.File?.AbsolutePath=="/ks.mp4","Kuaishou");
        var atlas=MediaLinks.Native(new("https://v.kuaishou.com/abc"),new("https://v.m.chenzhongtech.com/fw/photo/abc"),
            """window.INIT_STATE = {"share":{"result":1,"atlas":{"cdn":["cdn.example.org"],"list":["/a","/b"]},"photo":{"photoId":123,"mainMvUrls":[]}}}""");
        Check(atlas.Count==2 && atlas[0].File?.Host=="cdn.example.org","Kuaishou mobile album");
        var xhs=new Uri("https://www.xiaohongshu.com/explore/ff");
        var photos=MediaLinks.Native(xhs,xhs,"""window.__INITIAL_STATE__={"note":{"noteId":"ff","desc":"undefined","extra":undefined,"imageList":[{"urlDefault":"https://cdn.example/a"},{"urlDefault":"https://cdn.example/b"}]}}""");
        Check(photos.Count==2 && photos[1].Photo && photos[0].Title=="undefined","XHS gallery");
        var note=MediaLinks.Native(xhs,xhs,"""window.__INITIAL_STATE__={"note":{"noteId":"ff","type":"video","video":{"media":{"stream":{"h264":[{"masterUrl":"https://cdn.example/clip"}]}}}}}""").Single();
        Check(note.File?.AbsolutePath=="/clip","XHS movie");
        Check(MediaLinks.Native(ks,ks,"<meta property='og:video' content='file:///a'/>").Count==0,"reject local URL");
        Check(MediaLinks.Native(ks,ks,"<meta content='https://cdn.example/a?b=1&amp;c=2' property='og:video'>").Single().File?.Query=="?b=1&c=2","OpenGraph");
    }

    static void ExtraPlatforms()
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
        var part=MediaEngine.ReadEntry(tg,album.RootElement);
        Check(part.Index==2 && part.Identity==MediaEngine.ReadEntry(tgSingle,direct.RootElement).Identity &&
            part.Identity!=MediaEngine.ReadEntry(new("https://t.me/other/22"),direct.RootElement).Identity,"Telegram album and channel identity");
        try { MediaEngine.ReadEntry(new("https://t.me/testchannel/21?single"),direct.RootElement); throw new InvalidOperationException("Telegram wrong message"); }
        catch(MediaError) { }
        var post=VideoClipboard.Find("https://mobile.twitter.com/demo/status/123?s=20 https://x.com/demo/status/123#ref").Single();
        Check(post.AbsoluteUri=="https://x.com/demo/status/123","canonical X post");
        var second=VideoClipboard.Find("https://twitter.com/demo/status/123/video/2?ref=share").Single();
        Check(second.AbsolutePath.EndsWith("/video/2"),"X specific clip");
        foreach(string link in new[]{"https://x.com/i/web/status/123","https://twitter.com/statuses/123","https://twitter.com/i/videos/tweet/123"})
            Check(VideoClipboard.Find(link).Single().AbsoluteUri=="https://x.com/i/status/123","X alias");
        var ph=VideoClipboard.Find("https://www.pornhub.com/view_video.php?src=test&viewkey=phabc123#t=10 https://www.pornhub.com/embed/phabc123").Single();
        Check(ph.AbsoluteUri=="https://www.pornhub.com/view_video.php?viewkey=phabc123" && MediaLinks.PrivateSite(ph),"Pornhub canonicalization");
        foreach(var (url,site) in new (string,string)[]{
            ("https://fr.pornhub.com/video/show?viewkey=abcdef","Pornhub"),
            ("https://www.pornhub.net/view_video.php?viewkey=abc123","Pornhub"),
            ("https://www.xvideos.com/video.abc123/sample","XVideos"),
            ("https://www.xnxx.com/video-abc123/sample","XNXX"),
            ("https://xhamster.com/videos/sample-abc123","xHamster"),
            ("https://www.tiktok.com/@sample/video/12345","TikTok"),
            ("https://www.instagram.com/reel/abc123/","Instagram"),
            ("https://www.reddit.com/r/videos/comments/a123/test/","Reddit"),
            ("https://vimeo.com/12345","Vimeo")})
            Check(MediaLinks.Site(VideoClipboard.Find(url).Single())==site,"recognize "+site);
        foreach(var url in new[]{"https://pornhub.com/","https://www.pornhub.com/video/search?search=test",
            "https://www.pornhub.com/view_video.php?viewkey=","https://www.pornhub.com.fake.example/view_video.php?viewkey=abc123",
            "https://x.com/user/status/123/photo/1","https://x.com/user/status/123/video/0","https://instagram.com/user/",
            "https://www.xvideos.com/","https://www.xnxx.com/search/sample","https://xhamster.com/users/sample"})
            Check(VideoClipboard.Find(url).Length==0,"reject non-post");
        const string clip="""{"extractor_key":"Twitter","title":"Sample","id":"9876","playlist_index":2,"height":720,"duration":2.1}""";
        using var video=JsonDocument.Parse(clip);
        var grouped=MediaEngine.ReadEntry(post,video.RootElement);
        var single=MediaEngine.ReadEntry(second,video.RootElement);
        Check(grouped.Index==2 && grouped.TitleText.Contains("第 2 条") && single.Index==0 &&
            new MediaRequest(grouped,ExportKind.Video,0,"").Id==new MediaRequest(single,ExportKind.Video,0,"").Id,"X media identity");
        Check(MediaEngine.Failure("age verification required",false).Message.Contains("年龄验证") &&
            MediaEngine.Failure("DRM protected",false).Message.Contains("DRM"),"access errors");
    }

    static async Task Serve(TcpListener listener,string folder,CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            using var conn=await listener.AcceptTcpClientAsync(ct);
            try
            {
                using var socket=conn.GetStream();
                using var reader=new StreamReader(socket,Encoding.ASCII);
                var request=await reader.ReadLineAsync(ct)??"";
                while(await reader.ReadLineAsync(ct) is { Length:>0 }) { }
                if(request.Contains("stall")) { await Task.Delay(800,ct); continue; }
                bool jpg=request.Contains("/image.jpg"),html=request.Contains("/bad");
                var resource=request.Split(' ').ElementAtOrDefault(1);
                var (file,type)=resource switch {
                    "/silent.mp4"=>("silent.mp4","video/mp4"),
                    "/clip.m3u8"=>("clip.m3u8","application/vnd.apple.mpegurl"),
                    "/clip0.ts"=>("clip0.ts","video/mp2t"),
                    "/clip1.ts"=>("clip1.ts","video/mp2t"),
                    _=>jpg?("image.jpg","image/jpeg"):("movie.mp4","video/mp4")
                };
                var bytes=html ? Encoding.UTF8.GetBytes("<html>not media</html>") :
                    await File.ReadAllBytesAsync(Path.Combine(folder,file),ct);
                if(html) type="text/html";
                await socket.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {bytes.Length}\r\nContent-Type: {type}\r\nConnection: close\r\n\r\n"),ct);
                if(!request.StartsWith("HEAD")) await socket.WriteAsync(bytes,ct);
            }
            catch(IOException) { }
        }
    }

    internal static async Task<int> Providers(string root,string path,string provider)
    {
        Directory.CreateDirectory(path);
        using var report=new StreamWriter(Path.Combine(path,provider+".txt")){AutoFlush=true};
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var engine=new MediaEngine(root,new());
        try
        {
            if(provider=="telegram")
            {
                var tg=VideoClipboard.Find("https://t.me/s/telegram/459").Single();
                var clip=(await engine.Resolve(tg,deadline.Token)).Single();
                Check(clip.Telegram && clip.VideoId=="459","Telegram message ID");
                report.WriteLine($"PASS Telegram public message / {clip.Seconds}s");
                var file=new MediaDownload(engine,new(clip,ExportKind.Video,720,path));
                try
                {
                    var video=await file.Save(new Progress<MediaProgress>(),deadline.Token);
                    report.WriteLine($"PASS Telegram MP4 / ID checked / {new FileInfo(video).Length} bytes");
                }
                finally { file.Clean(); }
                return 0;
            }
            string[] samples=["https://www.pornhub.com/view_video.php?viewkey=phflyboxtest",
                "https://www.xvideos.com/video.abc123/sample","https://www.xnxx.com/video-abc123/sample",
                "https://xhamster.com/videos/sample-abc123"];
            // --list-extractors only matches the synthetic URLs against the local catalog.
            var found=new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string current="";
            await MediaEngine.Run(engine.Exe,["--ignore-config","--no-remote-components","--no-plugin-dirs","--list-extractors",..samples],
                line=>
                {
                    if(!line.StartsWith(' ')) current=line.Trim();
                    else if(samples.Contains(line.Trim()) && current.Equals(MediaLinks.Site(new Uri(line.Trim())),StringComparison.OrdinalIgnoreCase))
                        found.Add(current);
                },deadline.Token);
            Check(found.Count==samples.Length,"extractor mapping");
            report.WriteLine($"PASS offline site matching: {string.Join(", ",found)}");
            var post=VideoClipboard.Find("https://mobile.twitter.com/UltimaShadowX/status/1577719286659006464?s=20").Single();
            var all=await engine.Resolve(post,deadline.Token);
            var one=(await engine.Resolve(new(post.AbsoluteUri+"/video/2"),deadline.Token)).Single();
            Check(all.Count>1 && all.Select(i=>i.VideoId).Distinct().Count()==all.Count && one.VideoId.Length>0 &&
                all.Single(i=>i.Index==2).Identity==one.Identity && one.Index==0,"X selection");
            report.WriteLine($"PASS X live metadata: {all.Count} clips, clip 2 matched direct permalink at {one.Height}p");
            return 0;
        }
        catch(Exception e)
        {
            report.WriteLine(e is InvalidOperationException?e.Message:MediaEngine.Describe(e));
            return 1;
        }
    }

    public static async Task<int> Run(App app,string root,string path,bool online)
    {
        Directory.CreateDirectory(path);
        using var report=new StreamWriter(Path.Combine(path,online?"public.txt":"local.txt")) { AutoFlush=true };
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct=deadline.Token;
        try
        {
            Parser();
            report.WriteLine("PASS share filtering, Douyin, Kuaishou, XHS video/gallery, OpenGraph fixtures");
            var engine=new MediaEngine(root,new());
            var folder=Directory.CreateDirectory(Path.Combine(path,Guid.NewGuid().ToString("N"))).FullName;
            var ff=engine.FFmpeg??throw new Exception("missing FFmpeg");
            report.WriteLine($"yt-dlp installed={engine.Ready}, FFmpeg detected");
            async Task Export(MediaItem item,ExportKind kind,int limit=0)
            {
                var dl=new MediaDownload(engine,new(item,kind,limit,folder));
                try
                {
                    var file=await dl.Save(new Progress<MediaProgress>(),ct);
                    report.WriteLine($"PASS {item.Source} / {kind} / {new FileInfo(file).Length} bytes");
                }
                finally { dl.Clean(); }
            }
            if(online)
            {
                var isolated=new MediaEngine(folder,new());
                var engineDir=Directory.CreateDirectory(Path.GetDirectoryName(isolated.Exe)!);
                File.WriteAllText(isolated.Exe,"test placeholder");
                try
                {
                    await isolated.Update(false,ct);
                    Check(isolated.CanRollback,"missing rollback copy");
                    await MediaEngine.Run(isolated.Exe,["--ignore-config","--no-plugin-dirs","--version"],
                        line=>report.WriteLine("PASS stable installation / SHA-256 / version "+line),ct);
                    isolated.Rollback();
                    Check(File.ReadAllText(isolated.Exe)=="test placeholder","rollback failed");
                    report.WriteLine("PASS rollback in temporary directory");
                }
                finally
                {
                    File.Delete(isolated.Exe);
                    File.Delete(isolated.Exe+".previous");
                    engineDir.Delete();
                }
                var trailer=(await engine.Resolve(new("https://media.w3.org/2010/05/sintel/trailer.mp4"),ct)).Single();
                await Export(trailer,ExportKind.Video);
                var video=(await engine.Resolve(new("https://www.youtube.com/watch?v=aqz-KE-bpKQ"),ct)).Single();
                report.WriteLine($"PASS YouTube metadata {video.Seconds}s {video.Height}p");
                await Export(video,ExportKind.Cover);
                foreach(var link in new[] {
                    "https://v.kuaishou.com/EYhNCZ",
                    "https://www.douyin.com/video/6961737553342991651",
                    "https://www.xiaohongshu.com/discovery/item/674051740000000007027a15",
                    "https://x.com/UltimaShadowX/status/1577719286659006464",
                    "https://www.bilibili.com/video/BV1xx411c7mD" })
                {
                    var page=new Uri(link);
                    try
                    {
                        var parsed=await engine.Resolve(page,ct);
                        report.WriteLine($"LIVE {MediaLinks.Site(page)} {parsed.Count} items via {parsed.First().Source}, indices {string.Join(',',parsed.Select(x=>x.Index))}");
                    }
                    catch(Exception e) { report.WriteLine($"LIMIT {MediaLinks.Site(page)} {MediaEngine.Describe(e)}"); }
                }
                return 0;
            }
            await ClipboardMessages(ct);
            report.WriteLine("PASS synthetic WM_CLIPBOARDUPDATE, non-activating prompt, latest copy, confirmation, suppression, disable");
            await MediaEngine.Run(ff,["-loglevel","error","-nostdin","-f","lavfi","-i","testsrc2=size=320x180:rate=20:duration=2",
                "-f","lavfi","-i","sine=duration=2","-c:v","libx264","-g","20","-c:a","aac",Path.Combine(folder,"movie.mp4")],_=>{},ct,true);
            await MediaEngine.Run(ff,["-loglevel","error","-nostdin","-i",Path.Combine(folder,"movie.mp4"),
                "-c","copy","-hls_time","1","-hls_list_size","0","-hls_playlist_type","vod",Path.Combine(folder,"clip.m3u8")],_=>{},ct,true);
            await MediaEngine.Run(ff,["-loglevel","error","-nostdin","-i",Path.Combine(folder,"movie.mp4"),
                "-an","-c:v","copy",Path.Combine(folder,"silent.mp4")],_=>{},ct,true);
            await MediaEngine.Run(ff,["-loglevel","error","-nostdin","-i",Path.Combine(folder,"movie.mp4"),"-frames:v","1",Path.Combine(folder,"image.jpg")],_=>{},ct,true);
            using var server=new TcpListener(IPAddress.Loopback,0);
            server.Start();
            using var stop=CancellationTokenSource.CreateLinkedTokenSource(ct);
            var serving=Serve(server,folder,stop.Token);
            try
            {
                Uri Url(string suffix)=>new($"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/{suffix}");
                var web=Url("movie.mp4");
                var resolved=(await engine.Resolve(web,ct)).Single();
                await Export(resolved,ExportKind.Video);
                // Only loopback requests. Use the numeric local basename as yt-dlp's
                // media ID to exercise the same post-download check as an X clip.
                var numbered=Url("9876.mp4");
                var selected=(await engine.Resolve(numbered,ct)).Single() with {VideoId="9876"};
                await Export(selected,ExportKind.Video);
                var mismatch=new MediaDownload(engine,new(selected with {VideoId="1234"},ExportKind.Video,0,folder));
                try { await mismatch.Save(new Progress<MediaProgress>(),ct); throw new Exception("wrong clip accepted"); }
                catch(MediaError e) when(e.Message.Contains("不一致")) { report.WriteLine("PASS X payload ID and mismatch rejection"); }
                finally { mismatch.Clean(); }
                var hls=(await engine.Resolve(Url("clip.m3u8"),ct)).Single();
                await Export(hls,ExportKind.Video);
                report.WriteLine("PASS segmented HLS to MP4");
                var silent=(await engine.Resolve(Url("silent.mp4"),ct)).Single();
                await Export(silent,ExportKind.Video);
                report.WriteLine("PASS silent clip to MP4");
                var sample=new MediaItem(web,"test/clip:*","FlyBox","native",web,Url("image.jpg"));
                await Export(sample,ExportKind.Video,120);
                await Export(sample,ExportKind.Audio);
                await Export(sample,ExportKind.Gif);
                await Export(sample,ExportKind.Cover);
                await Export(sample with { File=sample.Cover, Photo=true },ExportKind.Photo);
                var invalid=new MediaDownload(engine,new(sample with { File=Url("bad") },ExportKind.Video,0,folder));
                try { await invalid.Save(new Progress<MediaProgress>(),ct); throw new Exception("accepted HTML"); }
                catch(MediaError) { report.WriteLine("PASS reject HTML"); }
                finally { invalid.Clean(); }
                var slow=new MediaDownload(engine,new(sample with { File=Url("stall") },ExportKind.Video,0,folder));
                using var cancel=new CancellationTokenSource(100);
                try { await slow.Save(new Progress<MediaProgress>(),cancel.Token); throw new Exception("ignored cancel"); }
                catch(OperationCanceledException) { report.WriteLine("PASS cancellation"); }
                finally { slow.Clean(); }
                Check(!Directory.EnumerateDirectories(folder).Any(),"temp files");
                report.WriteLine("PASS temp cleanup");
                app.Settings.Media.Folder=Path.Combine(folder,"queue");
                var ui=new MediaWindow(app,engine);
                ui.Append([sample,sample with { Index=1 },sample with { Index=2 }]);
                void Click() => ui.DownloadButton.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Click();
                Click();
                Check(ui.Rows.Children.Count==3,"queue deduplication");
                var row=(System.Windows.Controls.Border)ui.Rows.Children[2];
                var dock=(System.Windows.Controls.DockPanel)row.Child;
                var actions=(System.Windows.Controls.StackPanel)dock.Children[0];
                var pause=(System.Windows.Controls.Button)actions.Children[0];
                void Toggle()=>pause.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Toggle();
                while(!pause.IsEnabled) await Task.Delay(50,ct);
                Check(pause.Content.ToString()=="继续","pause");
                Toggle();
                while(ui.Queue.Content.ToString()!="下载队列")
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(100,ct);
                }
                ui.History.IsChecked=true;
                Check(ui.Past.Children.Count>=3 && Directory.GetFiles(app.Settings.Media.Folder,"*.mp4").Length==3,"history");
                await ui.StopTasks();
                ui.Close();
                report.WriteLine("PASS UI queue, pause/resume, deduplication and history");
                app.Settings.Media.Folder=Path.Combine(folder,"confirmed");
                var confirm=new MediaWindow(app,engine);
                confirm.Input.Text="unfinished draft";
                confirm.Append([sample with {Index=10}]);
                confirm.Format.SelectedIndex=1;
                await confirm.ParseLinks([web],true,true);
                while(confirm.Queue.Content.ToString()!="下载队列") await Task.Delay(75,ct);
                Check(confirm.Rows.Children.Count==1 && Directory.GetFiles(app.Settings.Media.Folder,"*.mp4").Length==1 &&
                    confirm.Input.Text=="unfinished draft" && confirm.Format.SelectedIndex==1,"only confirmed movie downloaded");
                await confirm.ParseLinks([web],true,false);
                Check(confirm.Rows.Children.Count==1 && confirm.Results.Items.Count==2 &&
                    ((MediaItem)confirm.Results.Items[0]).Selected && !((MediaItem)confirm.Results.Items[1]).Selected,"preview only");
                await confirm.StopTasks();
                confirm.Close();
                report.WriteLine("PASS quick export of confirmed link only, preview, draft and format preserved");
            }
            finally
            {
                stop.Cancel();
                try { await serving; } catch(OperationCanceledException) { }
            }
            return 0;
        }
        catch(Exception e) { report.WriteLine(e); return 1; }
    }
}
