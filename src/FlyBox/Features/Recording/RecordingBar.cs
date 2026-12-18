using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FlyBox;

internal sealed class RecordingBar : Window
{
    readonly TextBlock label = new() { VerticalAlignment=VerticalAlignment.Center,
        Margin=new Thickness(6,0,14,0), FontWeight=FontWeights.SemiBold };
    readonly Button action;
    readonly Button stop;
    readonly bool replay;
    bool closing;

    internal RecordingBar(bool isReplay,Action primary,Action end)
    {
        replay=isReplay;
        Title="FlyBox · 录制控制";
        WindowStyle=WindowStyle.None;
        ShowInTaskbar=false;
        AllowsTransparency=true;
        Topmost=true;
        ResizeMode=ResizeMode.NoResize;
        SizeToContent=SizeToContent.WidthAndHeight;
        FontFamily=new FontFamily("Microsoft YaHei UI");
        Background=Brushes.Transparent;
        Left=SystemParameters.WorkArea.Left+Math.Max(0,(SystemParameters.WorkArea.Width-372)/2);
        Top=SystemParameters.WorkArea.Top+22;
        Button Make(string caption,Action handler,Color bg)
        {
            var button = new Button { Content=caption,Padding=new Thickness(12,6,12,6),Background=new SolidColorBrush(bg),
                Margin=new Thickness(3,0,0,0),BorderThickness=new Thickness(0),Foreground=Brushes.White,Cursor=Cursors.Hand };
            button.Click+=(_,_)=>handler();
            return button;
        }
        action=Make(replay?"保存回放":"暂停",primary,Color.FromRgb(12,128,114));
        stop=Make(replay?"关闭回放":"结束",end,Color.FromRgb(191,63,79));
        var frame=new Border {CornerRadius=new CornerRadius(12),
            Padding=new Thickness(10,8,10,8),Child=new StackPanel {Orientation=Orientation.Horizontal,Children={label,action,stop}}};
        frame.SetResourceReference(Border.BackgroundProperty,"SheetBrush");
        frame.SetResourceReference(Border.BorderBrushProperty,"EdgeBrush");
        frame.BorderThickness=new Thickness(1);
        label.SetResourceReference(TextBlock.ForegroundProperty,"InkBrush");
        Content=frame;
        label.Cursor=Cursors.SizeAll;
        label.MouseLeftButtonDown+=(_,e)=>{ if(e.ButtonState==MouseButtonState.Pressed) DragMove(); };
        Closing+=(_,e)=> {if (!closing) {e.Cancel=true; Dispatcher.InvokeAsync(end);} };
        SourceInitialized+=(_,_)=>RecordingSource.SetWindowDisplayAffinity(this.Handle(),0x11);
        Update("正在准备…",true,false);
    }
    public void Update(string message,bool busy,bool paused)
    {
        label.Text=message;
        if(!replay) action.Content=paused?"继续":"暂停";
        action.IsEnabled=stop.IsEnabled=!busy;
    }
    public void Finish() {closing=true; Close();}
}
