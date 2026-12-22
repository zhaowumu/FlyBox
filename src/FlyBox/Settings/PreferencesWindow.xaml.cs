using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace FlyBox;

public partial class PreferencesWindow : Window
{
    readonly App app;
    internal readonly TextBox[] Editors=new TextBox[Shortcuts.Labels.Length];
    bool dirty;
    internal bool HasUnsavedKeys=>dirty;

    internal PreferencesWindow(App owner)
    {
        app=owner;
        InitializeComponent();
        Height=Math.Min(Height,SystemParameters.WorkArea.Height);
        for(int i=0;i<Editors.Length;i++)
        {
            var row=new DockPanel {Margin=new Thickness(0,5,0,5)};
            var edit=Editors[i]=new TextBox {Width=164,Height=35,MaxLength=32,FontFamily=new("Segoe UI"),
                FontWeight=FontWeights.SemiBold,HorizontalContentAlignment=HorizontalAlignment.Center,
                ToolTip="Ctrl 或 Alt，可加 Shift，再加字母、数字或 F1–F24"};
            AutomationProperties.SetName(edit,Shortcuts.Labels[i]);
            edit.Style=(Style)FindResource("KeyEditor");
            edit.GotKeyboardFocus+=(_,_)=>edit.SelectAll();
            edit.PreviewKeyDown+=ReadChord;
            edit.TextChanged+=(_,_)=>{dirty=true; Message("键位尚未保存。");};
            DockPanel.SetDock(edit,Dock.Right);
            row.Children.Add(edit);
            row.Children.Add(new TextBlock {Text=Shortcuts.Labels[i],VerticalAlignment=VerticalAlignment.Center});
            Rows.Children.Add(row);
        }
        LoadKeys(app.Settings);
        app.Updates.Changed+=ShowUpdate;
        Closed+=(_,_)=>app.Updates.Changed-=ShowUpdate;
        ShowUpdate();
        Sync();
        Activated+=(_,_)=>Sync();
        PreviewKeyDown+=(_,e)=>
        {
            if(e.Key!=Key.Escape) return;
            if(UpdatePanel.IsVisible) UpdatesPage(this,e); else Close();
        };
    }

