using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FlyBox;

internal enum SpriteAlignMode
{
    BottomCenterPerFrame, // 逐帧脚底居中（消除 AI 视频左右/上下漂移，适合跑/走/待机）
    PreserveMotionUnion,  // 保持相对位移（统一并集裁切框，适合跳跃/攻击等有高低位移的动作）
    CenterPerFrame        // 逐帧画布中心对齐
}

internal sealed class SpriteFrame : IDisposable
{
    public int Index { get; init; }
    public Bitmap RawBitmap { get; init; } = null!;
    public Bitmap? OriginalBitmap { get; init; }
    public bool Enabled { get; set; } = true;
    public Rectangle ContentBounds { get; set; }

    public void Dispose()
    {
        RawBitmap.Dispose();
        OriginalBitmap?.Dispose();
    }
}

internal sealed class VideoPreviewFrame : IDisposable
{
    public int Index { get; init; }
    public double TimeSeconds { get; init; }
    public Bitmap Bitmap { get; init; } = null!;
    public void Dispose() => Bitmap.Dispose();
}

internal sealed class VideoPreviewSession : IDisposable
{
    public string Path { get; init; } = "";
    public VideoProbeInfo Probe { get; init; } = null!;
    public double PreviewFps { get; init; }
    public List<VideoPreviewFrame> Frames { get; } = [];
    public void Dispose()
    {
        foreach (var f in Frames) f.Dispose();
        Frames.Clear();
    }
}

internal sealed record SpriteProcessOptions(
    int FixedWidth,  // 0 = 自动按内容比例紧裁
    int FixedHeight, // 0 = 自动按内容比例紧裁
    int MaxEdge,     // 自动紧裁时的最大单边像素上限（0 = 不缩放）
    SpriteAlignMode AlignMode,
    int Padding,
    byte AlphaThreshold,
    bool Defringe,
    int Columns,
    string AnimKey,
    string ActionLabel,
    bool Loop,
    int PlaybackFps,
    PointF? CustomFootNormalized = null,
    int ErodePixels = 0);

internal sealed record SpriteLayoutMetrics(
    int FrameWidth,
    int FrameHeight,
    Rectangle UnionBounds,
    int MaxContentWidth,
    int MaxContentHeight,
    double Scale);

internal sealed record PhaserExportResult(
    string SheetPath,
    string JsonPath,
    int FrameCount,
    int FrameWidth,
    int FrameHeight,
    int Columns,
    int Rows);

internal sealed record DollGameExportResult(
    string SheetPath,
    string JsonPath,
    string ActionKey,
    int FrameCount,
    int FrameWidth,
    int FrameHeight,
    int SheetWidth,
    int SheetHeight,
    int Columns,
    int Rows);

