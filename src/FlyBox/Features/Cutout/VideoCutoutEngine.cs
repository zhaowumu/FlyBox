using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace FlyBox;

internal enum VideoCutoutFormat { TransparentWebM, GreenScreenMp4, TransparentWebP, TransparentGif }

internal sealed record VideoProbeInfo(int Width, int Height, double Fps, double DurationSeconds);

internal static class VideoCutoutEngine
{
    public static VideoProbeInfo Probe(string ffmpeg, string inputPath)
    {
        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(inputPath);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 FFmpeg。");
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(5000);

        int w = 0, h = 0;
        double fps = 24, duration = 0;

        var durMatch = Regex.Match(stderr, @"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)");
        if (durMatch.Success)
        {
            duration = int.Parse(durMatch.Groups[1].Value) * 3600
                + int.Parse(durMatch.Groups[2].Value) * 60
                + double.Parse(durMatch.Groups[3].Value, CultureInfo.InvariantCulture);
        }

        foreach (var line in stderr.Split('\n'))
        {
            if (!line.Contains("Video:", StringComparison.Ordinal)) continue;
            var resMatch = Regex.Match(line, @",\s*(\d{2,5})x(\d{2,5})(?:\s|,|\[)");
            if (resMatch.Success)
            {
                w = int.Parse(resMatch.Groups[1].Value);
                h = int.Parse(resMatch.Groups[2].Value);
            }
            var fpsMatch = Regex.Match(line, @"(\d+(?:\.\d+)?)\s*fps");
            if (fpsMatch.Success && double.TryParse(fpsMatch.Groups[1].Value, CultureInfo.InvariantCulture, out double parsedFps) && parsedFps > 0)
                fps = parsedFps;
            break;
        }

        if (w <= 0 || h <= 0)
            throw new InvalidOperationException("无法读取该视频的分辨率信息，请确认文件未损坏。");
        return new(w, h, fps, duration);
    }

