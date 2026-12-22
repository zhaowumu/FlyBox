using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace FlyBox;

internal record Session(string Process, string Network, string Type, string Address, int Port,
    string Destination, int DestinationPort, string Chain, string Rule, string Id, string Host,
    long Down = 0, long Up = 0, DateTimeOffset Started = default, string RulePayload = "");
internal record Controller(string Mode, bool Tun, string Device, int[] Ports,
    Session[] Sessions, long Download, long Upload, bool HasSessions, string Name = VergeClient.Name, bool TunKnown = true)
{
    public string ShortName => Name == VergeClient.Name ? "Verge Rev" : "Clash for Windows";
}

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
    internal static string? FindPipe()
    {
        try
        {
            if (File.Exists(@"\\.\pipe\verge-mihomo")) return "verge-mihomo";
            foreach (var path in Directory.EnumerateFiles(@"\\.\pipe\", "verge-mihomo-*"))
            {
                var name = Path.GetFileName(path);
                if (!string.IsNullOrEmpty(name)) return name;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    static readonly HttpClient http = OpenPipe();
    internal static HttpClient OpenPipe() => new(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
        ConnectCallback = async (_, ct) =>
        {
            var pipe = new NamedPipeClientStream(".", FindPipe() ?? "verge-mihomo", PipeDirection.InOut,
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
            long.TryParse(Field(item, "download"), out long received);
            long.TryParse(Field(item, "upload"), out long sent);
            DateTimeOffset.TryParse(Field(item, "start"), out var started);
            sessions.Add(new(name, Field(meta, "network"), Field(meta, "type"), Field(meta, "sourceIP"),
                Port(meta, "sourcePort"), Field(meta, "destinationIP"), Port(meta, "destinationPort"),
                chain.Length > 0 ? chain : "出口未知", Field(item, "rule"), Field(item, "id"), Field(meta, "host"), received, sent, started,
                Field(item,"rulePayload")));
        }
        return new(mode, bool.TryParse(Field(tun, "enable"), out var enabled) && enabled,
            Field(tun, "device"), ports, sessions.ToArray(), down, up, available, TunKnown: bool.TryParse(Field(tun,"enable"),out _));
    }

    public static Task<Controller?> Read(CancellationToken ct) => ReadApi(http, ct);

    // Fall back to the current user's local CFW controller only. Verify the server end of
    // this exact TCP connection before HttpClient is allowed to write an authorization header.
    public static async Task<Controller?> ReadClassic(SystemView os, CancellationToken ct)
    {
        using var local = OpenClassic(os);
        if (local == null) return null;
        var result = await ReadApi(local,ct);
        return result == null ? null : result with {Name = "Clash for Windows"};
    }

    internal static HttpClient? OpenClassic(SystemView os)
    {
        const string classic = "Clash for Windows";
        if (!os.Clients.Contains(classic)) return null;
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".config", "clash", "config.yaml");
            int port = 0;
            string token = "";
            foreach (var line in File.ReadLines(path).Take(150))
            {
                var match = Regex.Match(line, @"^external-controller:\s*(?:127\.0\.0\.1|localhost):(\d{1,5})\s*$");
                if (match.Success) port = int.Parse(match.Groups[1].Value);
                if (line.StartsWith("secret:", StringComparison.Ordinal)) token = line[7..].Trim().Trim('"','\'');
            }
            bool IsCore(SocketRow r) => r.Local == "127.0.0.1" && r.Port == port &&
                r.App.ToLowerInvariant() is "clash-win64" or "clash-win32";
            if (port is < 1 or > 65535 || !os.Rows.Any(r=>r.Listener && IsCore(r))) return null;
            var local = new HttpClient(new SocketsHttpHandler {
                UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
                ConnectCallback = async (_, cancel) =>
                {
                    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    try
                    {
                        await socket.ConnectAsync(IPAddress.Loopback,port,cancel);
                        int from = ((IPEndPoint)socket.LocalEndPoint!).Port;
                        if (!WindowsNetwork.LocalTcpRows().Any(r=>IsCore(r) && r.Target == from && r.Remote == "127.0.0.1"))
                            throw new IOException();
                        return new NetworkStream(socket,ownsSocket:true);
                    }
                    catch { socket.Dispose(); throw; }
                }
            }) { BaseAddress = new Uri($"http://127.0.0.1:{port}/"), Timeout = TimeSpan.FromSeconds(2),
                MaxResponseContentBufferSize = 16 * 1024 * 1024 };
            if (token.Length > 0) local.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",token);
            return local;
        }
        catch (Exception e) when (Unavailable(e) || e is FormatException or ArgumentException) { return null; }
    }

    static async Task<Controller?> ReadApi(HttpClient client, CancellationToken ct)
    {
        try
        {
            using var config = JsonDocument.Parse(await client.GetByteArrayAsync("configs", ct));
            try
            {
                using var data = JsonDocument.Parse(await client.GetByteArrayAsync("connections", ct));
                return Parse(config.RootElement, data.RootElement);
            }
            catch (Exception e) when (Unavailable(e)) { return Parse(config.RootElement, default); }
        }
        catch (Exception e) when (Unavailable(e)) { return null; }
    }
    static bool Unavailable(Exception e) => e is HttpRequestException or IOException or OperationCanceledException
        or JsonException or TimeoutException or InvalidOperationException or UnauthorizedAccessException;
}
