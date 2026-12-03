using GtnhBackupManager;

namespace McTimeMachine.Tests;

internal static class SilentDaemonTests
{
    public static void RunAll()
    {
        TestNativeProcessCommandLineReader();
        TestInferGameRootFromCommandLine();
        TestLazySystemMetricsSleepAndWake();
        TestNamedPipeWakeIpc();
        TestSessionWatchModeOnScheduler();
        TestResolveWakeTargetRoot();
    }

    private static void TestNativeProcessCommandLineReader()
    {
        var ok = NativeProcessReader.TryGetProcessCommandLine(Environment.ProcessId, out var cmd);
        TestAssert.True(ok, "NativeProcessReader must read current process command line via Win32 NtQueryInformationProcess");
        TestAssert.True(!string.IsNullOrWhiteSpace(cmd), "Command line must be non-empty");
    }

    private static void TestInferGameRootFromCommandLine()
    {
        var root = TestHelpers.CreateTempDir("mc_tm_infer");
        try
        {
            var inst122 = Path.Combine(root, "versions", "1.2.2");
            var inst1710 = Path.Combine(root, "versions", "1.7.10");
            var inst1204 = Path.Combine(root, "versions", "1.20.4 Space");
            Directory.CreateDirectory(Path.Combine(inst122, "saves"));
            Directory.CreateDirectory(Path.Combine(inst1710, "saves"));
            Directory.CreateDirectory(Path.Combine(inst1204, "saves"));

            var cmd1204 = $"javaw.exe -Xmx4G -cp lwjgl.jar net.minecraft.client.main.Main --gameDir \"{inst1204}\" --version 1.20.4";
            TestAssert.Equal(inst1204, NativeProcessReader.TryInferGameRootFromCommandLine(cmd1204), "Infer 1.20.4 --gameDir with spaces");

            var cmd1710 = $"javaw.exe -cp launchwrapper.jar net.minecraft.launchwrapper.Launch --gameDir {inst1710} --tweakClass cpw.mods.fml.common.launcher.FMLTweaker";
            TestAssert.Equal(inst1710, NativeProcessReader.TryInferGameRootFromCommandLine(cmd1710), "Infer 1.7.10 --gameDir");

            var cmd122 = $"javaw.exe -Djava.library.path=\"{inst122}\\natives\" -cp minecraft.jar;lwjgl.jar net.minecraft.client.Minecraft";
            TestAssert.Equal(inst122, NativeProcessReader.TryInferGameRootFromCommandLine(cmd122, new[] { inst122 }), "Infer 1.2.2 from natives/knownRoots");

            var nonMc = $"java.exe -jar \"{inst1204}\\helper-tool.jar\"";
            TestAssert.True(NativeProcessReader.TryInferGameRootFromCommandLine(nonMc, new[] { inst1204 }) == null, "Non-MC Java app must return null");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(root);
        }
    }

    private static void TestLazySystemMetricsSleepAndWake()
    {
        using var svc = new SystemMetricsService();
        TestAssert.True(svc.IsSleeping, "SystemMetricsService must start asleep with 0 background polling");
        _ = svc.GetSnapshot();
        TestAssert.False(svc.IsSleeping, "SystemMetricsService must wake up immediately when GetSnapshot is called");
    }

    private static void TestNamedPipeWakeIpc()
    {
        var pipeName = "McTimeMachine_TestPipe_" + Guid.NewGuid().ToString("N")[..8];
        using var cts = new CancellationTokenSource();
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        _ = SilentDaemonHost.RunPipeServerAsync(cmd => received.TrySetResult(cmd), cts.Token, pipeName);
        Thread.Sleep(80);

        var signaled = SilentDaemonHost.TrySignalExistingInstance("OPEN_UI|E:\\TestRoot", pipeName, timeoutMs: 2000);
        TestAssert.True(signaled, "Named pipe wake client must connect and signal server");
        var completed = received.Task.Wait(TimeSpan.FromSeconds(3));
        TestAssert.True(completed, "Pipe server must receive wake command");
        TestAssert.Equal("OPEN_UI|E:\\TestRoot", received.Task.Result, "Wake command payload mismatch");

        cts.Cancel();
    }

    private static void TestSessionWatchModeOnScheduler()
    {
        var root = TestHelpers.CreateTempDir("mc_tm_watch_mode");
        try
        {
            TestHelpers.CreateSyntheticWorld(root, "WatchWorld", "1.20.4");
            var guard = new GameGuard(root);
            var scanner = new BackupScanner(root);
            var service = new BackupService(root, guard, scanner);
            using var scheduler = new AutoBackupScheduler(root, guard, scanner, service, new AutoBackupConfig(false, 15, 12, true, "skip"));

            TestAssert.False(scheduler.GetStatus().Enabled, "Saved auto-backup config remains disabled");
            scheduler.EnableSessionWatchMode();
            TestAssert.False(scheduler.GetStatus().Enabled, "Session watch override must not corrupt saved user config");
            var paused = scheduler.ToggleTrayPause();
            TestAssert.True(paused && scheduler.IsPausedByTray, "Tray pause toggle should pause");
            paused = scheduler.ToggleTrayPause();
            TestAssert.False(paused || scheduler.IsPausedByTray, "Tray pause toggle should resume");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(root);
        }
    }

    private static void TestResolveWakeTargetRoot()
    {
        var temp = TestHelpers.CreateTempDir("mc_tm_wake_root");
        try
        {
            var gameRoot = Path.Combine(temp, "versions", "[Pack-测试实例]");
            var savesDir = Path.Combine(gameRoot, "saves", "World1");
            Directory.CreateDirectory(savesDir);
            File.WriteAllBytes(Path.Combine(savesDir, "level.dat"), TestHelpers.BuildLevelDatBytes(levelName: "World1"));

            var nestedDir = Path.Combine(gameRoot, "mods", "deep");
            Directory.CreateDirectory(nestedDir);

            var resolved = GtnhBackupManager.Program.ResolveWakeTargetRoot(null, gameRoot, gameRoot);
            TestAssert.Equal(gameRoot, resolved, "ResolveWakeTargetRoot should detect gameRoot when explicitRoot is null");

            var resolvedNested = GtnhBackupManager.Program.ResolveWakeTargetRoot(null, nestedDir, nestedDir);
            TestAssert.Equal(gameRoot, resolvedNested, "ResolveWakeTargetRoot should walk up from nested folder");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(temp);
        }
    }
}