    public static (string OutputPath, string Provider, int Frames, long ElapsedMs) ProcessVideo(
        CutoutEngine engine,
        CutoutModelSpec model,
        string inputPath,
        string outputPath,
        VideoCutoutFormat format,
        int targetFps,
        int maxHeight,
        IProgress<(double Percent, string Text)>? progress,
        CancellationToken ct)
    {
        string ffmpeg = FFmpegLocator.Find() ?? throw new InvalidOperationException("需要 FFmpeg，请先在偏好设置中一键安装必需组件。");
        var probe = Probe(ffmpeg, inputPath);

        double fps = targetFps > 0 ? Math.Min(targetFps, Math.Max(1, probe.Fps)) : Math.Clamp(probe.Fps, 1, 60);
        if (format is VideoCutoutFormat.TransparentGif or VideoCutoutFormat.TransparentWebP && targetFps <= 0)
            fps = Math.Min(fps, 18);

        int outH = maxHeight > 0 && probe.Height > maxHeight ? maxHeight : probe.Height;
        int outW = (int)Math.Round(probe.Width * (outH / (double)probe.Height));
        outW = Math.Max(16, outW & ~1);
        outH = Math.Max(16, outH & ~1);

        int estFrames = probe.DurationSeconds > 0 ? Math.Max(1, (int)Math.Ceiling(probe.DurationSeconds * fps)) : 0;
        bool isRvm = model.Id == "rvm-mobilenetv3";
        var (session, provider) = engine.GetSession(
            model,
            msg => progress?.Report((0, msg)),
            allowCpuFallback: isRvm || engine.ForceCpu);

        // 1. 启动解码 FFmpeg (raw rgb24 -> stdout)
        var decInfo = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        decInfo.ArgumentList.Add("-nostdin");
        decInfo.ArgumentList.Add("-hide_banner");
        decInfo.ArgumentList.Add("-loglevel");
        decInfo.ArgumentList.Add("error");
        decInfo.ArgumentList.Add("-i");
        decInfo.ArgumentList.Add(inputPath);
        decInfo.ArgumentList.Add("-vf");
        decInfo.ArgumentList.Add($"fps={fps.ToString("0.###", CultureInfo.InvariantCulture)},scale={outW}:{outH}:flags=lanczos");
        decInfo.ArgumentList.Add("-f");
        decInfo.ArgumentList.Add("rawvideo");
        decInfo.ArgumentList.Add("-pix_fmt");
        decInfo.ArgumentList.Add("rgb24");
        decInfo.ArgumentList.Add("pipe:1");

        // 2. 启动编码 FFmpeg (stdin -> output)
        bool greenScreen = format == VideoCutoutFormat.GreenScreenMp4;
        var encInfo = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true
        };
        encInfo.ArgumentList.Add("-nostdin");
        encInfo.ArgumentList.Add("-hide_banner");
        encInfo.ArgumentList.Add("-loglevel");
        encInfo.ArgumentList.Add("error");
        encInfo.ArgumentList.Add("-y");
        encInfo.ArgumentList.Add("-f");
        encInfo.ArgumentList.Add("rawvideo");
        encInfo.ArgumentList.Add("-pix_fmt");
        encInfo.ArgumentList.Add(greenScreen ? "rgb24" : "rgba");
        encInfo.ArgumentList.Add("-s");
        encInfo.ArgumentList.Add($"{outW}x{outH}");
        encInfo.ArgumentList.Add("-r");
        encInfo.ArgumentList.Add(fps.ToString("0.###", CultureInfo.InvariantCulture));
        encInfo.ArgumentList.Add("-threads");
        encInfo.ArgumentList.Add(Math.Clamp(Environment.ProcessorCount / 2, 2, 8).ToString(CultureInfo.InvariantCulture));
        encInfo.ArgumentList.Add("-i");
        encInfo.ArgumentList.Add("pipe:0");

        if (format is VideoCutoutFormat.TransparentWebM or VideoCutoutFormat.GreenScreenMp4)
        {
            encInfo.ArgumentList.Add("-i");
            encInfo.ArgumentList.Add(inputPath);
            encInfo.ArgumentList.Add("-map");
            encInfo.ArgumentList.Add("0:v:0");
            encInfo.ArgumentList.Add("-map");
            encInfo.ArgumentList.Add("1:a:0?");
        }

        switch (format)
        {
            case VideoCutoutFormat.TransparentWebM:
                encInfo.ArgumentList.Add("-c:v"); encInfo.ArgumentList.Add("libvpx-vp9");
                encInfo.ArgumentList.Add("-pix_fmt"); encInfo.ArgumentList.Add("yuva420p");
                encInfo.ArgumentList.Add("-crf"); encInfo.ArgumentList.Add("20");
                encInfo.ArgumentList.Add("-b:v"); encInfo.ArgumentList.Add("0");
                encInfo.ArgumentList.Add("-deadline"); encInfo.ArgumentList.Add("good");
                encInfo.ArgumentList.Add("-cpu-used"); encInfo.ArgumentList.Add("4");
                encInfo.ArgumentList.Add("-auto-alt-ref"); encInfo.ArgumentList.Add("0");
                encInfo.ArgumentList.Add("-c:a"); encInfo.ArgumentList.Add("libopus");
                break;
            case VideoCutoutFormat.GreenScreenMp4:
                encInfo.ArgumentList.Add("-c:v"); encInfo.ArgumentList.Add("libx264");
                encInfo.ArgumentList.Add("-pix_fmt"); encInfo.ArgumentList.Add("yuv420p");
                encInfo.ArgumentList.Add("-preset"); encInfo.ArgumentList.Add("medium");
                encInfo.ArgumentList.Add("-crf"); encInfo.ArgumentList.Add("18");
                encInfo.ArgumentList.Add("-movflags"); encInfo.ArgumentList.Add("+faststart");
                encInfo.ArgumentList.Add("-c:a"); encInfo.ArgumentList.Add("aac");
                break;
            case VideoCutoutFormat.TransparentWebP:
                encInfo.ArgumentList.Add("-c:v"); encInfo.ArgumentList.Add("libwebp_anim");
                encInfo.ArgumentList.Add("-lossless"); encInfo.ArgumentList.Add("0");
                encInfo.ArgumentList.Add("-q:v"); encInfo.ArgumentList.Add("82");
                encInfo.ArgumentList.Add("-loop"); encInfo.ArgumentList.Add("0");
                break;
            case VideoCutoutFormat.TransparentGif:
                encInfo.ArgumentList.Add("-vf");
                encInfo.ArgumentList.Add("split[s0][s1];[s0]palettegen=reserve_transparent=1[p];[s1][p]paletteuse=alpha_threshold=128");
                break;
        }
        encInfo.ArgumentList.Add(outputPath);

        using var dec = Process.Start(decInfo) ?? throw new InvalidOperationException("无法启动视频解码器。");
        using var enc = Process.Start(encInfo) ?? throw new InvalidOperationException("无法启动视频编码器。");
        void StopAll()
        {
            try { if (!dec.HasExited) dec.Kill(true); } catch { }
            try { if (!enc.HasExited) enc.Kill(true); } catch { }
        }
        using var reg = ct.Register(StopAll);

        var decErrTask = dec.StandardError.ReadToEndAsync();
        var encErrTask = enc.StandardError.ReadToEndAsync();

        int inBytesLen = outW * outH * 3;
        byte[] rgbFrame = new byte[inBytesLen];
        byte[] prevRgb = new byte[inBytesLen];
        byte[] prevAlpha = new byte[outW * outH];
        bool hasPrev = false;
        byte[] outFrame = new byte[greenScreen ? inBytesLen : outW * outH * 4];

        // RVM recurrent states
        DenseTensor<float> r1 = new([1, 1, 1, 1]);
        DenseTensor<float> r2 = new([1, 1, 1, 1]);
        DenseTensor<float> r3 = new([1, 1, 1, 1]);
        DenseTensor<float> r4 = new([1, 1, 1, 1]);
        float ratioVal = Math.Clamp(512f / Math.Max(outW, outH), 0.1f, 1.0f);
        var ratioTensor = new DenseTensor<float>([1]);
        ratioTensor[0] = ratioVal;
        var srcTensor = isRvm ? new DenseTensor<float>([1, 3, outH, outW]) : null;

        var watch = Stopwatch.StartNew();
        int frames = 0;
        long lastReport = 0;

        try
        {
            var decStream = dec.StandardOutput.BaseStream;
            var encStream = enc.StandardInput.BaseStream;

            while (ReadExact(decStream, rgbFrame))
            {
                ct.ThrowIfCancellationRequested();
                if (isRvm)
                {
                    FillRgbTensor01(rgbFrame, srcTensor!, outW, outH);
                    var inputs = new List<NamedOnnxValue>
                    {
                        NamedOnnxValue.CreateFromTensor("src", srcTensor!),
                        NamedOnnxValue.CreateFromTensor("r1i", r1),
                        NamedOnnxValue.CreateFromTensor("r2i", r2),
                        NamedOnnxValue.CreateFromTensor("r3i", r3),
                        NamedOnnxValue.CreateFromTensor("r4i", r4),
                        NamedOnnxValue.CreateFromTensor("downsample_ratio", ratioTensor)
                    };
                    IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs;
                    try { outputs = session.Run(inputs); }
                    catch (OnnxRuntimeException) when (provider != "CPU")
                    {
                        (session, provider) = engine.ForceCpuSession(model);
                        outputs = session.Run(inputs);
                    }
                    using (outputs)
                    {
                        var map = outputs.ToDictionary(v => v.Name, v => v.AsTensor<float>());
                        var fgr = map["fgr"];
                        var pha = map["pha"];
                        r1 = CloneTensor(map["r1o"]);
                        r2 = CloneTensor(map["r2o"]);
                        r3 = CloneTensor(map["r3o"]);
                        r4 = CloneTensor(map["r4o"]);
                        ComposeRvmOutput(fgr, pha, outFrame, outW, outH, greenScreen);
                    }
                }
                else
                {
                    using var bmp = RgbBytesToBitmap(rgbFrame, outW, outH);
                    var (cut, usedProvider, _) = engine.RemoveBackground(bmp, model, ct, allowCpuFallback: false);
                    provider = usedProvider;
                    using (cut)
                        BitmapToRawOutput(cut, rgbFrame, prevRgb, prevAlpha, hasPrev, outFrame, outW, outH, greenScreen);
                    Buffer.BlockCopy(rgbFrame, 0, prevRgb, 0, inBytesLen);
                    hasPrev = true;
                }

                try { encStream.Write(outFrame, 0, outFrame.Length); }
                catch (IOException)
                {
                    string err = encErrTask.Wait(2000) ? encErrTask.Result : "";
                    throw new InvalidOperationException("视频编码器中断：" + (string.IsNullOrWhiteSpace(err) ? "管道已关闭" : err.Trim()));
                }
                frames++;
                // 给 Windows 桌面合成器 (DWM) 留出短暂 GPU 时间片，避免视频抠图时鼠标卡顿。
                if (provider != "CPU") Thread.Sleep(12);

                if (watch.ElapsedMilliseconds - lastReport >= 250)
                {
                    lastReport = watch.ElapsedMilliseconds;
                    double speed = frames / Math.Max(0.1, watch.Elapsed.TotalSeconds);
                    double pct = estFrames > 0 ? Math.Clamp(frames * 100.0 / estFrames, 0, 99) : 0;
                    string eta = estFrames > frames && speed > 0.1
                        ? $" · 剩余约 {(estFrames - frames) / speed:0} 秒"
                        : "";
                    progress?.Report((pct, $"正在抠图：第 {frames}{(estFrames > 0 ? $" / {estFrames}" : "")} 帧 · {speed:0.0} FPS{eta}（{provider}）"));
                }
            }

            enc.StandardInput.Close();
            dec.WaitForExit();
            enc.WaitForExit();
            string encErr = encErrTask.GetAwaiter().GetResult();
            string decErr = decErrTask.GetAwaiter().GetResult();
            ct.ThrowIfCancellationRequested();

            if (frames == 0)
                throw new InvalidOperationException("未能从视频中读取到有效画面。" + decErr);
            if (enc.ExitCode != 0 || !File.Exists(outputPath))
                throw new InvalidOperationException("视频封装失败：" + (string.IsNullOrWhiteSpace(encErr) ? "FFmpeg 退出异常" : encErr));

            watch.Stop();
            progress?.Report((100, $"视频抠图完成：共 {frames} 帧，耗时 {watch.Elapsed.TotalSeconds:0.1} 秒（{provider}）。"));
            return (outputPath, provider, frames, watch.ElapsedMilliseconds);
        }
        finally
        {
            StopAll();
        }
    }

