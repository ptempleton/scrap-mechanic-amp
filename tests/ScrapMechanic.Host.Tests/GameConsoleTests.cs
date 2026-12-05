using System.Text.RegularExpressions;
using ScrapMechanic.Host.Core;

namespace ScrapMechanic.Host.Tests;

// Game log in the AMP console and player join/leave markers (2026-12-04: AMP's user count was always wrong because
// the template had no join/leave regex and the game writes nothing to the console).
internal static class GameConsoleTests
{
    private static void Check(bool condition, string message = "Assertion failed")
    {
        if (!condition) throw new Exception(message);
    }

    // Lines as the live server writes them (game-20261204-142536.log).
    private const string A = "76561198040780903", B = "76561198049791162";
    private static string[] Join(string id, string handle = "3169107408") =>
    [
        "14:26:02 (101864644/670) [Main:21276] [Network] Connection Status Changed",
        $"14:26:02 (101864644/670) [Main:21276] [Network] \tConnection handle: {handle}, user: {id}",
        "14:26:02 (101864644/670) [Main:21276] [Network] \tState: None -> Connecting",
        "14:26:02 (101864644/670) [Main:21276] [Network] Connection Status Changed",
        $"14:26:02 (101864644/670) [Main:21276] [Network] \tConnection handle: {handle}, user: {id}",
        "14:26:02 (101864644/670) [Main:21276] [Network] \tState: Connecting -> Finding Route",
        "14:26:03 (101864655/677) [Main:21276] [Network] Connection Status Changed",
        $"14:26:03 (101864655/677) [Main:21276] [Network] \tConnection handle: {handle}, user: {id}",
        "14:26:03 (101864655/677) [Main:21276] [Network] \tState: Finding Route -> Connected",
        "14:26:03 (101864655/677) [Main:21276] [Network] \tHandled by SERVER",
    ];
    private static string[] Leave(string id, string handle = "3169107408") =>
    [
        "14:59:23 (101929109/33542) [Main:21276] [Network] Connection Status Changed",
        $"14:59:23 (101929109/33542) [Main:21276] [Network] \tConnection handle: {handle}, user: {id}",
        "14:59:23 (101929109/33542) [Main:21276] [Network] \tState: Connected -> Closed By Peer",
    ];
    private const string Noise = "18:19:47 (102396435/325958) [Logic Task:21276] [Lua] [PFP] event=link_move channel=7003 qty=2";
    private const string Useful = "18:19:47 (102396438/325961) [Logic Task:21276] [Lua] [PCL] event=farm_count soil=6";

    // The patterns in amp/scrapmechanic.kvp (kept in step by tests/test_template.py).
    private static readonly Regex JoinRegex = new(@"^SM_PLAYER_JOINED userid=(?<userid>\d+) username=(?<username>.+)$");
    private static readonly Regex LeaveRegex = new(@"^SM_PLAYER_LEFT userid=(?<userid>\d+) username=(?<username>.+)$");

    private sealed class TempLogs : IDisposable
    {
        public readonly string Dir = Path.Combine(Path.GetTempPath(), "smhost-log-" + Guid.NewGuid().ToString("N"));
        public TempLogs() => Directory.CreateDirectory(Dir);
        public string Write(string name, params string[] lines)
        {
            var path = Path.Combine(Dir, name);
            File.AppendAllText(path, string.Concat(lines.Select(l => l + "\r\n")));
            return path;
        }
        public void Dispose() { try { Directory.Delete(Dir, true); } catch (IOException) { } }
    }

