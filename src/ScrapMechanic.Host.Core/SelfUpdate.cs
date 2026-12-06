using System.Security.Cryptography;

namespace ScrapMechanic.Host.Core;

// The agent updates itself from the AMP instance's application folder after AMP's Update button has put a newer
// release there (amp/scrapmechanicupdates.json). The bridge asks for it before each start, while the game is stopped.
public static class SelfUpdate
{
    public static readonly string[] Files =
        ["ScrapMechanic.Host.dll", "ScrapMechanic.Host.Core.dll", "ScrapMechanic.Host.deps.json", "ScrapMechanic.Host.runtimeconfig.json"];

    // True when every release file exists in source and at least one differs from target.
    public static bool Differs(string sourceDirectory, string targetDirectory)
    {
        if (Same(sourceDirectory, targetDirectory)) return false;
        var differs = false;
        foreach (var name in Files)
        {
            var source = Path.Combine(sourceDirectory, name);
            if (!File.Exists(source)) return false;      // incomplete download or not an instance folder: leave it
            var target = Path.Combine(targetDirectory, name);
            if (!File.Exists(target) || !Hash(source).SequenceEqual(Hash(target))) differs = true;
        }
        return differs;
    }

    // Replaces the release files in target with those in source. A running agent cannot overwrite its loaded
    // assemblies but may rename them, so each current file becomes <name>.old first. All or nothing: any failure
    // puts the renamed files back.
    public static void Apply(string sourceDirectory, string targetDirectory)
    {
        // Copy to temporary names first so a failing read never leaves target half replaced.
        var staged = new List<(string temp, string target)>();
        var moved = new List<(string old, string target)>();
        try
        {
            foreach (var name in Files)
            {
                var temp = Path.Combine(targetDirectory, name + ".new");
                File.Copy(Path.Combine(sourceDirectory, name), temp, overwrite: true);
                staged.Add((temp, Path.Combine(targetDirectory, name)));
            }
            foreach (var (_, target) in staged)
            {
                var old = target + ".old";
                if (File.Exists(old)) File.Delete(old);           // the previous update's leftovers, no longer loaded
                if (File.Exists(target)) { File.Move(target, old); moved.Add((old, target)); }
            }
            foreach (var (temp, target) in staged) File.Move(temp, target);
        }
        catch
        {
            foreach (var (_, target) in staged) if (File.Exists(target) && moved.Exists(m => m.target == target)) TryDelete(target);
            foreach (var (old, target) in moved) { try { if (!File.Exists(target)) File.Move(old, target); } catch { } }
            foreach (var (temp, _) in staged) TryDelete(temp);
            throw;
        }
    }

    private static void TryDelete(string path) { try { File.Delete(path); } catch { } }

    private static bool Same(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private static byte[] Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return SHA256.HashData(stream);
    }
}
