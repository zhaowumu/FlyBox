using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using static FlyBox.ReleasePackage;

namespace FlyBox;

internal static class UpdateChecks
{
    static void Reject(Action action)
    {
        try { action(); }
        catch(UpdateError) { return; }
        throw new InvalidOperationException("Invalid update accepted");
    }
    internal static void Run(string root)
    {
        var now=DateTimeOffset.UtcNow;
        Require(AppUpdates.Due(null,now) && AppUpdates.Due(now.AddDays(-1),now) && !AppUpdates.Due(now.AddHours(-23),now));
        Require(AppUpdates.CanResume("9999.0.0","") && !AppUpdates.CanResume("9999.0.0","9999.0.0") &&
            !AppUpdates.CanResume(Installed,"") && !AppUpdates.CanResume("0.0.1",""),"pending version policy");
        Require(ValidVersion("1.10.0") && !ValidVersion("1.0.0-beta") && !ValidVersion("01.00.2") && !ValidVersion("../2"));
        Require(ReleaseInfo.Trusted(new("https://github.com/a")) && !ReleaseInfo.Trusted(new("http://github.com/a")) &&
            !ReleaseInfo.Trusted(new("https://github.com.evil.example/a")) && !ReleaseInfo.Trusted(new("https://user@github.com/a")));
        var update=new ReleaseInfo("FlyBox-win-x64",Installed,128,"sha256:"+new string('0',64));
        var payload=JsonSerializer.SerializeToUtf8Bytes(update);
        Require(!ReleaseInfo.Parse(payload).Newer && (update with {Version="9999.0.0"}).Newer);
        Reject(()=>ReleaseInfo.Parse(JsonSerializer.SerializeToUtf8Bytes(update with {Product="Other"})));
        using var key=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var signature=key.SignData(payload,HashAlgorithmName.SHA256);
        byte[] Envelope()=>JsonSerializer.SerializeToUtf8Bytes(new {Payload=payload,Signature=signature});
        Require(Authenticate(Envelope(),key).AsSpan().SequenceEqual(payload));
        Reject(()=>Authenticate(Envelope()));
        payload[2]^=1;
        Reject(()=>Authenticate(Envelope(),key));
        foreach(var bad in new[]{"FlyBox/../other.dll","FlyBox/evil.exe","FlyBox/C:/data.dll","FlyBox/tools/a.dll","FlyBox/FlyBox.dll:alt"})
        {
            using var data=new MemoryStream();
            using(var zip=new ZipArchive(data,ZipArchiveMode.Create,true)) {using var entry=zip.CreateEntry(bad).Open();entry.WriteByte(42);}
            using var read=new ZipArchive(new MemoryStream(data.ToArray()),ZipArchiveMode.Read);
            Reject(()=>Paths(read));
        }

        var test=Folder(Path.Combine(root,"swap-"+Guid.NewGuid().ToString("N")));
        var home=Folder(Path.Combine(test,"home"));
        var before=Folder(Path.Combine(test,"backup"));
        var after=Folder(Path.Combine(test,"next"));
        ReleasePackage old=new("FlyBox-win-x64","1.0.0",new() {["FlyBox.dll"]="",["Old.dll"]=""});
        ReleasePackage next=new("FlyBox-win-x64","1.1.0",new() {["FlyBox.dll"]="",["New.dll"]=""});
        foreach(var name in old.Names)
        {
            File.WriteAllText(Path.Combine(home,name),"old");
            File.WriteAllText(Path.Combine(before,name),"old");
        }
        foreach(var name in next.Names) File.WriteAllText(Path.Combine(after,name),"new");
        File.WriteAllText(Path.Combine(home,"ffmpeg.exe"),"keep");
        void Verify(string folder,string version)=>Require(File.ReadAllText(Path.Combine(folder,"FlyBox.dll"))==(version==next.Version?"new":"old"));
        bool attempted=false;
        Reject(()=>UpdateInstaller.Replace(home,before,after,old,next,Verify,()=>{attempted=true;throw new UpdateError("startup");}));
        Require(attempted && File.ReadAllText(Path.Combine(home,"FlyBox.dll"))=="old" && File.Exists(Path.Combine(home,"Old.dll"))
            && !File.Exists(Path.Combine(home,"New.dll")));
        UpdateInstaller.Replace(home,before,after,old,next,Verify,()=>{});
        Require(File.ReadAllText(Path.Combine(home,"FlyBox.dll"))=="new" && !File.Exists(Path.Combine(home,"Old.dll")) &&
            File.ReadAllText(Path.Combine(home,"ffmpeg.exe"))=="keep");
    }
}
