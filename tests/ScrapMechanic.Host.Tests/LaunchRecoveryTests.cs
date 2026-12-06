using ScrapMechanic.Host.Core;

namespace ScrapMechanic.Host.Tests;

// Unresolved-launch recovery (2026-11-23 live incident: a game crash, then a scheduled start that
// Steam never launched, left the persistent interlock set until an operator acknowledged it).
internal static class LaunchRecoveryTests
{
    private static void Check(bool condition, string message = "Assertion failed")
    {
        if (!condition) throw new Exception(message);
    }

    private static Fixture Enabled()
    {
        var f = new Fixture();
        f.Settings = f.Settings with { AutoRestartOnCrash = true, CrashRestartDelaySeconds = 300, CrashRestartWindowSeconds = 3600 };
        return f;
    }

    private static int Launches(Fixture f) => f.Platform.Calls.Count(c => c == "launch");

    public static void Register(Action<string, Func<Task>> test)
    {
        test("launch interlock settings: defaults and bounds are validated", () =>
        {
            using var f = new Fixture();
            Check(f.Settings.LaunchUnresolvedClearSeconds == 600 && f.Settings.LaunchTimeoutMaxAttempts == 3);
            (f.Settings with { LaunchUnresolvedClearSeconds = 0 }).Validate();
            (f.Settings with { LaunchUnresolvedClearSeconds = 120 }).Validate();
            foreach (var invalid in new[] {
                f.Settings with { LaunchUnresolvedClearSeconds = 119 }, f.Settings with { LaunchUnresolvedClearSeconds = 86401 },
                f.Settings with { StartupTimeoutSeconds = 300, LaunchUnresolvedClearSeconds = 200 },
                f.Settings with { LaunchTimeoutMaxAttempts = 0 }, f.Settings with { LaunchTimeoutMaxAttempts = 11 } })
            {
                try { invalid.Validate(); throw new Exception("Invalid launch interlock setting accepted"); }
                catch (InvalidDataException) { }
            }
            return Task.CompletedTask;
        });
        test("a fresh unresolved launch is refused and says when it clears itself", async () =>
        {
            using var f = new Fixture();
            f.Platform.LaunchAppears = false;
            Check(!(await f.Controller.ExecuteAsync("start")).Ok);
            f.Clock.Advance(TimeSpan.FromSeconds(100));
            f.Platform.LaunchAppears = true;
            var reply = await f.Controller.ExecuteAsync("start");
            Check(!reply.Ok && reply.Message.Contains("clears itself") && f.Guard.Pending);
            Check(Launches(f) == 1 && !f.Log.Names.Contains("launch_auto_resolved"));
            // 0 = never: only acknowledge-launch CONFIRM clears it, however old.
            f.Settings = f.Settings with { LaunchUnresolvedClearSeconds = 0 };
            f.Clock.Advance(TimeSpan.FromDays(2));
            reply = await f.Controller.ExecuteAsync("start");
            Check(!reply.Ok && !reply.Message.Contains("clears itself") && f.Guard.Pending && Launches(f) == 1);
        });
        test("operator Start clears a stale unresolved launch and launches again", async () =>
        {
            using var f = new Fixture();
            f.Platform.LaunchAppears = false;
            Check(!(await f.Controller.ExecuteAsync("start")).Ok);
            Check(f.Guard.Recovery.LaunchTimeouts == 1);
            f.Clock.Advance(TimeSpan.FromSeconds(601));
            f.Platform.LaunchAppears = true;
            var reply = await f.Controller.ExecuteAsync("start");
            Check(reply.Ok && reply.Status?.State == "Running" && !f.Guard.Pending);
            Check(Launches(f) == 2 && f.Log.Names.Contains("launch_auto_resolved") && f.Guard.Recovery.LaunchTimeouts == 0);
        });
        test("a scheduled restart is not blocked by a stale unresolved launch", async () =>
        {
            using var f = new Fixture();
            f.Platform.LaunchAppears = false;
            Check(!(await f.Controller.ExecuteAsync("start")).Ok);
            f.Clock.Advance(TimeSpan.FromSeconds(601));
            f.Platform.LaunchAppears = true;
            Check((await f.Controller.ExecuteAsync("restart")).Ok);
            Check(f.Platform.Calls.SequenceEqual(new[] { "launch", "backup", "launch" }));
        });
        test("a Windows restart after an unresolved launch clears the interlock", async () =>
        {
            using var f = new Fixture();
            f.Platform.LaunchAppears = false;
            Check(!(await f.Controller.ExecuteAsync("start")).Ok);
            // Restarting only the agent (no reboot) keeps it.
            Check(!(await f.NewController().ExecuteAsync("start")).Ok && f.Guard.Pending);
            f.Clock.Advance(TimeSpan.FromSeconds(30));
            f.BootTime = f.Clock.GetUtcNow();
            f.Platform.LaunchAppears = true;
            var controller = f.NewController();
            Check((await controller.ExecuteAsync("status")).Status?.State == "Stopped" && !f.Guard.Pending);
            Check(f.Log.Names.Contains("launch_auto_resolved"));
            Check((await controller.ExecuteAsync("start")).Ok && Launches(f) == 2);
        });
        test("old state files without a dispatch time use the file write time", () =>
        {
            using var f = new Fixture();
            var path = Path.Combine(f.Root, "state.json");
            File.WriteAllText(path, "{\"Pending\":true,\"StartBlockedReason\":null,\"ActiveSettings\":null}");
            var written = DateTime.UtcNow.AddHours(-3);
            File.SetLastWriteTimeUtc(path, written);
            var guard = new FileLaunchGuard(path);
            Check(guard.Pending && guard.PendingSinceUtc == new DateTimeOffset(written, TimeSpan.Zero));
            guard.Clear();
            Check(new FileLaunchGuard(path).PendingSinceUtc is null);
            var at = DateTimeOffset.UtcNow;
            guard.MarkPending(at);
            var reloaded = new FileLaunchGuard(path);
            Check(reloaded.Pending && reloaded.PendingSinceUtc == at);
            return Task.CompletedTask;
        });
        test("unattended: a start Steam ignored is retried through crash recovery once stale", async () =>
        {
            using var f = Enabled();
            f.Platform.LaunchAppears = false;
            Check(!(await f.Controller.ExecuteAsync("start")).Ok); // e.g. AMP's scheduled restart
            await f.Controller.PollAsync();
            Check(f.Guard.Pending && f.Guard.Recovery.DueUtc is null);
            Check((await f.Controller.ExecuteAsync("status")).Status?.State == "LaunchRetryWaiting");
            f.Platform.LaunchAppears = true;
            f.Clock.Advance(TimeSpan.FromSeconds(601));
            await f.Controller.PollAsync();
            Check(!f.Guard.Pending && f.Guard.Recovery.DueUtc is not null && f.Log.Names.Contains("launch_auto_resolved"));
            f.Clock.Advance(TimeSpan.FromSeconds(301));
            await f.Controller.PollAsync();
            Check((await f.Controller.ExecuteAsync("status")).Status?.State == "Running");
            Check(f.Platform.Calls.SequenceEqual(new[] { "launch", "backup", "launch" }) && f.Backups.LastPostCrash);
            Check(f.Guard.Recovery.LaunchTimeouts == 0 && f.Guard.Recovery.Attempts.Length == 1);
        });
        test("unattended retry needs crash recovery switched on", async () =>
        {
            using var f = new Fixture();
            f.Platform.LaunchAppears = false;
            Check(!(await f.Controller.ExecuteAsync("start")).Ok);
            f.Platform.LaunchAppears = true;
            f.Clock.Advance(TimeSpan.FromSeconds(3600));
            await f.Controller.PollAsync();
            Check(f.Guard.Pending && f.Guard.Recovery.DueUtc is null && Launches(f) == 1);
            Check((await f.Controller.ExecuteAsync("status")).Status?.State == "LaunchUnresolved");
        });
        test("a recovery launch Steam ignores is retried when stale, and the timeout cap blocks", async () =>
        {
            using var f = Enabled();
            f.Settings = f.Settings with { LaunchTimeoutMaxAttempts = 2, CrashRestartMaxAttempts = 10 };
            Check((await f.Controller.ExecuteAsync("start")).Ok);
            f.Platform.Games.Clear();
            await f.Controller.ExecuteAsync("status"); // crash observed, recovery scheduled
            f.Platform.LaunchAppears = false;
            f.Clock.Advance(TimeSpan.FromSeconds(301));
            await f.Controller.PollAsync(); // recovery launch 1 times out
            Check(f.Guard.Pending && f.Guard.StartBlockedReason is null && f.Guard.Recovery.LaunchTimeouts == 1);
            Check(f.Log.Names.Contains("crash_recovery_launch_timeout") && !f.Log.Names.Contains("crash_recovery_failed"));
            f.Clock.Advance(TimeSpan.FromSeconds(601));
            await f.Controller.PollAsync(); // stale: cleared and rescheduled
            Check(!f.Guard.Pending && f.Guard.Recovery.DueUtc is not null);
            f.Clock.Advance(TimeSpan.FromSeconds(301));
            await f.Controller.PollAsync(); // recovery launch 2 times out: cap reached
            Check(f.Guard.StartBlockedReason is not null && f.Guard.Recovery.LaunchTimeouts == 2);
            Check(f.Log.Names.Contains("crash_recovery_failed"));
            Check((await f.Controller.ExecuteAsync("status")).Status?.State == "LaunchUnresolved");
            f.Clock.Advance(TimeSpan.FromSeconds(3600));
            await f.Controller.PollAsync();
            Check(Launches(f) == 3 && !f.Platform.Calls.Contains("kill"));
        });
        test("bridge stays attached while the agent owns a launch retry", async () =>
        {
            var output = new StringWriter();
            var code = await Bridge.RunAsync(c => Task.FromResult(c == "start"
                ? new Reply(false, "Startup timed out.", new("LaunchRetryWaiting", null, 1))
                : new Reply(true, "ok", new("Stopped", null, 1))), new StringReader("stop\n"), output);
            Check(code == 0 && output.ToString().Contains("SM_CRASH_RECOVERY_WAITING") && !output.ToString().Contains("SM_PROCESS_RUNNING"));
            var failed = await Bridge.RunAsync(_ => Task.FromResult(new Reply(false, "Startup timed out.", new("LaunchUnresolved", null, 1))),
                new StringReader(""), new StringWriter());
            Check(failed == 2);
        });
        test("a lingering crash reporter is closed before the launch", async () =>
        {
            using var f = new Fixture();
            f.Platform.Reporters = 2;
            Check((await f.Controller.ExecuteAsync("start")).Ok);
            Check(f.Platform.Reporters == 0 && !f.Platform.LaunchedWithReporter && f.Log.Names.Contains("crash_reporter_closed"));
            using var clean = new Fixture();
            Check((await clean.Controller.ExecuteAsync("start")).Ok && !clean.Log.Names.Contains("crash_reporter_closed"));
        });
        test("StartMinimized minimizes the game window once it shows, then leaves it to the operator", async () =>
        {
            using var f = new Fixture();
            Check(f.Settings.StartMinimized);
            f.Platform.WindowShown = false;                       // still loading: no window yet
            Check((await f.Controller.ExecuteAsync("start")).Ok && f.Platform.Minimizes == 0);
            await f.Controller.PollAsync();
            Check(f.Platform.Minimizes == 0);
            f.Platform.WindowShown = true;
            await f.Controller.PollAsync();
            Check(f.Platform.Minimizes == 1 && f.Log.Names.Contains("game_minimized"));
            f.Platform.Iconic = false;                            // the game re-showed its window while loading
            await f.Controller.PollAsync();
            Check(f.Platform.Minimizes == 2);
            f.Clock.Advance(TimeSpan.FromSeconds(31));
            f.Platform.Iconic = false;                            // operator restored it later: left alone
            await f.Controller.PollAsync();
            await f.Controller.PollAsync();
            Check(f.Platform.Minimizes == 2);
            Check((await f.Controller.ExecuteAsync("restart")).Ok && f.Platform.Minimizes == 3, "a restart minimizes again");
        });
        test("StartMinimized off never touches the window; a crash restart minimizes when on", async () =>
        {
            using var off = new Fixture();
            off.Settings = off.Settings with { StartMinimized = false };
            Check((await off.Controller.ExecuteAsync("start")).Ok);
            await off.Controller.PollAsync();
            Check(off.Platform.Minimizes == 0);
            using var f = new Fixture();
            f.Settings = f.Settings with { AutoRestartOnCrash = true, CrashRestartDelaySeconds = 300, CrashRestartWindowSeconds = 3600 };
            Check((await f.Controller.ExecuteAsync("start")).Ok && f.Platform.Minimizes == 1);
            f.Platform.Games.Clear();
            await f.Controller.ExecuteAsync("status");
            f.Clock.Advance(TimeSpan.FromSeconds(301));
            await f.Controller.PollAsync();
            Check(f.Platform.Calls.Count(c => c == "launch") == 2 && f.Platform.Minimizes == 2, "crash restart minimized");
        });
        test("self-update runs only while stopped, and nothing launches until the agent restarts", async () =>
        {
            using var f = new Fixture();
            var copies = 0;
            f.SelfUpdate = () => { copies++; return "copied"; };
            Check((await f.Controller.ExecuteAsync("start")).Ok);
            var refused = await f.Controller.ExecuteAsync("self-update");
            Check(!refused.Ok && copies == 0 && refused.Status!.State == "Running", "refused while the game runs");
            Check((await f.Controller.ExecuteAsync("stop")).Ok);
            var applied = await f.Controller.ExecuteAsync("self-update");
            Check(applied.Ok && applied.Message.StartsWith("Updating") && copies == 1 && f.Log.Names.Contains("self_update_applied"));
            var again = await f.Controller.ExecuteAsync("self-update");
            Check(again.Ok && again.Message.StartsWith("Updating") && copies == 1, "a second ask does not copy again");
            var start = await f.Controller.ExecuteAsync("start");
            Check(!start.Ok && f.Platform.Calls.Count(c => c == "launch") == 1, "no launch before the restart");
            using var current = new Fixture();
            current.SelfUpdate = () => null;
            var upToDate = await current.Controller.ExecuteAsync("self-update");
            Check(upToDate.Ok && upToDate.Message == "Up to date." && (await current.Controller.ExecuteAsync("start")).Ok);
        });
        test("self-update copies all release files or none, and ignores an incomplete or same folder", () =>
        {
            using var f = new Fixture();
            var source = Directory.CreateDirectory(Path.Combine(f.Root, "instance")).FullName;
            var target = Directory.CreateDirectory(Path.Combine(f.Root, "bin")).FullName;
            foreach (var n in SelfUpdate.Files) { File.WriteAllText(Path.Combine(source, n), "new " + n); File.WriteAllText(Path.Combine(target, n), "old " + n); }
            Check(SelfUpdate.Differs(source, target) && !SelfUpdate.Differs(source, source));
            File.Delete(Path.Combine(source, SelfUpdate.Files[2]));
            Check(!SelfUpdate.Differs(source, target), "an incomplete download is left alone");
            File.WriteAllText(Path.Combine(source, SelfUpdate.Files[2]), "new " + SelfUpdate.Files[2]);
            SelfUpdate.Apply(source, target);
            foreach (var n in SelfUpdate.Files)
                Check(File.ReadAllText(Path.Combine(target, n)) == "new " + n && File.ReadAllText(Path.Combine(target, n + ".old")) == "old " + n);
            Check(!SelfUpdate.Differs(source, target));
            // A second update replaces the first one's .old files.
            foreach (var n in SelfUpdate.Files) File.WriteAllText(Path.Combine(source, n), "newer " + n);
            SelfUpdate.Apply(source, target);
            Check(File.ReadAllText(Path.Combine(target, SelfUpdate.Files[0] + ".old")) == "new " + SelfUpdate.Files[0]);
            // A source file that vanishes mid-way: nothing in target changes.
            File.Delete(Path.Combine(source, SelfUpdate.Files[3]));
            try { SelfUpdate.Apply(source, target); throw new Exception("expected a failure"); } catch (FileNotFoundException) { }
            foreach (var n in SelfUpdate.Files) Check(File.ReadAllText(Path.Combine(target, n)) == "newer " + n);
            Check(!Directory.GetFiles(target, "*.new").Any());
            return Task.CompletedTask;
        });
        test("bridge waits for the updated agent before starting; older agents and refusals never block", async () =>
        {
            var step = TimeSpan.FromMilliseconds(1);
            var calls = new List<string>();
            var restarted = 0;   // status calls answered by the restarting agent: 2 old, 3 missing, then the new one
            var output = new StringWriter();
            await Bridge.RunAsync(c =>
            {
                calls.Add(c);
                if (c == "self-update") return Task.FromResult(new Reply(true, "Updating: copied", new("Stopped", null, 1)));
                if (c == "status" && calls.Count(x => x == "start") == 0)
                {
                    restarted++;
                    if (restarted is > 2 and <= 5) throw new TimeoutException("pipe gone");
                }
                return Task.FromResult(new Reply(true, "ok", new(c == "stop" ? "Stopped" : "Running", c == "stop" ? null : 7, 1)));
            }, new StringReader("stop\n"), output, updateWaitStep: step);
            var text = output.ToString();
            Check(text.Contains("SM_HELPER_UPDATING") && text.Contains("SM_HELPER_UPDATED") && calls[0] == "self-update" && calls.Contains("start"));
            Check(calls.IndexOf("start") > calls.LastIndexOf("status") || calls.Count(x => x == "start") == 1);
            var old = new StringWriter();
            var oldCalls = new List<string>();
            await Bridge.RunAsync(c => { oldCalls.Add(c); return Task.FromResult(c == "self-update"
                ? new Reply(false, "Unknown command. Use start, stop, status.", new("Stopped", null, 1))
                : new Reply(true, "ok", new(c == "stop" ? "Stopped" : "Running", c == "stop" ? null : 7, 1))); }, new StringReader("stop\n"), old, updateWaitStep: step);
            Check(old.ToString().Contains("SM_HELPER_UPDATE_UNSUPPORTED") && oldCalls.SequenceEqual(new[] { "self-update", "start", "stop" }));
            var busy = new StringWriter();
            await Bridge.RunAsync(c => Task.FromResult(c == "self-update"
                ? new Reply(false, "The game is running", new("Running", 7, 1))
                : new Reply(true, "ok", new(c == "stop" ? "Stopped" : "Running", c == "stop" ? null : 7, 1))), new StringReader("stop\n"), busy, updateWaitStep: step);
            Check(busy.ToString().Contains("SM_HELPER_UPDATE_SKIPPED") && busy.ToString().Contains("SM_PROCESS_RUNNING"));
        });
        test("bridge keeps polling while stdin blocks like Console.In (review.10)", async () =>
        {
            using var reader = new BlockingConsoleReader();
            var statuses = 0;
            var output = new StringWriter();
            var run = Task.Run(() => Bridge.RunAsync(c =>
            {
                if (c == "status") Interlocked.Increment(ref statuses);
                return Task.FromResult(new Reply(true, "ok", new(c == "stop" ? "Stopped" : "Running", c == "stop" ? null : 7, 1)));
            }, reader, output, pollInterval: TimeSpan.FromMilliseconds(20)));
            await Task.Delay(400);
            var seen = Volatile.Read(ref statuses);
            reader.Send("stop");
            var code = await run.WaitAsync(TimeSpan.FromSeconds(5));
            Check(seen >= 5 && code == 0, $"status polls while stdin was idle: {seen}");
        });
        test("a window that never shows ends the minimize wait without affecting hosting", async () =>
        {
            using var f = new Fixture();
            f.Platform.WindowShown = false;
            Check((await f.Controller.ExecuteAsync("start")).Ok);
            f.Clock.Advance(TimeSpan.FromMinutes(6));
            await f.Controller.PollAsync();
            var status = await f.Controller.ExecuteAsync("status");
            Check(status.Ok && status.Status!.State == "Running" && f.Log.Names.Contains("minimize_skipped"));
        });
    }
}

// Like Console.In (a synchronized reader): ReadLineAsync blocks the caller until a line arrives.
internal sealed class BlockingConsoleReader : TextReader
{
    private readonly System.Collections.Concurrent.BlockingCollection<string?> lines = new();
    public void Send(string? line) => lines.Add(line);
    public override string? ReadLine() => lines.Take();
    public override Task<string?> ReadLineAsync() => Task.FromResult(ReadLine());
    protected override void Dispose(bool disposing) { if (disposing) lines.Dispose(); base.Dispose(disposing); }
}
