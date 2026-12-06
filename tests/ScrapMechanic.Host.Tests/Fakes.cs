using ScrapMechanic.Host.Core;

namespace ScrapMechanic.Host.Tests;

internal sealed class FakePlatform : IGamePlatform
{
    public int SessionId => 1;
    public List<GameProcess> Games { get; } = [];
    public List<string> Calls { get; } = [];
    public bool LaunchAppears = true;
    public bool CloseExits = true;
    public bool HasWindow = true;
    public bool LaunchThrows;
    public bool SteamAvailable = true;
    public bool InspectionThrows;
    public int Reporters;              // open crash reporter windows
    public bool LaunchedWithReporter;  // a launch was dispatched while one was still open
    private int nextId = 100;
    public IReadOnlyList<GameProcess> FindGames() => InspectionThrows ? throw new IOException("Inspection denied") : Games.ToArray();
    public Action PrepareLaunch(GameSettings settings)
    {
        if (!SteamAvailable) throw new HostOperationException("Start Steam in the agent's desktop session before launching the host.");
        return () =>
        {
            Calls.Add("launch");
            if (Reporters > 0) LaunchedWithReporter = true;
            if (LaunchThrows) throw new IOException("Launch result is uncertain");
            if (LaunchAppears) { Games.Add(new(nextId++, nextId, settings.GameExecutable, 1)); Iconic = false; }
        };
    }
    public bool IsAlive(GameProcess process) => Games.Contains(process);
    public bool RequestClose(GameProcess process)
    {
        Calls.Add("close");
        if (!HasWindow) return false;
        if (CloseExits) Games.Remove(process);
        return true;
    }
    public void EmergencyKill(GameProcess process) { Calls.Add("kill"); Games.Remove(process); }
    public int CloseCrashReporters(GameSettings settings) { var count = Reporters; Reporters = 0; return count; }
    public bool WindowShown = true;    // the game's main window exists and is visible
    public bool Iconic;                // minimized
    public int Minimizes;
    public WindowMinimize MinimizeWindow(GameProcess process)
    {
        if (!Games.Contains(process) || !WindowShown) return WindowMinimize.NoWindow;
        if (Iconic) return WindowMinimize.AlreadyMinimized;
        Iconic = true; Minimizes++;
        return WindowMinimize.Minimized;
    }
}

internal sealed class FakeBackup(FakePlatform platform) : IBackupStore
{
    public bool Throws;
    public GameSettings? LastSettings;
    public bool LastPostCrash;
    public string Create(GameSettings settings, Action assertStopped, bool postCrash = false)
    {
        assertStopped();
        platform.Calls.Add("backup");
        LastSettings = settings;
        LastPostCrash = postCrash;
        if (Throws) throw new IOException("Disk full");
        return "test-backup.zip";
    }
}

internal sealed class Events : IEventSink
{
    public List<string> Names { get; } = [];
    public void Write(string eventName, string message, object? data = null) => Names.Add(eventName);
}

internal sealed class MemoryGuard : ILaunchGuard
{
    public bool Pending { get; private set; }
    public DateTimeOffset? PendingSinceUtc { get; private set; }
    public string? StartBlockedReason { get; private set; }
    public GameSettings? ActiveSettings { get; set; }
    public CrashRecoveryState Recovery { get; set; } = new();
    public void MarkPending(DateTimeOffset sinceUtc) { Pending = true; PendingSinceUtc = sinceUtc; }
    public void Clear() { Pending = false; PendingSinceUtc = null; }
    public void BlockStart(string reason) => StartBlockedReason = reason;
    public void UnblockStart() => StartBlockedReason = null;
}

internal sealed class FastClock : TimeProvider
{
    private readonly DateTimeOffset origin = DateTimeOffset.UtcNow;
    private long elapsedTicks;
    // Logical time advances only on test-controlled delays. Filesystem scheduling/flush
    // latency on a Windows CI runner must not consume a simulated startup deadline.
    public void Advance(TimeSpan duration) => Interlocked.Add(ref elapsedTicks, duration.Ticks);
    public override DateTimeOffset GetUtcNow() => origin + TimeSpan.FromTicks(Interlocked.Read(ref elapsedTicks));
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        new FastTimer(this, callback, state, dueTime, period);
    private sealed class FastTimer : ITimer
    {
        private readonly Timer timer;
        private long dueTicks;
        public FastTimer(FastClock clock, TimerCallback callback, object? state, TimeSpan due, TimeSpan period)
        {
            timer = new(_ =>
            {
                clock.Advance(TimeSpan.FromTicks(Interlocked.Read(ref dueTicks)));
                callback(state);
            }, null, Timeout.Infinite, Timeout.Infinite);
            Change(due, period);
        }
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (period != Timeout.InfiniteTimeSpan) throw new NotSupportedException("Test clock supports one-shot Task.Delay timers only.");
            Interlocked.Exchange(ref dueTicks, dueTime.Ticks);
            return timer.Change(dueTime == Timeout.InfiniteTimeSpan ? Timeout.Infinite : 1, Timeout.Infinite);
        }
        public void Dispose() => timer.Dispose();
        public ValueTask DisposeAsync() => timer.DisposeAsync();
    }
}

internal sealed class Fixture : IDisposable
{
    public string Root { get; } = Path.Combine(OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(), "sm-test-" + Guid.NewGuid().ToString("N"));
    public FakePlatform Platform { get; } = new();
    public Events Log { get; } = new();
    public MemoryGuard Guard { get; } = new();
    public FakeBackup Backups { get; }
    public GameSettings Settings { get; set; }
    public HostController Controller { get; }
    public FastClock Clock { get; } = new();
    // Windows boot time seen by new controllers; default: long before any test launch.
    public DateTimeOffset? BootTime { get; set; }
    public Fixture(bool emergency = false)
    {
        Directory.CreateDirectory(Root);
        Settings = new()
        {
            SteamDirectory = Root,
            GameExecutable = Path.Combine(Root, "ScrapMechanic.exe"),
            BackupDirectory = Path.Combine(Root, "backups"),
            SaveDirectory = Path.Combine(Root, "saves"),
            StartupStableSeconds = 1,
            StartupTimeoutSeconds = 5,
            ShutdownTimeoutSeconds = 1,
            StoppedSettleSeconds = 0
        };
        Directory.CreateDirectory(Settings.SaveDirectory);
        File.WriteAllText(Path.Combine(Settings.SaveDirectory, "world.db"), "synthetic world only");
        Backups = new(Platform);
        Controller = NewController(emergency);
    }
    // review.9 self-update: what the agent's copy step returns (null = up to date); counts calls.
    public Func<string?>? SelfUpdate { get; set; }
    public HostController NewController(bool emergency = false) => new(Platform, Backups, Log, Guard, () => Settings, () => emergency, Clock,
        () => BootTime ?? Clock.GetUtcNow().AddDays(-1), selfUpdate: () => SelfUpdate?.Invoke());
    public void Dispose() => Directory.Delete(Root, true);
}
