using Point = System.Drawing.Point;

namespace FlyBox;

internal sealed class Preferences
{
    public string? VergePath { get; set; }
    public bool BackgroundMonitor { get; set; } = true;
    public bool Hidden { get; set; }
    public MediaOptions Media { get; set; } = new();
    public CivitaiOptions Civitai { get; set; } = new();
    public RecordingOptions Recording { get; set; } = new();
    public UpdateOptions Updates { get; set; } = new();
    public bool Dark { get; set; } = true;
    public string ScreenshotKey { get; set; } = "Alt+A";
    public string MediaKey { get; set; } = "";
    public string NetworkKey { get; set; } = "";
    public bool AutoSave { get; set; }
    public Point? Location { get; set; }
    public string? CutoutRoot { get; set; }
    public string? ExternalCudaDir { get; set; }
}