    public static void Register(Action<string, Func<Task>> test)
    {
        void Sync(string name, Action run) => test(name, () => { run(); return Task.CompletedTask; });

        Sync("players: a connection is a pair of lines; joined at Connected, left on any change away from it", () =>
        {
            var t = new PlayerTracker();
            var events = Join(A).Concat(Join(B, "3457948978")).Concat(Leave(A)).Select(t.Feed).Where(e => e is not null).ToList();
            Check(events.Count == 3, $"events {events.Count}");
            Check(events[0] == new PlayerEvent(PlayerChange.Joined, A) && events[1] == new PlayerEvent(PlayerChange.Joined, B));
            Check(events[2] == new PlayerEvent(PlayerChange.Left, A));
            Check(t.Online.SequenceEqual(new[] { B }));
            // a repeated Connected or a leave for someone not online changes nothing
            Check(Join(B).Select(t.Feed).All(e => e is null) && Leave(A).Select(t.Feed).All(e => e is null));
            // the server's own "Connecting to self" has no user line; a State line without a user before it is ignored
            Check(t.Feed("14:25:41 [Main:1] [Network] Connecting to self") is null && t.Feed("[Network] \tState: None -> Connected") is null);
            Check(t.Clear().SequenceEqual(new[] { new PlayerEvent(PlayerChange.Left, B) }) && t.Online.Count == 0);
        });

        Sync("log follower: whole lines only, picks up appends, switches to a newer log and survives truncation", () =>
        {
            using var logs = new TempLogs();
            var path = logs.Write("game-20261204-142536.log", "one", "two");
            File.AppendAllText(path, "thr");   // the game is mid-write
            var f = new GameLogFollower(logs.Dir);
            var lines = f.Read(out var switched);
            Check(switched && lines.SequenceEqual(new[] { "one", "two" }), string.Join("|", lines));
            File.AppendAllText(path, "ee\r\nfour\r\n");
            lines = f.Read(out switched);
            Check(!switched && lines.SequenceEqual(new[] { "three", "four" }), string.Join("|", lines));
            Check(f.Read(out _).Count == 0);
            logs.Write("game-20261204-200915.log", "new game");
            lines = f.Read(out switched);
            Check(switched && lines.SequenceEqual(new[] { "new game" }) && f.CurrentFile!.EndsWith("200915.log"));
            File.WriteAllText(f.CurrentFile!, "x\r\n");   // shorter than what was read: start over
            Check(f.Read(out _).SequenceEqual(new[] { "x" }));
            Check(new GameLogFollower(Path.Combine(logs.Dir, "missing")).Read(out switched).Count == 0 && !switched);
        });

        Sync("log follower: reads a log the game still holds open for writing", () =>
        {
            using var logs = new TempLogs();
            var path = Path.Combine(logs.Dir, "game-20261204-200915.log");
            using var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            writer.Write("held open\r\n"u8);
            writer.Flush();
            Check(new GameLogFollower(logs.Dir).Read(out _).SequenceEqual(new[] { "held open" }));
        });

        Sync("log directory is the Logs folder beside Release", () =>
            Check(GameLogFollower.LogDirectoryFor(@"C:\Program Files (x86)\Steam\steamapps\common\Scrap Mechanic\Release\ScrapMechanic.exe")
                == Path.Combine(@"C:\Program Files (x86)\Steam\steamapps\common\Scrap Mechanic", "Logs")));

        Sync("feed: attaching mid-game prints only the recent tail but reports everyone already online", () =>
        {
            using var logs = new TempLogs();
            var many = Enumerable.Range(1, 50).Select(i => $"line {i}").ToArray();
            logs.Write("game-20261204-142536.log", [.. Join(A), .. Join(B, "2"), .. Leave(A), .. many, Noise]);
            var feed = new GameConsoleFeed(new GameLogFollower(logs.Dir), true, GameSettings.DefaultHideRegex, $"{B}=syznow", backfillLines: 5);
            var out1 = feed.Poll();
            Check(out1[0] == "SM_GAMELOG_FOLLOWING file=game-20261204-142536.log", out1[0]);
            Check(out1.Skip(1).Take(5).SequenceEqual(many.Skip(45).Select(l => GameConsoleFeed.LogPrefix + l)), string.Join("|", out1));
            Check(out1.Last() == $"SM_PLAYER_JOINED userid={B} username=syznow" && out1.Count(l => l.StartsWith("SM_PLAYER")) == 1);
            var m = JoinRegex.Match(out1.Last());
            Check(m.Success && m.Groups["userid"].Value == B && m.Groups["username"].Value == "syznow");
        });

        Sync("feed: new lines are shown minus hidden noise, with join/leave markers right after their line", () =>
        {
            using var logs = new TempLogs();
            var path = logs.Write("game-20261204-142536.log", "start");
            var feed = new GameConsoleFeed(new GameLogFollower(logs.Dir), true, GameSettings.DefaultHideRegex, "");
            feed.Poll();
            logs.Write("game-20261204-142536.log", [.. Join(A), Noise, Useful, .. Leave(A)]);
            var out2 = feed.Poll();
            Check(!out2.Any(l => l.Contains("link_move")) && out2.Contains(GameConsoleFeed.LogPrefix + Useful));
            var joined = out2.ToList().IndexOf($"SM_PLAYER_JOINED userid={A} username={A}");
            Check(joined > 0 && out2[joined - 1].EndsWith("State: Finding Route -> Connected"), string.Join("|", out2));
            Check(LeaveRegex.IsMatch(out2.Last()) && out2.Last() == $"SM_PLAYER_LEFT userid={A} username={A}");
            // no console line can be mistaken for the readiness marker or a player marker
            Check(out2.Where(l => l.StartsWith(GameConsoleFeed.LogPrefix)).All(l => !JoinRegex.IsMatch(l) && !LeaveRegex.IsMatch(l)
                && !Regex.IsMatch(l, "^SM_PROCESS_RUNNING multiplayer_readiness=unverified$")));
        });

        Sync("feed: log hidden still tracks players; a relaunch (new log file) clears everyone first", () =>
        {
            using var logs = new TempLogs();
            logs.Write("game-20261204-142536.log", "start");
            var feed = new GameConsoleFeed(new GameLogFollower(logs.Dir), false, "", "");
            feed.Poll();
            logs.Write("game-20261204-142536.log", [.. Join(A), Useful]);
            Check(feed.Poll().SequenceEqual(new[] { $"SM_PLAYER_JOINED userid={A} username={A}" }));
            logs.Write("game-20261204-200915.log", Useful);
            var out3 = feed.Poll();
            Check(out3[0] == $"SM_PLAYER_LEFT userid={A} username={A}" && out3[1].StartsWith("SM_GAMELOG_FOLLOWING") && out3.Count == 2,
                string.Join("|", out3));
        });

        Sync("console settings: defaults, hide regex and player names are validated", () =>
        {
            var s = new GameSettings();
            Check(s.ConsoleGameLog && s.ConsoleLogHideRegex == GameSettings.DefaultHideRegex && s.PlayerNames == "");
            s.Validate();
            Throws(() => (s with { ConsoleLogHideRegex = "(" }).Validate());
            Throws(() => (s with { ConsoleLogHideRegex = new string('a', 1025) }).Validate());
            Throws(() => (s with { PlayerNames = "syznow" }).Validate());
            Throws(() => (s with { PlayerNames = "abc=syznow" }).Validate());
            var names = GameSettings.ParsePlayerNames($" {A}=Phillip , {B}=syznow;");
            Check(names[A] == "Phillip" && names[B] == "syznow" && names.Count == 2);
            // the shipped seed parses with the strict reader and matches the defaults
            var seed = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "config", "host-settings.example.json");
            if (File.Exists(seed))
            {
                var read = ConfigJson.Read<GameSettings>(seed);
                Check(read.ConsoleLogHideRegex == GameSettings.DefaultHideRegex && read.ConsoleGameLog && read.PlayerNames == "");
            }
        });

