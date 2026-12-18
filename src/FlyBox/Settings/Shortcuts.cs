using System;
using System.Collections.Generic;
using System.Linq;

namespace FlyBox;

internal readonly record struct Chord(uint Modifiers,uint Key)
{
    public static bool TryParse(string? text,out Chord chord)
    {
        chord=default;
        if(string.IsNullOrWhiteSpace(text)) return false;
        var parts=text.ToUpperInvariant().Split('+',StringSplitOptions.TrimEntries);
        uint mods=0;
        foreach(var token in parts[..^1])
        {
            uint bit=token switch { "CTRL"=>2u, "ALT"=>1u, "SHIFT"=>4u, _=>0u };
            if(bit==0 || (mods&bit)!=0) return false;
            mods|=bit;
        }
        if((mods&3)==0) return false;
        var last=parts[^1];
        if(last.Length==1 && char.IsAsciiLetterOrDigit(last[0])) chord=new(mods,last[0]);
        else if(last.StartsWith('F') && int.TryParse(last[1..],out int f) && f is >=1 and <=24)
            chord=new(mods,(uint)(111+f));
        else return false;
        return true;
    }
    public override string ToString() => ((Modifiers&2)!=0?"Ctrl+":"")+((Modifiers&1)!=0?"Alt+":"")+
        ((Modifiers&4)!=0?"Shift+":"")+(Key>=112?$"F{Key-111}":((char)Key).ToString());
}

internal sealed class Shortcuts(Func<int,Chord,bool> register,Action<int> release) : IDisposable
{
    internal static readonly string[] Labels=["区域截图","录屏面板 / 结束录制","暂停 / 继续录制","保存即时回放","媒体下载","网络管理中心"];
    internal static string[] Read(Preferences p) => [p.ScreenshotKey,p.Recording.RecordKey,p.Recording.PauseKey,
        p.Recording.ReplayKey,p.MediaKey,p.NetworkKey];
    internal static void Write(Preferences p,string[] keys) =>
        (p.ScreenshotKey,p.Recording.RecordKey,p.Recording.PauseKey,p.Recording.ReplayKey,p.MediaKey,p.NetworkKey)=
        (keys[0],keys[1],keys[2],keys[3],keys[4],keys[5]);

    // Keep each OS registration attached to its chord. Swapping actions does
    // not release either key, and a failed edit leaves the previous set intact.
    readonly Dictionary<Chord,int> active=[];
    readonly Dictionary<int,int> actions=[];
    Dictionary<Chord,int> configured=[];
    public int ActionFor(int id) => actions.GetValueOrDefault(id,-1);
    public bool Ready(int action) => actions.ContainsValue(action);
    public bool TryApply(string[] keys,bool startup,out string error)
    {
        error="";
        var wanted=new Dictionary<Chord,int>();
        for(int i=0;i<keys.Length;i++)
        {
            keys[i]=keys[i]?.Trim()??"";
            if(keys[i]=="") continue;
            if(!Chord.TryParse(keys[i],out var key))
            {
                if(startup) continue;
                error=Labels[i]+" 需要 Ctrl 或 Alt 加字母、数字或 F1–F24。";
                return false;
            }
            keys[i]=key.ToString();
            if(!wanted.TryAdd(key,i) && !startup)
            {
                error=$"{Labels[wanted[key]]}和{Labels[i]}都用了 {key}。请更换其中一个。";
                return false;
            }
        }
        var added=new List<Chord>();
        foreach(var (key,index) in wanted)
        {
            if(active.ContainsKey(key)) continue;
            int id=1;
            while(active.ContainsValue(id)) id++;
            if(!register(id,key))
            {
                if(startup || (index==0 && keys[0]=="Alt+A") || configured.GetValueOrDefault(key,-1)==index) continue;
                foreach(var temp in added) { release(active[temp]); active.Remove(temp); }
                error=$"{key} 已被占用或系统不支持，原快捷键已保留。";
                return false;
            }
            active.Add(key,id);
            added.Add(key);
        }
        configured=wanted;
        actions.Clear();
        foreach(var (key,id) in active.ToArray())
        {
            if(wanted.TryGetValue(key,out int index)) actions[id]=index;
            else { release(id); active.Remove(key); }
        }
        return true;
    }
    public bool RetryScreenshot()
    {
        if(Ready(0)) return true;
        foreach(var (key,index) in configured)
        {
            if(index!=0) continue;
            int id=1;
            while(active.ContainsValue(id)) id++;
            if(!register(id,key)) return false;
            active.Add(key,id);
            actions[id]=index;
            return true;
        }
        return false;
    }
    public void Dispose()
    {
        foreach(int id in active.Values) release(id);
        active.Clear();
        actions.Clear();
    }
}
