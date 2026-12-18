using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using NAudio.CoreAudioApi;

namespace FlyBox;

// Keep a bounded PCM queue and a steady clock even when WASAPI loopback is silent.
internal sealed class RecordingAudio : IDisposable
{
    readonly string name = "FlyBox-Audio-" + Guid.NewGuid().ToString("N");
    readonly CancellationTokenSource stop = new();
    readonly NamedPipeServerStream pipe;
    readonly WasapiCapture? device;
    readonly WaveFormat format;
    readonly BufferedWaveProvider samples;
    readonly int frequency;
    public string? Failure { get; private set; }

    public RecordingAudio(bool mic, bool synthetic)
    {
        frequency = mic ? 660 : 440;
        if (!synthetic) device = mic ? new WasapiCapture() : new WasapiLoopbackCapture();
        try
        {
            format = device?.WaveFormat ?? WaveFormat.CreateIeeeFloatWaveFormat(48000,2);
            if (format.BitsPerSample is not (16 or 24 or 32))
                throw new InvalidOperationException("不支持此音频格式。");
            samples = new(format) { BufferDuration = TimeSpan.FromMilliseconds(500), DiscardOnBufferOverflow = true, ReadFully = true };
            pipe = new(name,PipeDirection.Out,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            if (device != null)
            {
                device.DataAvailable += (_,e)=>samples.AddSamples(e.Buffer,0,e.BytesRecorded);
                device.RecordingStopped += (_,e)=> { if (!stop.IsCancellationRequested) Failure = "音频设备已断开或不可用。"; };
            }
        }
        catch { device?.Dispose(); throw; }
    }

    public void AddInput(List<string> args)
    {
        var pcm = format.Encoding == WaveFormatEncoding.IeeeFloat ||
            (format is WaveFormatExtensible ext && ext.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71"))
            ? "f32le" : $"s{format.BitsPerSample}le";
        args.AddRange(["-thread_queue_size","32","-probesize","32","-analyzeduration","0","-f",pcm,
            "-ar",format.SampleRate.ToString(),"-ac",format.Channels.ToString(),"-i",@"\\.\pipe\"+name]);
    }

    public void Start() => _ = Pump();
    async Task Pump()
    {
        try
        {
            await pipe.WaitForConnectionAsync(stop.Token).ConfigureAwait(false);
            device?.StartRecording();
            int frames = format.SampleRate/50;
            byte[] data = new byte[frames*format.BlockAlign];
            long frame = 0;
            var clock = Stopwatch.StartNew();
            while (!stop.IsCancellationRequested)
            {
                if (device == null)
                {
                    for (int i=0;i<frames;i++)
                    {
                        float value=(float)(.07*Math.Sin(2*Math.PI*frequency*(frame+i)/format.SampleRate));
                        BitConverter.TryWriteBytes(data.AsSpan(i*8),value);
                        BitConverter.TryWriteBytes(data.AsSpan(i*8+4),value);
                    }
                }
                else samples.Read(data,0,data.Length);
                await pipe.WriteAsync(data,stop.Token).ConfigureAwait(false);
                frame += frames;
                int wait=(int)(frame*1000/format.SampleRate-clock.ElapsedMilliseconds);
                if (wait>0) await Task.Delay(wait,stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception) when (stop.IsCancellationRequested) { }
        catch { Failure = "音频输入中断，请检查默认设备和麦克风权限。"; }
    }
    public void Dispose()
    {
        stop.Cancel();
        pipe.Dispose();
        device?.Dispose();
    }
}
