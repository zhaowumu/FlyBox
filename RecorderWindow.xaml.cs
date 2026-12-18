using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.Threading.Tasks;
using Forms=System.Windows.Forms;

namespace FlyBox;

public partial class RecorderWindow : Window
{
    readonly App app;
    readonly DispatcherTimer timer=new() {Interval=TimeSpan.FromMilliseconds(350)};
    readonly int[] limits=[720,1080,1440,2160];
    readonly int[] rates=[24,30,60];
    RecordingSession? session;
    RecordingSource? input;
    RecordingBar? bar;
    bool busy, exiting, initializing=true;
    int mode;
    string? engine;
    internal bool Active=>session!=null||busy;
    bool IsReplay=>ReplayTab.IsChecked==true;
    RecordingOptions Pref=>app.Settings.Recording;

    internal RecorderWindow(App owner)
    {
        app=owner;
        InitializeComponent();
        Height=Math.Min(Height,SystemParameters.WorkArea.Height);
        SizeChoice.ItemsSource=new[]{"720p · 节省空间","1080p · 高清","1440p · 2K","2160p · 4K"};
        Frames.ItemsSource=new[]{"24 FPS","30 FPS","60 FPS"};
        Sound.ItemsSource=new[]{"静音","系统声音","麦克风","系统声音 + 麦克风"};
        Format.ItemsSource=new[]{"MP4 · H.264","GIF · 无声动图"};
        Duration.ItemsSource=new[]{"最近 30 秒","最近 60 秒"};
        mode=Math.Clamp(Pref.Mode,0,2);
        SizeChoice.SelectedIndex=limits.Contains(Pref.Limit)?Array.IndexOf(limits,Pref.Limit):1;
        Frames.SelectedIndex=rates.Contains(Pref.Fps)?Array.IndexOf(rates,Pref.Fps):1;
        Sound.SelectedIndex=Math.Clamp(Pref.Audio,0,3);
        Format.SelectedIndex=Pref.Gif?1:0;
        Duration.SelectedIndex=Pref.ReplaySeconds==60?1:0;
        WithCursor.IsChecked=Pref.Cursor;
        Cpu.IsChecked=Pref.Software;
        ShowKeys();
        timer.Tick+=Tick;
        Closing+=(_,e)=>
        {
            if(exiting || Dispatcher.HasShutdownStarted) return;
            e.Cancel=true;
            if(!Active) {Store();Hide();Target.Items.Clear();}
        };
        initializing=false;
        RecordTab.IsChecked=true;
        UpdateMode(false);
        Status();
    }
    internal void Reveal()
    {
        if (Active)
        {
            if (bar!=null) {bar.WindowState=WindowState.Normal;bar.Activate();}
            return;
        }
        UpdateMode(true);
        if(HistoryTab.IsChecked==true)ListFiles();
        Status();
        Show();
        WindowState=WindowState.Normal;
        Activate();
        Desktop.SetForegroundWindow(this.Handle());
    }
    void Status()
    {
        try { engine=RecordingSession.FindFFmpeg(); } catch { engine=null; }
        InstallButton.Visibility=engine==null?Visibility.Visible:Visibility.Collapsed;
        BeginButton.IsEnabled=engine!=null;
        DirectoryLabel.Text=Pref.Output;
        DirectoryLabel.ToolTip=Pref.Output;
        Message.Text=engine==null?"需要带 gfxcapture 的 FFmpeg 完整版，请安装后重新打开面板。":
            "就绪   ·   "+(Cpu.IsChecked==true?"软件编码":"优先硬件编码")+"   ·   默认不在后台录制";
    }
    void EncodingChanged(object sender,RoutedEventArgs e)=>Status();
    void Navigate(object sender,RoutedEventArgs e)
    {
        Heading.Text=((RadioButton)sender).Content.ToString();
        Setup.Visibility=sender==RecordTab||sender==ReplayTab?Visibility.Visible:Visibility.Collapsed;
        Options.Visibility=sender==OptionsTab?Visibility.Visible:Visibility.Collapsed;
        History.Visibility=sender==HistoryTab?Visibility.Visible:Visibility.Collapsed;
        if(sender==HistoryTab) ListFiles();
        Format.Visibility=IsReplay?Visibility.Collapsed:Visibility.Visible;
        Duration.Visibility=IsReplay?Visibility.Visible:Visibility.Collapsed;
        FormatLabel.Text=IsReplay?"回放时长 · MP4":"文件格式";
        BeginButton.Content=IsReplay?"●   开启回放":"●   开始录制";
        FormatChanged(sender,e);
        if(sender==OptionsTab) ShowKeys();
        else if (IsVisible) Status();
    }
    void FormatChanged(object sender,RoutedEventArgs e)
    {
        if(initializing)return;
        bool gif=!IsReplay&&Format.SelectedIndex==1;
        Sound.IsEnabled=!gif;
        Explain.Text=IsReplay?"按需开启，最高 1080p / 30 FPS。循环保存已完成的 2 秒片段，关闭后清理缓存。":
            gif?"GIF 不含声音，导出为 12 FPS、宽度不超过 960 像素，适合短操作演示。":
            "录制时自动隐藏桌宠。保持目标窗口可见，最小化或关闭目标将结束录制。分辨率不超过原始尺寸。";
        if(!gif && Sound.SelectedIndex is 1 or 3) Explain.Text+=" 系统声音包含其他程序播放的声音。";
    }
    void AudioChanged(object sender,RoutedEventArgs e)=>FormatChanged(sender,e);
    void PickMode(object sender,RoutedEventArgs e)
    {
        mode=int.Parse((string)((Button)sender).Tag);
        UpdateMode(true);
    }
    void ReloadSources(object sender,RoutedEventArgs e)=>UpdateMode(true);
    void UpdateMode(bool populate)
    {
        Button[] buttons=[Region,DesktopMode,WindowMode];
        for(int i=0;i<buttons.Length;i++)
        {
            buttons[i].SetResourceReference(Button.BackgroundProperty,i==mode?"PrimaryBrush":"SoftBrush");
            if(i==mode) buttons[i].Foreground=Brushes.White;
            else buttons[i].SetResourceReference(Button.ForegroundProperty,"SecondaryBrush");
        }
        RegionHint.Visibility=mode==0?Visibility.Visible:Visibility.Collapsed;
        Reload.Visibility=Target.Visibility=mode==0?Visibility.Collapsed:Visibility.Visible;
        if(!populate)return;
        var previous=(Target.SelectedItem as ComboBoxItem)?.Tag as RecordingSource;
        Target.Items.Clear();
        if(mode==1)
        {
            int i=0;
            foreach(var screen in Forms.Screen.AllScreens)
            {
                var item=new ComboBoxItem {Content=$"显示器 {++i}    ·    {screen.Bounds.Width} × {screen.Bounds.Height}"+(screen.Primary?"    主屏幕":""),Tag=RecordingSource.Screen(screen)};
                Target.Items.Add(item);
                if(screen.DeviceName==Pref.Display||Target.SelectedIndex<0&&screen.Primary)Target.SelectedItem=item;
            }
            if(Target.SelectedIndex<0&&Target.Items.Count>0) Target.SelectedIndex=0;
        }
        else if(mode==2)
        {
            foreach(var window in RecordingSource.Windows())
            {
                var item=new ComboBoxItem {Content=window.Label,Tag=window};
                Target.Items.Add(item);
                if(previous?.Handle==window.Handle&&previous.Pid==window.Pid)Target.SelectedItem=item;
            }
        }
    }
    void Store()
    {
        Pref.Mode=mode; Pref.Limit=limits[SizeChoice.SelectedIndex]; Pref.Fps=rates[Frames.SelectedIndex];
        Pref.Audio=Sound.SelectedIndex; Pref.Cursor=WithCursor.IsChecked==true; Pref.Software=Cpu.IsChecked==true;
        Pref.Gif=Format.SelectedIndex==1; Pref.ReplaySeconds=Duration.SelectedIndex==1?60:30;
        if(mode==1&&Target.SelectedItem is ComboBoxItem {Tag:RecordingSource screen}) Pref.Display=screen.Label;
        app.Save();
    }
    void OpenPreferences(object sender,RoutedEventArgs e) => app.ShowPreferences();
    internal void ShowKeys()
    {
        var keys=Shortcuts.Read(app.Settings);
        string Label(int i)=>string.IsNullOrEmpty(keys[i]) ? "已禁用" : keys[i]+(app.Keys?.Ready(i)==false?" · 未接管":"");
        StartKey.Text=Label(1);
        PauseKey.Text=Label(2);
        ClipKey.Text=Label(3);
    }
    void ChooseFolder(object sender,RoutedEventArgs e)
    {
        var dlg=new Microsoft.Win32.OpenFolderDialog {Title="选择视频保存位置"};
        if(dlg.ShowDialog(this)!=true)return;
        Pref.Folder=dlg.FolderName;app.Save();Status();
    }
    void OpenFolder(object sender,RoutedEventArgs e)
    {
        try {Directory.CreateDirectory(Pref.Output);Process.Start(new ProcessStartInfo(Pref.Output){UseShellExecute=true});}
        catch {Message.Text="无法访问视频文件夹，请重新选择目录。";}
    }
    sealed record RecordingFile(string Name,string Date,string Size,string FullPath);
    void ListFiles()
    {
        try
        {
            var items=Directory.Exists(Pref.Output)?new DirectoryInfo(Pref.Output).EnumerateFiles("FlyBox-*")
                .Where(f=>f.Extension is ".mp4" or ".gif").OrderByDescending(f=>f.LastWriteTime)
                .Select(f=>new RecordingFile(f.Name,f.LastWriteTime.ToString("yyyy-MM-dd   HH:mm"),Volume.Format(f.Length),f.FullName)).ToArray():[];
            Files.ItemsSource=items;
            FileCount.Text=items.Length==0?"当前目录暂无录制":"当前目录  ·  "+items.Length+" 个文件";
        }
        catch {Files.ItemsSource=null;FileCount.Text="无法读取保存目录。";}
    }
    void Play(object sender,RoutedEventArgs e)
    {
        if(Files.SelectedItem is not RecordingFile file)return;
        try {Process.Start(new ProcessStartInfo(file.FullPath){UseShellExecute=true});}
        catch {Message.Text="文件已移动或没有可用的播放器。";}
    }
    async void Install(object sender,RoutedEventArgs e)
    {
        InstallButton.IsEnabled=false;
        try
        {
            using var install=Process.Start(new ProcessStartInfo(VergeClient.Winget,
                "install --id Gyan.FFmpeg --exact --source winget") {UseShellExecute=true});
            if(install!=null)await install.WaitForExitAsync();
            Status();
        }
        catch {Message.Text="WinGet 不可用。可手动将支持 gfxcapture 的 ffmpeg.exe 放置在 FlyBox.exe 旁。";}
        finally {InstallButton.IsEnabled=true;}
    }
    async void Begin(object sender,RoutedEventArgs e)
    {
        if(Active)return;
        Store();
        bool replay=IsReplay;
        busy=true;
        try
        {
            var options=new RecordingOptions {Mode=mode,Limit=replay?Math.Min(1080,Pref.Limit):Pref.Limit,
                Fps=replay?Math.Min(30,Pref.Fps):Pref.Fps,Cursor=Pref.Cursor,Software=Pref.Software,
                Gif=!replay&&Pref.Gif,Audio=Sound.IsEnabled?Pref.Audio:0,Folder=Pref.Output,ReplaySeconds=Pref.ReplaySeconds};
            input=(Target.SelectedItem as ComboBoxItem)?.Tag as RecordingSource;
            if(mode!=0 && (input==null||!input.Available))throw new InvalidOperationException("请选择有效的录制目标。");
            Hide();
            app.HideForRecording();
            await Task.Delay(180);
            if(mode==0)
            {
                var area=Forms.SystemInformation.VirtualScreen;
                using var bitmap=Snip.CaptureFrame(area);
                using var picker=new Snip(area,bitmap,true);
                picker.ShowDialog();
                if(picker.SelectedRegion is not { } region) {Reset();Reveal();return;}
                input=RecordingSource.Screen(Forms.Screen.FromRectangle(region),region);
            }
            session=new(options,input!,app.Root,replay);
            bar=new RecordingBar(replay,()=>Shortcut(replay?12:11),()=>_ = Stop());
            bar.Show();
            await session.Start();
            timer.Start();
        }
        catch(Exception ex)
        {
            Reset();
            Reveal();
            Message.Text=ex is InvalidOperationException?ex.Message:"录制启动失败，请检查 FFmpeg、默认音频设备和保存目录。";
        }
        finally{busy=false;}
    }
    void Tick(object? sender,EventArgs e)
    {
        if(session==null||busy)return;
        if(session.Exited||session.AudioFailure!=null||input?.Available==false)
        {
            _=Stop(session.AudioFailure??"目标不可用或编码已中断。");
            return;
        }
        string state=session.Replay?"回放":session.Paused?"暂停":"录制";
        string encoder=session.Encoder switch {"h264_nvenc"=>"NVENC","h264_amf"=>"AMF","h264_qsv"=>"QSV",_=>"CPU"};
        string sound=Sound.IsEnabled?Pref.Audio switch {1=>"系统",2=>"麦克风",3=>"混音",_=>"静音"}:"静音";
        bar?.Update($"● {state}   {session.Elapsed:hh\\:mm\\:ss}   {encoder} · {sound}",false,session.Paused);
    }
    internal async void Shortcut(int command)
    {
        if(busy||session==null)return;
        if(command==10){if(!session.Replay)await Stop();else Reveal();return;}
        if(command!=(session.Replay?12:11))return;
        busy=true;
        bar?.Update(session.Replay?"正在保存回放…":"正在切换…",true,session.Paused);
        try
        {
            if(session.Replay)app.Notify("回放已保存："+Path.GetFileName(await session.SaveReplay()));
            else if(session.Paused)await session.Start();
            else await session.Pause();
        }
        catch(Exception ex){app.Notify(ex is InvalidOperationException?ex.Message:"操作失败，请检查可用空间和录制目标。");}
        finally{busy=false;}
    }
    internal async Task<bool> Stop(string? reason=null)
    {
        if(busy)return false;
        if(session==null)return true;
        busy=true;
        timer.Stop();
        bool replay=session.Replay;
        bar?.Update(replay?"正在关闭回放…":"正在保存…",true,false);
        try
        {
            string? file=await session.Finish();
            app.Notify((reason??"")+(file==null?"回放已关闭，缓存已清理。":"已保存："+Path.GetFileName(file)));
        }
        catch {app.Notify("保存失败，请检查视频目录。可恢复的分段已保留在本地 FlyBox 的 Recorder 目录。");}
        finally {Reset();}
        return true;
    }
    void Reset()
    {
        timer.Stop();
        session?.Dispose();session=null;
        input=null;
        bar?.Finish();bar=null;
        busy=false;
        app.RestorePet();
    }
    internal void Terminate()
    {
        exiting=true;
        timer.Stop();
        session?.Dispose();
    }
}
