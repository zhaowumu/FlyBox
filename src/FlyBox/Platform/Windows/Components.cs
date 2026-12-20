using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FlyBox;

internal sealed record ComponentStatus(bool HasYtDlp, bool HasFFmpeg, string? YtDlpVersion, string? FFmpegPath)
{
    public bool Ready => HasYtDlp && HasFFmpeg;
    public string[] Missing
    {
        get
        {
            List<string> list = [];
            if (!HasYtDlp) list.Add("yt-dlp");
            if (!HasFFmpeg) list.Add("FFmpeg");
            return [.. list];
        }
    }
    public string MissingText => Missing.Length == 0 ? "已全部就绪" : "缺少 " + string.Join("、", Missing);
}

internal static class Components
{
    static readonly SemaphoreSlim gate = new(1, 1);
    static int installing;
    public static bool Installing => Volatile.Read(ref installing) > 0;

    public static ComponentStatus Check(MediaEngine engine)
    {
        bool hasYtDlp = engine.Ready;
        string? version = null;
        if (hasYtDlp)
        {
            try { version = FileVersionInfo.GetVersionInfo(engine.Exe).FileVersion ?? "已安装"; }
            catch { version = "已安装"; }
        }
        string? ffmpeg = null;
        try { ffmpeg = engine.FFmpeg; }
        catch { ffmpeg = null; }
        return new(hasYtDlp, ffmpeg != null, version, ffmpeg);
    }

    public static ComponentStatus Check(string root, MediaOptions options)
        => Check(new MediaEngine(root, options));

    public static async Task<(bool Ok, string Message)> InstallFFmpeg(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        Interlocked.Increment(ref installing);
        try
        {
            return await InstallFFmpegCore(ct);
        }
        finally
        {
            Interlocked.Decrement(ref installing);
            gate.Release();
        }
    }

    public static async Task<(bool Ok, string Message)> InstallMissing(
        MediaEngine engine, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var initial = Check(engine);
        if (initial.Ready) return (true, "必需组件已全部就绪。");

        await gate.WaitAsync(ct);
        Interlocked.Increment(ref installing);
        try
        {
            List<string> errors = [];
            if (!engine.Ready)
            {
                progress?.Report("正在下载并校验 yt-dlp 稳定版…");
                try { await engine.Update(false, ct); }
                catch (Exception ex) { errors.Add("yt-dlp：" + MediaEngine.Describe(ex)); }
            }
            if (FFmpegLocator.Find() == null)
            {
                progress?.Report("正在通过 WinGet 安装 FFmpeg（请留意弹出窗口）…");
                var (ok, msg) = await InstallFFmpegCore(ct);
                if (!ok) errors.Add("FFmpeg：" + msg);
            }
            var after = Check(engine);
            if (after.Ready) return (true, "必需组件已全部安装就绪。");
            return (false, errors.Count > 0 ? string.Join(" ", errors) : $"仍{after.MissingText}，请重试或手动安装。");
        }
        finally
        {
            Interlocked.Decrement(ref installing);
            gate.Release();
        }
    }

    static async Task<(bool Ok, string Message)> InstallFFmpegCore(CancellationToken ct)
    {
        if (FFmpegLocator.Find() != null) return (true, "FFmpeg 已就绪。");
        try
        {
            using var install = Process.Start(new ProcessStartInfo(
                VergeClient.Winget,
                "install --id Gyan.FFmpeg --exact --source winget --accept-package-agreements --accept-source-agreements")
            { UseShellExecute = true });
            if (install == null)
                return (false, "无法启动 WinGet。可手动将支持 gfxcapture 的 ffmpeg.exe 放置在 FlyBox.exe 旁。");
            await install.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return (false, "WinGet 不可用。可手动将支持 gfxcapture 的 ffmpeg.exe 放置在 FlyBox.exe 旁。");
        }
        if (FFmpegLocator.Find() != null) return (true, "FFmpeg 已安装并就绪。");
        return (false, "未检测到已安装的 FFmpeg，请确认安装完成，或将 ffmpeg.exe 放置在 FlyBox.exe 旁。");
    }
}
