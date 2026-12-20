using FlyBox.Parsers;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FlyBox;

internal sealed class MediaEngine(string root, MediaOptions options)
{
    readonly string folder = Path.Combine(root,"Engines");
    public string Exe => Path.Combine(folder,"yt-dlp.exe");
    string Previous => Exe + ".previous";
    public bool CanRollback => File.Exists(Previous);
    public bool Ready => File.Exists(Exe);
    public string? FFmpeg => FFmpegLocator.Find();

    string Proxy(Uri target)
    {
        if (options.Route==1 || target.IsLoopback) return "";
        if (options.Route==2) return $"http://127.0.0.1:{options.Port}";
        var system = HttpClient.DefaultProxy;
        if (system.IsBypassed(target) || system.GetProxy(target) is not Uri u || u==target) return "";
        if (u.Scheme is not ("http" or "https" or "socks5") || u.UserInfo.Length!=0)
            throw new MediaError("该系统代理不受支持，请指定本机 HTTP 端口。");
        return u.GetLeftPart(UriPartial.Authority);
    }

    public HttpClient Client(Uri url)
    {
        var proxy=Proxy(url);
        var handler = new HttpClientHandler { UseCookies=false, AutomaticDecompression=DecompressionMethods.All,
            UseProxy=proxy.Length>0, Proxy=proxy.Length>0?new WebProxy(proxy):null, MaxAutomaticRedirections=6 };
        var client = new HttpClient(handler) { Timeout=Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize=6*1024*1024 };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        return client;
    }

