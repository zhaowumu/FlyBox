using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using Microsoft.Win32.SafeHandles;

namespace FlyBox;

// Only the optional ETW reader runs elevated. One-way pipe carries byte deltas, never payloads.
internal sealed class SystemTraffic : IDisposable
{
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint id);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint id);

    readonly object gate = new();
    readonly Dictionary<string, Volume> pending = new(StringComparer.OrdinalIgnoreCase);
    CancellationTokenSource? lifetime;
    public bool Running { get; private set; }
    public bool Enabled => lifetime != null;
    public string Message { get; private set; } = "需 Windows 管理员授权。按进程统计非回环 TCP / UDP 收发量，退出后自动关闭。";
    public event Action? Changed;

    public Dictionary<string, Volume> Drain()
    {
        lock (gate)
        {
            var copy = new Dictionary<string, Volume>(pending);
            pending.Clear();
            return copy;
        }
    }

    public async Task Start()
    {
        if (Enabled) return;
        using var source = new CancellationTokenSource();
        lifetime = source;
        string name = "FlyBox-Meter-" + Guid.NewGuid().ToString("N");
        Message = "正在等待 Windows 授权和采集器连接…";
        Changed?.Invoke();
        try
        {
            using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var helper = await Task.Run(() => Process.Start(new ProcessStartInfo(Environment.ProcessPath!,
                $"--traffic-reader {Environment.ProcessId} {name}") { UseShellExecute = true, Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden }));
            if (helper == null) throw new IOException();
            source.CancelAfter(TimeSpan.FromSeconds(12));
            await pipe.WaitForConnectionAsync(source.Token);
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint id) || id != helper.Id) throw new IOException();
            using var reader = new StreamReader(pipe);
            while (await reader.ReadLineAsync(source.Token) is string line)
            {
                var batch = JsonSerializer.Deserialize<Dictionary<string,Volume>>(line) ?? throw new IOException();
                lock (gate)
                    foreach (var (app, delta) in batch) pending[app] = pending.GetValueOrDefault(app) + delta;
                if (!Running)
                {
                    Running = true;
                    Message = "全机统计运行中 · 统计进程收发，代理转发也计入对应进程。";
                    Changed?.Invoke();
                }
                source.CancelAfter(TimeSpan.FromSeconds(12));
            }
            Message = "采集器已停止，已恢复 普通统计。";
        }
        catch (Exception)
        {
            Message = "授权取消或采集器不可用，继续使用 普通统计。";
        }
        finally
        {
            Running = false;
            lifetime = null;
            Drain();
            Changed?.Invoke();
        }
    }
    public void Dispose() => lifetime?.Cancel();

    internal static async Task<int> Reader(int parent, string name)
    {
        const string prefix = "FlyBox-Meter-";
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(name[prefix.Length..],"N",out _)) return 2;
        try
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(5000).ConfigureAwait(false);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint server) || parent != server) return 3;
            using var owner = Process.GetProcessById(parent);
            if (!string.Equals(owner.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) return 4;
            using var trace = new TraceEventSession(name);
            trace.StopOnDispose = true;
            var totals = new Dictionary<int,Volume>();
            void Add(int pid, int size, bool sent, IPAddress remote)
            {
                if (pid <= 0 || size <= 0 || IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote)) return;
                lock (totals)
                    totals[pid] = totals.GetValueOrDefault(pid) + (sent ? new Volume(0,size) : new Volume(size,0));
            }
            trace.EnableKernelProvider(KernelTraceEventParser.Keywords.NetworkTCPIP);
            var kernel = trace.Source.Kernel;
            kernel.TcpIpSend += e => Add(e.ProcessID,e.size,true,e.daddr);
            kernel.TcpIpRecv += e => Add(e.ProcessID,e.size,false,e.saddr);
            kernel.UdpIpSend += e => Add(e.ProcessID,e.size,true,e.daddr);
            kernel.UdpIpRecv += e => Add(e.ProcessID,e.size,false,e.saddr);
            kernel.TcpIpSendIPV6 += e => Add(e.ProcessID,e.size,true,e.daddr);
            kernel.TcpIpRecvIPV6 += e => Add(e.ProcessID,e.size,false,e.saddr);
            kernel.UdpIpSendIPV6 += e => Add(e.ProcessID,e.size,true,e.daddr);
            kernel.UdpIpRecvIPV6 += e => Add(e.ProcessID,e.size,false,e.saddr);
            var pump = Task.Run(() => trace.Source.Process());
            using var output = new StreamWriter(pipe) { AutoFlush = true };
            while (!owner.HasExited && !pump.IsCompleted)
            {
                Dictionary<int,Volume> copy;
                lock (totals) { copy = new(totals); totals.Clear(); }
                var byApp = new Dictionary<string,Volume>(StringComparer.OrdinalIgnoreCase);
                foreach (var (pid, bytes) in copy)
                {
                    string app;
                    try { using var p = Process.GetProcessById(pid); app = p.ProcessName; }
                    catch { app = "进程未知"; }
                    byApp[app] = byApp.GetValueOrDefault(app) + bytes;
                }
                await output.WriteLineAsync(JsonSerializer.Serialize(byApp)).ConfigureAwait(false);
                await Task.Delay(1000).ConfigureAwait(false);
            }
            return 0;
        }
        catch { return 5; } // Closing the parent pipe also stops our private ETW session.
    }
}