    static bool ReadExact(Stream stream, byte[] buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = stream.Read(buffer, offset, buffer.Length - offset);
            if (n == 0) return false;
            offset += n;
        }
        return true;
    }

    static void FillRgbTensor01(byte[] rgb, DenseTensor<float> tensor, int w, int h)
    {
        var span = tensor.Buffer.Span;
        int plane = w * h;
        for (int i = 0; i < plane; i++)
        {
            int j = i * 3;
            span[i] = rgb[j] / 255f;
            span[plane + i] = rgb[j + 1] / 255f;
            span[plane * 2 + i] = rgb[j + 2] / 255f;
        }
    }

    static DenseTensor<float> CloneTensor(Tensor<float> src)
    {
        var dims = src.Dimensions.ToArray();
        var dst = new DenseTensor<float>(dims);
        var span = dst.Buffer.Span;
        int i = 0;
        foreach (var v in src) span[i++] = v;
        return dst;
    }

    static void ComposeRvmOutput(Tensor<float> fgr, Tensor<float> pha, byte[] dst, int w, int h, bool greenScreen)
    {
        int plane = w * h;
        var fSpan = fgr is DenseTensor<float> fd ? fd.Buffer.Span : fgr.ToArray();
        var pSpan = pha is DenseTensor<float> pd ? pd.Buffer.Span : pha.ToArray();

        if (greenScreen)
        {
            for (int i = 0; i < plane; i++)
            {
                float a = Math.Clamp(pSpan[i], 0f, 1f);
                float inv = 1f - a;
                float r = Math.Clamp(fSpan[i], 0f, 1f) * a;
                float g = Math.Clamp(fSpan[plane + i], 0f, 1f) * a + inv; // 绿幕 (0, 255, 0)
                float b = Math.Clamp(fSpan[plane * 2 + i], 0f, 1f) * a;
                int j = i * 3;
                dst[j] = (byte)(r * 255f);
                dst[j + 1] = (byte)(Math.Clamp(g, 0f, 1f) * 255f);
                dst[j + 2] = (byte)(b * 255f);
            }
        }
        else
        {
            for (int i = 0; i < plane; i++)
            {
                int j = i * 4;
                dst[j] = (byte)(Math.Clamp(fSpan[i], 0f, 1f) * 255f);
                dst[j + 1] = (byte)(Math.Clamp(fSpan[plane + i], 0f, 1f) * 255f);
                dst[j + 2] = (byte)(Math.Clamp(fSpan[plane * 2 + i], 0f, 1f) * 255f);
                dst[j + 3] = (byte)(Math.Clamp(pSpan[i], 0f, 1f) * 255f);
            }
        }
    }

    static Bitmap RgbBytesToBitmap(byte[] rgb, int w, int h)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        byte[] bgra = new byte[Math.Abs(data.Stride) * h];
        int stride = data.Stride;
        for (int y = 0; y < h; y++)
        {
            int dstRow = y * stride;
            int srcRow = y * w * 3;
            for (int x = 0; x < w; x++)
            {
                int si = srcRow + x * 3;
                int di = dstRow + x * 4;
                bgra[di] = rgb[si + 2];
                bgra[di + 1] = rgb[si + 1];
                bgra[di + 2] = rgb[si];
                bgra[di + 3] = 255;
            }
        }
        Marshal.Copy(bgra, 0, data.Scan0, bgra.Length);
        bmp.UnlockBits(data);
        return bmp;
    }

    static void BitmapToRawOutput(Bitmap bmp, byte[] curRgb, byte[] prevRgb, byte[] prevAlpha, bool hasPrev,
        byte[] dst, int w, int h, bool greenScreen)
    {
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        byte[] bgra = new byte[Math.Abs(data.Stride) * h];
        Marshal.Copy(data.Scan0, bgra, 0, bgra.Length);
        int stride = data.Stride;
        bmp.UnlockBits(data);

        for (int y = 0; y < h; y++)
        {
            int srcRow = y * stride;
            int pixRow = y * w;
            for (int x = 0; x < w; x++)
            {
                int si = srcRow + x * 4;
                int pi = pixRow + x;
                int rgbIdx = pi * 3;
                byte rawA = bgra[si + 3];

                // 运动自适应时序平滑：静止或微动区域混合上一帧 Alpha，减轻逐帧边缘闪烁。
                if (hasPrev)
                {
                    int diff = Math.Abs(curRgb[rgbIdx] - prevRgb[rgbIdx])
                        + Math.Abs(curRgb[rgbIdx + 1] - prevRgb[rgbIdx + 1])
                        + Math.Abs(curRgb[rgbIdx + 2] - prevRgb[rgbIdx + 2]);
                    if (diff < 36)
                        rawA = (byte)((rawA * 7 + prevAlpha[pi] * 3) / 10);
                }
                prevAlpha[pi] = rawA;

                if (greenScreen)
                {
                    float a = rawA / 255f;
                    float inv = 1f - a;
                    dst[rgbIdx] = (byte)(bgra[si + 2] * a);
                    dst[rgbIdx + 1] = (byte)Math.Clamp(bgra[si + 1] * a + 255f * inv, 0f, 255f);
                    dst[rgbIdx + 2] = (byte)(bgra[si] * a);
                }
                else
                {
                    int di = pi * 4;
                    dst[di] = bgra[si + 2];
                    dst[di + 1] = bgra[si + 1];
                    dst[di + 2] = bgra[si];
                    dst[di + 3] = rawA;
                }
            }
        }
    }
}
