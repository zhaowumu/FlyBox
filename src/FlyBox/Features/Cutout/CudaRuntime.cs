using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;

namespace FlyBox;

internal sealed record CudaEnvStatus(
    bool IsNvidiaGpu,
    bool HasOrtCuda,
    bool HasCuda12,
    bool HasCudnn9,
    string InstallDir,
    string[] ExternalBinDirs,
    string[] MissingItems)
{
    public bool Ready => IsNvidiaGpu && HasOrtCuda && HasCuda12 && HasCudnn9;
}

internal static class CudaRuntime
{
    const string OrtVersion = "1.24.4";
    const string OrtGpuNugetUrl =
        $"https://api.nuget.org/v3-flatcontainer/microsoft.ml.onnxruntime.gpu.windows/{OrtVersion}/microsoft.ml.onnxruntime.gpu.windows.{OrtVersion}.nupkg";

    static readonly string[] OrtCudaDlls =
    [
        "onnxruntime.dll",
        "onnxruntime_providers_shared.dll",
        "onnxruntime_providers_cuda.dll"
    ];

    static readonly (string Dll, string PyPiPackage, string Label)[] Cuda12Requirements =
    [
        ("cudart64_12.dll", "nvidia-cuda-runtime-cu12", "CUDA Runtime 12"),
        ("cublas64_12.dll", "nvidia-cublas-cu12", "cuBLAS 12"),
        ("cufft64_11.dll", "nvidia-cufft-cu12", "cuFFT 12"),
        ("curand64_10.dll", "nvidia-curand-cu12", "cuRAND 12"),
        ("nvrtc64_120_0.dll", "nvidia-cuda-nvrtc-cu12", "NVRTC 12"),
        ("nvJitLink_120_0.dll", "nvidia-nvjitlink-cu12", "nvJitLink 12")
    ];

    static readonly object ResolverLock = new();
    static bool ortInitialized;
    static bool ortUsingCuda;
    static bool resolverRegistered;
    static string? activeCudaDir;

    public static bool IsOrtInitialized { get { lock (ResolverLock) return ortInitialized; } }
    public static bool IsUsingCuda { get { lock (ResolverLock) return ortUsingCuda; } }
    public static bool NeedsRestartForCuda(string storageRoot, GpuInfo gpu, string? extraExternalDir = null)
    {
        lock (ResolverLock)
            return ortInitialized && !ortUsingCuda && Detect(storageRoot, gpu, extraExternalDir).Ready;
    }

    public static string GetInstallDir(string storageRoot) => Path.Combine(storageRoot, "cuda");

    public static bool IsNvidia(GpuInfo gpu) =>
        gpu.HasGpu && (gpu.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
            || gpu.Name.Contains("GeForce", StringComparison.OrdinalIgnoreCase)
            || gpu.Name.Contains("RTX", StringComparison.OrdinalIgnoreCase)
            || gpu.Name.Contains("GTX", StringComparison.OrdinalIgnoreCase)
            || gpu.Name.Contains("Quadro", StringComparison.OrdinalIgnoreCase)
            || gpu.Name.Contains("Tesla", StringComparison.OrdinalIgnoreCase));

    public static CudaEnvStatus Detect(string storageRoot, GpuInfo gpu, string? extraExternalDir = null)
    {
        bool nvidia = IsNvidia(gpu);
        string dir = GetInstallDir(storageRoot);
        var extDirs = FindExternalCudaDirs(storageRoot, extraExternalDir);
        var searchDirs = new List<string> { dir };
        searchDirs.AddRange(extDirs);

        string? ortDir = searchDirs.FirstOrDefault(d => OrtCudaDlls.All(dll => File.Exists(Path.Combine(d, dll))));
        bool hasOrt = ortDir != null;
        bool hasCuda12 = Cuda12Requirements.All(req => HasDllIn(searchDirs, req.Dll));
        bool hasCudnn9 = HasDllIn(searchDirs, "cudnn64_9.dll");

        var missing = new List<string>();
        if (!hasOrt) missing.Add("ONNX CUDA 运行库");
        if (!hasCuda12) missing.Add("CUDA 12 运行库");
        if (!hasCudnn9) missing.Add("cuDNN 9");

        return new(nvidia, hasOrt, hasCuda12, hasCudnn9, ortDir ?? dir, extDirs.ToArray(), missing.ToArray());
    }

