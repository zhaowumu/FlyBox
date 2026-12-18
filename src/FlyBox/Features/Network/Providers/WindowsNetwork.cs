using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace FlyBox;

internal record SocketRow(string App, int Pid, string Local, int Port, string Remote, int Target, bool Listener, bool Udp, bool Established = true);
internal record Endpoint(string Host, int Port)
{
    public bool Local => Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        (IPAddress.TryParse(Host, out var ip) && IPAddress.IsLoopback(ip));
    public string Label => Local ? $"本机 :{Port}" : $"远端 :{Port}";
    public static Endpoint? Parse(string input)
    {
        var text = input.Trim();
        if (!text.Contains("://")) text = "http://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Port is < 1 or > 65535) return null;
        return new(uri.IdnHost, uri.Port);
    }
}
internal record Adapter(string Name, int Hits, int Tests);
internal record SystemView(SocketRow[] Rows, string[] Clients, Endpoint[] Proxies, bool Enabled, bool Pac,
    Dictionary<string, Endpoint> EnvironmentProxies, Adapter[] Tunnels, int[] CfwPorts, bool Partial);

internal static class WindowsNetwork
{
    [DllImport("iphlpapi.dll")]
    static extern uint GetExtendedTcpTable([Out] byte[]? table, ref int size, bool sorted, int family, int kind, int reserved);
    [DllImport("iphlpapi.dll")]
    static extern uint GetExtendedUdpTable([Out] byte[]? table, ref int size, bool sorted, int family, int kind, int reserved);
    [DllImport("iphlpapi.dll")]
    static extern uint GetBestInterface(uint destination, out int index);

    // Windows IP Helper owner-PID rows store ports in network byte order, PIDs in native order.
    static bool ReadTable(List<SocketRow> rows, Dictionary<int,string> names, bool v6, bool udp)
    {
        int size = 0, family = v6 ? 23 : 2;
        byte[]? bytes = null;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            uint error = udp ? GetExtendedUdpTable(bytes, ref size, false, family, 1, 0)
                             : GetExtendedTcpTable(bytes, ref size, false, family, 5, 0);
            if (error == 122 && size is > 0 and < 67108864) { bytes = new byte[size + 4096]; size = bytes.Length; continue; }
            if (error != 0 || bytes == null) return false;
            int length = udp ? (v6 ? 28 : 12) : (v6 ? 56 : 24);
            int stride = v6 ? 24 : 8;
            int Port(int offset) => bytes[offset] * 256 + bytes[offset + 1];
            string Address(int offset)
            {
                var address = new IPAddress(bytes.AsSpan(offset, v6 ? 16 : 4));
                return (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
            }
            int count = BitConverter.ToInt32(bytes);
            if (count < 0 || count > (size - 4) / length) return false;
            for (int i = 0, start = 4; i < count; i++, start += length)
            {
                int state = udp ? 0 : BitConverter.ToInt32(bytes, start + (v6 ? 48 : 0));
                // During CLOSE_WAIT the controller may still report a live stream with a valid owner.
                if (!udp && state is < 2 or > 10) continue;
                int local = start + (v6 || udp ? 0 : 4), remote = local + stride;
                int pid = BitConverter.ToInt32(bytes, start + length - 4);
                if (pid == 0) continue;
                rows.Add(new(names.GetValueOrDefault(pid, $"PID {pid}"), pid, Address(local),
                    Port(remote - 4), udp ? "" : Address(remote), udp ? 0 : Port(remote + stride - 4), state == 2, udp, state == 5));
            }
            return true;
        }
        return false;
    }

