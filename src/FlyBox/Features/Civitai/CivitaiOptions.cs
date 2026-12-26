using System.Collections.Generic;

namespace FlyBox;

internal sealed record CivitaiOptions
{
    public string Username { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string DataFolder { get; set; } = "";
    public List<string> Starred { get; set; } = [];
    public string BaseModelFilter { get; set; } = "";
}
