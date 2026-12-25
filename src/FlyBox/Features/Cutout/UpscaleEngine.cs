using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace FlyBox;

internal static class UpscaleEngine
{
    public static (Bitmap Result, string Provider, long ElapsedMs) Upscale(
        CutoutEngine engine,
        Bitmap source,
        CutoutModelSpec model,
        int targetOutScale, // 0 = 模型原生倍率；2 = 强制输出 2×（若 4× 模型则超采样缩回 2×）
        CancellationToken ct,
        IProgress<(double Percent, string Text)>? progress = null)
    {
        ct.ThrowIfCancellationRequested();
        var watch = Stopwatch.StartNew();
        var (session, provider) = engine.GetSession(model, msg => progress?.Report((0, msg)));
        ct.ThrowIfCancellationRequested();

        int srcW = source.Width, srcH = source.Height;
        int modelScale = Math.Max(2, model.Scale);
        var inMeta = session.InputMetadata.First();
        string inputName = inMeta.Key;
        var dims = inMeta.Value.Dimensions;
        bool fixedInput = dims.Length == 4 && dims[2] > 0 && dims[3] > 0;
        int fixedH = fixedInput ? dims[2] : 0;
        int fixedW = fixedInput ? dims[3] : 0;

        // 读取原图 BGRA 并检测是否包含透明通道
        byte[] srcBgra = ExtractBgra(source, out int srcStride);
        bool hasAlpha = HasTransparency(srcBgra, srcW, srcH, srcStride);

        // 若含透明通道，先把前景颜色向外扩散到透明区域，避免超分时产生黑边/灰边
        byte[] rgbSource = hasAlpha
            ? BleedRgbIntoTransparent(srcBgra, srcW, srcH, srcStride)
            : srcBgra;

        int tileW = fixedInput ? fixedW : Math.Min(Math.Max(64, model.InputSize), Math.Max(64, srcW));
        int tileH = fixedInput ? fixedH : Math.Min(Math.Max(64, model.InputSize), Math.Max(64, srcH));
        int overlap = Math.Min(16, Math.Min(tileW, tileH) / 8);
        int stepW = Math.Max(16, tileW - overlap * 2);
        int stepH = Math.Max(16, tileH - overlap * 2);

        int tilesX = Math.Max(1, (int)Math.Ceiling(srcW / (double)stepW));
        int tilesY = Math.Max(1, (int)Math.Ceiling(srcH / (double)stepH));
        int totalTiles = tilesX * tilesY;

        int outW = srcW * modelScale;
        int outH = srcH * modelScale;
        byte[] outBgra = new byte[outW * outH * 4];
        int done = 0;

        for (int ty = 0; ty < tilesY; ty++)
        {
            int dstY0 = ty * stepH;
            int validH = Math.Min(stepH, srcH - dstY0);
            int padTop = Math.Min(overlap, dstY0);
            int inY0 = dstY0 - padTop;

            for (int tx = 0; tx < tilesX; tx++)
            {
                ct.ThrowIfCancellationRequested();
                int dstX0 = tx * stepW;
                int validW = Math.Min(stepW, srcW - dstX0);
                int padLeft = Math.Min(overlap, dstX0);
                int inX0 = dstX0 - padLeft;

                int runW = fixedInput ? fixedW : Math.Min(tileW, srcW - inX0);
                int runH = fixedInput ? fixedH : Math.Min(tileH, srcH - inY0);

                var inputTensor = BuildTileTensor(rgbSource, srcW, srcH, srcStride, inX0, inY0, runW, runH);
                IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs;
                try
                {
                    outputs = session.Run([NamedOnnxValue.CreateFromTensor(inputName, inputTensor)]);
                }
                catch (OnnxRuntimeException) when (provider != "CPU")
                {
                    (session, provider) = engine.ForceCpuSession(model);
                    inputName = session.InputMetadata.Keys.First();
                    outputs = session.Run([NamedOnnxValue.CreateFromTensor(inputName, inputTensor)]);
                }

                using (outputs)
                {
                    var outTensor = outputs.First().AsTensor<float>()
                        ?? throw new NotSupportedException($"暂不支持的超分输出张量类型：{outputs.First().ElementType}");
                    BlitTileOutput(
                        outTensor, runW * modelScale, runH * modelScale,
                        padLeft * modelScale, padTop * modelScale,
                        dstX0 * modelScale, dstY0 * modelScale,
                        validW * modelScale, validH * modelScale,
                        outBgra, outW, outH);
                }

                done++;
                double pct = done * 95.0 / totalTiles;
                progress?.Report((pct, $"正在使用 {model.Name} 超分：{done} / {totalTiles} 分块（{provider}）…"));
            }
        }

        // 重建清晰 Alpha 通道（保留透明 PNG 透明背景）
        if (hasAlpha)
        {
            using var alphaOrig = ExtractAlphaBitmap(srcBgra, srcW, srcH, srcStride);
            using var alphaUp = new Bitmap(outW, outH, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(alphaUp))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(alphaOrig, 0, 0, outW, outH);
            }
            byte[] aBuf = ExtractBgra(alphaUp, out int aStride);
            for (int y = 0; y < outH; y++)
            {
                int dstRow = y * outW * 4;
                int aRow = y * aStride;
                for (int x = 0; x < outW; x++)
                    outBgra[dstRow + x * 4 + 3] = aBuf[aRow + x * 4 + 3];
            }
        }
        else
        {
            for (int i = 3; i < outBgra.Length; i += 4)
                outBgra[i] = 255;
        }