internal static class SpriteSheetEngine
{
    public static VideoPreviewSession DecodeVideoPreview(
        string videoPath,
        IProgress<(double Percent, string Text)>? progress,
        CancellationToken ct)
    {
        string ffmpeg = FFmpegLocator.Find() ?? throw new InvalidOperationException("需要 FFmpeg，请先在偏好设置中一键安装必需组件。");
        var probe = VideoCutoutEngine.Probe(ffmpeg, videoPath);

        double srcFps = Math.Clamp(probe.Fps, 1, 60);
        double duration = probe.DurationSeconds > 0 ? probe.DurationSeconds : 10;
        // 保证预览解码极快且内存可控：最多约 300 帧、高度 ≤ 420p
        double previewFps = duration * srcFps > 300 ? Math.Max(4, 300.0 / duration) : srcFps;
        int outH = Math.Min(420, probe.Height);
        int outW = (int)Math.Round(probe.Width * (outH / (double)probe.Height));
        outW = Math.Max(16, outW & ~1);
        outH = Math.Max(16, outH & ~1);
        int estFrames = Math.Max(1, (int)Math.Ceiling(duration * previewFps));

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
        decInfo.ArgumentList.Add(videoPath);
        decInfo.ArgumentList.Add("-vf");
        decInfo.ArgumentList.Add($"fps={previewFps.ToString("0.###", CultureInfo.InvariantCulture)},scale={outW}:{outH}:flags=fast_bilinear");
        decInfo.ArgumentList.Add("-f");
        decInfo.ArgumentList.Add("rawvideo");
        decInfo.ArgumentList.Add("-pix_fmt");
        decInfo.ArgumentList.Add("rgb24");
        decInfo.ArgumentList.Add("pipe:1");

        using var dec = Process.Start(decInfo) ?? throw new InvalidOperationException("无法启动 FFmpeg 解码器。");
        using var reg = ct.Register(() => { try { if (!dec.HasExited) dec.Kill(true); } catch { } });
        var errTask = dec.StandardError.ReadToEndAsync();

        var session = new VideoPreviewSession
        {
            Path = videoPath,
            Probe = probe,
            PreviewFps = previewFps
        };

        byte[] buf = new byte[outW * outH * 3];
        var watch = Stopwatch.StartNew();
        long lastReport = 0;

        try
        {
            var stream = dec.StandardOutput.BaseStream;
            int idx = 0;
            while (ReadExact(stream, buf))
            {
                ct.ThrowIfCancellationRequested();
                session.Frames.Add(new VideoPreviewFrame
                {
                    Index = idx,
                    TimeSeconds = idx / previewFps,
                    Bitmap = RgbBytesToBitmap(buf, outW, outH)
                });
                idx++;
                if (watch.ElapsedMilliseconds - lastReport >= 120)
                {
                    lastReport = watch.ElapsedMilliseconds;
                    double pct = Math.Clamp(idx * 100.0 / estFrames, 1, 99);
                    progress?.Report((pct, $"正在载入原视频预览：{idx} / {estFrames} 帧…"));
                }
            }
            dec.WaitForExit();
            string err = errTask.GetAwaiter().GetResult();
            ct.ThrowIfCancellationRequested();
            if (session.Frames.Count == 0)
                throw new InvalidOperationException("无法解码视频预览帧。" + err);
            progress?.Report((100, $"原视频已载入（{session.Frames.Count} 帧预览，{probe.Width}×{probe.Height} · {probe.Fps:0.#} FPS）。"));
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    public static List<SpriteFrame> ExtractFromVideo(
        CutoutEngine engine,
        CutoutModelSpec model,
        string videoPath,
        double targetFps,
        double startSec,
        double endSec,
        bool skipCutout,
        int maxHeight,
        RectangleF? normalizedRoi,
        IProgress<(double Percent, string Text)>? progress,
        CancellationToken ct)
    {
        string ffmpeg = FFmpegLocator.Find() ?? throw new InvalidOperationException("需要 FFmpeg，请先在偏好设置中一键安装必需组件。");
        var probe = VideoCutoutEngine.Probe(ffmpeg, videoPath);

        double fps = targetFps > 0 ? Math.Min(targetFps, Math.Max(1, probe.Fps)) : Math.Clamp(probe.Fps, 1, 30);

        int cropX = 0, cropY = 0, cropW = probe.Width, cropH = probe.Height;
        bool hasRoi = normalizedRoi is { Width: >= 0.02f, Height: >= 0.02f };
        if (hasRoi)
        {
            var r = normalizedRoi!.Value;
            cropX = Math.Clamp((int)Math.Round(r.X * probe.Width), 0, probe.Width - 16) & ~1;
            cropY = Math.Clamp((int)Math.Round(r.Y * probe.Height), 0, probe.Height - 16) & ~1;
            cropW = Math.Clamp((int)Math.Round(r.Width * probe.Width), 16, probe.Width - cropX) & ~1;
            cropH = Math.Clamp((int)Math.Round(r.Height * probe.Height), 16, probe.Height - cropY) & ~1;
        }

        int outH = maxHeight > 0 && cropH > maxHeight ? maxHeight : cropH;
        int outW = (int)Math.Round(cropW * (outH / (double)cropH));
        outW = Math.Max(16, outW & ~1);
        outH = Math.Max(16, outH & ~1);

        double clipStart = Math.Max(0, startSec);
        double clipEnd = endSec > clipStart ? Math.Min(endSec, probe.DurationSeconds > 0 ? probe.DurationSeconds : endSec) : probe.DurationSeconds;
        double clipDur = clipEnd > clipStart ? clipEnd - clipStart : probe.DurationSeconds;
        int estFrames = clipDur > 0 ? Math.Max(1, (int)Math.Ceiling(clipDur * fps)) : 0;

        if (!skipCutout)
        {
            bool isRvm = model.Id == "rvm-mobilenetv3";
            engine.GetSession(model, msg => progress?.Report((0, msg)), allowCpuFallback: isRvm || engine.ForceCpu);
        }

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
        if (clipStart > 0.001)
        {
            decInfo.ArgumentList.Add("-ss");
            decInfo.ArgumentList.Add(clipStart.ToString("0.###", CultureInfo.InvariantCulture));
        }
        decInfo.ArgumentList.Add("-i");
        decInfo.ArgumentList.Add(videoPath);
        if (endSec > clipStart + 0.01)
        {
            decInfo.ArgumentList.Add("-t");
            decInfo.ArgumentList.Add((endSec - clipStart).ToString("0.###", CultureInfo.InvariantCulture));
        }
        string vf = hasRoi
            ? $"fps={fps.ToString("0.###", CultureInfo.InvariantCulture)},crop={cropW}:{cropH}:{cropX}:{cropY},scale={outW}:{outH}:flags=lanczos"
            : $"fps={fps.ToString("0.###", CultureInfo.InvariantCulture)},scale={outW}:{outH}:flags=lanczos";
        decInfo.ArgumentList.Add("-vf");
        decInfo.ArgumentList.Add(vf);
        decInfo.ArgumentList.Add("-f");
        decInfo.ArgumentList.Add("rawvideo");
        decInfo.ArgumentList.Add("-pix_fmt");
        decInfo.ArgumentList.Add(skipCutout ? "rgba" : "rgb24");
        decInfo.ArgumentList.Add("pipe:1");

        using var dec = Process.Start(decInfo) ?? throw new InvalidOperationException("无法启动 FFmpeg 解码器。");
        using var reg = ct.Register(() => { try { if (!dec.HasExited) dec.Kill(true); } catch { } });
        var errTask = dec.StandardError.ReadToEndAsync();

        int strideBytes = outW * outH * (skipCutout ? 4 : 3);
        byte[] rawBuf = new byte[strideBytes];
        var frames = new List<SpriteFrame>();
        var watch = Stopwatch.StartNew();
        long lastReport = 0;

        try
        {
            var stream = dec.StandardOutput.BaseStream;
            int idx = 0;
            while (ReadExact(stream, rawBuf))
            {
                ct.ThrowIfCancellationRequested();
                Bitmap frameBmp;
                Bitmap origBmp;
                string provider = "源透明";
                if (skipCutout)
                {
                    frameBmp = RgbaBytesToBitmap(rawBuf, outW, outH);
                    origBmp = new Bitmap(frameBmp);
                }
                else
                {
                    origBmp = RgbBytesToBitmap(rawBuf, outW, outH);
                    var (cut, usedProvider, _) = engine.RemoveBackground(origBmp, model, ct, allowCpuFallback: engine.ForceCpu);
                    frameBmp = cut;
                    provider = usedProvider;
                    if (provider != "CPU") Thread.Sleep(4);
                }

                var bounds = ComputeContentBounds(frameBmp, 12);
                frames.Add(new SpriteFrame
                {
                    Index = idx++,
                    RawBitmap = frameBmp,
                    OriginalBitmap = origBmp,
                    Enabled = true,
                    ContentBounds = bounds
                });

                if (watch.ElapsedMilliseconds - lastReport >= 150)
                {
                    lastReport = watch.ElapsedMilliseconds;
                    double speed = frames.Count / Math.Max(0.1, watch.Elapsed.TotalSeconds);
                    double pct = estFrames > 0 ? Math.Clamp(frames.Count * 100.0 / estFrames, 1, 99) : 0;
                    progress?.Report((pct, $"正在抠图选中区间：第 {frames.Count}{(estFrames > 0 ? $" / {estFrames}" : "")} 帧 · {speed:0.0} FPS（{provider}）"));
                }
            }

            dec.WaitForExit();
            string err = errTask.GetAwaiter().GetResult();
            ct.ThrowIfCancellationRequested();
            if (frames.Count == 0)
                throw new InvalidOperationException("未能从选中区间提取到有效帧。" + err);

            progress?.Report((100, $"抠图完成：共 {frames.Count} 帧，耗时 {watch.Elapsed.TotalSeconds:0.1} 秒。"));
            return frames;
        }
        catch
        {
            foreach (var f in frames) f.Dispose();
            throw;
        }
    }

    public static List<SpriteFrame> LoadFromPngFiles(
        string[] files,
        CutoutEngine? engine,
        CutoutModelSpec? model,
        bool skipCutout,
        IProgress<(double Percent, string Text)>? progress,
        CancellationToken ct)
    {
        var sorted = files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();
        var frames = new List<SpriteFrame>(sorted.Length);
        try
        {
            for (int i = 0; i < sorted.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                using var fs = File.OpenRead(sorted[i]);
                using var loaded = new Bitmap(fs);
                Bitmap bmp;
                Bitmap origBmp = new Bitmap(loaded.Width, loaded.Height, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(origBmp))
                    g.DrawImage(loaded, 0, 0, loaded.Width, loaded.Height);
                if (skipCutout || engine == null || model == null)
                {
                    bmp = new Bitmap(origBmp);
                }
                else
                {
                    var (cut, _, _) = engine.RemoveBackground(origBmp, model, ct, allowCpuFallback: engine.ForceCpu);
                    bmp = cut;
                }
                frames.Add(new SpriteFrame
                {
                    Index = i,
                    RawBitmap = bmp,
                    OriginalBitmap = origBmp,
                    Enabled = true,
                    ContentBounds = ComputeContentBounds(bmp, 12)
                });
                progress?.Report(((i + 1) * 100.0 / sorted.Length, $"正在载入图片序列：{i + 1} / {sorted.Length}"));
            }
            return frames;
        }
        catch
        {
            foreach (var f in frames) f.Dispose();
            throw;
        }
    }

    public static Rectangle ComputeContentBounds(Bitmap bmp, byte alphaThreshold)
    {
        int w = bmp.Width, h = bmp.Height;
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride;
            byte[] buf = new byte[Math.Abs(stride) * h];
            Marshal.Copy(data.Scan0, buf, 0, buf.Length);

            int minX = w, minY = h, maxX = -1, maxY = -1;
            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                for (int x = 0; x < w; x++)
                {
                    if (buf[row + x * 4 + 3] > alphaThreshold)
                    {
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }
            if (maxX < minX || maxY < minY)
                return new Rectangle(0, 0, w, h);
            return Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    public static SpriteLayoutMetrics ComputeMetrics(IReadOnlyList<SpriteFrame> frames, SpriteProcessOptions opt)
    {
        var active = frames.Where(f => f.Enabled).ToList();
        if (active.Count == 0) active = frames.ToList();
        if (active.Count == 0)
            return new(256, 256, new Rectangle(0, 0, 256, 256), 256, 256, 1.0);

        int uMinX = int.MaxValue, uMinY = int.MaxValue, uMaxX = 0, uMaxY = 0;
        int maxCW = 1, maxCH = 1;

        foreach (var f in active)
        {
            var b = f.ContentBounds;
            if (b.Width <= 0 || b.Height <= 0) b = new Rectangle(0, 0, f.RawBitmap.Width, f.RawBitmap.Height);
            if (b.Left < uMinX) uMinX = b.Left;
            if (b.Top < uMinY) uMinY = b.Top;
            if (b.Right > uMaxX) uMaxX = b.Right;
            if (b.Bottom > uMaxY) uMaxY = b.Bottom;
            if (b.Width > maxCW) maxCW = b.Width;
            if (b.Height > maxCH) maxCH = b.Height;
        }

        var union = Rectangle.FromLTRB(uMinX, uMinY, Math.Max(uMinX + 1, uMaxX), Math.Max(uMinY + 1, uMaxY));
        int pad2 = Math.Max(0, opt.Padding) * 2;
        int baseW = opt.AlignMode == SpriteAlignMode.PreserveMotionUnion ? union.Width : maxCW;
        int baseH = opt.AlignMode == SpriteAlignMode.PreserveMotionUnion ? union.Height : maxCH;

        int fw, fh;
        double scale = 1.0;
        if (opt.FixedWidth > 0 && opt.FixedHeight > 0)
        {
            fw = MakeEven(opt.FixedWidth);
            fh = MakeEven(opt.FixedHeight);
            int availW = Math.Max(1, fw - pad2);
            int availH = Math.Max(1, fh - pad2);
            scale = Math.Min(availW / (double)Math.Max(1, baseW), availH / (double)Math.Max(1, baseH));
        }
        else
        {
            int rawW = baseW + pad2;
            int rawH = baseH + pad2;
            if (opt.MaxEdge > 0 && Math.Max(rawW, rawH) > opt.MaxEdge)
            {
                int availMax = Math.Max(16, opt.MaxEdge - pad2);
                scale = Math.Min(1.0, availMax / (double)Math.Max(1, Math.Max(baseW, baseH)));
                fw = MakeEven((int)Math.Round(baseW * scale) + pad2);
                fh = MakeEven((int)Math.Round(baseH * scale) + pad2);
            }
            else
            {
                fw = MakeEven(rawW);
                fh = MakeEven(rawH);
            }
        }

        return new(Math.Max(16, fw), Math.Max(16, fh), union, maxCW, maxCH, scale);
    }

    public static (int Columns, int Rows, int SheetWidth, int SheetHeight) ComputeSheetGrid(
        int frameCount, int requestedCols, int frameWidth, int frameHeight)
    {
        int count = Math.Max(1, frameCount);
        int cols = requestedCols > 0
            ? Math.Min(requestedCols, count)
            : Math.Max(1, (int)Math.Ceiling(Math.Sqrt(count)));
        int rows = (int)Math.Ceiling(count / (double)cols);
        return (cols, rows, cols * frameWidth, rows * frameHeight);
    }

    public static List<SpriteFrame> BuildActiveSequence(IReadOnlyList<SpriteFrame> frames, bool pingPong)
    {
        var active = frames.Where(f => f.Enabled).ToList();
        if (!pingPong || active.Count < 2) return active;
        // 顶点停顿 1 帧后倒序回收，解决 AI 施法/受击后半段崩坏
        var seq = new List<SpriteFrame>(active.Count * 2);
        seq.AddRange(active);
        seq.Add(active[^1]);
        for (int i = active.Count - 2; i >= 0; i--)
            seq.Add(active[i]);
        return seq;
    }

    public static Bitmap RenderSheetPreview(
        IReadOnlyList<SpriteFrame> activeSequence,
        SpriteProcessOptions opt,
        SpriteLayoutMetrics metrics,
        int maxPreviewEdge = 1100)
    {
        int count = Math.Max(1, activeSequence.Count);
        var (cols, rows, sheetW, sheetH) = ComputeSheetGrid(count, opt.Columns, metrics.FrameWidth, metrics.FrameHeight);
        double scale = Math.Min(1.0, maxPreviewEdge / (double)Math.Max(1, Math.Max(sheetW, sheetH)));
        int cellW = Math.Max(8, (int)Math.Round(metrics.FrameWidth * scale));
        int cellH = Math.Max(8, (int)Math.Round(metrics.FrameHeight * scale));
        int outW = Math.Max(16, cellW * cols);
        int outH = Math.Max(16, cellH * rows);

        var bmp = new Bitmap(outW, outH, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;

        for (int i = 0; i < activeSequence.Count; i++)
        {
            int col = i % cols;
            int row = i / cols;
            int x = col * cellW;
            int y = row * cellH;
            using var frameBmp = RenderProcessedFrame(activeSequence[i], opt, metrics);
            g.DrawImage(frameBmp, x, y, cellW, cellH);
        }

        // 绘制淡色网格边界和帧号，方便检查是否贴边/裁断
        using var gridPen = new Pen(Color.FromArgb(110, 76, 201, 176), 1f) { DashPattern = [4f, 4f] };
        using var numFont = new Font("Segoe UI", Math.Max(8f, Math.Min(12f, cellH * 0.1f)), FontStyle.Bold);
        using var numBg = new SolidBrush(Color.FromArgb(150, 18, 22, 30));
        using var numFg = new SolidBrush(Color.FromArgb(230, 235, 242, 250));

        for (int c = 1; c < cols; c++)
            g.DrawLine(gridPen, c * cellW, 0, c * cellW, outH);
        for (int r = 1; r < rows; r++)
            g.DrawLine(gridPen, 0, r * cellH, outW, r * cellH);
        g.DrawRectangle(gridPen, 0, 0, outW - 1, outH - 1);

        for (int i = 0; i < activeSequence.Count; i++)
        {
            int x = (i % cols) * cellW + 4;
            int y = (i / cols) * cellH + 4;
            string tag = (i + 1).ToString(CultureInfo.InvariantCulture);
            var sz = g.MeasureString(tag, numFont);
            g.FillRectangle(numBg, x, y, sz.Width + 4, sz.Height);
            g.DrawString(tag, numFont, numFg, x + 2, y);
        }

        return bmp;
    }

    public static Bitmap RenderProcessedFrame(SpriteFrame frame, SpriteProcessOptions opt, SpriteLayoutMetrics metrics)
    {
        using var cleaned = ApplyAlphaCleanup(frame.RawBitmap, opt.AlphaThreshold, opt.Defringe, opt.ErodePixels);
        return RenderAlignedBitmap(cleaned, frame.ContentBounds, opt, metrics);
    }

    public static Bitmap RenderOriginalAligned(SpriteFrame frame, SpriteProcessOptions opt, SpriteLayoutMetrics metrics)
    {
        var src = frame.OriginalBitmap ?? frame.RawBitmap;
        return RenderAlignedBitmap(src, frame.ContentBounds, opt, metrics);
    }

    static Bitmap RenderAlignedBitmap(Bitmap source, Rectangle contentBounds, SpriteProcessOptions opt, SpriteLayoutMetrics metrics)
    {
        var canvas = new Bitmap(metrics.FrameWidth, metrics.FrameHeight, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(canvas);
        g.Clear(Color.Transparent);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;

        double scale = metrics.Scale;

        if (opt.AlignMode == SpriteAlignMode.PreserveMotionUnion)
        {
            var src = metrics.UnionBounds;
            int dstW = Math.Max(1, (int)Math.Round(src.Width * scale));
            int dstH = Math.Max(1, (int)Math.Round(src.Height * scale));
            int dstX = (metrics.FrameWidth - dstW) / 2;
            int dstY = metrics.FrameHeight - opt.Padding - dstH;
            g.DrawImage(source, new Rectangle(dstX, dstY, dstW, dstH), src, GraphicsUnit.Pixel);
        }
        else
        {
            var src = contentBounds;
            if (src.Width <= 0 || src.Height <= 0) src = new Rectangle(0, 0, source.Width, source.Height);

            int dstW = Math.Max(1, (int)Math.Round(src.Width * scale));
            int dstH = Math.Max(1, (int)Math.Round(src.Height * scale));
            int dstX = (metrics.FrameWidth - dstW) / 2;
            int dstY = opt.AlignMode == SpriteAlignMode.BottomCenterPerFrame
                ? metrics.FrameHeight - opt.Padding - dstH
                : (metrics.FrameHeight - dstH) / 2;

            g.DrawImage(source, new Rectangle(dstX, dstY, dstW, dstH), src, GraphicsUnit.Pixel);
        }

        return canvas;
    }

    static Bitmap ApplyAlphaCleanup(Bitmap source, byte threshold, bool defringe, int erodePx = 0)
    {
        int w = source.Width, h = source.Height;
        var copy = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(copy))
            g.DrawImage(source, 0, 0, w, h);

        if (threshold == 0 && !defringe && erodePx <= 0) return copy;

        var data = copy.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride;
            byte[] buf = new byte[Math.Abs(stride) * h];
            Marshal.Copy(data.Scan0, buf, 0, buf.Length);

            // 1. 透明噪点阈值归零
            if (threshold > 0)
            {
                for (int y = 0; y < h; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        int idx = row + x * 4;
                        if (buf[idx + 3] <= threshold)
                        {
                            buf[idx] = 0;
                            buf[idx + 1] = 0;
                            buf[idx + 2] = 0;
                            buf[idx + 3] = 0;
                        }
                    }
                }
            }

            // 2. 边缘收缩（消除 H.264 / YUV420 压缩产生的 1~2px 绿幕/背景色过渡圈）
            if (erodePx > 0 && w > 2 && h > 2)
            {
                int passes = Math.Clamp(erodePx, 1, 3);
                byte[] alphaCur = new byte[w * h];
                byte[] alphaNext = new byte[w * h];
                for (int y = 0; y < h; y++)
                {
                    int row = y * stride;
                    int py = y * w;
                    for (int x = 0; x < w; x++)
                        alphaCur[py + x] = buf[row + x * 4 + 3];
                }

                for (int p = 0; p < passes; p++)
                {
                    Array.Clear(alphaNext);
                    for (int y = 1; y < h - 1; y++)
                    {
                        int py = y * w;
                        for (int x = 1; x < w - 1; x++)
                        {
                            byte a = alphaCur[py + x];
                            if (a == 0) continue;
                            byte m = a;
                            byte l = alphaCur[py + x - 1]; if (l < m) m = l;
                            byte r = alphaCur[py + x + 1]; if (r < m) m = r;
                            byte u = alphaCur[py - w + x]; if (u < m) m = u;
                            byte d = alphaCur[py + w + x]; if (d < m) m = d;
                            alphaNext[py + x] = m;
                        }
                    }
                    (alphaCur, alphaNext) = (alphaNext, alphaCur);
                }

                for (int y = 0; y < h; y++)
                {
                    int row = y * stride;
                    int py = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int idx = row + x * 4;
                        byte na = alphaCur[py + x];
                        buf[idx + 3] = na;
                        if (na == 0)
                        {
                            buf[idx] = 0;
                            buf[idx + 1] = 0;
                            buf[idx + 2] = 0;
                        }
                    }
                }
            }

            // 3. 边缘去绿溢色（Green Despill）+ 内部净色回填（不伤角色内部绿色服装）
            if (defringe && w > 4 && h > 4)
            {
                // 计算每个像素到透明区的曼哈顿距离（0 = 半透明/透明，1~3 = 轮廓边缘带，255 = 纯内部）
                byte[] dist = new byte[w * h];
                for (int y = 0; y < h; y++)
                {
                    int row = y * stride;
                    int py = y * w;
                    for (int x = 0; x < w; x++)
                        dist[py + x] = buf[row + x * 4 + 3] < 240 ? (byte)0 : (byte)255;
                }
                for (byte ring = 1; ring <= 3; ring++)
                {
                    byte prev = (byte)(ring - 1);
                    for (int y = 1; y < h - 1; y++)
                    {
                        int py = y * w;
                        for (int x = 1; x < w - 1; x++)
                        {
                            int pi = py + x;
                            if (dist[pi] != 255) continue;
                            if (dist[pi - 1] == prev || dist[pi + 1] == prev || dist[pi - w] == prev || dist[pi + w] == prev)
                                dist[pi] = ring;
                        }
                    }
                }

                byte[] orig = (byte[])buf.Clone();

                for (int y = 2; y < h - 2; y++)
                {
                    int row = y * stride;
                    int py = y * w;
                    for (int x = 2; x < w - 2; x++)
                    {
                        int pi = py + x;
                        byte d = dist[pi];
                        if (d > 3) continue; // 深内部完全不改动，保护角色自身的绿色头发/衣物

                        int idx = row + x * 4;
                        byte a = orig[idx + 3];
                        if (a == 0) continue;

                        int b = orig[idx];
                        int g = orig[idx + 1];
                        int r = orig[idx + 2];

                        // 3a. 边缘绿幕溢色抑制（Despill）
                        int rbMax = Math.Max(r, b);
                        int rbAvg = (r + b) >> 1;
                        if (g > rbMax)
                        {
                            int spill = g - rbMax;
                            if (d <= 1 || a < 225)
                            {
                                // 最外圈：直接压平绿色溢色到红蓝上限，严重纯绿半透明光晕同时削弱 Alpha
                                g = rbMax;
                                if (a < 210 && spill > 22)
                                    a = (byte)(a * Math.Max(0, 100 - spill) / 115);
                            }
                            else
                            {
                                // 次外圈（2~3px）：平滑过渡抑制反光绿边
                                int targetG = Math.Min(g, (rbMax * 3 + rbAvg) >> 2);
                                float blend = d == 2 ? 0.78f : 0.45f;
                                g = (int)MathF.Round(g + (targetG - g) * blend);
                            }
                        }

                        // 3b. 半透明像素从附近干净内部像素（dist >= 2）回填真色，彻底去掉绿/白/灰边
                        if (a > 0 && a < 245)
                        {
                            int rSum = 0, gSum = 0, bSum = 0, cnt = 0;
                            for (int dy = -2; dy <= 2; dy++)
                            {
                                int ny = y + dy;
                                int nRow = ny * stride;
                                int nPy = ny * w;
                                for (int dx = -2; dx <= 2; dx++)
                                {
                                    int nx = x + dx;
                                    if (dist[nPy + nx] < 2) continue;
                                    int ni = nRow + nx * 4;
                                    if (orig[ni + 3] < 245) continue;
                                    int nb = orig[ni], ng = orig[ni + 1], nr = orig[ni + 2];
                                    // 采样时也避免把带明显绿溢色的像素拉进来
                                    int nMax = Math.Max(nr, nb);
                                    if (ng > nMax + 18 && dist[nPy + nx] <= 2) ng = nMax;
                                    bSum += nb;
                                    gSum += ng;
                                    rSum += nr;
                                    cnt++;
                                }
                            }
                            if (cnt > 0)
                            {
                                float pull = Math.Clamp((255 - a) / 220f, 0.35f, 1.0f);
                                int cr = rSum / cnt, cg = gSum / cnt, cb = bSum / cnt;
                                r = (int)MathF.Round(r + (cr - r) * pull);
                                g = (int)MathF.Round(g + (cg - g) * pull);
                                b = (int)MathF.Round(b + (cb - b) * pull);
                            }
                        }

                        buf[idx] = (byte)Math.Clamp(b, 0, 255);
                        buf[idx + 1] = (byte)Math.Clamp(g, 0, 255);
                        buf[idx + 2] = (byte)Math.Clamp(r, 0, 255);
                        buf[idx + 3] = a;
                    }
                }
            }

            Marshal.Copy(buf, 0, data.Scan0, buf.Length);
        }
        finally
        {
            copy.UnlockBits(data);
        }
        return copy;
    }

    public static DollGameExportResult ExportDollGameAction(
        IReadOnlyList<SpriteFrame> frames,
        SpriteProcessOptions opt,
        string outputDir,
        IProgress<(double Percent, string Text)>? progress,
        CancellationToken ct,
        bool pingPong = false)
    {
        var active = BuildActiveSequence(frames, pingPong);
        if (active.Count == 0)
            throw new InvalidOperationException("请至少勾选 1 帧再导出。");

        Directory.CreateDirectory(outputDir);
        string actionKey = SanitizeKey(opt.AnimKey);
        var metrics = ComputeMetrics(active, opt);
        var (cols, rows, sheetW, sheetH) = ComputeSheetGrid(active.Count, opt.Columns, metrics.FrameWidth, metrics.FrameHeight);

        string sheetFileName = $"{actionKey}.png";
        string sheetPath = Path.Combine(outputDir, sheetFileName);
        string jsonPath = Path.Combine(outputDir, "combat-actions.json");

        Rectangle firstBox = new(0, 0, metrics.FrameWidth, metrics.FrameHeight);
        int maxTipX = 0;
        int maxTipY = metrics.FrameHeight / 2;

        using (var sheet = new Bitmap(sheetW, sheetH, PixelFormat.Format32bppArgb))
        using (var g = Graphics.FromImage(sheet))
        {
            g.Clear(Color.Transparent);
            g.CompositingMode = CompositingMode.SourceCopy;

            for (int i = 0; i < active.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                int col = i % cols;
                int row = i / cols;
                int x = col * metrics.FrameWidth;
                int y = row * metrics.FrameHeight;

                using var processed = RenderProcessedFrame(active[i], opt, metrics);
                g.DrawImage(processed, x, y, metrics.FrameWidth, metrics.FrameHeight);

                var b = ComputeContentBounds(processed, Math.Max((byte)12, opt.AlphaThreshold));
                if (i == 0) firstBox = b;
                if (b.Right > maxTipX)
                {
                    maxTipX = b.Right;
                    maxTipY = b.Top + (int)Math.Round(b.Height * 0.42);
                }

                progress?.Report(((i + 1) * 95.0 / active.Count, $"正在导出 DollGame 网格图集：{i + 1} / {active.Count} 帧…"));
            }

            sheet.Save(sheetPath, ImageFormat.Png);
        }

        // 计算符合 DollGame CombatRig 严格校验规则的初始标定（优先使用用户手动标记的脚底点）
        int fw = metrics.FrameWidth, fh = metrics.FrameHeight;
        int footX = opt.CustomFootNormalized is PointF cf
            ? Math.Clamp((int)Math.Round(cf.X * fw), 0, fw)
            : Math.Clamp(firstBox.Left + firstBox.Width / 2, 0, fw);
        int footY = opt.CustomFootNormalized is PointF cf2
            ? Math.Clamp((int)Math.Round(cf2.Y * fh), 1, fh)
            : Math.Clamp(firstBox.Bottom, 1, fh);
        int minStanding = Math.Max(1, (int)Math.Ceiling(fh * 0.08));
        int standing = Math.Clamp(footY - firstBox.Top, minStanding, fh);
        int hitX = footX;
        int hitY = Math.Clamp(firstBox.Top + (int)Math.Round(standing * 0.48), 0, fh);
        int tipX = Math.Clamp(maxTipX > 0 ? maxTipX : firstBox.Right, 0, fw);
        int tipY = Math.Clamp(maxTipY, 0, fh);
        int contact = opt.Loop ? 1 : Math.Clamp((int)Math.Ceiling(active.Count * 0.45), 1, active.Count);

        string relSheet = BuildDollGameRelativeSheetPath(outputDir, sheetFileName);
        var actionEntry = new Dictionary<string, object>
        {
            ["label"] = string.IsNullOrWhiteSpace(opt.ActionLabel) ? actionKey : opt.ActionLabel.Trim(),
            ["sheet"] = relSheet,
            ["frames"] = active.Count,
            ["cols"] = cols,
            ["fps"] = opt.PlaybackFps,
            ["loop"] = opt.Loop,
            ["rig"] = new Dictionary<string, object>
            {
                ["width"] = fw,
                ["height"] = fh,
                ["footX"] = footX,
                ["footY"] = footY,
                ["standing"] = standing,
                ["hitX"] = hitX,
                ["hitY"] = hitY,
                ["tipX"] = tipX,
                ["tipY"] = tipY,
                ["contact"] = contact
            }
        };

        // 若目标目录已有 combat-actions.json，自动保留其他动作并合并当前动作
        var mergedActions = new Dictionary<string, object>(StringComparer.Ordinal);
        if (File.Exists(jsonPath))
        {
            try
            {
                using var existing = JsonDocument.Parse(File.ReadAllText(jsonPath, Encoding.UTF8));
                if (existing.RootElement.TryGetProperty("combatActions", out var existingMap) && existingMap.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in existingMap.EnumerateObject())
                        mergedActions[prop.Name] = prop.Value.Clone();
                }
            }
            catch { }
        }
        mergedActions[actionKey] = actionEntry;

        var rootObj = new Dictionary<string, object> { ["combatActions"] = mergedActions };
        string jsonText = JsonSerializer.Serialize(rootObj, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        File.WriteAllText(jsonPath, jsonText + "\n", new UTF8Encoding(false));

        progress?.Report((100, $"已导出 DollGame 动作：{sheetFileName}（{sheetW}×{sheetH}，{active.Count} 帧）。"));
        return new(sheetPath, jsonPath, actionKey, active.Count, fw, fh, sheetW, sheetH, cols, rows);
    }

    static string BuildDollGameRelativeSheetPath(string outputDir, string sheetFileName)
    {
        string norm = outputDir.Replace('\\', '/').TrimEnd('/');
        int idx = norm.IndexOf("/public/assets/", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
            return norm[(idx + "/public/".Length)..] + "/" + sheetFileName;
        int assetsIdx = norm.IndexOf("/assets/", StringComparison.OrdinalIgnoreCase);
        if (assetsIdx >= 0)
            return norm[(assetsIdx + 1)..] + "/" + sheetFileName;
        string folder = Path.GetFileName(norm);
        if (string.IsNullOrWhiteSpace(folder)) folder = "custom";
        return $"assets/characters/combat/{folder}/{sheetFileName}";
    }

    public static PhaserExportResult ExportPhaserAtlas(
        IReadOnlyList<SpriteFrame> frames,
        SpriteProcessOptions opt,
        string outputDir,
        IProgress<(double Percent, string Text)>? progress,
        CancellationToken ct,
        bool pingPong = false)
    {
        var active = BuildActiveSequence(frames, pingPong);
        if (active.Count == 0)
            throw new InvalidOperationException("请至少勾选 1 帧再导出。");

        Directory.CreateDirectory(outputDir);
        string safeKey = SanitizeKey(opt.AnimKey);
        var metrics = ComputeMetrics(active, opt);

        int cols = opt.Columns > 0
            ? Math.Min(opt.Columns, active.Count)
            : Math.Max(1, (int)Math.Ceiling(Math.Sqrt(active.Count)));
        int rows = (int)Math.Ceiling(active.Count / (double)cols);

        int sheetW = cols * metrics.FrameWidth;
        int sheetH = rows * metrics.FrameHeight;
        string sheetFileName = $"{safeKey}.png";
        string sheetPath = Path.Combine(outputDir, sheetFileName);
        string jsonPath = Path.Combine(outputDir, $"{safeKey}.json");

        var frameEntries = new Dictionary<string, object>();
        using (var sheet = new Bitmap(sheetW, sheetH, PixelFormat.Format32bppArgb))
        using (var g = Graphics.FromImage(sheet))
        {
            g.Clear(Color.Transparent);
            g.CompositingMode = CompositingMode.SourceCopy;

            double pivotY = opt.AlignMode == SpriteAlignMode.BottomCenterPerFrame ? 1.0 : 0.5;

            for (int i = 0; i < active.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                int col = i % cols;
                int row = i / cols;
                int x = col * metrics.FrameWidth;
                int y = row * metrics.FrameHeight;

                using var processed = RenderProcessedFrame(active[i], opt, metrics);
                g.DrawImage(processed, x, y, metrics.FrameWidth, metrics.FrameHeight);

                string frameName = $"{safeKey}_{i:D4}";
                frameEntries[frameName] = new
                {
                    frame = new { x, y, w = metrics.FrameWidth, h = metrics.FrameHeight },
                    rotated = false,
                    trimmed = false,
                    spriteSourceSize = new { x = 0, y = 0, w = metrics.FrameWidth, h = metrics.FrameHeight },
                    sourceSize = new { w = metrics.FrameWidth, h = metrics.FrameHeight },
                    pivot = new { x = 0.5, y = pivotY }
                };

                progress?.Report(((i + 1) * 95.0 / active.Count, $"正在拼合雪碧图：{i + 1} / {active.Count} 帧…"));
            }

            sheet.Save(sheetPath, ImageFormat.Png);
        }

        var atlasObj = new
        {
            frames = frameEntries,
            meta = new
            {
                app = "FlyBox Sprite Studio",
                version = "1.0",
                image = sheetFileName,
                format = "RGBA8888",
                size = new { w = sheetW, h = sheetH },
                scale = "1",
                animation = new
                {
                    key = safeKey,
                    fps = opt.PlaybackFps,
                    frameCount = active.Count,
                    frameWidth = metrics.FrameWidth,
                    frameHeight = metrics.FrameHeight,
                    columns = cols,
                    rows
                }
            }
        };

        var jsonText = JsonSerializer.Serialize(atlasObj, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(jsonPath, jsonText, new UTF8Encoding(false));
        progress?.Report((100, $"已导出 Phaser 雪碧图：{sheetFileName}（{sheetW}×{sheetH}，{active.Count} 帧）。"));

        return new(sheetPath, jsonPath, active.Count, metrics.FrameWidth, metrics.FrameHeight, cols, rows);
    }

    public static int ExportPngSequence(
        IReadOnlyList<SpriteFrame> frames,
        SpriteProcessOptions opt,
        string outputDir,
        IProgress<(double Percent, string Text)>? progress,
        CancellationToken ct,
        bool pingPong = false)
    {
        var active = BuildActiveSequence(frames, pingPong);
        if (active.Count == 0)
            throw new InvalidOperationException("请至少勾选 1 帧再导出。");

        Directory.CreateDirectory(outputDir);
        string safeKey = SanitizeKey(opt.AnimKey);
        var metrics = ComputeMetrics(active, opt);

        for (int i = 0; i < active.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            using var processed = RenderProcessedFrame(active[i], opt, metrics);
            string path = Path.Combine(outputDir, $"{safeKey}_{i:D4}.png");
            processed.Save(path, ImageFormat.Png);
            progress?.Report(((i + 1) * 100.0 / active.Count, $"正在导出 PNG 序列帧：{i + 1} / {active.Count}…"));
        }

        return active.Count;
    }

    public static (int BestEndIndex, double MatchPercent) FindBestLoopEndFrame(
        VideoPreviewSession preview, int startIndex, RectangleF? normalizedRoi)
    {
        int n = preview.Frames.Count;
        if (n < 4 || startIndex >= n - 2)
            return (Math.Max(0, n - 1), 0);

        int minGap = Math.Clamp((int)Math.Round(preview.PreviewFps * 0.35), 4, Math.Max(4, n - startIndex - 1));
        int maxGap = Math.Clamp((int)Math.Round(preview.PreviewFps * 4.5), minGap + 2, n - 1 - startIndex);
        int searchStart = Math.Min(n - 1, startIndex + minGap);
        int searchEnd = Math.Min(n - 1, startIndex + maxGap);

        byte[] refSig = SampleSignatureRgb(preview.Frames[startIndex].Bitmap, normalizedRoi, 64, 64);

        // 先计算每帧相对起点帧的像素平均差异（MAD），跳过刚离开起点的近邻帧
        var diffs = new List<(int Index, double Mad)>();
        double peakMad = 0;
        for (int i = startIndex + 1; i <= searchEnd; i++)
        {
            byte[] sig = SampleSignatureRgb(preview.Frames[i].Bitmap, normalizedRoi, 64, 64);
            double mad = MeanAbsDiff(refSig, sig);
            if (mad > peakMad) peakMad = mad;
            if (i >= searchStart) diffs.Add((i, mad));
        }

        if (diffs.Count == 0)
            return (Math.Min(n - 1, startIndex + 1), 0);

        // 优先挑选离开起点后重新回到低差异的局部极小值，避免慢速待机选到紧挨起点的帧
        var best = diffs[0];
        bool passedHalfPeak = false;
        double runningMax = 0;
        foreach (var item in diffs)
        {
            if (item.Mad > runningMax) runningMax = item.Mad;
            if (runningMax >= peakMad * 0.45) passedHalfPeak = true;
            if (passedHalfPeak && item.Mad < best.Mad)
                best = item;
        }
        if (!passedHalfPeak)
            best = diffs.OrderBy(d => d.Mad).First();

        // 终点取匹配帧的前 1 帧，避免首尾完全重合造成循环停顿一拍
        int endIdx = Math.Clamp(best.Index - 1, startIndex + 1, n - 1);
        double matchPct = Math.Clamp((1.0 - best.Mad / 90.0) * 100.0, 0, 99.5);
        return (endIdx, matchPct);
    }

    public static RectangleF? DetectAutoRoi(VideoPreviewSession preview, int startIndex, int endIndex)
    {
        int n = preview.Frames.Count;
        if (n == 0) return null;
        int lo = Math.Clamp(startIndex, 0, n - 1);
        int hi = Math.Clamp(endIndex, lo, n - 1);
        int span = hi - lo + 1;
        int sampleCount = Math.Min(span, 20);

        const int gw = 160;
        int srcW = preview.Frames[lo].Bitmap.Width;
        int srcH = preview.Frames[lo].Bitmap.Height;
        int gh = Math.Max(32, (int)Math.Round(gw * (srcH / (double)Math.Max(1, srcW))));

        var samples = new List<byte[]>(sampleCount);
        for (int s = 0; s < sampleCount; s++)
        {
            int idx = sampleCount == 1 ? lo : lo + (int)Math.Round(s * (span - 1.0) / (sampleCount - 1));
            samples.Add(SampleSignatureRgb(preview.Frames[idx].Bitmap, null, gw, gh));
        }

        // 1. 检测四角背景色是否均匀（纯色/绿幕/单色摄影棚背景）
        byte[] first = samples[0];
        var cornerR = new List<int>();
        var cornerG = new List<int>();
        var cornerB = new List<int>();
        int patch = Math.Max(4, Math.Min(10, Math.Min(gw, gh) / 8));
        void AddCorner(int cx, int cy)
        {
            for (int y = cy; y < cy + patch; y++)
            {
                for (int x = cx; x < cx + patch; x++)
                {
                    int k = (y * gw + x) * 3;
                    cornerR.Add(first[k]);
                    cornerG.Add(first[k + 1]);
                    cornerB.Add(first[k + 2]);
                }
            }
        }
        AddCorner(0, 0);
        AddCorner(gw - patch, 0);
        AddCorner(0, gh - patch);
        AddCorner(gw - patch, gh - patch);

        cornerR.Sort(); cornerG.Sort(); cornerB.Sort();
        int medR = cornerR[cornerR.Count / 2];
        int medG = cornerG[cornerG.Count / 2];
        int medB = cornerB[cornerB.Count / 2];
        double cornerSpread = 0;
        for (int i = 0; i < cornerR.Count; i++)
            cornerSpread += Math.Abs(cornerR[i] - medR) + Math.Abs(cornerG[i] - medG) + Math.Abs(cornerB[i] - medB);
        cornerSpread /= Math.Max(1, cornerR.Count);
        bool uniformBg = cornerSpread < 42.0;

        byte[] mask = new byte[gw * gh];
        if (uniformBg)
        {
            foreach (var img in samples)
            {
                for (int i = 0; i < gw * gh; i++)
                {
                    int k = i * 3;
                    int d = Math.Abs(img[k] - medR) + Math.Abs(img[k + 1] - medG) + Math.Abs(img[k + 2] - medB);
                    if (d > 48) mask[i] = 1;
                }
            }
        }
        else if (samples.Count >= 2)
        {
            // 2. 复杂静态背景：通过帧间运动能量定位人物与武器活动范围
            for (int i = 0; i < gw * gh; i++)
            {
                int k = i * 3;
                int minR = 255, maxR = 0, minG = 255, maxG = 0, minB = 255, maxB = 0;
                foreach (var img in samples)
                {
                    int r = img[k], g = img[k + 1], b = img[k + 2];
                    if (r < minR) minR = r; if (r > maxR) maxR = r;
                    if (g < minG) minG = g; if (g > maxG) maxG = g;
                    if (b < minB) minB = b; if (b > maxB) maxB = b;
                }
                if ((maxR - minR) + (maxG - minG) + (maxB - minB) > 54)
                    mask[i] = 1;
            }
        }

        // 3×3 邻域去孤立噪点并求紧包围盒
        int minX = gw, minY = gh, maxX = -1, maxY = -1;
        int hitPixels = 0;
        for (int y = 1; y < gh - 1; y++)
        {
            for (int x = 1; x < gw - 1; x++)
            {
                if (mask[y * gw + x] == 0) continue;
                int neigh = mask[(y - 1) * gw + x] + mask[(y + 1) * gw + x]
                    + mask[y * gw + x - 1] + mask[y * gw + x + 1];
                if (neigh < 2) continue;
                hitPixels++;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }

        if (hitPixels < 25 || maxX <= minX || maxY <= minY)
            return null;

        // 四周预留 8% 安全边距，防止挥出武器/飘动发梢贴边
        float rx = minX / (float)gw;
        float ry = minY / (float)gh;
        float rw = (maxX - minX + 1) / (float)gw;
        float rh = (maxY - minY + 1) / (float)gh;
        float padX = Math.Max(0.04f, rw * 0.10f);
        float padY = Math.Max(0.04f, rh * 0.10f);

        float x0 = Math.Clamp(rx - padX, 0f, 0.92f);
        float y0 = Math.Clamp(ry - padY, 0f, 0.92f);
        float x1 = Math.Clamp(rx + rw + padX, x0 + 0.06f, 1f);
        float y1 = Math.Clamp(ry + rh + padY, y0 + 0.06f, 1f);
        return new RectangleF(x0, y0, x1 - x0, y1 - y0);
    }

    static byte[] SampleSignatureRgb(Bitmap src, RectangleF? normalizedRoi, int w, int h)
    {
        Rectangle crop = new(0, 0, src.Width, src.Height);
        if (normalizedRoi is { Width: >= 0.02f, Height: >= 0.02f } r)
        {
            int cx = Math.Clamp((int)Math.Round(r.X * src.Width), 0, Math.Max(0, src.Width - 2));
            int cy = Math.Clamp((int)Math.Round(r.Y * src.Height), 0, Math.Max(0, src.Height - 2));
            int cw = Math.Clamp((int)Math.Round(r.Width * src.Width), 2, src.Width - cx);
            int ch = Math.Clamp((int)Math.Round(r.Height * src.Height), 2, src.Height - cy);
            crop = new Rectangle(cx, cy, cw, ch);
        }

        using var small = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(small))
        {
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.DrawImage(src, new Rectangle(0, 0, w, h), crop, GraphicsUnit.Pixel);
        }

        var data = small.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            int stride = data.Stride;
            byte[] raw = new byte[Math.Abs(stride) * h];
            Marshal.Copy(data.Scan0, raw, 0, raw.Length);
            byte[] rgb = new byte[w * h * 3];
            for (int y = 0; y < h; y++)
            {
                int srcRow = y * stride;
                int dstRow = y * w * 3;
                for (int x = 0; x < w; x++)
                {
                    rgb[dstRow + x * 3] = raw[srcRow + x * 3 + 2];
                    rgb[dstRow + x * 3 + 1] = raw[srcRow + x * 3 + 1];
                    rgb[dstRow + x * 3 + 2] = raw[srcRow + x * 3];
                }
            }
            return rgb;
        }
        finally
        {
            small.UnlockBits(data);
        }
    }

    static double MeanAbsDiff(byte[] a, byte[] b)
    {
        long sum = 0;
        int len = Math.Min(a.Length, b.Length);
        for (int i = 0; i < len; i++)
            sum += Math.Abs(a[i] - b[i]);
        return sum / (double)Math.Max(1, len);
    }

    public static string BuildPhaserSnippet(string animKey, int frameCount, int fps, int frameW, int frameH, bool bottomOrigin, PointF? customFoot = null)
    {
        string key = SanitizeKey(animKey);
        string origin = customFoot is PointF cf
            ? $"player.setOrigin({cf.X:0.###}, {cf.Y:0.###});"
            : bottomOrigin ? "player.setOrigin(0.5, 1);" : "player.setOrigin(0.5, 0.5);";
        return $$"""
// Phaser 3 加载与播放代码（由 FlyBox 序列帧工坊生成）
// 方式 1：使用 JSON Atlas（推荐）
preload() {
  this.load.atlas('{{key}}', 'assets/{{key}}.png', 'assets/{{key}}.json');
}

create() {
  this.anims.create({
    key: '{{key}}',
    frames: this.anims.generateFrameNames('{{key}}', {
      prefix: '{{key}}_',
      start: 0,
      end: {{Math.Max(0, frameCount - 1)}},
      zeroPad: 4
    }),
    frameRate: {{fps}},
    repeat: -1
  });

  const player = this.add.sprite(400, 300, '{{key}}');
  {{origin}}
  player.play('{{key}}');
}

// 方式 2：若只用 spritesheet（不加载 JSON）：
// this.load.spritesheet('{{key}}', 'assets/{{key}}.png', { frameWidth: {{frameW}}, frameHeight: {{frameH}} });
""";
    }

    public static string SanitizeKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "hero_anim";
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw.Trim())
        {
            if (char.IsLetterOrDigit(c) || c == '_' || c == '-') sb.Append(c);
            else if (c == ' ') sb.Append('_');
        }
        return sb.Length > 0 ? sb.ToString() : "hero_anim";
    }

    static int MakeEven(int v) => (v + 1) & ~1;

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

    static Bitmap RgbaBytesToBitmap(byte[] rgba, int w, int h)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        byte[] bgra = new byte[Math.Abs(data.Stride) * h];
        int stride = data.Stride;
        for (int y = 0; y < h; y++)
        {
            int dstRow = y * stride;
            int srcRow = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int si = srcRow + x * 4;
                int di = dstRow + x * 4;
                bgra[di] = rgba[si + 2];
                bgra[di + 1] = rgba[si + 1];
                bgra[di + 2] = rgba[si];
                bgra[di + 3] = rgba[si + 3];
            }
        }
        Marshal.Copy(bgra, 0, data.Scan0, bgra.Length);
        bmp.UnlockBits(data);
        return bmp;
    }
}
