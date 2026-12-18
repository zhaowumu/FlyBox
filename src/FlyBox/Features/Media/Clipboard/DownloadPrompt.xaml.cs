using FlyBox.Parsers;
using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Forms=System.Windows.Forms;
using Point=System.Drawing.Point;

namespace FlyBox;

public partial class DownloadPrompt : Window
{
    readonly DispatcherTimer timeout=new(){Interval=TimeSpan.FromSeconds(10)};
    Action<bool>? accepted;
    internal DownloadPrompt(Uri[] links,Action<bool> accepted)
    {
        InitializeComponent();
        this.accepted=accepted;
        if(links.Length==1)
        {
            var link=links[0];
            var source=MediaLinks.Site(link);
            bool discreet=MediaLinks.PrivateSite(link);
            SourceLabel.Text=discreet?"视频链接":link.IdnHost;
            Question.Text=discreet || source==link.IdnHost?"要下载刚复制的媒体吗？":$"要下载刚复制的 {source} 作品吗？";
            SaveNow.ToolTip="单个视频按最佳画质保存为 MP4，多项内容先选择";
        }
        else
        {
            SourceLabel.Text="批量链接";
            Question.Text=$"要解析刚复制的 {links.Length} 条链接吗？";
            SaveNow.Content="解析并选择";
            Preview.Visibility=Visibility.Collapsed;
        }
        timeout.Tick+=(_,_)=>Close();
        MouseEnter+=(_,_)=>timeout.Stop();
        MouseLeave+=(_,_)=>{ if(IsVisible) timeout.Start(); };
        Closed+=(_,_)=>{timeout.Stop(); this.accepted=null;};
        SourceInitialized+=(_,_)=>HwndSource.FromHwnd(this.Handle())?.AddHook(NoActivate);
    }

    // WM_MOUSEACTIVATE: keep the original app focused until a download action is chosen.
    static nint NoActivate(nint hwnd,int msg,nint wp,nint lp,ref bool handled)
    {
        if(msg!=0x21) return 0;
        handled=true;
        return 3;
    }

    internal void Reveal()
    {
        Opacity=0;
        Show();
        var work=Forms.Screen.FromPoint(Forms.Cursor.Position).WorkingArea;
        void Place()
        {
            var box=this.Bounds();
            this.MoveTo(Desktop.Clamp(new Point(work.Right-box.Width-6,work.Bottom-box.Height-6),work,box.Width,box.Height));
        }
        Place();
        UpdateLayout();
        Place();
        Opacity=1;
        timeout.Start();
    }

    void Accept(bool quick)
    {
        var action=accepted;
        Close();
        action?.Invoke(quick);
    }
    void Download(object sender,RoutedEventArgs e)=>Accept(Preview.Visibility==Visibility.Visible);
    void Choose(object sender,RoutedEventArgs e)=>Accept(false);
    void Ignore(object sender,RoutedEventArgs e)=>Close();
}
