using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FlyBox;

internal sealed class UpdateError(string message) : Exception(message);

internal sealed record ReleasePackage(string Product,string Version,Dictionary<string,string> Files)
{
    const string Key="MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE4D5fXZs+jiKFXkRuEivmrf4jBgD3aXzmMj4pSiZwcLIaFAmzwXjDgU24J4eCDRXg/PJ+83jk3U2PQxPZaMtsOg==";
    const string Manifest="FlyBox.update.json";
    public const string Asset="FlyBox-win-x64.zip";
    public const int MaxZip=64*1024*1024;
    const int MaxFiles=160,MaxBytes=192*1024*1024;
    internal static readonly string Home=Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    internal static readonly Version Current=typeof(App).Assembly.GetName().Version!;
    internal static string Installed=>Current.ToString(3);
    internal static string Work(string home)=>Path.Combine(home,".flybox-update");
    internal static bool ValidVersion(string? value)=>value!=null && Regex.IsMatch(value,@"\A(0|[1-9][0-9]{0,3})\.(0|[1-9][0-9]{0,3})\.(0|[1-9][0-9]{0,3})\z");
    static readonly Regex Allowed=new(@"\A(FlyBox\.(exe|deps\.json|runtimeconfig\.json)|README\.md|(?:(?:amd64|x86|arm64)/)?[a-zA-Z0-9._-]+\.dll)\z");
    internal static void Require(bool ok,string message="更新包校验失败，已停止安装。")
    {
        if(!ok) throw new UpdateError(message);
    }
    internal static void Plain(string path)
    {
        if(File.Exists(path) || Directory.Exists(path))
            Require((File.GetAttributes(path)&FileAttributes.ReparsePoint)==0,"更新目录含链接，无法安全更新。");
    }
    internal static string Folder(string path)
    {
        Plain(path);
        Directory.CreateDirectory(path);
        Plain(path);
        return path;
    }

    sealed record Envelope(byte[] Payload,byte[] Signature);
    internal static byte[] Authenticate(byte[] data,ECDsa? testKey=null)
    {
        Require(data.Length<65536);
        var signed=JsonSerializer.Deserialize<Envelope>(data) ?? throw new UpdateError("更新清单无效。");
        using var key=ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(Key),out _);
        Require((testKey??key).VerifyData(signed.Payload,signed.Signature,HashAlgorithmName.SHA256),"更新包签名不匹配，已停止安装。");
        return signed.Payload;
    }
    internal static ReleasePackage Verify(byte[] data,string version)
    {
        var package=JsonSerializer.Deserialize<ReleasePackage>(Authenticate(data)) ?? throw new UpdateError("更新清单无效。");
        Require(package.Product=="FlyBox-win-x64" && ValidVersion(version) && package.Version==version &&
            package.Files.Count is >0 and <=MaxFiles && package.Files.ContainsKey("FlyBox.exe") &&
            package.Files.ContainsKey("FlyBox.dll") && package.Files.ContainsKey("FlyBox.deps.json") &&
            package.Files.ContainsKey("FlyBox.runtimeconfig.json"));
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var (name,hash) in package.Files)
            Require(Allowed.IsMatch(name) && seen.Add(name) && Regex.IsMatch(hash,@"\A[A-F0-9]{64}\z"));
        return package;
    }
    internal static ReleasePackage Check(string folder,string version)
    {
        Plain(folder);
        var manifest=Path.Combine(folder,Manifest);
        Plain(manifest);
        Require(File.Exists(manifest) && new FileInfo(manifest).Length<65536,"缺少签名清单，请先解压完整的官方绿色版。");
        var package=Verify(File.ReadAllBytes(manifest),version);
        long bytes=0;
        foreach(var (name,hash) in package.Files)
        {
            var path=Path.Combine(folder,name);
            Plain(Path.GetDirectoryName(path)!);
            Plain(path);
            using var stream=File.OpenRead(path);
            bytes+=stream.Length;
            Require(bytes<=MaxBytes && Convert.ToHexString(SHA256.HashData(stream))==hash,"文件与签名清单不符，请重新下载完整的绿色版。");
        }
        Require(FileVersionInfo.GetVersionInfo(Path.Combine(folder,"FlyBox.dll")).FileVersion==version+".0");
        return package;
    }

    internal static string[] Paths(ZipArchive zip)
    {
        Require(zip.Entries.Count is >0 and <=MaxFiles+1);
        long total=0;
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return zip.Entries.Select(e=>
        {
            Require(e.FullName.StartsWith("FlyBox/",StringComparison.Ordinal));
            var name=e.FullName[7..];
            total+=e.Length;
            Require((name==Manifest || Allowed.IsMatch(name)) && seen.Add(name) && e.Length>0 &&
                total<=MaxBytes && (name!=Manifest || e.Length<65536));
            return name;
        }).ToArray();
    }

    internal static void Unpack(byte[] bytes,string digest,string version,string stage)
    {
        Require(bytes.Length is >0 and <=MaxZip &&
            string.Equals("sha256:"+Convert.ToHexString(SHA256.HashData(bytes)),digest,StringComparison.OrdinalIgnoreCase),"下载文件哈希不匹配。");
        Require(!Directory.Exists(stage));
        using var zip=new ZipArchive(new MemoryStream(bytes),ZipArchiveMode.Read);
        var names=Paths(zip);
        Folder(stage);
        try
        {
            for(int i=0;i<names.Length;i++)
            {
                string dest=Path.Combine(stage,names[i]);
                Folder(Path.GetDirectoryName(dest)!);
                zip.Entries[i].ExtractToFile(dest);
            }
            var package=Check(stage,version);
            Require(package.Files.Count+1==names.Length);
        }
        catch { RemoveStage(stage); throw; }
    }
    // Only clean known files in an updater-owned directory. Never recurse into links.
    internal static void RemoveStage(string dir)
    {
        if(!Directory.Exists(dir)) return;
        Plain(dir);
        foreach(var name in new[]{"amd64","x86","arm64",""})
        {
            var sub=Path.Combine(dir,name);
            if(!Directory.Exists(sub)) continue;
            Plain(sub);
            foreach(var file in Directory.EnumerateFiles(sub))
            {
                string relative=Path.GetRelativePath(dir,file).Replace('\\','/');
                if(relative==Manifest || Allowed.IsMatch(relative)) File.Delete(file);
            }
            Directory.Delete(sub);
        }
    }

    internal IEnumerable<string> Names=>Files.Keys.Append(Manifest);
    internal void Snapshot(string home,string snapshot)
    {
        Require(!Directory.Exists(snapshot));
        Folder(snapshot);
        foreach(var name in Names)
        {
            string dest=Path.Combine(snapshot,name);
            Folder(Path.GetDirectoryName(dest)!);
            File.Copy(Path.Combine(home,name),dest);
        }
        Check(snapshot,Version);
    }
}
