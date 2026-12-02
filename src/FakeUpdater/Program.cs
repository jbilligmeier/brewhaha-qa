using Sim.Common;

// FakeUpdater --ini <path> --to <build>
// Upgrades the database set the ini points at. No artificial delays; never downgrades.
string? iniPath = null, target = null;
for (var i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--ini") iniPath = args[i + 1];
    if (args[i] == "--to") target = args[i + 1];
}
if (iniPath is null || target is null)
{
    Console.Error.WriteLine("usage: FakeUpdater --ini <path to brewhaha.ini> --to <build, e.g. 3.14.1>");
    return 2;
}

try
{
    var started = DateTime.UtcNow;
    var result = await Upgrader.UpgradeAsync(AppIni.Load(iniPath), target);
    var secs = (DateTime.UtcNow - started).TotalSeconds;
    Console.WriteLine(result.From == result.To
        ? $"Already at {result.To}; nothing to do."
        : $"Upgraded {result.From} -> {result.To} ({string.Join(", ", result.UpgradedDatabases)}) in {secs:0.0}s.");
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine($"FakeUpdater failed: {e.Message}");
    return 1;
}
