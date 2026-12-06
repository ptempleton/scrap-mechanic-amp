using System.Text.Json;
using ScrapMechanic.Host.Core;

namespace ScrapMechanic.Host;

public static class Bridge
{
    public static async Task<int> RunAsync(Func<string, Task<Reply>> send, TextReader input, TextWriter output, TimeSpan? pollInterval = null,
        GameConsoleFeed? feed = null, TimeSpan? updateWaitStep = null)
    {
        void Print(Reply reply) => output.WriteLine(JsonSerializer.Serialize(reply, ConfigJson.Options));
        string? feedError = null;
        // Game log lines and player markers. A failing log read is reported once and never affects game control.
        async Task Feed(bool gameGone = false)
        {
            if (feed is null) return;
            try
            {
                foreach (var line in await feed.PollAsync()) output.WriteLine(line);
                if (feedError is not null) { output.WriteLine("SM_GAMELOG_RESUMED"); feedError = null; }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (feedError != ex.Message) output.WriteLine($"SM_GAMELOG_UNAVAILABLE reason={ex.Message}");
                feedError = ex.Message;
            }
            if (gameGone) foreach (var line in feed.ClearPlayers()) output.WriteLine(line);
        }
        await SelfUpdate(send, output, updateWaitStep ?? TimeSpan.FromSeconds(2));
        var started = await send("start");
        Print(started);
        static bool Waiting(HostStatus? status) => status?.State is "RecoveryWaiting" or "Recovering" or "LaunchRetryWaiting";
        // A start Steam ignored stays attached while the agent owns the retry (LaunchRetryWaiting).
        if ((!started.Ok || started.Status?.ProcessId is null) && !Waiting(started.Status)) return 2;
        output.WriteLine(Waiting(started.Status) ? "SM_CRASH_RECOVERY_WAITING multiplayer_readiness=unverified" :
            "SM_PROCESS_RUNNING multiplayer_readiness=unverified");
        var lastStatus = started.Status;
        await Feed(gameGone: Waiting(started.Status));
        await output.FlushAsync();
        var interval = pollInterval ?? TimeSpan.FromSeconds(2);
        // Console.In's ReadLineAsync is synchronous (it blocks until AMP sends a line), which froze the 2 s status and
        // game-log loop after the first poll (live 2026-12-05: console stopped after "Opening save file", AMP showed 0
        // players). Read stdin on a worker thread instead.
        Task<string?> ReadLine() => Task.Run(() => input.ReadLineAsync());
        var line = ReadLine();
        while (true)
        {
            var tick = Task.Delay(interval);
            if (await Task.WhenAny(line, tick) == line)
            {
                var command = await line;
                if (command is null)
                {
                    // AMP closing/killing the bridge must never kill the independently hosted game.
                    output.WriteLine("SM_BRIDGE_DETACHED game_state=unchanged");
                    return 3;
                }
                command = command.Trim();
                if (command.Length == 0) { line = ReadLine(); continue; }
                var response = await send(command);
                Print(response);
                if (command == "stop" && response.Ok)
                {
                    await Feed(gameGone: true);
                    await output.FlushAsync();
                    return 0;
                }
                await output.FlushAsync();
                // Failed stop stays alive for inspection/retry. Persistent interlock also prevents
                // relaunch if AMP later times out and kills this bridge.
                line = ReadLine();
            }
            else
            {
                var status = await send("status");
                if (!status.Ok)
                {
                    Print(status);
                    return 4; // Control plane unhealthy. Game is left untouched.
                }
                var gone = Waiting(status.Status) || status.Status?.ProcessId is null;
                await Feed(gameGone: gone);
                if (status.Status != lastStatus)
                {
                    Print(status);
                    if (Waiting(status.Status)) output.WriteLine("SM_CRASH_RECOVERY_WAITING multiplayer_readiness=unverified");
                    else if (status.Status?.ProcessId is not null && status.Status.State == "Running")
                        output.WriteLine("SM_PROCESS_RUNNING multiplayer_readiness=unverified");
                    lastStatus = status.Status;
                }
                await output.FlushAsync();
                if (Waiting(status.Status)) continue; // Agent owns retry; console Stop remains available.
                if (status.Status?.ProcessId is null)
                {
                    Print(status);
                    output.WriteLine("SM_PROCESS_EXITED see_agent_log");
                    await output.FlushAsync();
                    return 5;
                }
            }
        }
    }

    // Before each start: AMP's Update button may have put a newer helper in this folder. The agent copies it and
    // restarts; wait for the old agent to go (up to ~20 s) and the new one to answer (up to ~90 s). An older agent
    // without the command, or a refusal, never blocks the start.
    private static async Task SelfUpdate(Func<string, Task<Reply>> send, TextWriter output, TimeSpan step)
    {
        Reply reply;
        try { reply = await send("self-update"); }
        catch (Exception ex) { output.WriteLine($"SM_HELPER_UPDATE_SKIPPED reason={ex.Message}"); return; }
        if (!reply.Ok)
        {
            output.WriteLine(reply.Message.StartsWith("Unknown command", StringComparison.Ordinal)
                ? "SM_HELPER_UPDATE_UNSUPPORTED agent_is_older_than_review.9 run=scripts/Update-Host.ps1"
                : $"SM_HELPER_UPDATE_SKIPPED reason={reply.Message}");
            return;
        }
        if (!reply.Message.StartsWith("Updating", StringComparison.Ordinal)) return;
        output.WriteLine("SM_HELPER_UPDATING agent_restarting=true");
        await output.FlushAsync();
        var gone = false;
        for (var i = 0; i < 10 && !gone; i++)
        {
            await Task.Delay(step);
            try { await send("status"); } catch { gone = true; }
        }
        for (var i = 0; i < 45; i++)
        {
            try { var s = await send("status"); if (s.Ok) { output.WriteLine("SM_HELPER_UPDATED agent_online=true"); return; } }
            catch { }
            await Task.Delay(step);
        }
        output.WriteLine("SM_HELPER_UPDATE_AGENT_MISSING see_agent_log");
    }
}
