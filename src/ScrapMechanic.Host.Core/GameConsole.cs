using System.Text;
using System.Text.RegularExpressions;

namespace ScrapMechanic.Host.Core;

public enum PlayerChange { Joined, Left }
public sealed record PlayerEvent(PlayerChange Change, string SteamId);

// The game logs each connection change as two lines:
//   [Network] 	Connection handle: 3169107408, user: 76561198040780903
//   [Network] 	State: Finding Route -> Connected
// A player is online from "-> Connected" until their next change away from Connected.
public sealed class PlayerTracker
{
    private static readonly Regex UserLine = new(@"Connection handle: \d+, user: (\d+)", RegexOptions.CultureInvariant);
    private static readonly Regex StateLine = new(@"\bState: (.+?) -> (.+?)\s*$", RegexOptions.CultureInvariant);
    private readonly List<string> online = [];
    private string? pendingUser;

    public IReadOnlyList<string> Online => online;

    public PlayerEvent? Feed(string line)
    {
        var user = UserLine.Match(line);
        if (user.Success) { pendingUser = user.Groups[1].Value; return null; }
        if (pendingUser is null) return null;
        var state = StateLine.Match(line);
        if (!state.Success) return null;
        var id = pendingUser;
        pendingUser = null;
        var was = state.Groups[1].Value;
        var now = state.Groups[2].Value;
        if (now == "Connected")
        {
            if (online.Contains(id)) return null;
            online.Add(id);
            return new(PlayerChange.Joined, id);
        }
        // Only a change away from Connected is a leave; a new attempt (None -> Connecting) is not.
        return was == "Connected" && online.Remove(id) ? new(PlayerChange.Left, id) : null;
    }

    // Everyone still listed leaves: the game exited or a new log (a new game process) began.
    public IReadOnlyList<PlayerEvent> Clear()
    {
        var left = online.Select(id => new PlayerEvent(PlayerChange.Left, id)).ToList();
        online.Clear();
        pendingUser = null;
        return left;
    }
}

// Follows the newest game-*.log (the game holds it open and starts a new one each launch).
public sealed class GameLogFollower(string directory)
{
    private string? file;
    private long offset;

    public string Directory => directory;
    public string? CurrentFile => file;

    public static string LogDirectoryFor(string gameExecutable) =>
        Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(gameExecutable)!)!, "Logs");

    public string? Newest()
    {
        if (!System.IO.Directory.Exists(directory)) return null;
        // Names are game-yyyyMMdd-HHmmss.log, so the newest sorts last.
        return System.IO.Directory.GetFiles(directory, "game-*.log").OrderBy(Path.GetFileName, StringComparer.Ordinal).LastOrDefault();
    }

    // Complete new lines since the last call. switched is true when a newer log file replaced the previous one
    // (or on the first call); the returned lines then start at the beginning of that file.
    public IReadOnlyList<string> Read(out bool switched, long maxBytes = 4 * 1024 * 1024)
    {
        switched = false;
        var newest = Newest();
        if (newest is null) return [];
        if (!string.Equals(newest, file, StringComparison.OrdinalIgnoreCase))
        {
            file = newest; offset = 0; switched = true;
        }
        var lines = new List<string>();
        using var stream = new FileStream(newest, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length < offset) offset = 0;
        stream.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[64 * 1024];
        var decoder = Encoding.UTF8.GetDecoder();
        var chars = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
        long budget = maxBytes;
        while (budget > 0)
        {
            var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, budget));
            if (read <= 0) break;
            budget -= read;
            // Only whole lines are consumed; a trailing partial line is re-read next time (keeps UTF-8 intact).
            var lastNewline = Array.LastIndexOf(buffer, (byte)'\n', read - 1);
            if (lastNewline < 0)
            {
                if (read < buffer.Length) break; // no complete line yet
                lastNewline = read - 1;          // a single huge line: take it as is
            }
            var n = decoder.GetChars(buffer, 0, lastNewline + 1, chars, 0, flush: true);
            offset += lastNewline + 1;
            foreach (var line in new string(chars, 0, n).Split('\n'))
                if (line.Length > 0) lines.Add(line.TrimEnd('\r'));
            if (lastNewline + 1 < read) stream.Seek(offset, SeekOrigin.Begin);
        }
        return lines;
    }
}

// Turns the game log into AMP console lines: shown log lines (minus hidden noise) and player join/leave markers that
// Console.UserJoinRegex / Console.UserLeaveRegex match.
public sealed class GameConsoleFeed
{
    public const string LogPrefix = "SMLOG ";
    private readonly GameLogFollower follower;
    private readonly PlayerTracker players = new();
    private readonly bool showLog;
    private readonly Regex? hide;
    private readonly IReadOnlyDictionary<string, string> names;
    private readonly int backfillLines;

    public GameConsoleFeed(GameLogFollower follower, bool showLog, string hideRegex, string playerNames, int backfillLines = 20)
    {
        this.follower = follower;
        this.showLog = showLog;
        hide = hideRegex.Length == 0 ? null
            : new Regex(hideRegex, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
        names = GameSettings.ParsePlayerNames(playerNames);
        this.backfillLines = backfillLines;
    }

    public static GameConsoleFeed For(GameSettings settings) =>
        new(new GameLogFollower(GameLogFollower.LogDirectoryFor(settings.GameExecutable)),
            settings.ConsoleGameLog, settings.ConsoleLogHideRegex, settings.PlayerNames);

    public IReadOnlyList<string> Online => players.Online;

    public string NameOf(string steamId) => names.TryGetValue(steamId, out var name) ? name : steamId;

    public string Marker(PlayerEvent e) =>
        $"{(e.Change == PlayerChange.Joined ? "SM_PLAYER_JOINED" : "SM_PLAYER_LEFT")} userid={e.SteamId} username={NameOf(e.SteamId)}";

    private bool Shown(string line)
    {
        if (!showLog) return false;
        if (hide is null) return true;
        try { return !hide.IsMatch(line); }
        catch (RegexMatchTimeoutException) { return true; }
    }

    // Console lines for everything new in the log. The first file seen is read whole (to learn who is online right
    // now) but only its last few shown lines are printed; a later file (the game relaunched) is printed in full.
    public IReadOnlyList<string> Poll()
    {
        var first = follower.CurrentFile is null;
        var lines = follower.Read(out var switched, first ? long.MaxValue : 4 * 1024 * 1024);
        var output = new List<string>();
        if (switched)
        {
            output.AddRange(players.Clear().Select(Marker));
            output.Add($"SM_GAMELOG_FOLLOWING file={Path.GetFileName(follower.CurrentFile)}");
        }
        if (first && switched)
        {
            var shown = new List<string>();
            foreach (var line in lines)
            {
                players.Feed(line);
                if (Shown(line)) shown.Add(LogPrefix + line);
            }
            output.AddRange(shown.Skip(Math.Max(0, shown.Count - backfillLines)));
            output.AddRange(players.Online.Select(id => Marker(new PlayerEvent(PlayerChange.Joined, id))));
            return output;
        }
        foreach (var line in lines)
        {
            if (Shown(line)) output.Add(LogPrefix + line);
            var e = players.Feed(line);
            if (e is not null) output.Add(Marker(e));
        }
        return output;
    }

    // The game is gone (exited, crashed or waiting for crash recovery): everyone leaves.
    public IReadOnlyList<string> ClearPlayers() => players.Clear().Select(Marker).ToList();
}
