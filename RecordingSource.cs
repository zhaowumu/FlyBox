using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Forms = System.Windows.Forms;

namespace FlyBox;

internal sealed class RecordingOptions
{
    public int Mode { get; set; }
    public int Audio { get; set; }
    public int Limit { get; set; } = 1080;
    public int Fps { get; set; } = 30;
    public int ReplaySeconds { get; set; } = 30;
    public bool Cursor { get; set; } = true;
    public bool Software { get; set; }
    public bool Gif { get; set; }
    public string? Folder { get; set; }
    public string RecordKey { get; set; } = "Ctrl+Alt+F8";
    public string PauseKey { get; set; } = "Ctrl+Alt+F9";
    public string ReplayKey { get; set; } = "Ctrl+Alt+F10";
    public string? Display { get; set; }
    public string Output => string.IsNullOrEmpty(Folder)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),"FlyBox") : Folder;
}

internal record RecordingSource(string Label, nint Handle, bool Window, Rectangle Bounds, Rectangle Crop, uint Pid = 0)
{
    [DllImport("user32.dll")] static extern nint MonitorFromPoint(Point p,uint flags);
    [DllImport("user32.dll")] static extern bool EnumWindows(Func<nint,nint,bool> cb,nint param);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint handle);
    [DllImport("user32.dll")] static extern bool IsIconic(nint handle);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint handle,out uint pid);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetWindowText(nint handle,StringBuilder buffer,int size);
    [DllImport("user32.dll")] static extern bool GetClientRect(nint handle,out Rectangle area);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint hwnd,int attribute,out int value,int size);
    [DllImport("user32.dll")] internal static extern bool SetWindowDisplayAffinity(nint handle,uint affinity);

    public static RecordingSource Screen(Forms.Screen display, Rectangle? region = null)
    {
        var bounds = display.Bounds;
        var crop = region ?? bounds;
        if (!bounds.Contains(crop)) throw new InvalidOperationException("请在同一块显示器内选择区域。");
        return new(display.DeviceName,MonitorFromPoint(bounds.Location,0),false,bounds,crop);
    }

    public static RecordingSource ForWindow(nint handle,string title)
    {
        GetWindowThreadProcessId(handle,out uint pid);
        if (!GetClientRect(handle,out var area) || area.Width < 2 || area.Height < 2)
            throw new InvalidOperationException("目标窗口已关闭或没有可录制内容。");
        return new(title,handle,true,area,area,pid);
    }

    public static List<RecordingSource> Windows()
    {
        List<RecordingSource> result = [];
        EnumWindows((h,_) =>
        {
            GetWindowThreadProcessId(h,out var pid);
            if (pid == Environment.ProcessId || !IsWindowVisible(h) || IsIconic(h)) return true;
            if (DwmGetWindowAttribute(h,14,out int cloaked,4)==0 && cloaked!=0) return true;
            var name = new StringBuilder(256);
            if (GetWindowText(h,name,name.Capacity) > 0 && name.ToString() != "Program Manager")
                try { result.Add(ForWindow(h,name.ToString())); } catch (InvalidOperationException) { }
            return true;
        },0);
        return result;
    }

    public bool Available
    {
        get
        {
            if (Handle == 0) return false;
            if (!Window) return Forms.Screen.AllScreens.Any(s=>s.Bounds == Bounds && MonitorFromPoint(s.Bounds.Location,0)==Handle);
            GetWindowThreadProcessId(Handle,out var pid);
            return pid==Pid && IsWindowVisible(Handle) && !IsIconic(Handle);
        }
    }

    public Size OutputSize(int limit)
    {
        if (Crop.Width < 16 || Crop.Height < 16) throw new InvalidOperationException("所选区域太小，请至少选择 16 × 16 像素。");
        double factor = Math.Min(1,Math.Min(limit/(double)Math.Min(Crop.Width,Crop.Height),
            limit*16d/9/Math.Max(Crop.Width,Crop.Height)));
        return new(Math.Max(2,(int)(Crop.Width*factor)&~1),Math.Max(2,(int)(Crop.Height*factor)&~1));
    }

    public string Filter(RecordingOptions options, string encoder)
    {
        Size output = OutputSize(options.Limit);
        string id = Window ? $"hwnd={(nuint)Handle}" : $"hmonitor={(nuint)Handle}";
        string crop = Crop == Bounds ? "" :
            $":crop_left={Crop.Left-Bounds.Left}:crop_top={Crop.Top-Bounds.Top}:crop_right={Bounds.Right-Crop.Right}:crop_bottom={Bounds.Bottom-Crop.Bottom}";
        string gpu = $"gfxcapture={id}{crop}:capture_cursor={(options.Cursor?1:0)}:max_framerate={options.Fps}" +
            $":width={output.Width}:height={output.Height}:resize_mode=scale_aspect";
        return gpu + (encoder == "h264_nvenc" ? "" : ",hwdownload,format=bgra,format=nv12") + "[v]";
    }
}