        Sync("steam names: parsed from the profile XML (CDATA or plain), cleaned, and absent when missing", () =>
        {
            var xml = "<?xml version=\"1.0\"?><profile><steamID64>76561198049791162</steamID64><steamID><![CDATA[Syznow]]></steamID>"
                + "<onlineState>online</onlineState></profile>";
            Check(SteamCommunityNames.ParseName(xml) == "Syznow");
            Check(SteamCommunityNames.ParseName("<profile><steamID>Dead &amp; Duck</steamID></profile>") == "Dead & Duck");
            Check(SteamCommunityNames.ParseName("<profile><steamID><![CDATA[ \u0007 ]]></steamID></profile>") is null);
            Check(SteamCommunityNames.ParseName("<response><error>The specified profile could not be found.</error></response>") is null);
            Check(SteamCommunityNames.ParseName($"<steamID>{new string('x', 80)}</steamID>")!.Length == 64);
        });

        test("steam names: a join waits for the name, the leave uses the same one, overrides win, failures fall back", async () =>
        {
            using var logs = new TempLogs();
            logs.Write("game-20261204-142536.log", "start");
            var steam = new FakeSteam { [A] = "Dead Duck" };
            var feed = new GameConsoleFeed(new GameLogFollower(logs.Dir), false, "", $"{B}=Syz (override)", steam: steam);
            await feed.PollAsync();
            logs.Write("game-20261204-142536.log", [.. Join(A), .. Join(B, "2")]);
            var out1 = await feed.PollAsync();
            Check(out1.SequenceEqual(new[] { $"SM_PLAYER_JOINED userid={A} username=Dead Duck", $"SM_PLAYER_JOINED userid={B} username=Syz (override)" }),
                string.Join("|", out1));
            Check(steam.Asked.SequenceEqual(new[] { A }), "the override is not looked up");
            steam[A] = "Renamed";                                        // renamed on Steam mid-session
            logs.Write("game-20261204-142536.log", Leave(A));
            Check((await feed.PollAsync()).Single() == $"SM_PLAYER_LEFT userid={A} username=Dead Duck", "leave matches the join");
            logs.Write("game-20261204-142536.log", Join(A));
            Check((await feed.PollAsync()).Single() == $"SM_PLAYER_JOINED userid={A} username=Dead Duck", "remembered: asked once");
            Check(steam.Asked.Count == 1);
            // Steam down or slow: the Steam ID, and asked again at the next join
            var down = new FakeSteam { Fail = true };
            var feed2 = new GameConsoleFeed(new GameLogFollower(logs.Dir), false, "", "", steam: down, lookupWait: TimeSpan.FromMilliseconds(50));
            await feed2.PollAsync();
            logs.Write("game-20261204-142536.log", Leave(A));
            await feed2.PollAsync();
            logs.Write("game-20261204-142536.log", Join(A));
            Check((await feed2.PollAsync()).Single() == $"SM_PLAYER_JOINED userid={A} username={A}");
            var slow = new FakeSteam { Hang = true, [A] = "never" };
            var feed3 = new GameConsoleFeed(new GameLogFollower(logs.Dir), false, "", "", steam: slow, lookupWait: TimeSpan.FromMilliseconds(50));
            var t0 = DateTime.UtcNow;
            var out3 = await feed3.PollAsync();                          // attaches mid-game: A is online
            Check(out3.Last() == $"SM_PLAYER_JOINED userid={A} username={A}" && DateTime.UtcNow - t0 < TimeSpan.FromSeconds(3), string.Join("|", out3));
        });