    public async Task<string> Update(bool nightly,CancellationToken token)
    {
        string repo=nightly?"yt-dlp-nightly-builds":"yt-dlp";
        string release=$"https://github.com/yt-dlp/{repo}/releases/latest/download/";
        using var client=Client(new Uri(release));
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        var ct=deadline.Token;
        var sums=await client.GetStringAsync(release+"SHA2-256SUMS",ct);
        var match=Regex.Match(sums,@"(?m)^([a-f0-9]{64})[ \t]+\*?yt-dlp\.exe\r?$");
        if(!match.Success) throw new MediaError("官方发布清单不可用，已停止更新。");
        string digest=match.Groups[1].Value;
        string url=release+"yt-dlp.exe";
        Directory.CreateDirectory(folder);
        string temp=Path.Combine(folder,Guid.NewGuid().ToString("N")+".tmp");
        static async Task<string> Hash(string path,CancellationToken ct)
        {
            using var input=File.OpenRead(path);
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(input,ct));
        }
        if(Ready && await Hash(Exe,ct)==digest) return "已是该通道的最新版本，校验通过。";
        try
        {
            using var response=await client.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,ct);
            response.EnsureSuccessStatusCode();
            await using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None,81920,true))
                await response.Content.CopyToAsync(output,ct);
            if(await Hash(temp,ct)!=digest) throw new MediaError("引擎校验失败，已保留当前版本。");
            if(Ready) File.Replace(temp,Exe,Previous); else File.Move(temp,Exe);
            return "引擎已安装，SHA-256 校验通过。";
        }
        finally { File.Delete(temp); }
    }

    public void Rollback() => File.Replace(Previous,Exe,null);

    public static string Describe(Exception ex) => ex switch
    {
        MediaError => ex.Message,
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => "访问受限或链接已过期，请确认作品公开可访问。",
        HttpRequestException => "连接失败，请检查网络、代理和分享链接。",
        OperationCanceledException => "请求超时，请重试。",
        UnauthorizedAccessException or IOException => "文件读写失败，请检查路径、磁盘空间和权限。",
        _ => "处理失败，请检查引擎、链接或更换格式。"
    };

    internal static MediaError Failure(string message,bool encoder)
    {
        if(encoder) return new("媒体校验或转码失败，请检查源文件和 FFmpeg。");
        var s=message.ToLowerInvariant();
        if(s.Contains("drm")) return new("不支持受 DRM 保护的作品。");
        if(s.Contains("age verification") || s.Contains("age-restricted") || s.Contains("verify your age") || s.Contains("age restricted"))
            return new("网站要求年龄验证，FlyBox 无法直接下载此作品。");
        if(s.Contains("not available in your country") || s.Contains("geo-restricted") || s.Contains("blocked in your country"))
            return new("当前地区无法访问这个视频。");
        if(s.Contains("429") || s.Contains("rate limit")) return new("网站请求过于频繁，请稍后再试。");
        if(s.Contains("tweet") && (s.Contains("no video") || s.Contains("no media") || s.Contains("does not contain")))
            return new("该推文没有可下载的视频，请检查是否为文字或图片帖子。");
        if(s.Contains("cookie") || s.Contains("sign in") || s.Contains("login") || s.Contains("403") || s.Contains("private") || s.Contains("401"))
            return new("访问受限、需要登录或链接失效，请使用可公开访问的作品。");
        if(s.Contains("unsupported url") || s.Contains("no video")) return new("没有找到公开媒体，请用单条作品链接或更新引擎。");
        if(s.Contains("format is not available")) return new("没有匹配的清晰度，请切换到最佳。");
        if(s.Contains("timeout") || s.Contains("timed out") || s.Contains("connect") || s.Contains("proxy")) return new("连接失败，请检查网络或代理。");
        return new("引擎未能处理该链接，请确认作品可访问或尝试更新引擎。");
    }

    public static async Task Run(string exe,IEnumerable<string> args,Action<string> output,CancellationToken ct,bool encoder=false)
    {
        ct.ThrowIfCancellationRequested();
        var info=new ProcessStartInfo(exe) { UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardOutput=true, RedirectStandardError=true, StandardOutputEncoding=Encoding.UTF8,
            StandardErrorEncoding=Encoding.UTF8, WorkingDirectory=Path.GetDirectoryName(exe)! };
        foreach(var arg in args) info.ArgumentList.Add(arg);
        using var process=Process.Start(info) ?? throw new MediaError("无法启动媒体工具。");
        void Stop() { try { if(!process.HasExited) process.Kill(true); } catch { } }
        using var cancel=ct.Register(Stop);
        var errors=process.StandardError.ReadToEndAsync();
        try
        {
            while(await process.StandardOutput.ReadLineAsync() is string line)
            {
                ct.ThrowIfCancellationRequested();
                output(line);
            }
            await process.WaitForExitAsync();
            var error=await errors;
            ct.ThrowIfCancellationRequested();
            if(process.ExitCode!=0) throw Failure(error,encoder);
        }
        finally { Stop(); await process.WaitForExitAsync(); }
    }

    public List<string> Arguments(Uri page)
    {
        if(!Ready) throw new MediaError("请到「引擎与设置」安装 yt-dlp。");
        List<string> args=["--ignore-config","--no-plugin-dirs","--no-remote-components","--encoding","utf-8","--no-warnings",
            "--no-cache-dir","--socket-timeout","15","--retries","2","--fragment-retries","2","--extractor-retries","1",
            MediaLinks.IncludePlaylist(page) ? "--yes-playlist" : "--no-playlist",
            "--playlist-end","30","--proxy",Proxy(page),"--js-runtimes","node"];
        if(FFmpeg is string ff) args.AddRange(["--ffmpeg-location",ff]);
        if(options.UseCookies && !page.IsLoopback && CookieStore.ValidFile(options.CookieFile))
            args.AddRange(["--cookies",options.CookieFile!]);
        return args;
    }

    public async Task<List<MediaItem>> Resolve(Uri page,CancellationToken token,bool skipNative=false)
    {
        page=MediaLinks.Normalize(page);
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(65));
        var ct=timeout.Token;
        MediaLinks.Validate(page);
        if(!skipNative && MediaLinks.Request(page) is { } request)
        {
            using var brief=CancellationTokenSource.CreateLinkedTokenSource(ct);
            brief.CancelAfter(TimeSpan.FromSeconds(14));
            try
            {
                using var client=Client(page);
                if(request.Mobile)
                {
                    client.DefaultRequestHeaders.UserAgent.Clear();
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Linux; Android 13; Mobile) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Mobile Safari/537.36");
                }
                using var response=await client.GetAsync(request.Target,brief.Token);
                if(response.IsSuccessStatusCode)
                {
                    var html=await response.Content.ReadAsStringAsync(brief.Token);
                    var parsed=MediaLinks.Native(page,response.RequestMessage!.RequestUri!,html);
                    if(parsed.Count>0) return parsed;
                }
            }
            catch(Exception e) when(e is HttpRequestException or TaskCanceledException or System.Text.RegularExpressions.RegexMatchTimeoutException) { }
            ct.ThrowIfCancellationRequested();
            if(!request.AllowFallback) throw new MediaError(MediaLinks.Site(page)+"页面未提供可识别的公开媒体，请检查链接、访问限制或页面变化。");
        }
        var args=Arguments(page);
        args.AddRange(["--skip-download","--dump-json","--",page.AbsoluteUri]);
        List<MediaItem> results=[];
        await Run(Exe,args,line=>
        {
            if(!line.StartsWith('{')) return;
            using var json=JsonDocument.Parse(line);
            results.Add(YtDlpMetadata.ReadEntry(page,json.RootElement));
        },ct);
        if(results.Count==0) throw new MediaError(MediaLinks.MissingMedia(page));
        return results;
    }
}