    internal static string? Client(string process)
    {
        string n = process.ToLowerInvariant();
        if (n.EndsWith(".exe")) n = n[..^4];
        return n switch
        {
            "clash-verge" or "verge-mihomo" or "verge-mihomo-alpha" => VergeClient.Name,
            "clash for windows" or "clash-win64" or "clash-win32" => "Clash for Windows",
            "clash" or "mihomo" or "clash-meta" => "Clash / Mihomo",
            "v2rayn" => "v2rayN", "v2ray" => "V2Ray", "xray" => "Xray", "sing-box" => "sing-box",
            "nekoray" or "nekobox" => "NekoBox", "hiddify" => "Hiddify",
            "shadowsocks" => "Shadowsocks", "clash-nyanpasu" => "Clash Nyanpasu",
            _ => null
        };
    }
    internal static bool Loop(string address) => IPAddress.TryParse(address, out var ip) && IPAddress.IsLoopback(ip);
    static int[] CfwPorts()
    {
        // Only read the top-level port settings. Never parse subscriptions, proxies or controller secrets.
        var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "clash", "config.yaml");
        try
        {
            return File.ReadLines(file).Take(150).Select(line =>
                Regex.Match(line, @"^(?:mixed-port|port|socks-port):\s*(\d{1,5})\s*(?:#.*)?$"))
                .Where(m => m.Success).Select(m => int.Parse(m.Groups[1].Value)).Where(p => p is > 0 and <= 65535).Distinct().ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    static Adapter[] Adapters(string? device)
    {
        var routes = new List<int>();
        foreach (string test in new[] { "1.1.1.1", "8.8.8.8", "192.0.2.1", "223.5.5.5" })
            if (GetBestInterface(BitConverter.ToUInt32(IPAddress.Parse(test).GetAddressBytes()), out int route) == 0)
                routes.Add(route);
        List<Adapter> adapters = [];
        foreach (var a in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (a.OperationalStatus != OperationalStatus.Up || !a.Supports(NetworkInterfaceComponent.IPv4)) continue;
            if (!a.Name.Equals(device, StringComparison.OrdinalIgnoreCase) &&
                !Regex.IsMatch(a.Name + " " + a.Description, @"(?i)mihomo|clash|wintun|wireguard|meta tunnel|tun2socks|sing-box|openvpn|tap-windows|\btun\d*\b")) continue;
            int index = a.GetIPProperties().GetIPv4Properties().Index;
            adapters.Add(new(a.Name, routes.Count(r => r == index), routes.Count));
        }
        return adapters.ToArray();
    }

    internal static List<SocketRow> LocalTcpRows()
    {
        List<SocketRow> rows = [];
        Dictionary<int,string> names = [];
        foreach (string core in new[] {"clash-win64","clash-win32"})
            foreach (var p in Process.GetProcessesByName(core))
                using (p) names[p.Id] = core;
        ReadTable(rows,names,false,false);
        return rows;
    }
    public static SystemView Read(string? device)
    {
        Dictionary<int,string> names = [];
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try { names[p.Id] = p.ProcessName; }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        string[] clients = names.Values.Select(Client).OfType<string>().Distinct().Order().ToArray();
        List<SocketRow> rows = [];
        bool partial = false;
        foreach (bool v6 in new[] { false, true })
        foreach (bool udp in new[] { false, true })
            if (!ReadTable(rows, names, v6, udp)) partial = true;
        bool enabled = false, pac = false;
        List<Endpoint> proxies = [];
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
            enabled = key?.GetValue("ProxyEnable") is 1;
            pac = !string.IsNullOrWhiteSpace(key?.GetValue("AutoConfigURL") as string);
            if (enabled && key?.GetValue("ProxyServer") is string servers)
                foreach (var item in servers.Split(';', StringSplitOptions.RemoveEmptyEntries))
                    if (Endpoint.Parse(item.Split('=', 2)[^1]) is { } ep && !proxies.Contains(ep)) proxies.Add(ep);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException) { partial = true; }
        Dictionary<string,Endpoint> env = [];
        foreach (string name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY" })
            if (Environment.GetEnvironmentVariable(name) is {Length: > 0} value && Endpoint.Parse(value) is { } ep)
                env.Add(name, ep);
        Adapter[] adapters = [];
        try { adapters = Adapters(device); }
        catch (NetworkInformationException) { partial = true; }
        return new(rows.ToArray(), clients, proxies.ToArray(), enabled, pac, env, adapters,
            clients.Contains("Clash for Windows") ? CfwPorts() : [], partial);
    }
}
