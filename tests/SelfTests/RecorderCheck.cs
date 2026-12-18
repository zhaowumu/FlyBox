using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.Threading.Tasks;

namespace FlyBox;

internal static class RecorderCheck
{
    internal static async Task<int> Run(string root)
    {
        Directory.CreateDirectory(root);
        using var log = new StreamWriter(Path.Combine(root,"capture-check.txt")) {AutoFlush=true};
        var title = new TextBlock {Text="FlyBox    /    Recording check", FontSize=25, Foreground=Brushes.White,
            HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center };
        var bar = new Border { Background=Brushes.Turquoise, Width=48, Height=10, VerticalAlignment=VerticalAlignment.Bottom,
            HorizontalAlignment=HorizontalAlignment.Left };
        var target=new Window {Title="FlyBox · 录屏自检",Width=640,Height=360, WindowStyle=WindowStyle.None,
            WindowStartupLocation=WindowStartupLocation.CenterScreen, ShowInTaskbar=false, ShowActivated=false,
            ResizeMode=ResizeMode.NoResize,Content=new Grid {Background=Brushes.DarkSlateBlue,Children={title,bar}}};
        var tick=new DispatcherTimer {Interval=TimeSpan.FromMilliseconds(24)};
        var clock=Stopwatch.StartNew();
        tick.Tick+=(_,_)=>{bar.Margin=new Thickness(290+280*Math.Sin(clock.Elapsed.TotalSeconds*3),0,0,60);
            title.Text=$"FlyBox    /    {clock.Elapsed.TotalSeconds:0.00} s";};
        RecordingSession? session=null;
        try
        {
            target.Show();
            tick.Start();
            await Task.Delay(350);
            var input=RecordingSource.ForWindow(target.Handle(),"FlyBox test");
            if(input.Pid!=Environment.ProcessId) throw new InvalidOperationException();
            foreach (int index in new[]{0,1,2})
            {
                bool replay=index==2;
                if(replay)
                {
                    var dpi=VisualTreeHelper.GetDpi(target);
                    target.Left=SystemParameters.VirtualScreenLeft-1600/dpi.DpiScaleX;
                    target.Width=1920/dpi.DpiScaleX;
                    target.Height=1080/dpi.DpiScaleY;
                    await Task.Delay(500);
                    input=RecordingSource.ForWindow(target.Handle(),"FlyBox replay test");
                }
                var area=index==1?input with {Crop=new(80,60,480,240)}:input;
                var options=new RecordingOptions { Folder=root, Fps=index==0?60:30, Audio=index==0?3:index==1?0:1, Cursor=false, Software=index==1,
                    Gif=index==1, ReplaySeconds=30 };
                session = new(options,area,root,replay,true);
                await session.Start();
                log.WriteLine($"capture {index} encoder={session.Encoder} width={input.Crop.Width} height={input.Crop.Height}");
                var cpu=session.Cpu;
                await Task.Delay(index==0?1800:index==1?1200:38900);
                log.WriteLine($"running={!session.Exited} seconds={session.Elapsed.TotalSeconds:F1} cpu-ms={(session.Cpu-cpu).TotalMilliseconds:F0} memory-MiB={session.EncoderMemory/1048576} ring={session.CacheSize}");
                if (index==0)
                {
                    await session.Pause();
                    var elapsed=session.Elapsed;
                    await Task.Delay(600);
                    if(session.Elapsed!=elapsed)throw new InvalidOperationException("Pause");
                    await session.Start();
                    await Task.Delay(1600);
                }
                if(replay)
                {
                    var clip=await session.SaveReplay();
                    if(session.Exited || Directory.GetFiles(Path.Combine(root,"Recorder"),"ring*.mkv",SearchOption.AllDirectories).Length > options.ReplaySeconds/2+3)
                        throw new InvalidOperationException("Replay ring");
                    log.WriteLine($"replay saved={new FileInfo(clip).Length} still running={!session.Exited}");
                    await Task.Delay(700);
                }
                string? result=await session.Finish();
                if(result!=null)log.WriteLine($"export {index} bytes={new FileInfo(result).Length}");
                session.Dispose();
                session=null;
            }
            return 0;
        }
        catch (Exception ex) { log.WriteLine($"{ex.GetType().Name} {ex.Message} {session?.Error}"); return 1; }
        finally {session?.Dispose(); tick.Stop();target.Close();}
    }
}
