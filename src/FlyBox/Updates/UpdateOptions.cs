using System;

namespace FlyBox;

internal sealed class UpdateOptions
{
    public bool Check {get;set;}=true;
    public bool Download {get;set;}=true;
    public bool Install {get;set;}=true;
    public DateTimeOffset? LastCheck {get;set;}
}
