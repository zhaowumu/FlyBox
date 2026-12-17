using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net.Http;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace FlyBox;

internal record Session(string Process, string Network, string Type, string Address, int Port,
    string Destination, int DestinationPort, string Chain, string Rule, string Id, string Host);
internal record Controller(string Mode, bool Tun, string Device, int[] Ports,
    Session[] Sessions, long Download, long Upload, bool HasSessions);

internal static class VergeClient
{
    public const string Name = "Clash Verge Rev";
    public const string InstallerArgs = "install --id ClashVergeRev.ClashVergeRev --exact --source winget --no-upgrade";
    public static string Winget => Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe");

    public static bool Valid(string? path) => !string.IsNullOrWhiteSpace(path) &&
        Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\") &&
        Path.GetFileName(path).Equals("clash-verge.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path);

    public static string? Discover()
    {
        string? running = null;
        foreach (var p in Process.GetProcessesByName("clash-verge"))
        {
            using (p)
            {
                try { running ??= p.MainModule?.FileName; }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            }
        }
        if (Valid(running)) return running;
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        foreach (var prefix in new[] { @"SOFTWARE\", @"SOFTWARE\WOW6432Node\" })
        {
            try
            {
                using var apps = hive.OpenSubKey(prefix + @"Microsoft\Windows\CurrentVersion\Uninstall");
                if (apps == null) continue;
                foreach (var id in apps.GetSubKeyNames())
                {
                    using var entry = apps.OpenSubKey(id);
                    if (entry?.GetValue("DisplayName") is not ("Clash Verge" or Name)) continue;
                    var folder = entry.GetValue("InstallLocation") as string;
                    if (!string.IsNullOrWhiteSpace(folder))
                    {
                        var path = Path.Combine(folder.Trim('"'), "clash-verge.exe");
                        if (Valid(path)) return path;
                    }
                    var icon = (entry.GetValue("DisplayIcon") as string)?.Split(',')[0].Trim('"');
                    if (Valid(icon)) return icon;
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException) { }
        }
        return new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.ProgramFilesX86 }.SelectMany(f => new[] { "Clash Verge", @"Programs\Clash Verge", "Clash Verge Rev" },
                (f, d) => Path.Combine(Environment.GetFolderPath(f), d, "clash-verge.exe")).FirstOrDefault(Valid);
    }

    // The controller is a local Windows pipe. Never send requests to a system proxy or follow redirects.
    static readonly HttpClient http = new(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
        ConnectCallback = async (_, ct) =>
        {
            var pipe = new NamedPipeClientStream(".", "verge-mihomo", PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            try { await pipe.ConnectAsync(850, ct); return pipe; }
            catch { pipe.Dispose(); throw; }
        }
    }) { BaseAddress = new Uri("http://localhost/"), Timeout = TimeSpan.FromSeconds(3),
        MaxResponseContentBufferSize = 16 * 1024 * 1024 };

    static string Field(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var item) ? item.ToString() : "";
    static int Port(JsonElement value, string key) =>
        int.TryParse(Field(value, key), out int n) && n is > 0 and <= 65535 ? n : 0;

    internal static Controller Parse(JsonElement config, JsonElement data)
    {
        string mode = Field(config, "mode").ToLowerInvariant() switch
        {
            "rule" => "规则", "global" => "全局", "direct" => "直连", _ => "未知"
        };
        config.TryGetProperty("tun", out var tun);
        var ports = new[] { "mixed-port", "port", "socks-port" }.Select(k => Port(config, k))
            .Where(n => n != 0).Distinct().ToArray();
        List<Session> sessions = [];
        long.TryParse(Field(data, "downloadTotal"), out long down);
        long.TryParse(Field(data, "uploadTotal"), out long up);
        bool available = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("connections", out _);
        if (available && data.GetProperty("connections") is { ValueKind: JsonValueKind.Array } items)
        foreach (var item in items.EnumerateArray())
        {
            if (!item.TryGetProperty("metadata", out var meta)) continue;
            var name = Field(meta, "process");
            if (name.Length == 0) name = Field(meta, "processPath");
            name = Path.GetFileName(name);
            var chain = item.TryGetProperty("chains", out var c) && c.ValueKind == JsonValueKind.Array ?
                string.Join(" → ", c.EnumerateArray().Reverse().Select(v => v.ToString())) : "";
            sessions.Add(new(name, Field(meta, "network"), Field(meta, "type"), Field(meta, "sourceIP"),
                Port(meta, "sourcePort"), Field(meta, "destinationIP"), Port(meta, "destinationPort"),
                chain.Length > 0 ? chain : "出口未知", Field(item, "rule"), Field(item, "id"), Field(meta, "host")));
        }
        return new(mode, bool.TryParse(Field(tun, "enable"), out var enabled) && enabled,
            Field(tun, "device"), ports, sessions.ToArray(), down, up, available);
    }

    public static async Task<Controller?> Read(CancellationToken ct)
    {
        try
        {
            using var config = JsonDocument.Parse(await http.GetByteArrayAsync("configs", ct));
            try
            {
                using var data = JsonDocument.Parse(await http.GetByteArrayAsync("connections", ct));
                return Parse(config.RootElement, data.RootElement);
            }
            catch (Exception e) when (Unavailable(e)) { return Parse(config.RootElement, default); }
        }
        catch (Exception e) when (Unavailable(e)) { return null; }
    }
    static bool Unavailable(Exception e) => e is HttpRequestException or IOException or OperationCanceledException
        or JsonException or TimeoutException or InvalidOperationException or UnauthorizedAccessException;
}
