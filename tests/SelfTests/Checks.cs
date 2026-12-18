using FlyBox.Parsers;
using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;

namespace FlyBox;

static class Checks
{
    static void Assert(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException(what);
    }

    static byte[] Render(FrameworkElement view, int w, int h, double scale = 1)
    {
        view.Measure(new System.Windows.Size(w, h));
        view.Arrange(new Rect(0, 0, w, h));
        view.UpdateLayout();
        var bmp = new RenderTargetBitmap((int)(w * scale), (int)(h * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bmp.Render(view);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bmp));
        using var stream = new MemoryStream();
        png.Save(stream);
        return stream.ToArray();
    }

    static void Icon(string root)
    {
        var fox = new Fox();
        File.WriteAllBytes(Path.Combine(root, "pet.png"), Render(fox, 160, 160, 2));
        using var writer = new BinaryWriter(File.Create(Path.Combine(root, "FlyBox.ico")));
        byte[] sizes = [16, 24, 32, 48, 64, 128, 0];
        var images = sizes.Select(s => Render(fox, 160, 160, (s == 0 ? 256 : s) / 160.0)).ToArray();
        writer.Write((ushort)0);
        writer.Write((ushort)1);
        writer.Write((ushort)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            writer.Write(sizes[i]); writer.Write(sizes[i]); writer.Write((ushort)0);
            writer.Write((ushort)1); writer.Write((ushort)32);
            writer.Write(images[i].Length); writer.Write(offset);
            offset += images[i].Length;
        }
        foreach (var bytes in images) writer.Write(bytes);
    }

