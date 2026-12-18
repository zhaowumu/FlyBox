using System;
using System.IO;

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
