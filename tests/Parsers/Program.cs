using FlyBox.Tests;

var suites = ParserChecks.Suites;
if (args is ["--list"])
{
    foreach (var suite in suites) Console.WriteLine(suite.Name);
    return 0;
}

if (args.Length > 0)
{
    var names = new HashSet<string>(args, StringComparer.OrdinalIgnoreCase);
    var selected = suites.Where(s => names.Contains(s.Name)).ToArray();
    if (selected.Length != names.Count)
    {
        Console.Error.WriteLine("Unknown test group. Use --list to see available groups.");
        return 2;
    }
    suites = selected;
}

foreach (var suite in suites)
{
    suite.Run();
    Console.WriteLine($"PASS {suite.Name}");
}
return 0;
