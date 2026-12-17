using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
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
        var menu = new Toolbox(app);
        menu.KeysLabel.Text = "Ctrl + Alt + A";
        void Panel(string file)
        {
            menu.Card.UpdateLayout();
            menu.Card.InvalidateMeasure();
            menu.Card.Measure(new System.Windows.Size(364, double.PositiveInfinity));
            File.WriteAllBytes(Path.Combine(root, file),
                Render(menu.Card, 364, (int)Math.Ceiling(menu.Card.DesiredSize.Height), 1.5));
        }
        Panel("home.png");
        menu.Close();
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
        Assert(nested.Issues.Any(i => i.Title.Contains("其他代理进程")) && nested.Flows.Any(f => f.App == "Verge 内部"),"chain and inner");
        var straight = NetworkReport.Analyze(os, controller with {Sessions = [loop.Sessions[0] with { Chain = "规则 → DIRECT" }]});
        Assert(straight.Issues.Any(i => i.Title.Contains("其他代理进程") && i.Level == "信息"), "direct egress is not double proxy");
        var multi = NetworkReport.Analyze(os with { Tunnels = [new("Mihomo", 2, 4), new("Other", 2, 4)] }, controller);
        Assert(multi.Issues.Any(i => i.Title.Contains("多个疑似")), "multiple TUN");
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
        window.Display(data);
        window.Launch.Content = "打开 Clash Verge Rev";
        window.Stamp.Text = "示例数据  ·  16:30:00";
        window.Rates.Text = "Verge   ↓ 1.8 MB/s    ↑ 46 KB/s";
        void Export(string name) => File.WriteAllBytes(Path.Combine(root, name + ".png"), Render(window.Surface, 1100, 685));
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
        window.Settings.IsChecked = true;
        window.Display(offline);
        Export("settings");
        window.Close();
        report.WriteLine("PASS cached identity, expiry, closing TCP, host filter, inner sessions, multiple TUN, proxy chaining");
        report.WriteLine("PASS window, search, diagnostics, settings, offline fallback");
        return Task.CompletedTask;
    }

    public static async Task<int> Inspect(string path)
    {
        try
        {
            var data = await Task.Run(() => NetworkReport.Capture(CancellationToken.None));
            var api = data.Api;
            var known = data.Flows.Where(f => f.Known).ToArray();
            string[] lines = [
                $"discovery={VergeClient.Valid(VergeClient.Discover())} winget={File.Exists(VergeClient.Winget)} clients={data.Clients.Length}",
                $"controller={api != null} sessions={api?.Sessions.Length} mode={api?.Mode} tun={api?.Tun} matched={known.Sum(f=>f.Count)}",
                $"apps={known.Where(f => f.App is not ("进程未知" or "Verge 内部")).Select(f=>f.App).Distinct().Count()} unknownProcess={known.Where(f=>f.App == "进程未知").Sum(f=>f.Count)}",
                $"verge={known.Where(f => f.Entry.Contains("Verge")).Sum(f=>f.Count)} cfw={known.Where(f=>f.Entry.Contains("Clash for Windows")).Sum(f=>f.Count)}",
                $"inner={known.Where(f => f.App == "Verge 内部").Sum(f => f.Count)} nested={data.Issues.Any(i=>i.Title.Contains("其他代理进程"))} cfwInTun={known.Any(f=>WindowsNetwork.Client(f.App) == "Clash for Windows" && f.Entry.EndsWith("TUN"))}",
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
