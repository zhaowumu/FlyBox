using System;
using System.IO;
using System.Linq;

namespace FlyBox;

internal static class FFmpegLocator
{
    public static string? Find()
    {
        string? Check(string? file) => file!=null && Path.IsPathFullyQualified(file) &&
            !file.StartsWith(@"\\") && File.Exists(file) ? file : null;
        var local = Check(Path.Combine(AppContext.BaseDirectory,"ffmpeg.exe"));
        if (local!=null) return local;
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH")??"").Split(';'))
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            var match = Check(Path.Combine(folder.Trim().Trim('"'),"ffmpeg.exe"));
            if (match!=null) return match;
        }
        var packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft","WinGet","Packages");
        if (Directory.Exists(packages))
            foreach (var folder in Directory.EnumerateDirectories(packages,"Gyan.FFmpeg_*"))
                foreach (var sub in Directory.EnumerateDirectories(folder,"ffmpeg-*").OrderDescending())
                    if (Check(Path.Combine(sub,"bin","ffmpeg.exe")) is string match) return match;
        return null;
    }
}
