using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScrapMechanic.Host.Core;

public sealed record GameSettings
{
    public string SteamDirectory { get; init; } = @"C:\Program Files (x86)\Steam";
    public string GameExecutable { get; init; } = @"C:\Program Files (x86)\Steam\steamapps\common\Scrap Mechanic\Release\ScrapMechanic.exe";
    public string LaunchMode { get; init; } = "Steam";
    public string Arguments { get; init; } = "-dedicated_server -last_save";
    public int StartupTimeoutSeconds { get; init; } = 120;
    public int StartupStableSeconds { get; init; } = 3;
    public int ShutdownTimeoutSeconds { get; init; } = 120;
    public int StoppedSettleSeconds { get; init; } = 3;
    public string SaveDirectory { get; init; } = "";
    public string BackupDirectory { get; init; } = @"C:\ScrapMechanicHost\Backups";
    public int BackupRetention { get; init; } = 10;
    public bool BackupOnStop { get; init; } = true;
    public bool AutoRestartOnCrash { get; init; }
    public int CrashRestartDelaySeconds { get; init; } = 30;
    public int CrashRestartMaxAttempts { get; init; } = 3;
    public int CrashRestartWindowSeconds { get; init; } = 900;
    // A pending launch with no game process this long after dispatch is cleared automatically
    // (by operator Start/Stop/Restart/backup, or unattended crash recovery). 0 = acknowledgement only.
    public int LaunchUnresolvedClearSeconds { get; init; } = 600;
    public int LaunchTimeoutMaxAttempts { get; init; } = 3;
    // The bridge follows the game's newest Logs\game-*.log: shown lines go to the AMP console, and player
    // connections become SM_PLAYER_JOINED / SM_PLAYER_LEFT for AMP's user list.
    public bool ConsoleGameLog { get; init; } = true;
    public string ConsoleLogHideRegex { get; init; } = DefaultHideRegex;
    // "76561198000000000=Name, 76561198000000001=Other": overrides; others get their Steam profile name when
    // SteamNameLookup is on, else (or if Steam can't be reached) their Steam ID.
    public string PlayerNames { get; init; } = "";
    public bool SteamNameLookup { get; init; } = true;
    // Minimize the game window once it appears after every launch by the agent (Start, Restart, crash
    // recovery). The game keeps running; restore it from the taskbar to watch it.
    public bool StartMinimized { get; init; } = true;

    public const string DefaultHideRegex =
        @"Skip sending unreliable network data|load player dummy|event=(junction_trace|ramp_trace|link_move|link_idle|pump_idle|cell_acquire|cell_release|wait_cell|heartbeat|off_heartbeat|bridge|junction_enter|station_list|station_dir|ramp_fillers|ramp_filler_orphan_removed|ramp_limit|ramp_chain|vault_item)\b";

    public static IReadOnlyDictionary<string, string> ParsePlayerNames(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in text.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = entry.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || parts[0].Length is < 1 or > 20 || !parts[0].All(char.IsAsciiDigit) || parts[1].Length is < 1 or > 64
                || parts[1].Any(char.IsControl))
                throw new InvalidDataException($"PlayerNames entry '{entry}' must be SteamID=Name.");
            map[parts[0]] = parts[1];
        }
        return map;
    }

    public void Validate()
    {
        foreach (var path in new[] { SteamDirectory, GameExecutable, BackupDirectory })
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
                throw new InvalidDataException("Steam, game and backup paths must be absolute.");
        if (SaveDirectory.Length > 0 && !Path.IsPathFullyQualified(SaveDirectory))
            throw new InvalidDataException("SaveDirectory must be absolute or empty for discovery.");
        if (LaunchMode is not ("Steam" or "Executable" or "SteamUri"))
            throw new InvalidDataException("LaunchMode must be Steam, Executable or SteamUri.");
        if (Arguments.Length > 4096 || Arguments.Any(char.IsControl))
            throw new InvalidDataException("Arguments contain control characters or exceed 4096 characters.");
        Range(StartupTimeoutSeconds, 5, 600, nameof(StartupTimeoutSeconds));
        Range(StartupStableSeconds, 1, 60, nameof(StartupStableSeconds));
        if (StartupStableSeconds >= StartupTimeoutSeconds)
            throw new InvalidDataException("StartupStableSeconds must be less than StartupTimeoutSeconds.");
        Range(ShutdownTimeoutSeconds, 1, 600, nameof(ShutdownTimeoutSeconds));
        Range(StoppedSettleSeconds, 0, 60, nameof(StoppedSettleSeconds));
        Range(BackupRetention, 1, 10000, nameof(BackupRetention));
        Range(CrashRestartDelaySeconds, 5, 600, nameof(CrashRestartDelaySeconds));
        Range(CrashRestartMaxAttempts, 1, 10, nameof(CrashRestartMaxAttempts));
        Range(CrashRestartWindowSeconds, 60, 86400, nameof(CrashRestartWindowSeconds));
        if (CrashRestartWindowSeconds < CrashRestartDelaySeconds)
            throw new InvalidDataException("Crash restart window must be at least the restart delay.");
        if (LaunchUnresolvedClearSeconds != 0)
        {
            Range(LaunchUnresolvedClearSeconds, 120, 86400, nameof(LaunchUnresolvedClearSeconds));
            if (LaunchUnresolvedClearSeconds <= StartupTimeoutSeconds)
                throw new InvalidDataException("LaunchUnresolvedClearSeconds must be 0 or more than StartupTimeoutSeconds.");
        }
        Range(LaunchTimeoutMaxAttempts, 1, 10, nameof(LaunchTimeoutMaxAttempts));
        if (ConsoleLogHideRegex.Length > 1024) throw new InvalidDataException("ConsoleLogHideRegex exceeds 1024 characters.");
        try { _ = new System.Text.RegularExpressions.Regex(ConsoleLogHideRegex); }
        catch (ArgumentException ex) { throw new InvalidDataException("ConsoleLogHideRegex is not a valid regex: " + ex.Message); }
        if (PlayerNames.Length > 4096) throw new InvalidDataException("PlayerNames exceeds 4096 characters.");
        ParsePlayerNames(PlayerNames);
    }

    private static void Range(int value, int min, int max, string name)
    {
        if (value < min || value > max) throw new InvalidDataException($"{name} must be {min}..{max}.");
    }
}

public static class ConfigJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Converters = { new FlexibleBooleanConverter() },
        WriteIndented = false
    };

    public static T Read<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options)
        ?? throw new InvalidDataException($"Empty configuration: {path}");
}

public sealed class FlexibleBooleanConverter : JsonConverter<bool>
{
    public override bool Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.True => true,
            JsonTokenType.False => false,
            JsonTokenType.String when bool.TryParse(reader.GetString(), out var value) => value,
            _ => throw new JsonException("Expected a boolean or true/false string.")
        };
    public override void Write(Utf8JsonWriter writer, bool value, JsonSerializerOptions options) => writer.WriteBooleanValue(value);
}
