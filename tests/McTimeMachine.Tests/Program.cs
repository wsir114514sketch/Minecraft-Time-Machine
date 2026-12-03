using McTimeMachine.Tests;

var suites = new (string Name, Action Run)[]
{
    ("BaselineRegressionTests", BaselineRegressionTests.RunAll),
    ("CasIncrementalTests", CasIncrementalTests.RunAll),
    ("SecurityAndFaultTests", SecurityAndFaultTests.RunAll),
    ("WorldPreviewTests", WorldPreviewTests.RunAll),
    ("BackupDiffTests", BackupDiffTests.RunAll),
    ("BackupDirBindingTests", BackupDirBindingTests.RunAll),
    ("SilentDaemonTests", SilentDaemonTests.RunAll),
    ("GameRootDiscoveryTests", GameRootDiscoveryTests.RunAll),
    ("AppUpdateTests", AppUpdateTests.RunAll)
};

var filter = args.Length > 0 ? args[0] : null;
var selected = string.IsNullOrWhiteSpace(filter)
    ? suites
    : suites.Where(s => s.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();

var failed = 0;
foreach (var (name, run) in selected)
{
    try
    {
        Console.Write($"[RUN ] {name} ... ");
        run();
        Console.WriteLine("PASS");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine("FAIL");
        Console.Error.WriteLine(ex);
    }
}

Console.WriteLine($"\nSummary: {selected.Length - failed}/{selected.Length} suites passed.");
return failed == 0 ? 0 : 1;
