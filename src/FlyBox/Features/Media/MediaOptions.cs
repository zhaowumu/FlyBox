using System;
using System.IO;

namespace FlyBox;

internal sealed record MediaOptions
{
    public bool PromptForLinks { get; set; } = true;
    public string Folder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Downloads","FlyBox");
    public int Route { get; set; }
    public int Port { get; set; } = 7897;
    public bool UseCookies { get; set; }
    public string? CookieFile { get; set; }
}
