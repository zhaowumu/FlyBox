using System.Windows;
using System.Windows.Media;

namespace FlyBox;

internal static class Palette
{
    static readonly (string Name,string Dark,string Light)[] colors=
    [
        ("Canvas","#101215","#F3F6F9"),
        ("Sheet","#1A1D21","#FFFFFF"),
        ("Ink","#F2F4F6","#172C3C"),
        ("Secondary","#D0D8DF","#314C61"),
        ("Muted","#AAB5C0","#586F80"),
        ("Hint","#94A1AC","#6C7F8B"),
        ("Outline","#30353B","#DFE7ED"),
        ("Edge","#48515A","#C9D9E2"),
        ("Field","#14171B","#FFFFFF"),
        ("Soft","#282D34","#EFF3F7"),
        ("Hover","#303740","#F0F6F8"),
        ("Over","#19FFFFFF","#100B2438"),
        ("Pressed","#2AFFFFFF","#230B4E52"),
        ("Primary","#0B7C6E","#08796E"),
        ("Accent","#62DFBF","#087567"),
        ("AccentSoft","#183B36","#E0F1ED"),
        ("AccentInk","#85E7CE","#165752"),
        ("Blue","#8FBAFF","#426BB6"),
        ("Warning","#FFC573","#925107"),
        ("WarningSoft","#412F1C","#FFF2DA"),
        ("Danger","#FF8994","#B33440"),
        ("RoseSoft","#45252F","#FFE5E9"),
        ("Purple","#BCA6FF","#7456CD"),
        ("PurpleSoft","#362C4C","#EEE9FF"),
        ("Orange","#FFAC74","#BE5318"),
        ("OrangeSoft","#432F22","#FFEBDC"),
        ("Nav","#15181C","#FFFFFF"),
        ("NavInk","#F7F8FA","#152D3A"),
        ("NavText","#B5C0CB","#506578"),
        ("NavActive","#73E4C8","#087567"),
        ("NavSelected","#193E37","#E0F4EE"),
        ("NavHover","#272E33","#EDF3F6"),
        ("Banner","#15423E","#15575B"),
    ];

    public static void Apply(Application app,bool dark)
    {
        // WPF handles native controls, popups, scrollbars and window chrome.
#pragma warning disable WPF0001
        app.ThemeMode=dark ? ThemeMode.Dark : ThemeMode.Light;
#pragma warning restore WPF0001
        foreach(var entry in colors)
        {
            var brush=new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark?entry.Dark:entry.Light));
            brush.Freeze();
            app.Resources[entry.Name+"Brush"]=brush;
        }
    }
}
