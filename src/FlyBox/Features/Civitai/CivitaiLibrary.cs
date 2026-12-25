using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace FlyBox;

internal sealed record CreatorLocalStats(int FileCount, int JsonCount, string Folder);

internal static class CivitaiLibrary
{
    static readonly HashSet<string> MediaExts = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".webp", ".mp4", ".gif" };

    public static string CacheFile(string root) => Path.Combine(root, "civitai-following.json");

    public static List<CivitaiCreator> LoadCache(string root)
    {
        try
        {
            string file = CacheFile(root);
            if (!File.Exists(file)) return [];
            return JsonSerializer.Deserialize<List<CivitaiCreator>>(File.ReadAllText(file)) ?? [];
        }
        catch { return []; }
    }

    public static void SaveCache(string root, List<CivitaiCreator> creators)
    {
        try
        {
            Directory.CreateDirectory(root);
            string file = CacheFile(root);
            string temp = file + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(creators));
            File.Move(temp, file, true);
        }
        catch { }
    }

    public static Dictionary<string, CreatorLocalStats> ScanLocalStats(string dataFolder)
    {
        Dictionary<string, CreatorLocalStats> stats = new(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(dataFolder) || !Directory.Exists(dataFolder)) return stats;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(dataFolder))
            {
                string name = Path.GetFileName(dir);
                if (string.IsNullOrWhiteSpace(name)) continue;
                int files = 0;
                int jsonCount = 0;
                try
                {
                    foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        var ext = Path.GetExtension(f);
                        if (MediaExts.Contains(ext)) files++;
                    }
                    var cache = Path.Combine(dir, "stats_cache.json");
                    if (File.Exists(cache))
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(cache));
                        if (doc.RootElement.TryGetProperty("json_count", out var jc) && jc.TryGetInt32(out int v))
                            jsonCount = v;
                    }
                    else
                    {
                        var dataJson = Path.Combine(dir, "data.json");
                        if (File.Exists(dataJson))
                        {
                            using var doc = JsonDocument.Parse(File.ReadAllText(dataJson));
                            if (doc.RootElement.TryGetProperty("images", out var imgs) && imgs.ValueKind == JsonValueKind.Array)
                                jsonCount = imgs.GetArrayLength();
                        }
                    }
                }
                catch { }
                stats[name] = new(files, jsonCount, dir);
            }
        }
        catch { }
        return stats;
    }

    public static (bool Ok, string Username, string ApiKey, string DataFolder, string Message) ReadLegacyIni(string iniPath)
    {
        if (!File.Exists(iniPath))
            return (false, "", "", "", "找不到所选配置文件。");
        string username = "", apiKey = "", dataRoot = "";
        foreach (var raw in File.ReadAllLines(iniPath))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';') || line.StartsWith('[')) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string k = line[..eq].Trim().ToLowerInvariant();
            string v = line[(eq + 1)..].Trim();
            if (k == "civitai_name") username = v;
            else if (k == "api_key") apiKey = v;
            else if (k == "data_root") dataRoot = v;
        }
        string folder = "";
        if (!string.IsNullOrWhiteSpace(dataRoot))
        {
            folder = Path.IsPathRooted(dataRoot)
                ? dataRoot
                : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(iniPath)!, dataRoot));
        }
        if (string.IsNullOrWhiteSpace(username) && string.IsNullOrWhiteSpace(apiKey) && string.IsNullOrWhiteSpace(folder))
            return (false, "", "", "", "未在文件中识别到 CivitaiSyncTool 配置项。");
        return (true, username, apiKey, folder, "已导入旧版配置。");
    }
}
