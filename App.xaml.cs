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
    public bool Hidden { get; set; }
    public bool AutoSave { get; set; }
    public Point? Location { get; set; }
}

public partial class App : Application
{
    internal string Root { get; private set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlyBox");
    internal static string Pictures => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "FlyBox");
    internal Preferences Settings { get; private set; } = new();
    internal string? HotkeyLabel { get; private set; }
    string SettingsPath => Path.Combine(Root, "preferences.json");
    Mutex? single;
    EventWaitHandle? networkSignal;
    RegisteredWaitHandle? networkListener;
    Pet pet = null!;
    Toolbox? menu;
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

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--check-network", var report])
        {
            Shutdown(await Checks.Inspect(report));
            return;
        }
        if (e.Args is ["--check", var dir])
        {
            Root = Path.GetFullPath(dir);
            Directory.CreateDirectory(Root);
            try { await Checks.Run(this); Shutdown(0); }
            catch (Exception ex) { File.WriteAllText(Path.Combine(Root, "failure.txt"), ex.ToString()); Shutdown(1); }
            return;
        }

        const string instanceName = @"Local\FlyBox-65394c86-2221-4dfb-8c9d-401bea376acd";
        networkSignal = new EventWaitHandle(false, EventResetMode.AutoReset, instanceName + "-network");
        single = new Mutex(true, instanceName, out bool first);
        if (!first)
        {
            if (e.Args is ["--network"]) networkSignal.Set();
            Shutdown();
            return;
        }
        Directory.CreateDirectory(Root);
        try { Settings = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(SettingsPath)) ?? new(); }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { }

        receiver = new HwndSource(new HwndSourceParameters("FlyBox.Hotkey")
            { ParentWindow = new IntPtr(-3), WindowStyle = 0 });
        receiver.AddHook(Hotkey);
        foreach (char letter in "ASQ")
            if (RegisterHotKey(receiver.Handle, 1, 0x4003, letter))
            {
                HotkeyLabel = $"Ctrl + Alt + {letter}";
                break;
            }
        tray = new Forms.NotifyIcon
        {
            Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application,
            Text = HotkeyLabel is string label ? $"FlyBox · {label} 截图" : "FlyBox · 快捷键已被占用",
            Visible = true
        };
        pet = new Pet();
        menu = new Toolbox(this);
        pet.Dropped += pos => { Settings.Location = pos; Save(); };
        pet.Open += menu.Reveal;
        tray.MouseClick += (_, _) => { if (!capturing) menu.Reveal(Forms.Cursor.Position); };
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += DisplayChanged;
        if (!Settings.Hidden) pet.Display(Settings.Location);
        networkListener = ThreadPool.RegisterWaitForSingleObject(networkSignal,
            (_, _) => Dispatcher.InvokeAsync(ShowNetwork), null, Timeout.Infinite, false);
        if (e.Args is ["--network"]) ShowNetwork();
    }

    void DisplayChanged(object? sender, EventArgs e) => Dispatcher.InvokeAsync(() =>
    {
        if (pet.IsVisible) pet.Display(Settings.Location);
    });

    nint Hotkey(nint hwnd, int msg, nint wp, nint lp, ref bool handled)
    {
        if (msg == 0x312 && wp == 1) { handled = true; Capture(); }
        return 0;
    }

    internal void Notify(string text) => tray?.ShowBalloonTip(2400, "FlyBox", text, Forms.ToolTipIcon.Info);

    internal void Save()
    {
        try { File.WriteAllText(SettingsPath, JsonSerializer.Serialize(Settings)); }
        catch { Notify("偏好设置保存失败。"); }
    }

    internal void TogglePet()
    {
        Settings.Hidden = !Settings.Hidden;
        if (Settings.Hidden) pet.Hide(); else pet.Display(Settings.Location);
        Save();
    }

    internal async void Capture()
    {
        if (capturing) return;
        capturing = true;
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
            if (!Settings.Hidden && !Dispatcher.HasShutdownStarted) pet.Display(Settings.Location);
            capturing = false;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (menu != null)
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= DisplayChanged;
            network?.Stop();
        }
        if (HotkeyLabel != null) UnregisterHotKey(receiver!.Handle, 1);
        receiver?.Dispose();
        tray?.Dispose();
        networkListener?.Unregister(null);
        networkSignal?.Dispose();
        single?.Dispose();
        base.OnExit(e);
    }
}
