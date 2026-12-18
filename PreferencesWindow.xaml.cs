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
        Sync();
        Activated+=(_,_)=>Sync();
        PreviewKeyDown+=(_,e)=>{ if(e.Key==Key.Escape) Close(); };
    }

    void Sync()
    {
        Dark.IsChecked=app.Settings.Dark;
        Light.IsChecked=!app.Settings.Dark;
        ShowPet.IsChecked=!app.Settings.Hidden;
        AutoSave.IsChecked=app.Settings.AutoSave;
        Prompt.IsChecked=app.ListeningForLinks;
        Monitor.IsChecked=app.Settings.BackgroundMonitor;
        ShowStatus();
    }
    void ChooseTheme(object sender,RoutedEventArgs e) => app.SetDark(sender==Dark);
    void Toggle(object sender,RoutedEventArgs e)
    {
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
