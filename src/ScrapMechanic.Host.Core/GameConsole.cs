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

// Steam display names. The game log only has Steam IDs; every public Steam profile has an XML page with the name
// (https://steamcommunity.com/profiles/<id>?xml=1), no API key needed.
public interface ISteamNames
{
    Task<string?> LookUpAsync(string steamId, CancellationToken cancellation);
}

public sealed class SteamCommunityNames(HttpClient http) : ISteamNames
{
    private static readonly Regex NameTag = new(@"<steamID>\s*(?:<!\[CDATA\[(.*?)\]\]>|([^<]*))\s*</steamID>",
        RegexOptions.CultureInvariant | RegexOptions.Singleline, TimeSpan.FromMilliseconds(100));

    public static SteamCommunityNames Create() => new(new HttpClient { Timeout = TimeSpan.FromSeconds(5) });

    public async Task<string?> LookUpAsync(string steamId, CancellationToken cancellation)
    {
        if (steamId.Length is < 1 or > 20 || !steamId.All(char.IsAsciiDigit)) return null;
        var xml = await http.GetStringAsync($"https://steamcommunity.com/profiles/{steamId}/?xml=1", cancellation);
        return ParseName(xml);
    }

    public static string? ParseName(string xml)
    {
        var m = NameTag.Match(xml);
        if (!m.Success) return null;
        var raw = System.Net.WebUtility.HtmlDecode(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
        var name = new string(raw.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (name.Length > 64) name = name[..64];
        return name.Length == 0 ? null : name;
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
    private readonly ISteamNames? steam;
    private readonly TimeSpan lookupWait;
    private readonly Dictionary<string, string> steamNames = new(StringComparer.Ordinal);
    // The name each online player joined under: their leave uses the same one, so AMP matches the two.
    private readonly Dictionary<string, string> joinedAs = new(StringComparer.Ordinal);
    private readonly int backfillLines;

    public GameConsoleFeed(GameLogFollower follower, bool showLog, string hideRegex, string playerNames, int backfillLines = 20,
        ISteamNames? steam = null, TimeSpan? lookupWait = null)
    {
        this.follower = follower;
        this.showLog = showLog;
        hide = hideRegex.Length == 0 ? null
            : new Regex(hideRegex, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
        names = GameSettings.ParsePlayerNames(playerNames);
        this.backfillLines = backfillLines;
        this.steam = steam;
        this.lookupWait = lookupWait ?? TimeSpan.FromSeconds(4);
    }

    public static GameConsoleFeed For(GameSettings settings) =>
        new(new GameLogFollower(GameLogFollower.LogDirectoryFor(settings.GameExecutable)),
            settings.ConsoleGameLog, settings.ConsoleLogHideRegex, settings.PlayerNames,
            steam: settings.SteamNameLookup ? SteamCommunityNames.Create() : null);

    public IReadOnlyList<string> Online => players.Online;

    // Player names setting first, then a name already fetched from Steam, else the Steam ID.
    public string NameOf(string steamId) =>
        names.TryGetValue(steamId, out var name) ? name : steamNames.TryGetValue(steamId, out var s) ? s : steamId;

    private async Task<string> ResolveAsync(string steamId)
    {
        if (names.ContainsKey(steamId) || steamNames.ContainsKey(steamId) || steam is null) return NameOf(steamId);
        try
        {
            using var wait = new CancellationTokenSource(lookupWait);
            var found = await steam.LookUpAsync(steamId, wait.Token);
            if (found is not null) steamNames[steamId] = found;   // a failure is retried at the next join
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException) { }
        return NameOf(steamId);
    }

    private async Task<string> MarkerAsync(PlayerEvent e)
    {
        if (e.Change == PlayerChange.Left) return Left(e.SteamId);
        var name = await ResolveAsync(e.SteamId);
        joinedAs[e.SteamId] = name;
        return $"SM_PLAYER_JOINED userid={e.SteamId} username={name}";
    }

    private string Left(string steamId)
    {
        var name = joinedAs.Remove(steamId, out var n) ? n : NameOf(steamId);
        return $"SM_PLAYER_LEFT userid={steamId} username={name}";
    }

    private bool Shown(string line)
    {
        if (!showLog) return false;
        if (hide is null) return true;
        try { return !hide.IsMatch(line); }
        catch (RegexMatchTimeoutException) { return true; }
    }

    public IReadOnlyList<string> Poll() => PollAsync().GetAwaiter().GetResult();

    // Console lines for everything new in the log. The first file seen is read whole (to learn who is online right
    // now) but only its last few shown lines are printed; a later file (the game relaunched) is printed in full.
    public async Task<IReadOnlyList<string>> PollAsync()
    {
        var first = follower.CurrentFile is null;
        var lines = follower.Read(out var switched, first ? long.MaxValue : 4 * 1024 * 1024);
        var output = new List<string>();
        if (switched)
        {
            output.AddRange(ClearPlayers());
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
            foreach (var id in players.Online.ToList()) output.Add(await MarkerAsync(new PlayerEvent(PlayerChange.Joined, id)));
            return output;
        }
        foreach (var line in lines)
        {
            if (Shown(line)) output.Add(LogPrefix + line);
            var e = players.Feed(line);
            if (e is not null) output.Add(await MarkerAsync(e));
        }
        return output;
    }

    // The game is gone (exited, crashed or waiting for crash recovery): everyone leaves.
    public IReadOnlyList<string> ClearPlayers() => players.Clear().Select(e => Left(e.SteamId)).ToList();
}