    public static bool EnsureNativeResolver(string storageRoot, GpuInfo gpu, string? extraExternalDir = null)
    {
        lock (ResolverLock)
        {
            if (ortInitialized) return ortUsingCuda;

            var status = Detect(storageRoot, gpu, extraExternalDir);
            if (status.Ready)
            {
                var pathDirs = new List<string> { status.InstallDir };
                pathDirs.AddRange(status.ExternalBinDirs);
                PrependProcessPath(pathDirs);
                activeCudaDir = status.InstallDir;

                if (!resolverRegistered)
                {
                    NativeLibrary.SetDllImportResolver(typeof(InferenceSession).Assembly, ResolveOnnxRuntime);
                    resolverRegistered = true;
                }
                ortUsingCuda = true;
            }
            else
            {
                ortUsingCuda = false;
            }

            ortInitialized = true;
            return ortUsingCuda;
        }
    }

    static IntPtr ResolveOnnxRuntime(string libraryName, System.Reflection.Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (activeCudaDir != null &&
            (libraryName.Equals("onnxruntime", StringComparison.OrdinalIgnoreCase) ||
             libraryName.Equals("onnxruntime.dll", StringComparison.OrdinalIgnoreCase)))
        {
            string full = Path.Combine(activeCudaDir, "onnxruntime.dll");
            if (File.Exists(full) && NativeLibrary.TryLoad(full, out var handle))
                return handle;
        }
        return IntPtr.Zero;
    }

    static void PrependProcessPath(IEnumerable<string> dirs)
    {
        string current = Environment.GetEnvironmentVariable("PATH") ?? "";
        var existing = new HashSet<string>(
            current.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim().TrimEnd('\\')),
            StringComparer.OrdinalIgnoreCase);

