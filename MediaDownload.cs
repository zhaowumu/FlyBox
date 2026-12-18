using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FlyBox;

internal enum ExportKind { Video, Audio, Gif, Cover, Photo }
internal sealed record MediaRequest(MediaItem Item,ExportKind Kind,int Limit,string Folder)
{
    public string Id => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{Item.Identity}|{Kind}|{Limit}")))[..16];
    public string Label => Kind switch
    {
        ExportKind.Photo => "图片", ExportKind.Cover => "封面", ExportKind.Audio => "MP3",
        ExportKind.Gif => "GIF", _ => Limit>0?$"MP4 · ≤{Limit}p":"MP4"
    };
}

internal sealed record MediaProgress(string Message, double Percent=0);

internal sealed class MediaDownload(MediaEngine engine, MediaRequest request)
{
    readonly string work=Path.Combine(request.Folder,".flybox-"+Guid.NewGuid().ToString("N"));
    readonly MediaItem item=request.Item;
    public void Clean()
    {
        try
        {
            var dir=new DirectoryInfo(work);
            if(!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
            foreach(var file in dir.EnumerateFiles()) file.Delete();
            dir.Delete();
        }
        catch(IOException) { }
        catch(UnauthorizedAccessException) { }
    }

    public async Task<string> Save(IProgress<MediaProgress> progress,CancellationToken ct)
    {
        var kind=request.Kind;
        bool picture=kind is ExportKind.Cover or ExportKind.Photo;
        var ff=engine.FFmpeg;
        if(ff==null) throw new MediaError("需要 FFmpeg，请先安装或放入 FlyBox 程序目录。");
        Directory.CreateDirectory(work);
        var direct=kind==ExportKind.Cover ? item.Cover : item.File;
        if(picture && direct==null) throw new MediaError("此作品未提供封面。");
        string input;
        if(direct!=null)
        {
            try { input=await Fetch(direct,progress,ct); }
            catch(Exception e) when(!picture && e is (System.Net.Http.HttpRequestException or MediaError) &&
                MediaLinks.Site(item.Page) is "抖音" or "小红书" && engine.Ready)
            {
                progress.Report(new("直链失效，切换 yt-dlp"));
                input=await Download(progress,ct);
            }
        }
        else input=await Download(progress,ct);
        ct.ThrowIfCancellationRequested();
        progress.Report(new(picture?"正在处理图片":"正在封装或转码",96));
        string ext=kind switch { ExportKind.Audio=>".mp3", ExportKind.Gif=>".gif", ExportKind.Video=>".mp4", _=>".jpg" };
        var temp=Path.Combine(work,"export"+ext);
        List<string> args=["-nostdin","-hide_banner","-loglevel","error","-xerror","-y","-protocol_whitelist","file,pipe",
            "-format_whitelist","mov,mp4,m4a,3gp,3g2,mj2,matroska,webm,avi,mpeg,mpegts,flv,aac,ogg,mp3,wav,flac,image2,jpeg_pipe,png_pipe,webp_pipe,gif,av1,heif",
            "-i",input,"-map_metadata","-1","-sn","-dn"];
        switch(kind)
        {
            case ExportKind.Video:
                args.AddRange(["-map","0:V:0","-map","0:a:0?","-c","copy","-movflags","+faststart"]);
                if((item.File!=null || item.Telegram) && request.Limit>0)
                    args.AddRange(["-c:v","libx264","-preset","veryfast","-vf",$"scale=-2:trunc(min(ih\\,{request.Limit})/2)*2"]);
                break;
            case ExportKind.Audio: args.AddRange(["-map","0:a:0","-c:a","libmp3lame","-q:a","2"]); break;
            case ExportKind.Gif: args.AddRange(["-map","0:V:0","-an","-t","15","-vf","fps=12,scale=min(720\\,iw):-2:flags=lanczos,split[a][b];[a]palettegen[p];[b][p]paletteuse"]); break;
            default: args.AddRange(["-frames:v","1","-q:v","2","-an"]); break;
        }
        args.Add(temp);
        await MediaEngine.Run(ff,args,_=>{},ct,true);
        if(!File.Exists(temp) || new FileInfo(temp).Length<32) throw new MediaError("未生成有效文件。");
        await MediaEngine.Run(ff,["-nostdin","-loglevel","error","-xerror","-protocol_whitelist","file,pipe",
            "-i",temp,"-map",kind==ExportKind.Audio?"0:a:0":"0:v:0","-t","0.1","-f","null","-"],_=>{},ct,true);
        ct.ThrowIfCancellationRequested();
        string name=new(item.TitleText.Where(c=>!char.IsControl(c) && !Path.GetInvalidFileNameChars().Contains(c)
            && CharUnicodeInfo.GetUnicodeCategory(c)!=UnicodeCategory.Format).Take(70).ToArray());
        var stem=Path.Combine(request.Folder,$"FlyBox {name.Trim()} [{request.Id}]");
        for(int i=0;i<1000;i++)
        {
            string dest=stem+(i==0?"":$" ({i})")+ext;
            try { File.Move(temp,dest); return dest; }
            catch(IOException) when(File.Exists(dest)) { }
        }
        throw new MediaError("同名文件过多，请更换保存文件夹。");
    }

    async Task<string> Fetch(Uri url,IProgress<MediaProgress> progress,CancellationToken token)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct=timeout.Token;
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        using var client=engine.Client(url);
        client.DefaultRequestHeaders.Referrer=new Uri(item.Page.GetLeftPart(UriPartial.Authority)+"/");
        using var response=await client.GetAsync(url,System.Net.Http.HttpCompletionOption.ResponseHeadersRead,ct);
        response.EnsureSuccessStatusCode();
        var mime=response.Content.Headers.ContentType?.MediaType ?? "";
        if(mime.StartsWith("text/") || mime.Contains("json") || mime.Contains("mpegurl",StringComparison.OrdinalIgnoreCase))
            throw new MediaError("返回内容不是媒体文件，请重新解析。");
        var total=response.Content.Headers.ContentLength;
        var path=Path.Combine(work,"original.bin");
        await using var source=await response.Content.ReadAsStreamAsync(ct);
        await using var dest=new FileStream(path,FileMode.Create,FileAccess.Write,FileShare.None,81920,true);
        byte[] bytes=new byte[81920];
        var watch=Stopwatch.StartNew();
        long received=0,last=0;
        while(true)
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(35));
            int n=await source.ReadAsync(bytes,ct);
            if(n==0) break;
            await dest.WriteAsync(bytes.AsMemory(0,n),ct);
            received+=n;
            if(watch.ElapsedMilliseconds-last<300) continue;
            last=watch.ElapsedMilliseconds;
            progress.Report(new($"{received/1048576d:0.0} MB   ·   {received/1048576d/watch.Elapsed.TotalSeconds:0.0} MB/s",
                total>0 ? received*95d/total.Value : 0));
        }
        if(received==0 || total>0 && total!=received) throw new MediaError("文件不完整，请重新下载。");
        return path;
    }

    async Task<string> Download(IProgress<MediaProgress> progress,CancellationToken ct)
    {
        // Pin an album selection to its message, even if the album order changes.
        var target=item.Telegram ? new Uri(item.Page,item.VideoId+"?single") : item.Page;
        var args=engine.Arguments(target);
        // Telegram exposes one MP4 without a declared height. Scale at export.
        string height=request.Limit>0 && !item.Telegram ? $"[height<={request.Limit}]" : "";
        string format=request.Kind==ExportKind.Audio?"ba/b":$"bv*{height}+ba/b{height}/bv{height}";
        args.AddRange(["-f",format,"--continue","--abort-on-unavailable-fragments","--no-simulate","--progress","--newline",
            "--progress-delta","0.35","--progress-template","download:FB|%(progress._percent_str)s|%(progress._speed_str)s|%(progress._eta_str)s",
            "--print","after_move:filepath","-P",work,"-o","source.%(ext)s"]);
        if(item.Index>0 && !item.Telegram) args.AddRange(["--playlist-items",item.Index.ToString()]);
        if(item.VideoId.Length>0) args.AddRange(["--print","after_move:FBID|%(id)s"]);
        args.AddRange(["--",target.AbsoluteUri]);
        string? path=null;
        string? downloadedId=null;
        await MediaEngine.Run(engine.Exe,args,line=>
        {
            if(line.StartsWith("FB|") && line.Split('|') is [_,var percent,var speed,var eta])
            {
                double.TryParse(percent.Trim().TrimEnd('%'),CultureInfo.InvariantCulture,out var value);
                progress.Report(new($"{percent.Trim()}   ·   {speed.Trim()}   ·   剩余 {eta.Trim()}",Math.Clamp(value*.95,0,95)));
            }
            else if(line.StartsWith("FBID|",StringComparison.Ordinal)) downloadedId=line[5..].Trim();
            else if(Path.IsPathFullyQualified(line) && string.Equals(Path.GetDirectoryName(Path.GetFullPath(line)),work,StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(line).StartsWith("source.",StringComparison.Ordinal)) path=line;
        },ct);
        if(item.VideoId.Length>0 && downloadedId!=item.VideoId) throw new MediaError("下载的视频与选择不一致，请重新解析后再试。");
        if(path==null || !File.Exists(path)) throw new MediaError("引擎未生成媒体文件。");
        return path;
    }
}
