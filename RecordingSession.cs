using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace FlyBox;

internal sealed class RecordingSession : IDisposable
{
    readonly RecordingOptions options;
    readonly RecordingSource source;
    readonly string work;
    readonly string ffmpeg;
    readonly bool syntheticAudio;
    readonly List<string> clips = [];
    readonly List<RecordingAudio> audio = [];
    readonly Stopwatch elapsed = new();
    Process? engine;
    SafeFileHandle? job;
    string? current;
    public string Encoder { get; private set; } = "";
    public bool Replay { get; }
    public TimeSpan Elapsed => elapsed.Elapsed;
    public bool Paused => engine == null;
    public bool Exited => engine?.HasExited == true;
    public string? AudioFailure => audio.Select(a=>a.Failure).FirstOrDefault(m=>m!=null);
    public string? Error { get; private set; }
    public long CacheSize => Directory.Exists(work) ? new DirectoryInfo(work).EnumerateFiles("ring*.mkv").Sum(f=>f.Length) : 0;
    public long EncoderMemory => engine is { HasExited:false } p ? p.WorkingSet64 : 0;
    public TimeSpan Cpu => engine is { HasExited:false } p ? p.TotalProcessorTime : default;

    public static string? FindFFmpeg()
    {
        string? Check(string? file) => file!=null && Path.IsPathFullyQualified(file) &&
            !file.StartsWith(@"\\") && File.Exists(file) ? file : null;
        var local = Check(Path.Combine(AppContext.BaseDirectory,"ffmpeg.exe"));
        if (local!=null) return local;
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH")??"").Split(';'))
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            var match = Check(Path.Combine(folder.Trim().Trim('"'),"ffmpeg.exe"));
            if (match!=null) return match;
        }
        var packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft","WinGet","Packages");
        if (Directory.Exists(packages))
            foreach (var folder in Directory.EnumerateDirectories(packages,"Gyan.FFmpeg_*"))
                foreach (var sub in Directory.EnumerateDirectories(folder,"ffmpeg-*").OrderDescending())
                    if (Check(Path.Combine(sub,"bin","ffmpeg.exe")) is string match) return match;
        return null;
    }

    public RecordingSession(RecordingOptions settings, RecordingSource target, string root, bool replay, bool testAudio=false)
    {
        options=settings;
        source=target;
        Replay=replay;
        syntheticAudio=testAudio;
        ffmpeg=FindFFmpeg() ?? throw new InvalidOperationException("未找到 FFmpeg，请先安装完整版本。");
        work=Path.Combine(root,"Recorder",Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(options.Output);
        Directory.CreateDirectory(work);
    }

    // An unexpected exit of the UI must never leave a screen recorder running.
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern SafeFileHandle CreateJobObject(nint security,string? name);
    [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(SafeFileHandle job,int kind,byte[] info,int length);
    [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(SafeFileHandle job,SafeProcessHandle process);
    static SafeFileHandle Bind(Process process)
    {
        var handle = CreateJobObject(0,null);
        byte[] info = new byte[IntPtr.Size==8 ? 144 : 112];
        BitConverter.TryWriteBytes(info.AsSpan(16),0x2000); // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if (!handle.IsInvalid && SetInformationJobObject(handle,9,info,info.Length) &&
            AssignProcessToJobObject(handle,process.SafeHandle)) return handle;
        handle.Dispose();
        if (!process.HasExited) process.Kill();
        throw new InvalidOperationException("无法绑定录屏进程，已取消录制。");
    }

    Process Launch(IEnumerable<string> args)
    {
        var start = new ProcessStartInfo(ffmpeg) { UseShellExecute=false, CreateNoWindow=true,
            RedirectStandardError=true, RedirectStandardOutput=true, RedirectStandardInput=true, WorkingDirectory=work };
        start.Environment.Remove("FFREPORT");
        foreach (string arg in new[]{"-hide_banner","-loglevel","error","-nostats","-y"}.Concat(args)) start.ArgumentList.Add(arg);
        return Process.Start(start) ?? throw new InvalidOperationException("无法启动 FFmpeg。");
    }

    List<string> Command(string codec,string output)
    {
        var args = new List<string> { "-progress","pipe:1","-stats_period","0.2" };
        foreach (var input in audio) input.AddInput(args);
        string graph=source.Filter(options,codec);
        if (audio.Count==2) graph+=";[0:a][1:a]amix=inputs=2:duration=longest:dropout_transition=0[a]";
        args.AddRange(["-filter_complex",graph,"-map","[v]"]);
        if (audio.Count>0) args.AddRange(["-map",audio.Count==2?"[a]":"0:a","-ar","48000","-ac","2","-c:a","aac","-b:a","160k","-shortest"]);
        int fps=options.Fps;
        var size=source.OutputSize(options.Limit);
        int kbps=Math.Clamp((int)(size.Width*(double)size.Height*fps/10000),1200,45000);
        args.AddRange(["-r",fps.ToString(),"-fps_mode","cfr","-c:v",codec,"-g",(fps*2).ToString(),
            "-bf","0","-b:v",$"{kbps}k","-maxrate",$"{kbps*3/2}k","-bufsize",$"{kbps*2}k"]);
        if (codec=="h264_nvenc") args.AddRange(["-preset","p2","-tune","ll"]);
        if (codec=="libx264") args.AddRange(["-preset","veryfast","-tune","zerolatency","-pix_fmt","yuv420p"]);
        if (Replay)
        {
            int count=options.ReplaySeconds/2;
            args.AddRange(["-force_key_frames","expr:gte(t,n_forced*2)","-f","segment","-segment_time","2",
                "-segment_wrap",(count+3).ToString(),"-reset_timestamps","1","-segment_list","recent.csv",
                "-segment_list_type","csv","-segment_list_size",count.ToString()]);
        }
        args.Add(output);
        return args;
    }

    public async Task Start()
    {
        if (engine != null) return;
        string[] choices=Encoder!="" ? [Encoder] : options.Software ? ["libx264"] :
            Replay ? ["h264_nvenc","h264_qsv","h264_amf"] :
            ["h264_nvenc","h264_qsv","h264_amf","libx264"];
        foreach (var codec in choices)
        {
            if (!source.Available) throw new InvalidOperationException("目标已关闭、最小化或显示器已断开，请重新选择。");
            current=Replay?"ring%03d.mkv":$"part{clips.Count:D5}.mkv";
            try
            {
                if (options.Audio is 1 or 3) audio.Add(new(false,syntheticAudio));
                if (options.Audio is 2 or 3) audio.Add(new(true,syntheticAudio));
                Error=null;
                var ready=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var p=engine=Launch(Command(codec,current));
                job=Bind(p);
                p.ErrorDataReceived+=(_,e)=> { if (!string.IsNullOrWhiteSpace(e.Data)) Error=e.Data; };
                p.OutputDataReceived+=(_,e)=>
                {
                    if (e.Data?.StartsWith("frame=")==true && int.TryParse(e.Data.AsSpan(6),out int n) && n>0)
                        ready.TrySetResult(true);
                };
                p.BeginErrorReadLine();
                p.BeginOutputReadLine();
                foreach (var input in audio) input.Start();
                var done=p.WaitForExitAsync();
                await Task.WhenAny(ready.Task,done,Task.Delay(5500));
                if (AudioFailure is string failure) throw new InvalidOperationException(failure);
                if (ready.Task.IsCompleted && !p.HasExited)
                {
                    Encoder=codec;
                    elapsed.Start();
                    return;
                }
                if (!p.HasExited) throw new InvalidOperationException("等待首帧超时，请确认窗口可见、音频设备可用。");
                await done;
                if (!Replay) File.Delete(Path.Combine(work,current));
            }
            catch { Release(); throw; }
            Release();
        }
        if (Replay && !options.Software)
            throw new InvalidOperationException("硬件回放启动失败。为避免持续占用 CPU，未自动切换到软件编码。可降低画质并手动勾选软件编码。");
        throw new InvalidOperationException("无法开始录屏。请确认 FFmpeg 支持 gfxcapture、目标窗口可见且未限制捕获。");
    }

    void Release()
    {
        elapsed.Stop();
        job?.Dispose();
        job=null;
        engine?.Dispose();
        engine=null;
        foreach (var item in audio) item.Dispose();
        audio.Clear();
    }
    public async Task Pause()
    {
        if (engine is not { } p) return;
        elapsed.Stop();
        try
        {
            if (!p.HasExited)
            {
                try { await p.StandardInput.WriteLineAsync("q"); await p.StandardInput.FlushAsync(); }
                catch (IOException) { }
                await Task.WhenAny(p.WaitForExitAsync(),Task.Delay(4500));
                if (!p.HasExited) p.Kill();
            }
            await p.WaitForExitAsync();
            if (!Replay && current!=null && new FileInfo(Path.Combine(work,current)) is { Exists:true, Length:>500 })
                clips.Add(current);
        }
        finally { Release(); }
    }

    async Task<string> Export(string[] names,bool gif)
    {
        if (names.Length==0) throw new InvalidOperationException("还没有可保存的视频片段。");
        string tag=Guid.NewGuid().ToString("N")[..8];
        string list=Path.Combine(work,tag+".txt");
        string extension=gif?".gif":".mp4";
        string destination=Path.Combine(options.Output,$"FlyBox-{(Replay?"Replay-":"")}{DateTime.Now:yyyyMMdd-HHmmss}-{tag}{extension}");
        string partial=Path.Combine(options.Output,".FlyBox-"+tag+".tmp"+extension);
        try
        {
            File.WriteAllLines(list,names.Select(file=>$"file '{file}'"));
            List<string> args=["-f","concat","-safe","1","-i",list];
            if (gif) args.AddRange(["-an","-vf","fps=12,scale='min(960,iw)':-2:flags=lanczos,split[a][b];[a]palettegen=stats_mode=single[p];[b][p]paletteuse=new=1"]);
            else
            {
                // Matroska rounds timestamps to milliseconds. Rebuild the CFR timeline on
                // the MP4 track clock (no B frames), without recompressing the recording.
                int fps=options.Fps;
                args.AddRange(["-map","0:v:0","-map","0:a?","-c","copy","-movflags","+faststart",
                    "-video_track_timescale",(fps*1000).ToString(),
                    "-bsf:v",$"setts=ts=N/({fps}*TB_OUT):duration=1/({fps}*TB_OUT)"]);
                if (options.Audio!=0) args.AddRange(["-bsf:a","setts=ts=N*1024/(48000*TB_OUT):duration=1024/(48000*TB_OUT)","-shortest"]);
            }
            args.Add(partial);
            using var convert=Launch(args);
            using var guard=Bind(convert);
            var errors=convert.StandardError.ReadToEndAsync();
            await convert.WaitForExitAsync();
            Error=await errors;
            if (convert.ExitCode!=0 || new FileInfo(partial) is not {Exists:true, Length:>100})
                throw new InvalidOperationException("导出失败，请检查存储空间和文件夹权限。");
            File.Move(partial,destination);
            return destination;
        }
        finally { File.Delete(list); if(File.Exists(partial)) File.Delete(partial); }
    }

    public async Task<string> SaveReplay()
    {
        if (!Replay || engine==null) throw new InvalidOperationException("即时回放未开启。");
        string list=Path.Combine(work,"recent.csv");
        string[] names=[];
        for (int attempt=0;attempt<12 && names.Length==0;attempt++)
        {
            try
            {
                names=File.ReadAllLines(list).Select(l=>l.Split(',')[0].Trim('"'))
                    .Where(n=>System.Text.RegularExpressions.Regex.IsMatch(n,@"^ring\d{3}\.mkv$")).ToArray();
            }
            catch (IOException) { }
            if (names.Length==0) await Task.Delay(200);
        }
        if (names.Length==0) throw new InvalidOperationException("正在积累回放，请稍等两秒后再保存。");
        List<string> copies=[];
        try
        {
            await Task.Run(()=>
            {
                foreach (string file in names)
                {
                    string copy=$"save{copies.Count:D3}.mkv";
                    File.Copy(Path.Combine(work,file),Path.Combine(work,copy),true);
                    copies.Add(copy);
                }
            });
            return await Export(copies.ToArray(),false);
        }
        finally { foreach (var copy in copies) File.Delete(Path.Combine(work,copy)); }
    }

    public async Task<string?> Finish()
    {
        await Pause();
        if (Replay) return null;
        string result=await Export(clips.ToArray(),options.Gif);
        clips.Clear();
        return result;
    }
    public void Dispose()
    {
        Release();
        if (clips.Count>0) return; // Keep recoverable fragments after an export failure.
        try
        {
            foreach (var path in Directory.EnumerateFiles(work)) File.Delete(path);
            Directory.Delete(work);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
