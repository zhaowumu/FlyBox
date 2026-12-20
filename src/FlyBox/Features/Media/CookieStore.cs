using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace FlyBox;

internal static class CookieStore
{
    public static string FilePath(string root) => Path.Combine(root, "cookies.txt");

    public static bool ValidFile(string? path)
        => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\") && File.Exists(path);

    public static (bool Ok, string Message, string[] Domains) ImportText(string root, string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return (false, "内容为空，请先复制或选择 Netscape 格式的 cookies.txt。", []);
        if (raw.Length > 2 * 1024 * 1024)
            return (false, "Cookie 文件过大（超过 2 MB），请只导出需要的站点。", []);

        var lines = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        List<string> valid = [];
        HashSet<string> domains = new(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            bool httpOnly = line.StartsWith("#HttpOnly_", StringComparison.OrdinalIgnoreCase);
            if (line.StartsWith('#') && !httpOnly) continue;
            var check = httpOnly ? line[10..] : line;
            var cols = check.Split('\t');
            if (cols.Length < 7) continue;
            var domain = cols[0].Trim().TrimStart('.');
            if (domain.Length == 0 || domain.Contains(' ')) continue;
            valid.Add(line);
            domains.Add(domain);
        }

        if (valid.Count == 0)
            return (false, "未识别到有效的 Netscape Cookie 记录，请使用 Get cookies.txt LOCALLY 等扩展导出。", []);

        Directory.CreateDirectory(root);
        string target = FilePath(root);
        string temp = target + ".tmp";
        var content = "# Netscape HTTP Cookie File\n" + string.Join("\n", valid) + "\n";
        File.WriteAllText(temp, content, new UTF8Encoding(false));
        File.Move(temp, target, true);
        var list = domains.OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToArray();
        return (true, $"已导入 {valid.Count} 条 Cookie（{FormatDomains(list)}）。", list);
    }

    public static (bool Ok, string Message, string[] Domains) ImportFile(string root, string sourcePath)
    {
        if (!File.Exists(sourcePath))
            return (false, "找不到所选文件。", []);
        var info = new FileInfo(sourcePath);
        if (info.Length > 2 * 1024 * 1024)
            return (false, "文件超过 2 MB，请只导出需要的站点 Cookie。", []);
        return ImportText(root, File.ReadAllText(sourcePath, Encoding.UTF8));
    }

    public static string Describe(string? path)
    {
        if (!ValidFile(path)) return "未导入";
        try
        {
            HashSet<string> domains = new(StringComparer.OrdinalIgnoreCase);
            int count = 0;
            foreach (var rawLine in File.ReadLines(path!))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                bool httpOnly = line.StartsWith("#HttpOnly_", StringComparison.OrdinalIgnoreCase);
                if (line.StartsWith('#') && !httpOnly) continue;
                var cols = (httpOnly ? line[10..] : line).Split('\t');
                if (cols.Length < 7) continue;
                var domain = cols[0].Trim().TrimStart('.');
                if (domain.Length > 0) { domains.Add(domain); count++; }
            }
            if (count == 0) return "文件无效，请重新导入";
            var list = domains.OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToArray();
            return $"已就绪 · {count} 条（{FormatDomains(list)}）";
        }
        catch { return "无法读取，请重新导入"; }
    }

    public static void Clear(string root, string? currentPath)
    {
        string managed = FilePath(root);
        try { if (File.Exists(managed)) File.Delete(managed); } catch { }
        if (!string.IsNullOrWhiteSpace(currentPath) &&
            string.Equals(Path.GetFullPath(currentPath), Path.GetFullPath(managed), StringComparison.OrdinalIgnoreCase))
            return;
    }

    static string FormatDomains(string[] domains)
    {
        if (domains.Length == 0) return "未知站点";
        if (domains.Length <= 3) return string.Join("、", domains);
        return $"{domains[0]}、{domains[1]} 等 {domains.Length} 个站点";
    }
}
