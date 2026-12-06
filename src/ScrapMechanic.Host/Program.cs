using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using ScrapMechanic.Host.Core;

namespace ScrapMechanic.Host;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length == 2 && args[0] == "verify-backup")
            {
                var manifest = BackupStore.Verify(args[1]);
                Console.WriteLine(JsonSerializer.Serialize(new { verified = true, manifest.SourceDirectory, files = manifest.Files.Count }));
                return 0;
            }
            if (args.Length == 0 || args[0] is "help" or "--help")
            {
                Console.WriteLine("ScrapMechanic.Host agent --config <agent.json>\nScrapMechanic.Host bridge --config <client.json>\nScrapMechanic.Host <start|stop|status|restart|backup> --config <client.json>\nScrapMechanic.Host <emergency-stop|acknowledge-launch> --confirm --config <client.json>\nScrapMechanic.Host verify-backup <archive.zip>");
                return 0;
            }
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Game management requires Windows. Portable tests and backup verification can run elsewhere.");
            return await RunWindows(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(JsonSerializer.Serialize(new { time = DateTimeOffset.UtcNow, @event = "launcher_error", error = ex.Message }));
            return 1;
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task<int> RunWindows(string[] args)
    {
        var confirm = args.Length == 4 && args[1] == "--confirm";
        var offset = confirm ? 2 : 1;
        if (args.Length != offset + 2 || args[offset] != "--config") throw new ArgumentException("Expected --config <path>; use --help.");
        var configPath = Path.GetFullPath(args[offset + 1]);
        if (args[0] == "agent" && !confirm)
        {
            var config = ConfigJson.Read<AgentConfiguration>(configPath);
            config.Validate();
            // Started by an agent that just updated itself: wait for it to exit, then hand back to the scheduled task.
            if (await AfterSelfUpdate(config)) return 0;
            // The named kernel object is held for the agent lifetime, with no thread-affine lock ownership.
            using var singleton = new Mutex(false, @"Global\ScrapMechanicHost-Agent", out var created);
            if (!created) throw new InvalidOperationException("Another Scrap Mechanic agent already owns this machine.");
            Directory.CreateDirectory(config.DataDirectory);
            var log = new JsonLog(Path.Combine(config.DataDirectory, "logs"));
            try
            {
                using var cancel = new CancellationTokenSource();
                var platform = new WindowsGamePlatform();
                // AMP's Update button puts a newer release in the instance folder beside host-settings.json.
                var instanceFolder = Path.GetDirectoryName(Path.GetFullPath(config.SettingsFile))!;
                var ownFolder = AppContext.BaseDirectory;
                string? ApplySelfUpdate()
                {
                    if (!SelfUpdate.Differs(instanceFolder, ownFolder)) return null;
                    SelfUpdate.Apply(instanceFolder, ownFolder);
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(1500);   // let the reply reach the bridge
                        try { Relaunch(); log.Write("agent_restarting", "Restarting with the updated helper."); }
                        catch (Exception ex) { log.Write("agent_restart_failed", "Could not start the updated agent; start the task by hand.", new { error = ex.Message }); }
                        cancel.Cancel();
                    });
                    return $"helper files copied from {instanceFolder}; the agent restarts now.";
                }
                var userData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Axolot Games", "Scrap Mechanic", "User");
                var controller = new HostController(platform, new BackupStore(userData, log), log,
                    new FileLaunchGuard(Path.Combine(config.DataDirectory, "state.json")),
                    () => ConfigJson.Read<GameSettings>(config.SettingsFile),
                    () => ConfigJson.Read<AgentConfiguration>(configPath).AllowEmergencyTermination,
                    selfUpdate: ApplySelfUpdate);
                Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
                log.Write("agent_started", "Interactive agent online; only crash recovery (including a retry of a stale unresolved launch) can relaunch automatically.", new { platform.SessionId });
                var monitor = Monitor(controller, cancel.Token);
                try { await PipeTransport.ServeAsync(config, controller, log, cancel.Token); }
                finally { cancel.Cancel(); await monitor; }
                return 0;
            }
            catch (OperationCanceledException) { log.Write("agent_stopped", "Agent stopped; game is not force-terminated."); return 0; }
            catch (Exception ex) { log.Write("agent_error", ex.Message); throw; }
        }
        var client = ConfigJson.Read<ClientConfiguration>(configPath);
        client.Validate();
        if (args[0] == "bridge" && !confirm)
            return await Bridge.RunAsync(command => PipeTransport.SendAsync(client, command), Console.In, Console.Out,
                feed: ConsoleFeed(Path.Combine(Path.GetDirectoryName(configPath)!, "host-settings.json")));
        var reply = await PipeTransport.SendAsync(client, args[0] + (confirm ? " CONFIRM" : ""));
        Console.WriteLine(JsonSerializer.Serialize(reply, ConfigJson.Options));
        return reply.Ok ? 0 : 2;
    }

    // The bridge reads AMP's host-settings.json (next to client.json) only for the console feed; the agent still owns
    // every game setting. Without it the bridge runs exactly as before.
    private static GameConsoleFeed? ConsoleFeed(string settingsPath)
    {
        try
        {
            var settings = ConfigJson.Read<GameSettings>(settingsPath);
            settings.Validate();
            return GameConsoleFeed.For(settings); // player tracking runs even when the log itself is hidden
        }
        catch (Exception ex)
        {
            Console.WriteLine($"SM_GAMELOG_UNAVAILABLE reason={ex.Message}");
            return null;
        }
    }

    private const string WaitPidVariable = "SMHOST_AFTER_UPDATE_PID";

    // Starts this same command line again (now loading the updated files) as a detached process that first waits
    // for this process to exit.
    private static void Relaunch()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown process path.");
        var args = Environment.GetCommandLineArgs();
        // "dotnet ScrapMechanic.Host.dll agent ..." reports the .dll as args[0]; a native host reports itself.
        var dotnetHost = string.Equals(Path.GetFileNameWithoutExtension(exe), "dotnet", StringComparison.OrdinalIgnoreCase);
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory };
        foreach (var a in dotnetHost ? args : args.Skip(1)) start.ArgumentList.Add(a);
        start.Environment[WaitPidVariable] = Environment.ProcessId.ToString();
        using var _ = Process.Start(start) ?? throw new InvalidOperationException("Process.Start returned no process.");
    }

    // In the relaunched agent: wait (up to 60 s) for the old one to exit. Then ask Task Scheduler to run the agent
    // task so it stays the task's process; if the task does not come up (no permission, or not found), carry on as
    // the agent here. True = the task took over, so this process should exit.
    [SupportedOSPlatform("windows")]
    private static async Task<bool> AfterSelfUpdate(AgentConfiguration config)
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable(WaitPidVariable), out var pid)) return false;
        Environment.SetEnvironmentVariable(WaitPidVariable, null);
        try { using var old = Process.GetProcessById(pid); if (!old.WaitForExit(60000)) throw new InvalidOperationException("The previous agent did not exit."); }
        catch (ArgumentException) { /* already gone */ }
        try
        {
            var installation = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(config.DataDirectory))!, "installation.json");
            if (!File.Exists(installation)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(installation));
            var task = doc.RootElement.TryGetProperty("TaskName", out var t) ? t.GetString() : null;
            if (string.IsNullOrWhiteSpace(task)) return false;
            var run = new ProcessStartInfo("schtasks.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "/run", "/tn", task }) run.ArgumentList.Add(a);
            using (var p = Process.Start(run)!) { p.WaitForExit(15000); if (!p.HasExited || p.ExitCode != 0) return false; }
            for (var i = 0; i < 30; i++)
            {
                await Task.Delay(500);
                if (Mutex.TryOpenExisting(@"Global\ScrapMechanicHost-Agent", out var m)) { m.Dispose(); return true; }
            }
        }
        catch { }
        return false;
    }

    private static async Task Monitor(HostController controller, CancellationToken cancellation)
    {
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                await controller.PollAsync();
                await Task.Delay(1000, cancellation);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }
}