        var fullBmp = CreateBitmapFromBgra(outBgra, outW, outH);
        Bitmap finalBmp = fullBmp;

        // 可选超采样缩放（如 4× 超分后高质量缩回 2×，画质比原生 2× 更锐利且体积小 4 倍）
        if (targetOutScale > 0 && targetOutScale < modelScale)
        {
            int fw = Math.Max(1, srcW * targetOutScale);
            int fh = Math.Max(1, srcH * targetOutScale);
            var resized = new Bitmap(fw, fh, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(resized))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.DrawImage(fullBmp, 0, 0, fw, fh);
            }
            fullBmp.Dispose();
            finalBmp = resized;
        }

        watch.Stop();
        progress?.Report((100, $"超分完成：{srcW}×{srcH} → {finalBmp.Width}×{finalBmp.Height}（耗时 {watch.Elapsed.TotalSeconds:0.2} 秒，{provider}）。"));
        return (finalBmp, provider, watch.ElapsedMilliseconds);
    }

    static DenseTensor<float> BuildTileTensor(byte[] bgra, int srcW, int srcH, int stride, int x0, int y0, int tileW, int tileH)
    {
        var tensor = new DenseTensor<float>([1, 3, tileH, tileW]);
        var span = tensor.Buffer.Span;
        int plane = tileW * tileH;
        for (int y = 0; y < tileH; y++)
        {
            int sy = Math.Clamp(y0 + y, 0, srcH - 1);
            int row = sy * stride;
            int outRow = y * tileW;
            for (int x = 0; x < tileW; x++)
            {
                int sx = Math.Clamp(x0 + x, 0, srcW - 1);
                int idx = row + sx * 4;
                int p = outRow + x;
                span[p] = bgra[idx + 2] / 255f;
                span[plane + p] = bgra[idx + 1] / 255f;
                span[plane * 2 + p] = bgra[idx] / 255f;
            }
        }
        return tensor;
    }

    static void BlitTileOutput(
        Tensor<float> tensor, int tileOutW, int tileOutH,
        int srcOffX, int srcOffY,
        int dstX0, int dstY0,
        int copyW, int copyH,
        byte[] dstBgra, int outW, int outH)
    {
        int plane = tileOutW * tileOutH;
        var span = tensor is DenseTensor<float> dense ? dense.Buffer.Span : tensor.ToArray().AsSpan();
        for (int y = 0; y < copyH; y++)
        {
            int dy = dstY0 + y;
            if (dy < 0 || dy >= outH) continue;
            int sy = srcOffY + y;
            int srcRow = sy * tileOutW;
            int dstRow = dy * outW * 4;
            for (int x = 0; x < copyW; x++)
            {
                int dx = dstX0 + x;
                if (dx < 0 || dx >= outW) continue;
                int p = srcRow + srcOffX + x;
                int di = dstRow + dx * 4;
                dstBgra[di] = (byte)Math.Clamp((int)MathF.Round(span[plane * 2 + p] * 255f), 0, 255);
                dstBgra[di + 1] = (byte)Math.Clamp((int)MathF.Round(span[plane + p] * 255f), 0, 255);
                dstBgra[di + 2] = (byte)Math.Clamp((int)MathF.Round(span[p] * 255f), 0, 255);
                dstBgra[di + 3] = 255;
            }
        }
    }

    static byte[] ExtractBgra(Bitmap bmp, out int stride)
    {
        int w = bmp.Width, h = bmp.Height;
        using var argb = bmp.PixelFormat == PixelFormat.Format32bppArgb ? null : new Bitmap(w, h, PixelFormat.Format32bppArgb);
        Bitmap src = argb ?? bmp;
        if (argb != null)
        {
            using var g = Graphics.FromImage(argb);
            g.DrawImage(bmp, 0, 0, w, h);
        }
        var data = src.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            stride = data.Stride;
            byte[] buf = new byte[Math.Abs(stride) * h];
            Marshal.Copy(data.Scan0, buf, 0, buf.Length);
            return buf;
        }
        finally
        {
            src.UnlockBits(data);
        }
    }

    static bool HasTransparency(byte[] bgra, int w, int h, int stride)
    {
        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            for (int x = 0; x < w; x++)
                if (bgra[row + x * 4 + 3] < 250) return true;
        }
        return false;
    }

    static byte[] BleedRgbIntoTransparent(byte[] bgra, int w, int h, int stride)
    {
        byte[] work = (byte[])bgra.Clone();
        byte[] next = (byte[])bgra.Clone();
        // 8 轮邻域色彩外扩，确保透明区边界带有真实前景 RGB，超分后不产生黑边
        for (int pass = 0; pass < 8; pass++)
        {
            Buffer.BlockCopy(work, 0, next, 0, work.Length);
            bool any = false;
            for (int y = 1; y < h - 1; y++)
            {
                int row = y * stride;
                for (int x = 1; x < w - 1; x++)
                {
                    int idx = row + x * 4;
                    if (work[idx + 3] >= 16) continue;
                    int rSum = 0, gSum = 0, bSum = 0, cnt = 0;
                    int[] offs = [-4, 4, -stride, stride];
                    foreach (int o in offs)
                    {
                        int ni = idx + o;
                        if (work[ni + 3] >= 16)
                        {
                            bSum += work[ni];
                            gSum += work[ni + 1];
                            rSum += work[ni + 2];
                            cnt++;
                        }
                    }
                    if (cnt > 0)
                    {
                        next[idx] = (byte)(bSum / cnt);
                        next[idx + 1] = (byte)(gSum / cnt);
                        next[idx + 2] = (byte)(rSum / cnt);
                        next[idx + 3] = 255;
                        any = true;
                    }
                }
            }
            (work, next) = (next, work);
            if (!any) break;
        }
        return work;
    }

    static Bitmap ExtractAlphaBitmap(byte[] bgra, int w, int h, int stride)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte[] dst = new byte[Math.Abs(data.Stride) * h];
            for (int y = 0; y < h; y++)
            {
                int sRow = y * stride;
                int dRow = y * data.Stride;
                for (int x = 0; x < w; x++)
                {
                    byte a = bgra[sRow + x * 4 + 3];
                    int di = dRow + x * 4;
                    dst[di] = a;
                    dst[di + 1] = a;
                    dst[di + 2] = a;
                    dst[di + 3] = a;
                }
            }
            Marshal.Copy(dst, 0, data.Scan0, dst.Length);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return bmp;
    }

    static Bitmap CreateBitmapFromBgra(byte[] bgra, int w, int h)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            if (data.Stride == w * 4)
            {
                Marshal.Copy(bgra, 0, data.Scan0, bgra.Length);
            }
            else
            {
                for (int y = 0; y < h; y++)
                    Marshal.Copy(bgra, y * w * 4, data.Scan0 + y * data.Stride, w * 4);
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return bmp;
    }
}