    void UpdatesPage(object sender,RoutedEventArgs e)
    {
        bool show=UpdatePanel.Visibility!=Visibility.Visible;
        UpdatePanel.Visibility=show?Visibility.Visible:Visibility.Collapsed;
        GeneralPanel.Visibility=show?Visibility.Collapsed:Visibility.Visible;
        PageTitle.Text=show?"软件更新":"偏好设置";
        ShowUpdate();
    }
    void ShowUpdate()
    {
        var service=app.Updates;
        var options=app.Settings.Updates;
        VersionLabel.Text="FlyBox  v"+ReleasePackage.Installed+"    ·    Windows x64";
        LastCheck.Text="正式版    ·    "+(options.LastCheck?.ToLocalTime().ToString("上次检查 yyyy-MM-dd HH:mm")??"尚未检查");
        UpdatesLink.Content=UpdatePanel.Visibility==Visibility.Visible?"‹  返回偏好设置":
            service.Available!=""?"新版 v"+service.Available+"  ›":"软件更新  ›";
        CheckNow.Content=service.Busy?"处理中…":service.ActionLabel;
        CheckNow.IsEnabled=!service.Busy;
        AutoCheck.IsChecked=options.Check;
        AutoDownload.IsChecked=options.Download && options.Check;
        AutoInstall.IsChecked=options.Install && options.Check && options.Download;
        AutoCheck.IsEnabled=!service.Busy;
        AutoDownload.IsEnabled=options.Check && !service.Busy;
        AutoInstall.IsEnabled=options.Check && options.Download && !service.Busy;
        Rollback.IsEnabled=!service.Busy && service.Previous!="";
        Rollback.Content=service.Previous==""?"暂无可恢复版本":"恢复到 v"+service.Previous;
        UpdateStatus.Text=service.Status!=""?service.Status:"可随时手动检查更新，升级后可恢复到上一版本。";
    }
    void UpdateOption(object sender,RoutedEventArgs e)
    {
        var options=app.Settings.Updates;
        if(sender==AutoCheck) options.Check=AutoCheck.IsChecked==true;
        if(sender==AutoDownload) options.Download=AutoDownload.IsChecked==true;
        if(sender==AutoInstall) options.Install=AutoInstall.IsChecked==true;
        app.Updates.SettingsChanged();
    }
    async void CheckUpdate(object sender,RoutedEventArgs e)
    {
        var service=app.Updates;
        if(service.Staged && dirty) {UpdateStatus.Text="请先返回偏好设置保存快捷键，或关闭窗口放弃修改。";return;}
        await service.Perform(true,install:service.Staged,download:service.Available!="");
    }
    async void RestoreVersion(object sender,RoutedEventArgs e)
    {
        if(dirty) {UpdateStatus.Text="请先保存快捷键。";return;}
        if(MessageBox.Show(this,"恢复到 v"+app.Updates.Previous+" 并重启？当前版本将不再自动安装。","恢复上一版本",
            MessageBoxButton.OKCancel,MessageBoxImage.Question)==MessageBoxResult.OK)
            await app.Updates.Perform(true,rollback:true);
    }
    void Changes(object sender,RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(ReleaseInfo.Releases){UseShellExecute=true}); }
        catch { UpdateStatus.Text="无法打开浏览器。"; }
    }

    void Sync()
    {
        Dark.IsChecked=app.Settings.Dark;
        Light.IsChecked=!app.Settings.Dark;
        LaunchAtLogin.IsChecked=Startup.Enabled;
        ShowPet.IsChecked=!app.Settings.Hidden;
        AutoSave.IsChecked=app.Settings.AutoSave;
        Prompt.IsChecked=app.ListeningForLinks;
        Monitor.IsChecked=app.Settings.BackgroundMonitor;
        SyncComponents();
        ShowStatus();
    }
    void SyncComponents(string? hint=null)
    {
        var status=Components.Check(app.Root,app.Settings.Media);
        ComponentsSummary.Text=$"FFmpeg：{(status.HasFFmpeg?"已就绪":"未安装")}       ·       yt-dlp：{(status.HasYtDlp?status.YtDlpVersion:"未安装")}";
        InstallComponentsButton.Visibility=status.Ready?Visibility.Collapsed:Visibility.Visible;
        InstallComponentsButton.IsEnabled=RecheckButton.IsEnabled=!Components.Installing;
        if(hint!=null) ComponentsHint.Text=hint;
        else if(!Components.Installing)
            ComponentsHint.Text=status.Ready?"必需组件已全部就绪，媒体下载与屏幕录制均可正常使用。":
                $"当前{status.MissingText}，点击「一键安装」自动补齐。";
    }
    void RecheckComponents(object sender,RoutedEventArgs e)
    {
        SyncComponents();
        app.RefreshComponentStatus();
    }
    async void InstallComponents(object sender,RoutedEventArgs e)
    {
        if(Components.Installing) return;
        InstallComponentsButton.IsEnabled=RecheckButton.IsEnabled=false;
        var engine=new MediaEngine(app.Root,app.Settings.Media);
        var progress=new Progress<string>(msg=>ComponentsHint.Text=msg);
        try
        {
            var (_,message)=await Components.InstallMissing(engine,progress);
            SyncComponents(message);
            app.RefreshComponentStatus();
        }
        catch(Exception ex)
        {
            SyncComponents(MediaEngine.Describe(ex));
        }
    }
    void ChooseTheme(object sender,RoutedEventArgs e) => app.SetDark(sender==Dark);
    void Toggle(object sender,RoutedEventArgs e)
    {
        if(sender==LaunchAtLogin && !Startup.Set(LaunchAtLogin.IsChecked==true))
        {
            LaunchAtLogin.IsChecked=Startup.Enabled;
            Message("无法修改开机启动项，请检查系统权限。",true);
        }
        if(sender==ShowPet) app.TogglePet();
        if(sender==Monitor) app.SetBackground(Monitor.IsChecked==true);
        if(sender==AutoSave) {app.Settings.AutoSave=AutoSave.IsChecked==true; app.Save();}
        if(sender==Prompt && !app.SetLinkPrompts(Prompt.IsChecked==true))
        {
            Prompt.IsChecked=app.ListeningForLinks;
            Message("无法开启剪贴板提示，请稍后重试。",true);
        }
    }
    void OpenFolder(object sender,RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(App.Pictures);
            Process.Start(new ProcessStartInfo(App.Pictures) { UseShellExecute=true });
        }
        catch { Message("无法打开截图文件夹。",true); }
    }
    void LoadKeys(Preferences settings)
    {
        var values=Shortcuts.Read(settings);
        for(int i=0;i<values.Length;i++) Editors[i].Text=values[i];
        dirty=false;
    }
    void Message(string text,bool warning=false)
    {
        Status.Text=text;
        Status.SetResourceReference(TextBlock.ForegroundProperty,warning?"WarningBrush":"MutedBrush");
    }
    internal void ShowStatus(string success="空白表示禁用。外观和常用设置即时生效。")
    {
        if(dirty) return;
        var failed=Shortcuts.Read(app.Settings).Where((k,i)=>!string.IsNullOrEmpty(k) && app.Keys?.Ready(i)==false).ToArray();
        if(failed.Length==0) Message(success);
        else Message("未接管："+string.Join("、",failed)+"。"+
            (failed.Contains(app.Settings.ScreenshotKey)?"截图键释放后会自动重试。":"请检查其他程序的快捷键。"),true);
    }
    void Reset(object sender,RoutedEventArgs e)
    {
        LoadKeys(new());
        dirty=true;
        Message("已填入默认键位，点击「保存快捷键」生效。");
    }
    void Apply(object sender,RoutedEventArgs e)
    {
        if(!app.ApplyKeys(Editors.Select(t=>t.Text).ToArray(),out var message)) {Message(message,true);return;}
        LoadKeys(app.Settings);
        ShowStatus(message);
    }
    // Already registered chords arrive through WM_HOTKEY instead of KeyDown.
    internal bool CaptureRegistered(string chord)
    {
        if(!IsActive || Keyboard.FocusedElement is not TextBox edit || !Editors.Contains(edit)) return false;
        edit.Text=chord;
        edit.SelectAll();
        return true;
    }
    void ReadChord(object sender,KeyEventArgs e)
    {
        var key=e.Key==Key.System ? e.SystemKey : e.Key;
        var edit=(TextBox)sender;
        if(key==Key.Delete) {edit.Clear(); e.Handled=true; return;}
        if(key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.Tab) return;
        var modifiers=Keyboard.Modifiers;
        if((modifiers&(ModifierKeys.Control|ModifierKeys.Alt))==0) return;
        e.Handled=true;
        var vk=KeyInterop.VirtualKeyFromKey(key);
        if((modifiers&ModifierKeys.Windows)!=0 || vk is not (>=48 and <=57 or >=65 and <=90 or >=112 and <=135))
        {
            Message("请使用字母、数字或 F1–F24 搭配 Ctrl 或 Alt。",true);
            return;
        }
        edit.Text=new Chord((uint)modifiers,(uint)vk).ToString();
        edit.SelectAll();
    }
}
