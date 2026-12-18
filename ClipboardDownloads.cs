using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Interop;
using System.Windows.Threading;

namespace FlyBox;

internal static class VideoClipboard
{
    public const int MaxChars=30000;

    // Keep the clipboard allowlist narrower than manual parsing. A platform's
    // home page, search, user profile or an arbitrary web link is not a post.
    internal static Uri[] Find(string text)
    {
        if(text.Length>MaxChars || (!text.Contains("http",StringComparison.OrdinalIgnoreCase)
            && !text.Contains("t.me/",StringComparison.OrdinalIgnoreCase)
            && !text.Contains("telegram.me/",StringComparison.OrdinalIgnoreCase))) return [];
        var links=MediaLinks.Extract(text).Where(MediaLinks.IsPost).Take(21).ToArray();
        return links.Length<=20?links:[];
    }
}

// Read bounded Unicode text only. Never enumerate other clipboard contents,
// store a clipboard history, or touch the clipboard at application startup.
internal sealed class ClipboardDownloads : IDisposable
{
    const int ClipboardUpdate=0x031D;
    const uint UnicodeText=13;
    [DllImport("user32.dll")] static extern bool AddClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll")] static extern bool RemoveClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] static extern bool CloseClipboard();
    [DllImport("user32.dll")] static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern uint RegisterClipboardFormat(string format);
    [DllImport("kernel32.dll")] static extern nuint GlobalSize(nint handle);
    [DllImport("kernel32.dll")] static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(nint handle);

    static readonly uint Excluded=RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    static readonly uint History=RegisterClipboardFormat("CanIncludeInClipboardHistory");
    readonly HwndSource receiver;
    readonly Func<bool> suppressed;
    readonly Action<Uri[],bool> accept;
    readonly Func<uint> getSequence;
    readonly Func<bool> hasText;
    readonly Func<uint,Uri[]?> read;
    readonly DispatcherTimer debounce=new() { Interval=TimeSpan.FromMilliseconds(160) };
    DownloadPrompt? current;
    internal bool ShowingPrompt=>current?.IsVisible==true;
    bool reading;
    int revision;
    uint sequence;
    public bool Enabled { get; private set; }

    public ClipboardDownloads(HwndSource source,Func<bool> suppressed,Action<Uri[],bool> accept)
        :this(source,suppressed,accept,GetClipboardSequenceNumber,()=>IsClipboardFormatAvailable(UnicodeText),Read) { }

    internal ClipboardDownloads(HwndSource source,Func<bool> suppressed,Action<Uri[],bool> accept,
        Func<uint> getSequence,Func<bool> hasText,Func<uint,Uri[]?> read)
    {
        receiver=source;
        this.suppressed=suppressed;
        this.accept=accept;
        this.getSequence=getSequence;
        this.hasText=hasText;
        this.read=read;
        debounce.Tick+=ReadLatest;
    }

    public bool Enable()
    {
        if(Enabled) return true;
        sequence=getSequence();
        if(!AddClipboardFormatListener(receiver.Handle)) return false;
        receiver.AddHook(Watch);
        Enabled=true;
        return true;
    }

    public void Dismiss()
    {
        revision++;
        debounce.Stop();
        current?.Close();
    }

    public void Dispose()
    {
        if(!Enabled) return;
        Enabled=false;
        receiver.RemoveHook(Watch);
        RemoveClipboardFormatListener(receiver.Handle);
        Dismiss();
    }

    nint Watch(nint hwnd,int msg,nint wp,nint lp,ref bool handled)
    {
        if(msg!=ClipboardUpdate || !Enabled) return 0;
        uint next=getSequence();
        if(sequence==next) return 0;
        sequence=next;
        Dismiss();
        if(!suppressed() && hasText()) debounce.Start();
        return 0;
    }

    static bool IsPrivate()
    {
        if(IsClipboardFormatAvailable(Excluded)) return true;
        if(!IsClipboardFormatAvailable(History)) return false;
        var data=GetClipboardData(History);
        if(data==0 || GlobalSize(data)<4) return true;
        var ptr=GlobalLock(data);
        if(ptr==0) return true;
        try { return Marshal.ReadInt32(ptr)==0; }
        finally { GlobalUnlock(data); }
    }

    static Uri[]? Read(uint expected)
    {
        if(!OpenClipboard(0)) return null;
        string? text;
        try
        {
            if(expected!=GetClipboardSequenceNumber() || IsPrivate()) return [];
            var data=GetClipboardData(UnicodeText);
            if(data==0) return [];
            var bytes=GlobalSize(data);
            if(bytes<2 || bytes>(VideoClipboard.MaxChars+1)*2) return [];
            var ptr=GlobalLock(data);
            if(ptr==0) return [];
            try { text=Marshal.PtrToStringUni(ptr,(int)bytes/2); }
            finally { GlobalUnlock(data); }
        }
        finally { CloseClipboard(); }
        if(text==null) return [];
        int end=text.IndexOf('\0');
        return VideoClipboard.Find(end<0 ? text : text[..end]);
    }

    async void ReadLatest(object? sender,EventArgs args)
    {
        debounce.Stop();
        if(reading || !Enabled || suppressed()) return;
        int run=revision;
        uint expected=sequence;
        reading=true;
        try
        {
            for(int attempt=0;attempt<4;attempt++)
            {
                var links=await Task.Run(()=>read(expected));
                if(run!=revision || !Enabled || suppressed() || expected!=getSequence()) return;
                if(links==null) { await Task.Delay(90); if(run!=revision) return; continue; }
                if(links.Length>0) Present(links);
                return;
            }
        }
        catch(Exception ex) when(ex is ExternalException or UriFormatException or InvalidOperationException)
        {
            // Clipboard data can become unavailable as the source app closes.
        }
        finally
        {
            reading=false;
            if(run!=revision && Enabled && !suppressed() && sequence!=expected && hasText()) debounce.Start();
        }
    }

    void Present(Uri[] links)
    {
        int run=revision;
        var popup=new DownloadPrompt(links,quick=>
        {
            if(Enabled && run==revision && !suppressed() && sequence==getSequence()) accept(links,quick);
        });
        current=popup;
        popup.Closed+=(_,_)=> { if(current==popup) current=null; };
        popup.Reveal();
    }
}