        var toAdd = new List<string>();
        foreach (var d in dirs)
        {
            if (string.IsNullOrWhiteSpace(d) || !Directory.Exists(d)) continue;
            string norm = d.Trim().TrimEnd('\\');
            if (existing.Add(norm)) toAdd.Add(norm);
        }
        if (toAdd.Count > 0)
            Environment.SetEnvironmentVariable("PATH", string.Join(";", toAdd) + ";" + current);
    }

    static List<string> FindExternalCudaDirs(string storageRoot, string? extraExternalDir)
    {
        var dirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddIfExists(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            string norm = p.Trim().TrimEnd('\\');
            if (Directory.Exists(norm) && seen.Add(norm)) dirs.Add(norm);
        }

        // 1. 用户手动指定的外部 CUDA / cuDNN 目录（优先复用）
        if (!string.IsNullOrWhiteSpace(extraExternalDir))
        {
            AddIfExists(extraExternalDir);
            AddIfExists(Path.Combine(extraExternalDir, "bin"));
        }

        // 2. 兼容旧版目录（存储目录\Engines\cuda 及软件目录\Data\cuda）
        AddIfExists(Path.Combine(storageRoot, "Engines", "cuda"));
        AddIfExists(Path.Combine(AppContext.BaseDirectory, "Data", "cuda"));
        AddIfExists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlyBox", "Engines", "cuda"));

        // 3. 系统 CUDA_PATH 与 NVIDIA 官方安装目录
        string? cudaPath = Environment.GetEnvironmentVariable("CUDA_PATH");
        if (!string.IsNullOrWhiteSpace(cudaPath))
        {
            AddIfExists(Path.Combine(cudaPath, "bin"));
            AddIfExists(cudaPath);
        }

        string toolkitRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA GPU Computing Toolkit", "CUDA");
        if (Directory.Exists(toolkitRoot))
        {
            foreach (var v in Directory.GetDirectories(toolkitRoot, "v12.*").OrderByDescending(x => x))
                AddIfExists(Path.Combine(v, "bin"));
        }

        string cudnnRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA", "CUDNN");
        if (Directory.Exists(cudnnRoot))
        {
            foreach (var v in Directory.GetDirectories(cudnnRoot, "v9.*").OrderByDescending(x => x))
            {
                string bin = Path.Combine(v, "bin");
                if (!Directory.Exists(bin)) continue;
                foreach (var sub in Directory.GetDirectories(bin, "12.*").OrderByDescending(x => x))
                    AddIfExists(sub);
                AddIfExists(bin);
            }
        }

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var entry in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = entry.Trim();
            if (trimmed.Contains("CUDA", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains("cuDNN", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
            {
                AddIfExists(trimmed);
            }
        }
        return dirs;
    }

    static bool HasDllIn(IEnumerable<string> dirs, string dll) =>
        dirs.Any(d => File.Exists(Path.Combine(d, dll)));

    public static void Uninstall(string storageRoot)
    {
        lock (ResolverLock)
        {
            if (ortUsingCuda)
                throw new InvalidOperationException("当前进程正在使用 CUDA 运行库，请先退出 FlyBox 或重开后再删除，或直接打开目录手动删除。");
        }
        string dir = GetInstallDir(storageRoot);
        if (Directory.Exists(dir))
            Directory.Delete(dir, true);
        string legacy = Path.Combine(storageRoot, "Engines", "cuda");
        if (Directory.Exists(legacy))
            Directory.Delete(legacy, true);
    }

    public static async Task InstallAsync(
        string storageRoot,
        GpuInfo gpu,
        MediaOptions network,
        IProgress<(double Percent, string Text)>? progress,
        CancellationToken ct,
        string? extraExternalDir = null)
    {
        var status = Detect(storageRoot, gpu, extraExternalDir);
        if (!status.IsNvidiaGpu)
            throw new InvalidOperationException("未检测到 NVIDIA 显卡，无法安装 CUDA 加速环境。");

        string destDir = GetInstallDir(storageRoot);
        Directory.CreateDirectory(destDir);
        var searchDirs = new List<string> { destDir };
        searchDirs.AddRange(status.ExternalBinDirs);

        var tasks = new List<(string Label, Func<HttpClient, Task<string>> GetUrl, Func<string, bool> EntryFilter)>();

        if (!status.HasOrtCuda)
        {
            tasks.Add((
                "ONNX CUDA 运行库",
                _ => Task.FromResult(OrtGpuNugetUrl),
                entry => entry.StartsWith("runtimes/win-x64/native/", StringComparison.OrdinalIgnoreCase)
                    && entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)));
        }

        foreach (var req in Cuda12Requirements)
        {
            if (HasDllIn(searchDirs, req.Dll)) continue;
            string pkg = req.PyPiPackage;
            tasks.Add((
                req.Label,
                client => ResolvePyPiWin64WheelAsync(client, pkg, ct),
                entry => entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)));
        }

        if (!status.HasCudnn9)
        {
            tasks.Add((
                "cuDNN 9 运行库",
                client => ResolvePyPiWin64WheelAsync(client, "nvidia-cudnn-cu12", ct),
                entry => entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)));
        }

        if (tasks.Count == 0)
        {
            progress?.Report((100, "CUDA 加速环境已全部就绪。"));
            return;
        }

        string tempRoot = Path.Combine(destDir, ".tmp-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        try
        {
            for (int idx = 0; idx < tasks.Count; idx++)
            {
                ct.ThrowIfCancellationRequested();
                var (label, getUrl, entryFilter) = tasks[idx];
                double basePct = idx * 100.0 / tasks.Count;
                double slice = 100.0 / tasks.Count;

                progress?.Report((basePct, $"[{idx + 1}/{tasks.Count}] 正在获取 {label} 下载地址…"));
                string url;
                using (var metaClient = CreateHttp(network, new Uri("https://pypi.org/")))
                    url = await getUrl(metaClient);

                string archivePath = Path.Combine(tempRoot, $"pkg_{idx}.zip");
                using (var dlClient = CreateHttp(network, new Uri(url)))
                {
                    using var resp = await dlClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                    resp.EnsureSuccessStatusCode();
                    long? total = resp.Content.Headers.ContentLength;
                    await using var src = await resp.Content.ReadAsStreamAsync(ct);
                    await using var dst = new FileStream(archivePath, FileMode.Create, FileAccess.Write, FileShare.None, 131072, true);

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
                        double frac = total > 0 ? Math.Clamp(received / (double)total.Value, 0, 1) : 0;
                        double overall = basePct + frac * slice * 0.85;
                        string sizeText = total > 0
                            ? $"{received / 1048576.0:0.0} / {total.Value / 1048576.0:0.0} MB（{frac * 100:0}%）"
                            : $"{received / 1048576.0:0.0} MB";
                        progress?.Report((overall, $"[{idx + 1}/{tasks.Count}] 正在下载 {label}：{sizeText}"));
                    }
                }

                ct.ThrowIfCancellationRequested();
                progress?.Report((basePct + slice * 0.9, $"[{idx + 1}/{tasks.Count}] 正在解压 {label}…"));
                await Task.Run(() => ExtractDlls(archivePath, destDir, entryFilter, ct), ct);
                try { File.Delete(archivePath); } catch { }
            }

            var finalStatus = Detect(storageRoot, gpu, extraExternalDir);
            if (!finalStatus.Ready)
                throw new InvalidOperationException("安装后仍缺少必要文件：" + string.Join("、", finalStatus.MissingItems));

            progress?.Report((100, "CUDA 加速环境安装完成！"));
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    static void ExtractDlls(string zipPath, string destDir, Func<string, bool> filter, CancellationToken ct)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.Name)) continue;
            string norm = entry.FullName.Replace('\\', '/');
            if (!filter(norm)) continue;

            string outFile = Path.Combine(destDir, Path.GetFileName(entry.Name));
            string tmpFile = outFile + ".tmp";
            entry.ExtractToFile(tmpFile, true);
            File.Move(tmpFile, outFile, true);
        }
    }

    static async Task<string> ResolvePyPiWin64WheelAsync(HttpClient client, string packageName, CancellationToken ct)
    {
        string json = await client.GetStringAsync($"https://pypi.org/pypi/{packageName}/json", ct);
        using var doc = JsonDocument.Parse(json);

        static string? PickWin64Url(JsonElement array)
        {
            if (array.ValueKind != JsonValueKind.Array) return null;
            foreach (var item in array.EnumerateArray())
            {
                if (item.TryGetProperty("yanked", out var yanked) && yanked.ValueKind == JsonValueKind.True)
                    continue;
                string? filename = item.TryGetProperty("filename", out var fn) ? fn.GetString() : null;
                string? url = item.TryGetProperty("url", out var u) ? u.GetString() : null;
                if (!string.IsNullOrWhiteSpace(filename) && !string.IsNullOrWhiteSpace(url) &&
                    filename.EndsWith("win_amd64.whl", StringComparison.OrdinalIgnoreCase))
                {
                    return url;
                }
            }
            return null;
        }

        if (doc.RootElement.TryGetProperty("urls", out var urls))
        {
            string? latest = PickWin64Url(urls);
            if (latest != null) return latest;
        }

        if (doc.RootElement.TryGetProperty("releases", out var releases) && releases.ValueKind == JsonValueKind.Object)
        {
            string? bestUrl = null;
            foreach (var rel in releases.EnumerateObject())
            {
                string? candidate = PickWin64Url(rel.Value);
                if (candidate != null) bestUrl = candidate;
            }
            if (bestUrl != null) return bestUrl;
        }

        throw new InvalidOperationException($"未能从 PyPI 获取 {packageName} 的 Windows x64 运行库地址。");
    }

    static HttpClient CreateHttp(MediaOptions network, Uri target)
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
}
