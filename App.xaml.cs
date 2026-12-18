using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using Forms = System.Windows.Forms;
using Point = System.Drawing.Point;

namespace FlyBox;

internal sealed class Preferences
{
    public string? VergePath { get; set; }
    public bool BackgroundMonitor { get; set; } = true;
    public bool Hidden { get; set; }
    public MediaOptions Media { get; set; } = new();
    public RecordingOptions Recording { get; set; } = new();
    public UpdateOptions Updates { get; set; } = new();
    public bool Dark { get; set; } = true;
    public string ScreenshotKey { get; set; } = "Alt+A";
    public string MediaKey { get; set; } = "";
    public string NetworkKey { get; set; } = "";
    public bool AutoSave { get; set; }
    public Point? Location { get; set; }
}

public partial class App : Application
{
    internal static string LocalRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlyBox");
    internal string Root { get; private set; } = LocalRoot;
    internal static string Pictures => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "FlyBox");
    internal Preferences Settings { get; private set; } = new();
    AppUpdates? updates;
    internal AppUpdates Updates=>updates??=new(this);
    internal bool CanRestart(bool automatic)=>!capturing && !Dispatcher.HasShutdownStarted &&
        recorder?.Active!=true && recorder?.IsVisible!=true && recorder?.InstallButton.IsEnabled!=false &&
        media?.BlocksRestart!=true && media?.IsVisible!=true && network?.IsVisible!=true &&
        !NetworkWindow.Installing && Monitor.SystemMeter.Enabled==false && menu?.IsVisible!=true &&
        (preferences==null || (!automatic && !preferences.HasUnsavedKeys)) &&
        (!automatic || copiedLinks?.ShowingPrompt!=true);
    readonly System.Windows.Threading.DispatcherTimer retryHotkey = new() { Interval = TimeSpan.FromSeconds(3) };
    internal Shortcuts? Keys { get; private set; }
    PreferencesWindow? preferences;
    internal void ShowPreferences()
    {
        menu?.Hide();
        if(preferences==null)
        {
            preferences=new PreferencesWindow(this);
            preferences.Closed+=(_,_)=>preferences=null;
        }
        preferences.Show();
        preferences.WindowState=WindowState.Normal;
        preferences.Activate();
        Desktop.SetForegroundWindow(preferences.Handle());
    }
    internal void SetBackground(bool enabled)
    {
        Settings.BackgroundMonitor=enabled;
        if(network==null) Monitor.SetWindow(false);
        network?.ShowOptions();
        Save();
    }
    internal void SetDark(bool value)
    {
        Settings.Dark=value;
        Palette.Apply(this,value);
        Save();
    }
    string SettingsPath => Path.Combine(Root, "preferences.json");
    Mutex? single;
    EventWaitHandle? networkSignal;
    RegisteredWaitHandle? networkListener;
    EventWaitHandle? settingsSignal;
    RegisteredWaitHandle? settingsListener;
    EventWaitHandle? recorderSignal;
    RegisteredWaitHandle? recorderListener;
    RecorderWindow? recorder;
    EventWaitHandle? mediaSignal;
    RegisteredWaitHandle? mediaListener;
    MediaWindow? media;
    ClipboardDownloads? copiedLinks;
    internal bool ListeningForLinks => copiedLinks?.Enabled==true;
    internal void DismissLinkPrompt() => copiedLinks?.Dismiss();
    internal bool SetLinkPrompts(bool enabled)
    {
        if(enabled && copiedLinks?.Enable()!=true) return false;
        if(!enabled) copiedLinks?.Dispose();
        Settings.Media.PromptForLinks=enabled;
        if(media!=null) media.PromptForLinks.IsChecked=enabled;
        Save();
        return true;
    }
    void OfferMedia(Uri[] links,bool quick)
    {
        ShowMedia();
        media?.AcceptLinks(links,quick);
    }
    internal void ShowMedia()
    {
        if (capturing) return;
        menu?.Hide();
        media ??= new MediaWindow(this);
        media.Reveal();
    }
    internal string RecordKeyLabel => string.IsNullOrEmpty(Settings.Recording.RecordKey) ? "未设置" :
        Keys?.Ready(1)==true ? Settings.Recording.RecordKey : "快捷键占用";
    internal void ShowRecorder()
    {
        if (capturing) return;
        menu?.Hide();
        recorder ??= new RecorderWindow(this);
        recorder.Reveal();
    }
    internal void HideForRecording()
    {
        copiedLinks?.Dismiss();
        menu?.Hide();
        pet.Hide();
    }
    internal void RestorePet()
    {
        if (!Settings.Hidden && !capturing && !Dispatcher.HasShutdownStarted && recorder?.Active != true)
            pet.Display(Settings.Location);
    }
    internal async void Quit()
    {
        if (recorder?.Active == true && !await recorder.Stop()) return;
        copiedLinks?.Dispose();
        if (media != null) await media.StopTasks();
        Shutdown();
    }
    internal bool ApplyKeys(string[] keys,out string message)
    {
        message="快捷键服务尚未就绪。";
        if(Keys==null || !Keys.TryApply(keys,false,out message)) return false;
        Shortcuts.Write(Settings,keys);
        UpdateKeyStatus();
        recorder?.ShowKeys();
        message=Save()?"快捷键已保存。":"键位本次生效，写入设置失败，重启后会恢复。";
        return true;
    }
    Pet pet = null!;
    Toolbox? menu;
    internal NetworkMonitor Monitor { get; private set; } = null!;
    NetworkWindow? network;
    internal void ShowNetwork()
    {
        if (network == null)
        {
            network = new NetworkWindow(this);
            network.Closed += (_, _) => network = null;
        }
        network.Reveal();
    }

    Forms.NotifyIcon? tray;
    HwndSource? receiver;
    bool capturing;

    [DllImport("user32.dll")]
    static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")]
    static extern bool UnregisterHotKey(nint hwnd, int id);
    internal static Shortcuts RegisterKeys(nint handle) =>
        new((id,key)=>RegisterHotKey(handle,id,key.Modifiers|0x4000,key.Key),id=>UnregisterHotKey(handle,id));

    internal void InitializeShortcuts(Shortcuts keys)
    {
        Keys=keys;
        var bindings=Shortcuts.Read(Settings);
        keys.TryApply(bindings,true,out _);
        Shortcuts.Write(Settings,bindings);
        retryHotkey.Tick+=(_,_)=>{ if(keys.RetryScreenshot()) UpdateKeyStatus(); };
        UpdateKeyStatus();
    }
    void UpdateKeyStatus()
    {
        bool active=Keys?.Ready(0)==true;
        var key=Settings.ScreenshotKey;
        if(active || !Chord.TryParse(key,out _)) retryHotkey.Stop();
        else retryHotkey.Start();
        menu?.SetScreenshotKey(active);
        preferences?.ShowStatus();
        if(tray!=null) tray.Text=string.IsNullOrEmpty(key) ? "FlyBox · 点击区域截图" :
            active ? $"FlyBox · {key} 截图" : "FlyBox · 截图快捷键未接管，可点击区域截图";
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if(e.Args is ["--install-update",var process,var target,var ticket] && int.TryParse(process,out int parentId))
        {
            Shutdown(UpdateInstaller.Run(parentId,target,ticket));
            return;
        }
        if(e.Args is ["--verify-package"])
        {
            try { ReleasePackage.Check(ReleasePackage.Home,ReleasePackage.Installed); Shutdown(0); }
            catch { Shutdown(1); }
            return;
        }
        if(e.Args is ["--check-release",var directoryName])
        {
            string testRoot=Path.GetFullPath(directoryName);
            Directory.CreateDirectory(testRoot);
            string reportFile=Path.Combine(testRoot,"release.txt");
            try
            {
                var info=await ReleaseInfo.Latest(CancellationToken.None);
                var stage=Path.Combine(testRoot,"release-"+Guid.NewGuid().ToString("N"));
                await info.FetchPackage(stage,_=>{},CancellationToken.None);
                File.WriteAllText(reportFile,$"PASS v{info.Version} {info.Size} {info.Digest} {stage}");
                Shutdown(0);
            }
            catch(Exception ex) { File.WriteAllText(reportFile,ex.Message); Shutdown(1); }
            return;
        }
        if(e.Args.Length>0 && e.Args[0].StartsWith("--check")) Palette.Apply(this,true);
        if (e.Args is ["--check-sites", var siteDirectory])
        {
            Root=Path.GetFullPath(siteDirectory);
            Directory.CreateDirectory(Root);
            Monitor=new(this);
            Shutdown(await Checks.SitesOnline(this));
            return;
        }
        if (e.Args is ["--check-media", var providersPath, var provider] && provider is "providers" or "telegram")
        {
            Shutdown(await MediaChecks.Providers(Root,Path.GetFullPath(providersPath),provider));
            return;
        }
        if (e.Args is ["--check-media", var testPath, var mode] && mode is "local" or "public")
        {
            var installed = Root;
            Root = Path.GetFullPath(testPath);
            Shutdown(await MediaChecks.Run(this, installed, Root, mode=="public"));
            return;
        }
        if (e.Args is ["--check-recorder", var directory])
        {
            Shutdown(await RecorderCheck.Run(Path.GetFullPath(directory)));
            return;
        }
        if (e.Args is ["--traffic-reader", var pid, var name] && int.TryParse(pid, out int parent))
        {
            Shutdown(await SystemTraffic.Reader(parent, name));
            return;
        }
        if (e.Args is ["--check-network", var report])
        {
            Shutdown(await Checks.Inspect(report));
            return;
        }
        if (e.Args is ["--check", var dir])
        {
            Root = Path.GetFullPath(dir);
            Directory.CreateDirectory(Root);
            Monitor = new(this);
            try { await Checks.Run(this); Shutdown(0); }
            catch (Exception ex) { File.WriteAllText(Path.Combine(Root, "failure.txt"), ex.ToString()); Shutdown(1); }
            return;
        }

        const string instanceName = @"Local\FlyBox-65394c86-2221-4dfb-8c9d-401bea376acd";
        networkSignal = new EventWaitHandle(false, EventResetMode.AutoReset, instanceName + "-network");
        settingsSignal = new EventWaitHandle(false, EventResetMode.AutoReset, instanceName + "-settings");
        recorderSignal = new EventWaitHandle(false, EventResetMode.AutoReset, instanceName + "-recorder");
        mediaSignal = new EventWaitHandle(false, EventResetMode.AutoReset, instanceName + "-media");
        single = new Mutex(true, instanceName, out bool first);
        if (!first)
        {
            if (e.Args is ["--network"]) networkSignal.Set();
            if (e.Args is ["--settings"]) settingsSignal.Set();
            if (e.Args is ["--record"]) recorderSignal.Set();
            if (e.Args is ["--media"]) mediaSignal.Set();
            Shutdown();
            return;
        }
        Directory.CreateDirectory(Root);
        try { Settings = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(SettingsPath)) ?? new(); }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { }

        Settings.Media ??= new();
        Settings.Recording ??= new();
        Settings.Updates ??= new();
        Palette.Apply(this,Settings.Dark);
        receiver = new HwndSource(new HwndSourceParameters("FlyBox.Hotkey")
            { ParentWindow = new IntPtr(-3), WindowStyle = 0 });
        receiver.AddHook(Hotkey);
        tray = new Forms.NotifyIcon
        {
            Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application,
            Visible = true
        };
        pet = new Pet();
        Monitor = new(this);
        Monitor.Updated += sample => pet.ShowNetwork(sample, Settings.BackgroundMonitor);
        Monitor.SetWindow(false);
        menu = new Toolbox(this);
        InitializeShortcuts(RegisterKeys(receiver.Handle));
        copiedLinks=new ClipboardDownloads(receiver,()=>capturing || recorder?.Active==true || Dispatcher.HasShutdownStarted,OfferMedia);
        if(Settings.Media.PromptForLinks && !copiedLinks.Enable())
            Notify("剪贴板提示未启动，可在媒体下载设置中重试。");
        mediaListener = ThreadPool.RegisterWaitForSingleObject(mediaSignal,
            (_, _) => Dispatcher.InvokeAsync(ShowMedia), null, Timeout.Infinite, false);
        recorderListener = ThreadPool.RegisterWaitForSingleObject(recorderSignal,
            (_, _) => Dispatcher.InvokeAsync(ShowRecorder), null, Timeout.Infinite, false);
        pet.Dropped += pos => { Settings.Location = pos; Save(); };
        pet.Open += menu.Reveal;
        tray.MouseClick += (_, _) => { if (!capturing) menu.Reveal(Forms.Cursor.Position); };
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += DisplayChanged;
        if (!Settings.Hidden) pet.Display(Settings.Location);
        networkListener = ThreadPool.RegisterWaitForSingleObject(networkSignal,
            (_, _) => Dispatcher.InvokeAsync(ShowNetwork), null, Timeout.Infinite, false);
        settingsListener = ThreadPool.RegisterWaitForSingleObject(settingsSignal,
            (_, _) => Dispatcher.InvokeAsync(ShowPreferences), null, Timeout.Infinite, false);
        if (e.Args is ["--settings"]) ShowPreferences();
        if (e.Args is ["--network"]) ShowNetwork();
        if (e.Args is ["--record"]) ShowRecorder();
        if (e.Args is ["--media"]) ShowMedia();
        Updates.Start();
        if(e.Args is ["--updated",var id]) UpdateInstaller.Signal(id);
    }

    void DisplayChanged(object? sender, EventArgs e) => Dispatcher.InvokeAsync(() =>
    {
        if (pet.IsVisible) pet.Display(Settings.Location);
    });

    nint Hotkey(nint hwnd, int msg, nint wp, nint lp, ref bool handled)
    {
        if(msg!=0x312 || Keys==null || capturing) return 0;
        int action=Keys.ActionFor((int)wp);
        if(action<0) return 0;
        handled=true;
        if(preferences?.CaptureRegistered(Shortcuts.Read(Settings)[action])==true) return 0;
        if(action==0) Capture();
        else if(action==4) ShowMedia();
        else if(action==5) { menu?.Hide(); ShowNetwork(); }
        else if(action==1 && recorder?.Active!=true) ShowRecorder();
        else recorder?.Shortcut(action+9);
        return 0;
    }

    internal void Notify(string text) => tray?.ShowBalloonTip(2400, "FlyBox", text, Forms.ToolTipIcon.Info);

    internal bool Save()
    {
        try
        {
            File.WriteAllText(SettingsPath+".tmp",JsonSerializer.Serialize(Settings));
            File.Move(SettingsPath+".tmp",SettingsPath,true);
            return true;
        }
        catch { Notify("偏好设置保存失败。"); return false; }
    }

    internal void TogglePet()
    {
        Settings.Hidden = !Settings.Hidden;
        if (Settings.Hidden) pet.Hide(); else RestorePet();
        Save();
    }

    internal async void Capture()
    {
        if (capturing) return;
        capturing = true;
        copiedLinks?.Dismiss();
        try
        {
            menu?.Hide();
            pet.Hide();
            await Task.Delay(140);
            Rectangle area = Forms.SystemInformation.VirtualScreen;
            using var image = Snip.CaptureFrame(area);
            using var overlay = new Snip(area, image);
            overlay.ShowDialog();
            using var result = overlay.Result;
            if (result == null) return;
            bool copied = false;
            try
            {
                Forms.Clipboard.SetDataObject(new Forms.DataObject(Forms.DataFormats.Bitmap, result), true, 5, 60);
                copied = true;
            }
            catch (ExternalException) { }
            if (!copied || overlay.SaveFile || Settings.AutoSave)
            {
                try
                {
                    Snip.SavePng(result, Pictures);
                    if (!copied) Notify("剪贴板繁忙，已改存到图片文件夹下的 FlyBox。");
                }
                catch { Notify(copied ? "已复制，保存 PNG 失败。" : "截图复制和保存均失败。"); }
            }
        }
        catch { Notify("截图失败，请检查当前桌面是否允许截屏。"); }
        finally
        {
            capturing = false;
            RestorePet();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        updates?.Dispose();
        if (menu != null)
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= DisplayChanged;
            network?.Stop();
        }
        Monitor?.Dispose();
        copiedLinks?.Dispose();
        media?.Terminate();
        mediaListener?.Unregister(null);
        mediaSignal?.Dispose();
        recorder?.Terminate();
        recorderListener?.Unregister(null);
        recorderSignal?.Dispose();
        retryHotkey.Stop();
        Keys?.Dispose();
        receiver?.Dispose();
        tray?.Dispose();
        networkListener?.Unregister(null);
        networkSignal?.Dispose();
        settingsListener?.Unregister(null);
        settingsSignal?.Dispose();
        single?.Dispose();
        base.OnExit(e);
    }
}
