using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.Win32;

namespace FlyBox;

internal sealed record GpuInfo(string Name, double VramGb)
{
    public bool HasGpu => VramGb >= 0.5;
    public string ShortName => Name
        .Replace("NVIDIA GeForce ", "", StringComparison.OrdinalIgnoreCase)
        .Replace("AMD Radeon ", "Radeon ", StringComparison.OrdinalIgnoreCase)
        .Trim();
}

internal sealed record CutoutModelSpec(
    string Id,
    string Name,
    string FileName,
    string Url,
    string SizeHint,
    string Description,
    float[] Mean,
    float[] Std,
    bool ApplySigmoid,
    int MinVramGb,
    int RecommendedVramGb,
    bool VideoOnly = false);

internal sealed class CutoutEngine(string root, MediaOptions network) : IDisposable
{
    public static readonly CutoutModelSpec[] Models =
    [
        new(
            "isnet-anime",
            "ISNet Anime · 二次元专精",
            "isnet-anime.onnx",
            "https://github.com/danielgatis/rembg/releases/download/v0.0.0/isnet-anime.onnx",
            "约 176 MB",
            "专为动漫/AI 插画训练，图片与二次元短视频边缘最干净。",
            [0.5f, 0.5f, 0.5f], [1f, 1f, 1f], false, 4, 4),
        new(
            "rmbg-1.4",
            "RMBG-1.4 · 通用全能",
            "rmbg-1.4.onnx",
            "https://huggingface.co/briaai/RMBG-1.4/resolve/main/onnx/model.onnx",
            "约 176 MB",
            "擅长真人照片、2.5D 写实图、商品与日常截图物体，综合表现稳健。",
            [0.5f, 0.5f, 0.5f], [1f, 1f, 1f], false, 4, 4),
        new(
            "ben2",
            "BEN2 · 高精发丝",
            "ben2-base.onnx",
            "https://huggingface.co/PramaLLC/BEN2/resolve/main/BEN2_Base.onnx",
            "约 213 MB",
            "PramaLLC 官方 ONNX，发丝与半透明边缘精度高，体积小，图片与视频均适用。",
            [0.485f, 0.456f, 0.406f], [0.229f, 0.224f, 0.225f], false, 6, 6),
        new(
            "ben3",
            "BEN3 · DINOv3 旗舰",
            "ben3.onnx",
            "https://huggingface.co/Crealika/BEN3-ONNX/resolve/main/ben3.onnx",
            "约 414 MB",
            "基于 Meta DINOv3 与多假设分割的新一代开源旗舰，复杂前景与细节表现极强。",
            [0.485f, 0.456f, 0.406f], [0.229f, 0.224f, 0.225f], false, 8, 8),
        new(
            "birefnet",
            "BiRefNet · 细节天花板",
            "birefnet-general.onnx",
            "https://github.com/danielgatis/rembg/releases/download/v0.0.0/BiRefNet-general-epoch_244.onnx",
            "约 970 MB",
            "高精度 SOTA 模型，擅长复杂背景、蕾丝薄纱与极细发丝，体积较大。",
            [0.485f, 0.456f, 0.406f], [0.229f, 0.224f, 0.225f], true, 8, 12),
        new(
            "rvm-mobilenetv3",
            "RVM · 轻量高速",
            "rvm_mobilenetv3_fp32.onnx",
            "https://github.com/PeterL1n/RobustVideoMatting/releases/download/v1.0.0/rvm_mobilenetv3_fp32.onnx",
            "约 15 MB",
            "超轻量 15MB 移动端模型，仅适合简单背景真人近景，复杂场景/二次元请用上方高精度模型。",
            [0f, 0f, 0f], [1f, 1f, 1f], false, 2, 4, VideoOnly: true)
    ];

