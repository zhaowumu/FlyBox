using System;

namespace FlyBox.Tests;

internal static partial class ParserChecks
{
    static void Check(bool ok,string label)
    {
        if(!ok) throw new InvalidOperationException(label);
    }

    internal static readonly (string Name, Action Run)[] Suites =
    [
        (nameof(Links), Links),
        (nameof(Douyin), Douyin),
        (nameof(Kuaishou), Kuaishou),
        (nameof(Xiaohongshu), Xiaohongshu),
        (nameof(Twitter), Twitter),
        (nameof(Telegram), Telegram)
    ];

    public static void Run()
    {
        foreach (var suite in Suites) suite.Run();
    }
}