        test("bridge: prints the game log and markers, and clears players when the game exits", async () =>
        {
            using var logs = new TempLogs();
            logs.Write("game-20261204-142536.log", Join(A));
            var feed = new GameConsoleFeed(new GameLogFollower(logs.Dir), true, GameSettings.DefaultHideRegex, $"{A}=Phillip");
            var output = new StringWriter();
            var polls = 0;
            var code = await Bridge.RunAsync(c =>
            {
                if (c == "status" && ++polls == 1) logs.Write("game-20261204-142536.log", Useful);
                var alive = c == "start" || polls < 2;
                return Task.FromResult(new Reply(true, "observed", new(alive ? "Running" : "Faulted", alive ? 1 : null, 1)));
            }, new PendingReader(), output, TimeSpan.FromMilliseconds(1), feed);
            var text = output.ToString().Split(Environment.NewLine);
            Check(code == 5);
            var joined = Array.IndexOf(text, "SM_PLAYER_JOINED userid=" + A + " username=Phillip");
            var shown = Array.IndexOf(text, GameConsoleFeed.LogPrefix + Useful);
            var left = Array.IndexOf(text, "SM_PLAYER_LEFT userid=" + A + " username=Phillip");
            var exited = Array.IndexOf(text, "SM_PROCESS_EXITED see_agent_log");
            Check(joined > 0 && shown > joined && left > shown && exited > left, string.Join("|", text));
        });

        test("bridge: an unreadable log is reported once and never stops game control", async () =>
        {
            using var logs = new TempLogs();
            var path = logs.Write("game-20261204-142536.log", "x");
            using var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var feed = new GameConsoleFeed(new GameLogFollower(logs.Dir), true, "", "");
            var output = new StringWriter();
            var polls = 0;
            var code = await Bridge.RunAsync(c =>
            {
                if (c == "status") polls++;
                var alive = c == "start" || polls < 4;
                return Task.FromResult(new Reply(true, "observed", new(alive ? "Running" : "Faulted", alive ? 1 : null, 1)));
            }, new PendingReader(), output, TimeSpan.FromMilliseconds(1), feed);
            var text = output.ToString();
            Check(code == 5 && Regex.Matches(text, "SM_GAMELOG_UNAVAILABLE").Count == 1 && text.Contains("SM_PROCESS_RUNNING"), text);
        });
    }

    private sealed class FakeSteam : Dictionary<string, string>, ISteamNames
    {
        public bool Fail, Hang;
        public readonly List<string> Asked = [];
        public async Task<string?> LookUpAsync(string steamId, CancellationToken cancellation)
        {
            Asked.Add(steamId);
            if (Hang) await Task.Delay(Timeout.Infinite, cancellation);
            if (Fail) throw new HttpRequestException("offline");
            return TryGetValue(steamId, out var n) ? n : null;
        }
    }

    private static void Throws(Action action)
    {
        try { action(); } catch (InvalidDataException) { return; }
        throw new Exception("Expected InvalidDataException");
    }
}