    public static Task Run(App app)
    {
        string root = app.Root;
        File.Delete(Path.Combine(root, "failure.txt"));
        using var report = new StreamWriter(Path.Combine(root, "checks.txt")) { AutoFlush = true };
        Icon(root);
        MediaChecks.Parser();
        var links=VideoClipboard.Find("分享 https://www.youtube.com/watch?v=aqz-KE-bpKQ&list=private ，https://example.org/ 复制此链接");
        Assert(links.Length==1 && links[0].Query.EndsWith("private"),"filter unrelated links but preserve query");
        foreach(string text in new[]{"plain text","https://www.youtube.com/","https://www.youtube.com/results?search_query=cat",
            "https://youtube.com.evil.example/watch?v=aqz-KE-bpKQ","https://x.com/username","https://user:pass@example.org/file.mp4",
            "https://www.douyin.com/user/123","http://localhost/video.mp4","https://www.bilibili.com/","https://github.com/yt-dlp/yt-dlp",
            new string('x',30001)+" https://v.douyin.com/test/"})
            Assert(VideoClipboard.Find(text).Length==0,"ignore non-video clipboard");
        foreach(string text in new[]{"https://v.douyin.com/abcdef/","https://www.douyin.com/video/123456789","https://v.kuaishou.com/abcdef",
            "https://www.kuaishou.com/short-video/3xs456","http://xhslink.com/a/ASD789","https://www.xiaohongshu.com/explore/6411cf99000000001300b6d9",
            "https://x.com/username/status/1234","https://twitter.com/i/web/status/12345","https://www.bilibili.com/video/BV1xx411c7mD/",
            "https://b23.tv/abc","https://youtu.be/aqz-KE-bpKQ","https://www.youtube.com/shorts/aqz-KE-bpKQ","https://example.org/a.mp4?a=1"})
            Assert(VideoClipboard.Find($"分享 {text}，复制链接 {text}").Length==1,"clipboard post and duplicate");
        Assert(VideoClipboard.Find(string.Join(" ",Enumerable.Range(1,21).Select(i=>$"https://x.com/u/status/{i}"))).Length==0,"batch bound");
        using(var messageWindow=new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("FlyBox.ClipboardTest")
            { ParentWindow=new IntPtr(-3),WindowStyle=0 }))
        {
            using var listener=new ClipboardDownloads(messageWindow,()=>true,(_,_)=>throw new Exception("unexpected clipboard read"));
            Assert(listener.Enable() && listener.Enabled,"register native clipboard notifications");
            listener.Dispose();
            Assert(!listener.Enabled && listener.Enable(),"unregister and re-register");
        }
        bool? quick=null;
        var prompt=new DownloadPrompt(links,value=>quick=value);
        Assert(!prompt.ShowActivated && !prompt.ShowInTaskbar && !prompt.SourceLabel.Text.Contains("private"),"passive privacy-safe prompt");
        File.WriteAllBytes(Path.Combine(root,"clipboard.png"),Render(prompt.Surface,374,172,1.5));
        Click(prompt.Skip);
        Assert(quick==null,"ignore without action");
        var discreet=new DownloadPrompt(VideoClipboard.Find("https://www.pornhub.com/embed/phabc123"),_=>{});
        Assert(!discreet.SourceLabel.Text.Contains("pornhub",StringComparison.OrdinalIgnoreCase) &&
            !discreet.Question.Text.Contains("pornhub",StringComparison.OrdinalIgnoreCase),"discreet copy prompt");
        Click(discreet.Skip);
        Click(new DownloadPrompt(links,value=>quick=value).SaveNow);
        Assert(quick==true,"explicit quick download");
        Click(new DownloadPrompt(links,value=>quick=value).Preview);
        Assert(quick==false,"preview only");
        quick=null;
        Click(new DownloadPrompt([links[0],new("https://v.kuaishou.com/abcdef")],value=>quick=value).SaveNow);
        Assert(quick==false,"batch requires selection");
        report.WriteLine("PASS clipboard subscription, filters, deduplication, privacy, prompt and opt-in actions");
        var media = new MediaWindow(app,new MediaEngine(App.LocalRoot,app.Settings.Media));
        File.WriteAllBytes(Path.Combine(root,"media.png"), Render(media.Surface,1000,655));
        media.Input.Text="https://www.youtube.com/watch?v=aqz-KE-bpKQ";
        media.Append([new(new Uri(media.Input.Text),"Big Buck Bunny","Blender","yt-dlp",Seconds:635,Height:2160)]);
        File.WriteAllBytes(Path.Combine(root,"media-result.png"), Render(media.Surface,940,610));
        app.SetDark(false);
        File.WriteAllBytes(Path.Combine(root,"media-light.png"), Render(media.Surface,940,610));
        app.SetDark(true);
        media.Append([new(new Uri("https://x.com/demo/status/123"),"示例短片","FlyBox","yt-dlp",Index:2,Seconds:6,Height:720)]);
        File.WriteAllBytes(Path.Combine(root,"media-twitter.png"),Render(media.Surface,940,620));
        Click(media.MoreSites);
        Assert(media.Platforms.Visibility==Visibility.Visible,"platform help");
        File.WriteAllBytes(Path.Combine(root,"platforms.png"),Render(media.Surface,940,620));
        media.Platforms.Visibility=Visibility.Collapsed;
        report.WriteLine("PASS X numbered clips, platform aliases and filters, discreet prompt, more sites");
        media.Settings.IsChecked=true;
        File.WriteAllBytes(Path.Combine(root,"media-settings.png"), Render(media.Surface,970,640));
        media.Terminate();
        media.Close();
        report.WriteLine("PASS media parser fixtures and window rendering");
        var menu = new Toolbox(app);
        var keys=Shortcuts.Read(app.Settings);
        bool blocked=true;
        var registered=new System.Collections.Generic.Dictionary<int,Chord>();
        using var bindings=new Shortcuts((id,key)=>!(blocked && key.ToString()=="Alt+A" || key.ToString()=="Ctrl+F3")
            && !registered.ContainsValue(key) && registered.TryAdd(id,key),id=>registered.Remove(id));
        Assert(bindings.TryApply(keys,true,out _) && !bindings.Ready(0) && registered.Count==3,"Alt+A conflict");
        menu.SetScreenshotKey(false);
        Assert(menu.KeysLabel.Text.Contains("未接管"),"no fallback");
        blocked=false;
        Assert(bindings.RetryScreenshot() && bindings.Ready(0),"retry");
        menu.SetScreenshotKey(true);
        Assert(menu.KeysLabel.Text=="Alt + A","Alt+A label");
        Assert(!bindings.TryApply(["Alt+A","Alt+Ctrl+F8","Ctrl+Alt+F8","","",""],false,out _),"duplicate");
        Assert(!bindings.TryApply(["Alt+S","","","","Ctrl+F3",""],false,out _) && registered.Count==4 &&
            registered.Values.Any(c=>c.ToString()=="Alt+A"),"external conflict rollback");
        Assert(bindings.TryApply(["Ctrl+Alt+F8","Alt+A","","","Ctrl+Shift+D","Alt+N"],false,out _) &&
            bindings.ActionFor(registered.Single(k=>k.Value.ToString()=="Alt+A").Key)==1 && !bindings.Ready(2),"swap and disable");
        Assert(bindings.TryApply(["","","","","",""],false,out _) && registered.Count==0 && !bindings.RetryScreenshot(),"disable all");
        report.WriteLine("PASS edit, retry, duplicate, conflict rollback, swap, disable and release");
        void Panel(string file)
        {
            menu.Card.UpdateLayout();
            menu.Card.InvalidateMeasure();
            menu.Card.Measure(new System.Windows.Size(364, double.PositiveInfinity));
            File.WriteAllBytes(Path.Combine(root, file),
                Render(menu.Card, 364, (int)Math.Ceiling(menu.Card.DesiredSize.Height), 1.5));
        }
        Panel("home.png");
        app.SetDark(false);
        Panel("home-light.png");
        app.SetDark(true);
        menu.Close();
        Assert(Chord.TryParse(app.Settings.Recording.RecordKey,out var record) && record==new Chord(3,119),"record shortcut");
        Assert(!Chord.TryParse("R",out _) && !Chord.TryParse("Ctrl+Ctrl+F3",out _) && !Chord.TryParse("Shift+F8",out _),"invalid keys");
        var legacy=JsonSerializer.Deserialize<Preferences>("""{"AutoSave":true,"Recording":{"RecordKey":"Ctrl+Alt+R"}}""")!;
        Assert(legacy.Dark && legacy.AutoSave && legacy.Recording.RecordKey=="Ctrl+Alt+R" &&
            legacy.ScreenshotKey=="Alt+A" && legacy.NetworkKey=="","upgrade preferences");
        app.InitializeShortcuts(bindings);
        var prefs=new PreferencesWindow(app);
        Assert(app.Settings.Dark && prefs.Dark.IsChecked==true && prefs.Editors[0].Text=="Alt+A","default dark");
        File.WriteAllBytes(Path.Combine(root,"preferences.png"),Render(prefs.Surface,826,595));
        Click(prefs.UpdatesLink);
        File.WriteAllBytes(Path.Combine(root,"updates.png"),Render(prefs.Surface,826,595));
        Assert(prefs.UpdatePanel.Visibility==Visibility.Visible && prefs.AutoCheck.IsChecked==true &&
            prefs.AutoDownload.IsChecked==true && prefs.AutoInstall.IsChecked==true,"update defaults");
        Click(prefs.UpdatesLink);
        UpdateChecks.Run(root);
        report.WriteLine("PASS signed update checks, version ordering, trusted hosts, archive safety, failure rollback");
        var original=prefs.Surface.Background;
        prefs.Light.IsChecked=true;
        prefs.Light.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
        File.WriteAllBytes(Path.Combine(root,"preferences-light.png"),Render(prefs.Surface,826,595));
        Assert(!Equals(prefs.Surface.Background,original) && !JsonSerializer.Deserialize<Preferences>(
            File.ReadAllText(Path.Combine(root,"preferences.json")))!.Dark,"live theme and storage");
        prefs.Editors[0].Text="Alt+Q";
        prefs.Editors[4].Text="Shift+Ctrl+D";
        prefs.Editors[5].Text="Ctrl+Shift+D";
        Click(prefs.SaveButton);
        Assert(app.Settings.ScreenshotKey=="Alt+A" && prefs.Status.Text.Contains("都用了"),"reject duplicate in editor");
        prefs.Editors[5].Text="Ctrl+F3";
        Click(prefs.SaveButton);
        Assert(app.Settings.ScreenshotKey=="Alt+A" && prefs.Status.Text.Contains("占用"),"refuse unavailable key");
        prefs.Editors[5].Text="Ctrl+Shift+N";
        Click(prefs.SaveButton);
        var storedKeys=JsonSerializer.Deserialize<Preferences>(File.ReadAllText(Path.Combine(root,"preferences.json")))!;
        Assert(storedKeys.ScreenshotKey=="Alt+Q" && storedKeys.MediaKey=="Ctrl+Shift+D" && storedKeys.NetworkKey=="Ctrl+Shift+N" &&
            bindings.Ready(4) && bindings.Ready(5) && !storedKeys.Dark,"editor apply and store");
        Click(prefs.DefaultKeys);
        Click(prefs.SaveButton);
        Assert(Shortcuts.Read(app.Settings).SequenceEqual(keys) && !bindings.Ready(4),"reset defaults");
        app.SetDark(true);
        prefs.Close();
        report.WriteLine("PASS default dark, live palette switch and persistence");
        var testSource = new RecordingSource("test",1,false,new(-1920,0,1920,1080),new(-1820,250,801,449));
        Assert(testSource.OutputSize(1080) == new System.Drawing.Size(800,448),"even video dimensions");
        Assert(testSource.Filter(new(),"h264_nvenc").Contains("crop_left=100:crop_top=250"),"secondary monitor");
        var recorder = new RecorderWindow(app);
        recorder.DirectoryLabel.Text = @"视频\FlyBox";
        File.WriteAllBytes(Path.Combine(root,"recorder.png"),Render(recorder.Surface,790,575));
        app.SetDark(false);
        File.WriteAllBytes(Path.Combine(root,"recorder-light.png"),Render(recorder.Surface,790,575));
        app.SetDark(true);
        recorder.ReplayTab.IsChecked=true;
        File.WriteAllBytes(Path.Combine(root,"replay.png"),Render(recorder.Surface,790,575));
        Assert(!recorder.Active,"no capture on tab switch");
        recorder.Terminate();
        recorder.Close();
        report.WriteLine("PASS recorder UI, shortcuts, region, idle replay");
        Assert(Desktop.Clamp(new Point(-550, 700), new Rectangle(-500, 0, 500, 600), 90, 80) == new Point(-500, 520), "clamp");
        using var image = new Bitmap(30, 40);
        image.SetPixel(2, 4, System.Drawing.Color.Coral);
        var box = Snip.Crop(new Point(50, 60), new Point(2, 4), image.Size);
        Assert(box == new Rectangle(2, 4, 28, 36), "crop");
        using var sample = image.Clone(box, image.PixelFormat);
        using var png = new Bitmap(Snip.SavePng(sample, root));
        Assert(png.GetPixel(0, 0).ToArgb() == System.Drawing.Color.Coral.ToArgb(), "PNG pixel");
        report.WriteLine("PASS pet, menu, PNG, crop");
        using var config = JsonDocument.Parse("""{"mode":"rule","tun":{"enable":true,"device":"Mihomo"},"mixed-port":7897}""");
        using var conn = JsonDocument.Parse("""
        {"connections":[
          {"id":"sample","metadata":{"type":"HTTP","host":"example.org","sourceIP":"127.0.0.1","network":"tcp","sourcePort":"54000"},"chains":["新加坡 01","自动选择","国际服务"],"rule":"DomainSuffix"},
          {"metadata":{"type":"Tun","process":"Code.exe","network":"tcp"},"chains":["东京 02","开发工具"],"rule":"RuleSet"},
          {"metadata":{"type":"Tun","process":"Code.exe","network":"tcp"},"chains":["DIRECT"],"rule":"GeoIP"},
          {"metadata":{"type":"Tun","process":"Teams.exe","network":"udp"},"chains":["DIRECT"],"rule":"GeoSite"},
          {"metadata":{"type":"Tun","process":"OneDrive.exe","network":"tcp"},"chains":["香港 03","自动选择"],"rule":"Match"}
        ]}
        """);
        var controller = VergeClient.Parse(config.RootElement, conn.RootElement);
        SocketRow[] rows = [
            new("verge-mihomo",1,"0.0.0.0",7897,"",0,true,false),
            new("clash-win64",2,"127.0.0.1",7890,"",0,true,false),
            new("Chrome",3,"127.0.0.1",54000,"127.0.0.1",7897,false,false),
            new("Steam",4,"127.0.0.1",54001,"127.0.0.1",7890,false,false),
            new("Steam",4,"127.0.0.1",54002,"127.0.0.1",7890,false,false),
            new("Example",5,"192.0.2.1",54003,"192.0.2.2",443,false,false)
        ];
        SystemView os = new(rows, ["Clash Verge Rev","Clash for Windows"], [new("127.0.0.1",7897)],true,false,
            new(){ ["HTTPS_PROXY"] = new("localhost",7890) }, [new("Mihomo",4,4)], [7890], false);
        var history = new System.Collections.Generic.Dictionary<string,string>();
        var data = NetworkReport.Analyze(os, controller, history);
        var closing = NetworkReport.Analyze(os with {Rows = [rows[2] with {Established = false}]}, controller);
        Assert(closing.Flows.Any(f => f.App == "Chrome"),"closing TCP owned by process");
        var missed = NetworkReport.Analyze(os with { Rows = rows[..2] }, controller, history);
        Assert(missed.Details.Any(r => r.App == "Chrome" && r.Host == "example.org"), "cached prior PID");
        NetworkReport.Analyze(os, null, history);
        Assert(history.Count == 0, "expired IDs");
        var loop = controller with { Sessions = [controller.Sessions[1] with { Process = "clash-win64.exe" },
            controller.Sessions[0] with { Type = "Inner" }] };
        var nested = NetworkReport.Analyze(os, loop);
        Assert(nested.Issues.Any(i => i.Title.Contains("其他代理进程")) && nested.Flows.Any(f => f.App == "内核内部"),"chain and inner");
        var straight = NetworkReport.Analyze(os, controller with {Sessions = [loop.Sessions[0] with { Chain = "规则 → DIRECT" }]});
        Assert(straight.Issues.Any(i => i.Title.Contains("其他代理进程") && i.Level == "信息"), "direct egress is not double proxy");
        var multi = NetworkReport.Analyze(os with { Tunnels = [new("Mihomo", 2, 4), new("Other", 2, 4)] }, controller);
        Assert(multi.Issues.Any(i => i.Title.Contains("多个疑似")), "multiple TUN");
        var classic = NetworkReport.Analyze(os,controller with {Name="Clash for Windows"});
        Assert(classic.Flows.Any(f=>f.App=="Chrome" && f.Entry.StartsWith("Clash for Windows")), "classic label");
        var mismatch = NetworkReport.Analyze(os with { Rows = [new("Wrong",88,"192.0.2.1",4600,"192.0.2.2",443,false,false)] },
            controller with { Sessions = [controller.Sessions[0] with {Type="Tun",Address="192.0.2.1",Port=4600,Destination="192.0.2.3",DestinationPort=443}]});
        Assert(!mismatch.Flows.Any(f=>f.App=="Wrong" && f.Known), "mismatched TCP destination");
        Assert(data.Flows.Single(f => f.App == "Chrome").Chain == "国际服务 → 自动选择 → 新加坡 01", "chain order / PID");
        Assert(data.Flows.Single(f => f.App == "Steam").Count == 2 && data.Warnings == 2, "different ports");
        Assert(data.Flows.Count(f => f.App == "Code") == 2 && data.Flows.Single(f => !f.Known).App == "Example", "multi-route and unknown");
        var offline = NetworkReport.Analyze(os with {Rows = [], EnvironmentProxies = new()}, null);
        Assert(offline.Issues[0].Level == "异常" && offline.Flows.Length == 0, "dead proxy");
        Assert(NetworkReport.Analyze(os with {Rows = rows[..2], EnvironmentProxies = new()}, null).Warnings == 0, "idle clients coexist");
        Assert(Endpoint.Parse("socks5://alice:password@localhost:1234")?.Label == "本机 :1234", "no credentials");
        Assert(!VergeClient.Valid(Environment.ProcessPath) && !VergeClient.Valid("clash-verge.exe"), "path restrictions");
        report.WriteLine("PASS attribution, chain order, multi-route, unverified TCP, dead port, coexistence, credential masking, path validation");
        var window = new NetworkWindow(app);
        var meter = new TrafficMeter();
        var at = DateTimeOffset.Now;
        var start = meter.Next(data,new(){["net"]=new(400,10)},at);
        Assert(start.Rate == null && start.Apps.All(r=>r.Sum.Total == 0),"baseline");
        var more = controller with {Sessions = controller.Sessions.Select(r=>r with {Down=1000,Up=200}).ToArray()};
        var second = meter.Next(NetworkReport.Analyze(os,more),new(){["net"]=new(5400,90)},at.AddSeconds(2));
        Assert(second.Rate == new Volume(2500,40) && second.Apps.Single(a=>a.App=="Chrome").Speed == new Volume(500,100), "per app delta");
        var reset = meter.Next(data,new(){["net"]=new(200,0)},at.AddSeconds(4));
        Assert(reset.Rate == default(Volume) && reset.Apps.Single(a=>a.App=="Chrome").Sum.Total == 1200,"reset");
        meter.Next(data,[],at.AddSeconds(6),new());
        var all = meter.Next(data,[],at.AddSeconds(8),new(){["Steam"]=new(400,40)});
        Assert(all.Enhanced && all.Apps[0].Speed == new Volume(200,20) && all.Apps[0].App == "Steam", "enhanced mode");
        var log = app.Monitor.History;
        log.Clear();
        log.Observe(data.Issues,at);
        Assert(log.Items.Count==0,"transient");
        log.Observe(data.Issues,at);
        log.Observe(data.Issues,at);
        Assert(log.Items.Count==2,"deduplication");
        log.Observe([],at);
        log.Observe([],at);
        Assert(log.Items.Count==4 && log.Items[0].Level=="恢复","recovery");
        var saved = new IncidentLog(Path.Combine(root,"network-events.json"));
        Assert(saved.Items.Count==4 && !File.ReadAllText(Path.Combine(root,"network-events.json")).Contains("example.org"),"private history");
        report.WriteLine("PASS rates, resets, source switch, persistence, deduplication, recovery");
        var demo = second with { At = at.Date.AddHours(16.5), Rate = new(7500000,470320),
            Trend = Enumerable.Range(0,60).Select(i=>new Volume((long)(4600000+1600000*Math.Sin(i*.35)+1100000*Math.Sin(i*.7)+650000*Math.Cos(i*2.7)),
                (long)(760000+270000*Math.Sin(i*.9)+131000*Math.Cos(i*1.2)))).ToArray(),
            Apps = second.Apps.Select((row,k)=>row with { Measured = row.App is not ("Steam" or "Example"), Speed = new(5010290/(1+k*k),453009/(1+k*k)),
                Sum = new(81503890/(k+1),3480040/(k+1)) }).OrderByDescending(r=>r.Measured).ToArray() };
        window.Present(demo);
        window.Launch.Content = "打开 Clash Verge Rev";
        window.Stamp.Text = "示例数据  ·  16:30:00";
        window.Rates.Text = "Verge   ↓ 1.8 MB/s    ↑ 46 KB/s";
        void Export(string name) => File.WriteAllBytes(Path.Combine(root, name + ".png"), Render(window.Surface, 1100, 685));
        Export("overview");
        void DoubleClickRow(ContentControl table, int index)
        {
            var list = NetworkWindow.Descendant<ListBox>(table)!;
            var row = list.ItemContainerGenerator.ContainerFromIndex(index);
            Assert(row != null, "rate row visible");
            list.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = Control.MouseDoubleClickEvent, Source = row });
        }
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        DoubleClickRow(window.Ranking, 0);
        Assert(window.Apps.IsChecked == true && window.FlowNavigation.Visibility == Visibility.Visible &&
            window.FlowList.Items.OfType<Flow>().Single().App == "Chrome", "overview drill-down");
        Export("flow-detail");
        Click(window.BackToRates);
        Assert(window.Overview.IsChecked == true && window.Unknown.IsChecked == false, "return to overview");
        window.Traffic.IsChecked = true;
        Export("traffic");
        window.AppSearch.Text = "chrome";
        Assert(window.AllRates.Content is AppRate[] {Length:1},"rate filter");
        window.AppSearch.Text = "";
        window.SortRates.SelectedIndex = 3;
        Assert(((AppRate[])window.AllRates.Content).First().App=="Chrome","traffic sort");
        window.Query.Text = "Steam";
        window.AppSearch.Text = "Code";
        var many = demo with { Apps = Enumerable.Range(0,30).Select(i=>demo.Apps[0] with {
            App = i == 12 ? "Code" : "Code-"+i, Sum = new(1000-i,0) }).ToArray() };
        window.Present(many);
        Render(window.Surface,1100,685);
        var viewer = NetworkWindow.Descendant<ScrollViewer>(window.AllRates)!;
        viewer.ScrollToVerticalOffset(10);
        Render(window.Surface,1100,685);
        Assert(viewer.VerticalOffset > 0, "scroll before drill-down");
        double savedOffset = viewer.VerticalOffset;
        DoubleClickRow(window.AllRates,12);
        Assert(window.FlowList.Items.Count == 2 && window.Query.Text == "", "exact app filter");
        window.Present(many with {Apps = many.Apps.Select(a => a with {Speed = new(1234,0)}).ToArray()});
        Click(window.BackToRates);
        Render(window.Surface,1100,685);
        Assert(window.Traffic.IsChecked == true && window.AppSearch.Text=="Code" &&
            window.SortRates.SelectedIndex==3 && window.Query.Text=="Steam" && window.Unknown.IsChecked == false,
            "restore list page and independent filters after refresh");
        Assert(NetworkWindow.Descendant<ScrollViewer>(window.AllRates)!.VerticalOffset == savedOffset, "restore position");
        DoubleClickRow(window.AllRates,11);
        Assert(window.FlowList.Items.Count == 0 && window.FlowNavigation.Visibility == Visibility.Visible, "empty detail can return");
        using (var source = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("FlyBox.Test")
            { ParentWindow = new IntPtr(-3), WindowStyle = 0 }))
        {
            var escape = new KeyEventArgs(Keyboard.PrimaryDevice,source,Environment.TickCount,Key.Escape)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            window.RaiseEvent(escape);
            Assert(escape.Handled && window.Traffic.IsChecked == true, "Escape from empty detail");
        }
        Render(window.Surface,1100,685);
        DoubleClickRow(window.AllRates,12);
        Click(window.ShowAllFlows);
        Assert(window.FlowNavigation.Visibility == Visibility.Collapsed && window.Query.Text == "" &&
            window.FlowList.Items.Count == data.Flows.Count(f=>f.Known), "show all flows");
        window.AppSearch.Clear();
        window.Present(demo);
        report.WriteLine("PASS double-click, back to overview and rates, scroll after refresh, filter restore, Escape from empty detail, all flows");
        window.History.IsChecked = true;
        Export("history");
        log.Clear();
        Assert(!File.Exists(Path.Combine(root,"network-events.json")),"clear history");
        window.Apps.IsChecked = true;
        window.FlowList.SelectedIndex = 0;
        Assert(window.PathDetail.Text.Contains("新加坡"), "path display");
        Export("network");
        window.ExpandHosts.IsChecked = true;
        window.Query.Text = "example.org";
        Assert(window.FlowList.Items.Count == 1,"host filter");
        window.ExpandHosts.IsChecked = false;
        window.Query.Text = "Steam";
        Assert(window.FlowList.Items.Count == 1,"search");
        window.Query.Text = "";
        window.Diagnostics.IsChecked = true;
        Export("issues");
        window.Sites.IsChecked = true;
        var sites=SiteCases();
        window.ShowSiteResults(sites);
        window.Present(demo);
        Assert(window.SitePage.Visibility==Visibility.Visible && window.SiteResults.Items.Count==3 && window.CopySite.IsEnabled, "site results survive refresh");
        Export("sites");
        File.WriteAllBytes(Path.Combine(root,"sites-small.png"),Render(window.Surface,925,565));
        report.WriteLine("PASS website DNS, CDN, Fake-IP, route, node, proxy, TLS, attribution, masking, refresh");
        window.Settings.IsChecked = true;
        Assert(window.SitePage.Visibility==Visibility.Collapsed && window.Notice.Visibility==Visibility.Visible,"leave diagnostic");
        window.Display(offline);
        Export("settings");
        window.Close();
        report.WriteLine("PASS cached identity, expiry, closing TCP, host filter, inner sessions, multiple TUN, proxy chaining");
        report.WriteLine("PASS window, classic fallback, endpoint mismatch, traffic sorting, search, diagnostics, settings, offline fallback");
        return Task.CompletedTask;
    }

    static SiteResult[] SiteCases()
    {
        var yt=SiteTarget.Targets("YouTube");
        Assert(yt.Length==3 && SiteTarget.Targets("https://www.example.org/a?s=private#fragment").Single().Url.AbsoluteUri=="https://www.example.org/","domain only");
        foreach(string input in new[]{"", "ftp://example.org","https://user:secret@example.org","[::1]","172.20.1.1","localhost","printer.local","example.org:9090"})
            Assert(SiteTarget.Targets(input).Length==0,"reject unsafe target");
        foreach(string addr in new[]{"127.0.0.1","10.0.0.2","192.168.1.1","169.254.169.254","198.18.0.1","::1","::ffff:10.0.0.1","fe80::a"})
            Assert(!SiteProbe.PublicAddress(System.Net.IPAddress.Parse(addr)),"block reserved address");
        var session=new Session("FlyBox","tcp","HTTP","127.0.0.1",52341,"",443,"自动选择 → 日本 01","DomainSuffix","id","www.youtube.com");
        var ep=new System.Net.IPEndPoint(System.Net.IPAddress.Loopback,52341);
        Assert(SiteProbe.Match([session,session with { Port=1 }],ep,session.Host,true)==session &&
            SiteProbe.Match([session,session],ep,session.Host,true)==null &&
            SiteProbe.Match([session],ep,"other.org",true)==null &&
            SiteProbe.Match([session],ep,session.Host,false)==null,"probe identity");
        var ok=new SiteHit(200,423,Flow:session);
        var failed=new SiteHit(Error:"连接超时");
        var row=new SiteResult(yt[0],ok,"本机代理 :7890",["31.13.92.37"],["142.251.150.4"],failed,new(200,645),Mode:"规则");
        Assert(row.Verdict.Kind=="DNS 风险" && !row.Summary.Contains("日本"),"dns risk and masking");
        Assert((row with {Direct=ok,Pinned=null}).Verdict.Kind=="正常","cdn is not failure");
        Assert((row with {Tunnel=true,Local=["198.18.0.5"]}).Verdict.Kind=="正常","fake-ip");
        var dns=row with {SystemHit=failed,Entry="系统直连"};
        using var rules=JsonDocument.Parse("""[{"type":"DomainSuffix","payload":"notyoutube.com","proxy":"DIRECT"},{"type":"DomainSuffix","payload":"youtube.com","proxy":"REJECT"}]""");
        var hint=SiteProbe.Hint(row with {SystemHit=failed},rules.RootElement);
        Assert(hint.Candidate=="REJECT" && hint.Route.Contains("推测") && hint.Verdict.Kind=="分流规则" &&
            SiteProbe.Hint(row,rules.RootElement).RuleHint=="","rule hints never replace actual flow");
        Assert((row with {Pinned=failed}).Verdict.Kind=="路径差异","both direct probes failed, not proof of DNS");
        Assert(dns.Verdict.Kind=="DNS" && (dns with {Pinned=null}).Verdict.Kind=="证据不足","DNS controlled comparison");
        var broken=row with {SystemHit=failed with {Flow=session},SameNodeFailed=true,OtherNodeWorked=true};
        Assert(broken.Verdict.Kind=="节点" && (broken with {OtherNodeWorked=false}).Verdict.Kind=="证据不足","node differential");
        var rule=row with {SystemHit=failed with {Flow=session with {Chain="DIRECT"}},SelectedWorked=true};
        Assert(rule.Verdict.Kind=="分流规则" && (rule with {Mode="直连"}).Verdict.Kind=="代理模式","direct policy vs mode");
        Assert((rule with {SystemHit=failed with {Flow=session with {Chain="REJECT"}}}).Verdict.Kind=="分流规则","reject");
        Assert((row with {SystemHit=failed,ProxyMissing=true}).Verdict.Kind=="代理入口" &&
            (row with {SystemHit=new(403)}).Verdict.Kind=="访问限制" &&
            (row with {SystemHit=new(Error:"TLS 或证书验证失败")}).Verdict.Kind=="TLS" &&
            (row with {SystemHit=ok with {Retried=true}}).Verdict.Kind=="波动","proxy, HTTP, TLS, retry");
        return [row,row with {Target=yt[1],Local=["142.251.148.6"],Public=["142.251.148.6"],Direct=new(200,235),Pinned=null},
            row with {Target=yt[2],SystemHit=ok with {Code=404},Pinned=null}];
    }

    internal static async Task<int> SitesOnline(App app)
    {
        using var log=new StreamWriter(Path.Combine(app.Root,"sites.txt")){AutoFlush=true};
        try
        {
            using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(42));
            var window=new NetworkWindow(app);
            window.Display(await Task.Run(()=>NetworkReport.Capture(limit.Token)));
            window.Sites.IsChecked=true;
            Render(window.Surface,1110,795);
            Assert(window.SiteName.Text=="YouTube","default site");
            var pending=window.StartSite();
            Assert(!window.SiteName.IsEnabled,"form locked while busy");
            await window.StartSite();
            await pending;
            Assert(window.SiteName.IsEnabled && window.SiteResults.ItemsSource==null && !window.CopySite.IsEnabled,"cancel probe");
            log.WriteLine("PASS cancel and reset");
            await window.StartSite();
            if(window.SiteResults.ItemsSource is not SiteResult[] rows || rows.Length!=3 || rows.Any(r=>r.Pending))
                throw new InvalidOperationException("incomplete probe");
            foreach(var row in rows)
            {
                log.WriteLine(row.Summary);
                log.WriteLine($"{row.Route} / {row.DnsText} / {row.Comparison}");
            }
            File.WriteAllBytes(Path.Combine(app.Root,"live.png"),Render(window.Surface,1110,795));
            window.Close();
            return rows.All(r=>r.SystemHit.Responded)?0:2;
        }
        catch(Exception ex) { log.WriteLine(ex.GetType().Name+" "+ex.StackTrace); return 1; }
    }

    public static async Task<int> Inspect(string path)
    {
        try
        {
            var data = await Task.Run(() => NetworkReport.Capture(CancellationToken.None));
            var meter = new TrafficMeter();
            meter.Next(data,TrafficMeter.ReadAdapters(),DateTimeOffset.Now);
            await Task.Delay(2100);
            data = await Task.Run(() => NetworkReport.Capture(CancellationToken.None));
            var sample = meter.Next(data,TrafficMeter.ReadAdapters(),DateTimeOffset.Now);
            var api = data.Api;
            var known = data.Flows.Where(f => f.Known).ToArray();
            string[] lines = [
                $"gateways={sample.Adapters} rateAvailable={sample.Rate.HasValue} measured={sample.Apps.Count(a=>a.Measured)} nonzero={sample.Apps.Count(a=>a.Speed.Total>0)}",
                $"discovery={VergeClient.Valid(VergeClient.Discover())} winget={File.Exists(VergeClient.Winget)} clients={data.Clients.Length}",
                $"controller={api != null} sessions={api?.Sessions.Length} mode={api?.Mode} tun={api?.Tun} matched={known.Sum(f=>f.Count)}",
                $"apps={known.Where(f => f.App is not ("进程未知" or "内核内部")).Select(f=>f.App).Distinct().Count()} unknownProcess={known.Where(f=>f.App == "进程未知").Sum(f=>f.Count)}",
                $"verge={known.Where(f => f.Entry.Contains("Verge")).Sum(f=>f.Count)} cfw={known.Where(f=>f.Entry.Contains("Clash for Windows")).Sum(f=>f.Count)}",
                $"inner={known.Where(f => f.App == "内核内部").Sum(f => f.Count)} nested={data.Issues.Any(i=>i.Title.Contains("其他代理进程"))} cfwInTun={known.Any(f=>WindowsNetwork.Client(f.App) == "Clash for Windows" && f.Entry.EndsWith("TUN"))}",
                $"cfwTunDirect={known.Where(f=>WindowsNetwork.Client(f.App) == "Clash for Windows" && f.Entry.EndsWith("TUN") && f.Chain.EndsWith("DIRECT")).Sum(f=>f.Count)} cfwTunOther={known.Where(f=>WindowsNetwork.Client(f.App) == "Clash for Windows" && f.Entry.EndsWith("TUN") && !f.Chain.EndsWith("DIRECT")).Sum(f=>f.Count)}",
                $"warnings={data.Warnings} errors={data.Issues.Count(i=>i.Level == "异常")} routes={data.Issues.Any(i=>i.Title.Contains("抽样") && i.Level == "信息")}",
                $"envDifference={data.Issues.Any(i=>i.Title.StartsWith("环境变量与"))} multipleInputs={data.Issues.Any(i=>i.Title.StartsWith("应用正在"))}"
            ];
            File.WriteAllLines(path, lines);
            return api?.HasSessions == true ? 0 : 2;
        }
        catch (Exception ex) { File.WriteAllText(path, ex.GetType().Name); return 1; }
    }
}