    public static GpuInfo DetectGpu()
    {
        string bestName = "";
        ulong bestBytes = 0;
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\ControlSet001\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls != null)
            {
                foreach (var subName in cls.GetSubKeyNames())
                {
                    if (subName.Length != 4 || !subName.All(char.IsDigit)) continue;
                    using var sub = cls.OpenSubKey(subName);
                    if (sub == null) continue;
                    ulong bytes = sub.GetValue("HardwareInformation.qwMemorySize") switch
                    {
                        long l when l > 0 => (ulong)l,
                        ulong ul => ul,
                        int i when i > 0 => (ulong)i,
                        byte[] b when b.Length >= 8 => BitConverter.ToUInt64(b, 0),
                        byte[] b when b.Length >= 4 => BitConverter.ToUInt32(b, 0),
                        _ => 0
                    };
                    if (bytes <= bestBytes) continue;
                    string name = sub.GetValue("HardwareInformation.AdapterString") as string
                        ?? sub.GetValue("DriverDesc") as string
                        ?? "";
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    bestBytes = bytes;
                    bestName = name.Trim();
                }
            }
        }
        catch { }
        return new(bestName, bestBytes / (1024.0 * 1024.0 * 1024.0));
    }

    public static string VramRequirement(CutoutModelSpec model) =>
        model.MinVramGb == model.RecommendedVramGb
            ? $"需 ≥{model.MinVramGb}G 显存"
            : $"需 {model.MinVramGb}~{model.RecommendedVramGb}G 显存";

    public static string FitTag(CutoutModelSpec model, GpuInfo gpu)
    {
        if (!gpu.HasGpu) return "建议 CPU";
        if (gpu.VramGb + 0.2 >= model.RecommendedVramGb) return "推荐";
        if (gpu.VramGb + 0.2 >= model.MinVramGb) return "可用";
        return "显存不足·建议 CPU";
    }

    public static string ChoiceLabel(CutoutModelSpec model, GpuInfo gpu)
        => $"{model.Name}（{VramRequirement(model)} · {FitTag(model, gpu)}）";

    public static CutoutModelSpec[] ImageModels => Models.Where(m => !m.VideoOnly).ToArray();
    public static CutoutModelSpec[] VideoModels => [Models[0], Models[2], Models[3], Models[1], Models[5]];

    readonly string modelsDir = Path.Combine(root, "Models");
    readonly GpuInfo gpu = DetectGpu();
    readonly object sessionLock = new();
    readonly HashSet<string> cpuOnlyModels = new(StringComparer.OrdinalIgnoreCase);
    bool forceCpu;
    InferenceSession? cachedSession;
    string? cachedModelId;
    string cachedProvider = "CPU";

    public CudaEnvStatus DetectCuda() => CudaRuntime.Detect(root, gpu);
    public bool NeedsRestartForCuda => CudaRuntime.NeedsRestartForCuda(root, gpu);
    public Task InstallCudaAsync(IProgress<(double Percent, string Text)>? progress, CancellationToken ct) =>
        CudaRuntime.InstallAsync(root, gpu, network, progress, ct);
    public void UninstallCuda() => CudaRuntime.Uninstall(root);

    public bool HasLoadedSession
    {
        get { lock (sessionLock) return cachedSession != null; }
    }

    public string LoadedSummary
    {
        get
        {
            lock (sessionLock)
            {
                if (cachedSession == null || cachedModelId == null) return "空闲（未占显存）";
                return $"{cachedModelId} · {cachedProvider}";
            }
        }
    }

    public void Unload()
    {
        lock (sessionLock)
        {
            if (cachedSession == null) return;
            cachedSession.Dispose();
            cachedSession = null;
            cachedModelId = null;
        }
        GC.Collect(0, GCCollectionMode.Optimized);
    }

    public static Task<T> RunLowPriorityAsync<T>(Func<T> work, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                tcs.TrySetResult(work());
            }
            catch (OperationCanceledException ex) { tcs.TrySetCanceled(ex.CancellationToken); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "FlyBox.Cutout"
        };
        thread.Start();
        return tcs.Task;
    }

    public bool ForceCpu
    {
        get { lock (sessionLock) return forceCpu; }
        set
        {
            lock (sessionLock)
            {
                if (forceCpu == value) return;
                forceCpu = value;
                cachedSession?.Dispose();
                cachedSession = null;
                cachedModelId = null;
            }
        }
    }

    public string ModelPath(CutoutModelSpec model) => Path.Combine(modelsDir, model.FileName);
    public bool IsDownloaded(CutoutModelSpec model)
    {
        var path = ModelPath(model);
        long minBytes = model.VideoOnly ? 5 * 1024 * 1024 : 10 * 1024 * 1024;
        return File.Exists(path) && new FileInfo(path).Length > minBytes;
    }

    public void DeleteModel(CutoutModelSpec model)
    {
        lock (sessionLock)
        {
            if (cachedModelId == model.Id)
            {
                cachedSession?.Dispose();
                cachedSession = null;
                cachedModelId = null;
            }
        }
        var path = ModelPath(model);
        if (File.Exists(path)) File.Delete(path);
    }

    HttpClient CreateHttp(Uri target)
    {
        IWebProxy? proxy = null;
        bool useProxy = false;
        if (network.Route == 2)
        {
            useProxy = true;
            proxy = new WebProxy($"http://127.0.0.1:{network.Port}");
        }
        else if (network.Route == 0)
        {
            var sys = HttpClient.DefaultProxy;
            if (!sys.IsBypassed(target) && sys.GetProxy(target) is Uri u && u != target &&
                u.Scheme is ("http" or "https" or "socks5") && u.UserInfo.Length == 0)
            {
                useProxy = true;
                proxy = new WebProxy(u.GetLeftPart(UriPartial.Authority));
            }
        }
        var handler = new HttpClientHandler
        {
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            UseProxy = useProxy,
            Proxy = proxy,
            MaxAutomaticRedirections = 10
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) FlyBox");
        return client;
    }

    public async Task DownloadModelAsync(CutoutModelSpec model, IProgress<(double Percent, string Text)>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(modelsDir);
        string dest = ModelPath(model);
        string tmp = dest + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        using var client = CreateHttp(new Uri(model.Url));
        try
        {
            using var resp = await client.GetAsync(model.Url, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            long? total = resp.Content.Headers.ContentLength;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 131072, true))
            {
                byte[] buffer = new byte[131072];
                long received = 0;
                long lastTick = 0;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (true)
                {
                    int n = await src.ReadAsync(buffer, ct);
                    if (n == 0) break;
                    await dst.WriteAsync(buffer.AsMemory(0, n), ct);
                    received += n;
                    if (watch.ElapsedMilliseconds - lastTick < 200) continue;
                    lastTick = watch.ElapsedMilliseconds;
                    double pct = total > 0 ? received * 100.0 / total.Value : 0;
                    string text = total > 0
                        ? $"正在下载 {model.Name}：{received / 1048576.0:0.0} / {total.Value / 1048576.0:0.0} MB（{pct:0}%）"
                        : $"正在下载 {model.Name}：{received / 1048576.0:0.0} MB";
                    progress?.Report((pct, text));
                }
            }
            long minBytes = model.VideoOnly ? 5 * 1024 * 1024 : 10 * 1024 * 1024;
            if (new FileInfo(tmp).Length < minBytes)
                throw new InvalidOperationException("下载的模型文件不完整，请检查网络或代理后重试。");
            File.Move(tmp, dest, true);
            progress?.Report((100, $"{model.Name} 已下载就绪。"));
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    internal (InferenceSession Session, string Provider) ForceCpuSession(CutoutModelSpec model)
    {
        lock (sessionLock)
        {
            cpuOnlyModels.Add(model.Id);
            if (cachedModelId == model.Id)
            {
                cachedSession?.Dispose();
                cachedSession = null;
                cachedModelId = null;
            }
        }
        return GetSession(model);
    }

    internal (InferenceSession Session, string Provider) GetSession(
        CutoutModelSpec model, Action<string>? onStatus = null, bool allowCpuFallback = true)
    {
        lock (sessionLock)
        {
            if (cachedSession != null && cachedModelId == model.Id)
            {
                if (!forceCpu && !allowCpuFallback && cachedProvider == "CPU")
                    throw new InvalidOperationException(
                        $"{model.Name} 暂不兼容 DirectML 显卡加速，已停止以避免 CPU 慢速硬跑。请换用 BEN2 / ISNet Anime / RMBG-1.4，或勾选左下角「仅使用 CPU」强制运行。");
                return (cachedSession, cachedProvider);
            }

            cachedSession?.Dispose();
            cachedSession = null;
            cachedModelId = null;

            string path = ModelPath(model);
            if (!File.Exists(path))
                throw new FileNotFoundException("模型尚未下载，请先点击下载模型。", path);

            bool useCuda = CudaRuntime.EnsureNativeResolver(root, gpu);
            string gpuLabel = useCuda ? "CUDA" : "DirectML";

            onStatus?.Invoke(forceCpu
                ? $"正在加载 {model.Name} 到 CPU（首次需 1~3 秒）…"
                : $"正在加载 {model.Name} 到显卡 {gpuLabel}（首次编译需 2~5 秒，请稍候）…");

            if (!forceCpu && !cpuOnlyModels.Contains(model.Id))
            {
                try
                {
                    if (useCuda)
                    {
                        var cuda = new SessionOptions
                        {
                            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL
                        };
                        cuda.AppendExecutionProvider_CUDA(0);
                        cachedSession = new InferenceSession(path, cuda);
                        cachedProvider = "GPU (CUDA)";
                    }
                    else
                    {
                        var dml = new SessionOptions
                        {
                            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_BASIC,
                            EnableMemoryPattern = false,
                            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL
                        };
                        dml.AppendExecutionProvider_DML(0);
                        cachedSession = new InferenceSession(path, dml);
                        cachedProvider = "GPU (DirectML)";
                    }
                }
                catch
                {
                    cpuOnlyModels.Add(model.Id);
                }
            }

            if (cachedSession == null)
            {
                if (!forceCpu && !allowCpuFallback)
                {
                    string hint = useCuda
                        ? $"{model.Name} CUDA 显卡加载失败（显存不足或驱动异常），已停止以避免 CPU 慢速硬跑。请降低分辨率上限、换用 BEN2 / ISNet Anime，或勾选左下角「仅使用 CPU」。"
                        : CudaRuntime.IsNvidia(gpu)
                            ? $"{model.Name} 暂不兼容 DirectML 显卡加速。请点击左侧「安装 CUDA 环境」（或进入「模型管理」）启用 NVIDIA CUDA 加速，或换用 BEN2 / ISNet Anime。"
                            : $"{model.Name} 暂不兼容 DirectML 显卡加速，已停止以避免 CPU 慢速硬跑。请换用 BEN2 / ISNet Anime / RMBG-1.4，或勾选左下角「仅使用 CPU」强制运行。";
                    throw new InvalidOperationException(hint);
                }

                if (!forceCpu)
                    onStatus?.Invoke($"{gpuLabel} 暂不支持 {model.Name}，已自动回退到 CPU 加载…");

                var cpu = new SessionOptions
                {
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                    IntraOpNumThreads = Math.Max(2, Environment.ProcessorCount / 2),
                    InterOpNumThreads = 1
                };
                cachedSession = new InferenceSession(path, cpu);
                cachedProvider = "CPU";
            }

            cachedModelId = model.Id;
            return (cachedSession, cachedProvider);
        }
    }

    public (Bitmap Result, string Provider, long ElapsedMs) RemoveBackground(
        Bitmap source, CutoutModelSpec model, CancellationToken ct, bool allowCpuFallback = true, Action<string>? onStatus = null)
    {
        ct.ThrowIfCancellationRequested();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var (session, provider) = GetSession(model, onStatus, allowCpuFallback);
        ct.ThrowIfCancellationRequested();
        onStatus?.Invoke($"正在使用 {model.Name} 抠图（{provider}）…");

        const int inputSize = 1024;
        var inputMeta = session.InputMetadata.First();
        var inputName = inputMeta.Key;
        var inputValue = CreateInputValue(source, inputName, inputMeta.Value.ElementType, inputSize, model.Mean, model.Std);

        ct.ThrowIfCancellationRequested();
        IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results;
        try
        {
            results = session.Run([inputValue]);
        }
        catch (OnnxRuntimeException) when (provider != "CPU")
        {
            if (!allowCpuFallback)
                throw new InvalidOperationException("显卡显存不足或 DirectML 算子不兼容，已停止以避免 CPU 满载。请降低分辨率上限或换用 BEN2 / ISNet Anime / RMBG-1.4。");
            (session, provider) = ForceCpuSession(model);
            inputMeta = session.InputMetadata.First();
            inputName = inputMeta.Key;
            inputValue = CreateInputValue(source, inputName, inputMeta.Value.ElementType, inputSize, model.Mean, model.Std);
            results = session.Run([inputValue]);
        }
        using (results)
        {
            var (vals, outW, outH) = ReadMaskOutput(results.First(), inputSize, model.ApplySigmoid);
            ct.ThrowIfCancellationRequested();

            using var maskSmall = BuildMaskBitmap(vals, outW, outH);
            var result = ApplyMask(source, maskSmall);
            watch.Stop();
            return (result, provider, watch.ElapsedMilliseconds);
        }
    }

    static NamedOnnxValue CreateInputValue(Bitmap src, string name, Type elementType, int size, float[] mean, float[] std)
    {
        var tensor = Preprocess(src, size, mean, std);
        if (elementType == typeof(Float16))
        {
            var srcSpan = tensor.Buffer.Span;
            var fp16 = new DenseTensor<Float16>([1, 3, size, size]);
            var dstSpan = fp16.Buffer.Span;
            for (int i = 0; i < srcSpan.Length; i++)
                dstSpan[i] = (Float16)srcSpan[i];
            return NamedOnnxValue.CreateFromTensor(name, fp16);
        }
        return NamedOnnxValue.CreateFromTensor(name, tensor);
    }

    static (float[] Values, int Width, int Height) ReadMaskOutput(DisposableNamedOnnxValue value, int fallbackSize, bool sigmoid)
    {
        if (value.AsTensor<float>() is Tensor<float> f32)
        {
            int h = f32.Dimensions.Length >= 2 ? f32.Dimensions[^2] : fallbackSize;
            int w = f32.Dimensions.Length >= 1 ? f32.Dimensions[^1] : fallbackSize;
            int total = w * h;
            float[] vals = new float[total];
            if (f32 is DenseTensor<float> dense && dense.Buffer.Length >= total)
            {
                var span = dense.Buffer.Span;
                for (int i = 0; i < total; i++)
                {
                    float raw = span[i];
                    vals[i] = sigmoid ? 1f / (1f + MathF.Exp(-Math.Clamp(raw, -40f, 40f))) : raw;
                }
            }
            else
            {
                int i = 0;
                foreach (var raw in f32)
                {
                    if (i >= total) break;
                    vals[i++] = sigmoid ? 1f / (1f + MathF.Exp(-Math.Clamp(raw, -40f, 40f))) : raw;
                }
            }
            return (vals, w, h);
        }

        if (value.AsTensor<Float16>() is Tensor<Float16> f16)
        {
            int h = f16.Dimensions.Length >= 2 ? f16.Dimensions[^2] : fallbackSize;
            int w = f16.Dimensions.Length >= 1 ? f16.Dimensions[^1] : fallbackSize;
            int total = w * h;
            float[] vals = new float[total];
            if (f16 is DenseTensor<Float16> dense && dense.Buffer.Length >= total)
            {
                var span = dense.Buffer.Span;
                for (int i = 0; i < total; i++)
                {
                    float raw = (float)span[i];
                    vals[i] = sigmoid ? 1f / (1f + MathF.Exp(-Math.Clamp(raw, -40f, 40f))) : raw;
                }
            }
            else
            {
                int i = 0;
                foreach (var raw16 in f16)
                {
                    if (i >= total) break;
                    float raw = (float)raw16;
                    vals[i++] = sigmoid ? 1f / (1f + MathF.Exp(-Math.Clamp(raw, -40f, 40f))) : raw;
                }
            }
            return (vals, w, h);
        }

        if (value.AsTensor<BFloat16>() is Tensor<BFloat16> bf16)
        {
            int h = bf16.Dimensions.Length >= 2 ? bf16.Dimensions[^2] : fallbackSize;
            int w = bf16.Dimensions.Length >= 1 ? bf16.Dimensions[^1] : fallbackSize;
            int total = w * h;
            float[] vals = new float[total];
            int i = 0;
            foreach (var rawBf in bf16)
            {
                if (i >= total) break;
                float raw = (float)rawBf;
                vals[i++] = sigmoid ? 1f / (1f + MathF.Exp(-Math.Clamp(raw, -40f, 40f))) : raw;
            }
            return (vals, w, h);
        }

        throw new NotSupportedException($"暂不支持的模型输出张量类型：{value.ElementType}。");
    }

    static DenseTensor<float> Preprocess(Bitmap src, int size, float[] mean, float[] std)
    {
        using var resized = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(resized))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Black);
            g.DrawImage(src, 0, 0, size, size);
        }

        var data = resized.LockBits(new Rectangle(0, 0, size, size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        byte[] bytes = new byte[Math.Abs(data.Stride) * size];
        Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
        int stride = data.Stride;
        resized.UnlockBits(data);

        var tensor = new DenseTensor<float>([1, 3, size, size]);
        var span = tensor.Buffer.Span;
        int plane = size * size;
        float m0 = mean[0], m1 = mean[1], m2 = mean[2];
        float s0 = std[0], s1 = std[1], s2 = std[2];

        for (int y = 0; y < size; y++)
        {
            int row = y * stride;
            int outRow = y * size;
            for (int x = 0; x < size; x++)
            {
                int idx = row + x * 4;
                float b = bytes[idx] / 255f;
                float g = bytes[idx + 1] / 255f;
                float r = bytes[idx + 2] / 255f;
                int p = outRow + x;
                span[p] = (r - m0) / s0;
                span[plane + p] = (g - m1) / s1;
                span[plane * 2 + p] = (b - m2) / s2;
            }
        }
        return tensor;
    }

    static Bitmap BuildMaskBitmap(float[] vals, int w, int h)
    {
        int total = w * h;
        float min = float.MaxValue, max = float.MinValue;
        for (int i = 0; i < total; i++)
        {
            float v = vals[i];
            if (v < min) min = v;
            if (v > max) max = v;
        }
        float range = max - min;
        var mask = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var data = mask.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        byte[] bytes = new byte[Math.Abs(data.Stride) * h];
        int stride = data.Stride;

        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            int srcRow = y * w;
            for (int x = 0; x < w; x++)
            {
                float norm = range > 1e-5f ? (vals[srcRow + x] - min) / range : vals[srcRow + x];
                byte a = (byte)Math.Clamp((int)MathF.Round(norm * 255f), 0, 255);
                int idx = row + x * 4;
                bytes[idx] = a;
                bytes[idx + 1] = a;
                bytes[idx + 2] = a;
                bytes[idx + 3] = 255;
            }
        }
        Marshal.Copy(bytes, 0, data.Scan0, bytes.Length);
        mask.UnlockBits(data);
        return mask;
    }

    static Bitmap ApplyMask(Bitmap source, Bitmap maskSmall)
    {
        int w = source.Width, h = source.Height;
        using var maskFull = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(maskFull))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(maskSmall, 0, 0, w, h);
        }

        var result = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(result))
            g.DrawImage(source, 0, 0, w, h);

        var dstData = result.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        var mskData = maskFull.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte[] dst = new byte[Math.Abs(dstData.Stride) * h];
            byte[] msk = new byte[Math.Abs(mskData.Stride) * h];
            Marshal.Copy(dstData.Scan0, dst, 0, dst.Length);
            Marshal.Copy(mskData.Scan0, msk, 0, msk.Length);
            int dStride = dstData.Stride, mStride = mskData.Stride;

            for (int y = 0; y < h; y++)
            {
                int dRow = y * dStride;
                int mRow = y * mStride;
                for (int x = 0; x < w; x++)
                {
                    int di = dRow + x * 4;
                    int mi = mRow + x * 4;
                    byte alpha = msk[mi];
                    byte origAlpha = dst[di + 3];
                    dst[di + 3] = (byte)((alpha * origAlpha) / 255);
                }
            }
            Marshal.Copy(dst, 0, dstData.Scan0, dst.Length);
        }
        finally
        {
            result.UnlockBits(dstData);
            maskFull.UnlockBits(mskData);
        }
        return result;
    }

    public void Dispose()
    {
        lock (sessionLock)
        {
            cachedSession?.Dispose();
            cachedSession = null;
            cachedModelId = null;
        }
    }
}
