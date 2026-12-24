using System.IO;
using System.Text.RegularExpressions;

namespace AppSweep.Core;

public enum MatchKind { Program, Vendor, Portable, Store }

public sealed record NameMatch(MatchKind Kind, string Text, RegistryProgram? Program, int Score)
{
    /// <summary>The link rests on a part of a word only.</summary>
    public bool IsGuess => Score < NameMatcher.Confident;
}

/// <summary>
/// Links folder names to known software. Deliberately loose: a wrong link only hides a candidate,
/// while a missed link could offer the data of a working program for deletion.
/// </summary>
public sealed partial class NameMatcher
{
    /// <summary>Links at or above this score are based on whole words, not on substrings.</summary>
    public const int Confident = 60;

    private sealed record Candidate(MatchKind Kind, string Text, RegistryProgram? Program, string[] Tokens, string Norm);

    private static readonly HashSet<string> Generic = new(StringComparer.OrdinalIgnoreCase)
    {
        "app", "apps", "application", "bin", "cache", "backup", "common", "config", "data", "debug", "files", "game", "games",
        "install", "installer", "launcher", "lib", "logs", "main", "media", "music", "video", "new", "plugins", "program",
        "programs", "release", "resources", "service", "setup", "shared", "software", "studio", "system", "temp", "test",
        "tools", "tool", "unins000", "uninst", "uninstall", "uninstaller", "update", "updater", "user", "users", "win32",
        "win64", "windows", "x64", "x86", "binaries", "client", "desktop", "editor", "player", "free", "pro", "default", "java",
        "electron", "msiexec", "icon", "microsoft", "the", "audio", "packages", "server", "driver", "drivers", "support", "local", "roaming",
    };

    private static readonly HashSet<string> Noise = new(StringComparer.OrdinalIgnoreCase)
    {
        "com", "org", "net", "io", "ru", "www", "llc", "inc", "ltd", "gmbh", "corp", "corporation", "co", "company", "limited",
        "sa", "srl", "bv", "ab", "ag", "oy", "sp", "z", "o", "oo", "kg", "updater", "installer", "x64", "x86", "64", "32",
        "bit", "amd64", "win32", "win64", "version", "user",
    };

    [GeneratedRegex(@"[\p{L}\p{Nd}]+")] private static partial Regex Word();
    [GeneratedRegex(@"\([^)]*\)|\bv?\d+(\.\d+)+\S*", RegexOptions.IgnoreCase)] private static partial Regex VersionPart();

    private readonly List<Candidate> _candidates = new();

    public static string Norm(string s) => string.Concat(Word().Matches(s).Select(m => m.Value)).ToLowerInvariant();

    public static string[] Tokens(string s)
    {
        var all = Word().Matches(VersionPart().Replace(s, " ")).Select(m => m.Value.ToLowerInvariant()).ToArray();
        var useful = all.Where(t => !Noise.Contains(t)).ToArray();
        return useful.Length > 0 ? useful : all;
    }

    /// <summary>Name without versions, architecture and legal suffixes, normalised for equality checks.</summary>
    public static string Key(string s) => string.Concat(Tokens(s));

    public static bool IsUsableKey(string key) => key.Length >= 2 && !Generic.Contains(key) && !key.All(char.IsDigit);

    public NameMatcher(IEnumerable<RegistryProgram> programs, IEnumerable<string>? portable = null, IEnumerable<string>? store = null)
    {
        foreach (var p in programs)
        {
            Add(MatchKind.Program, p.DisplayName, p.DisplayName, p);
            if (p.InstallDir is not null)
            {
                Add(MatchKind.Program, Path.GetFileName(p.InstallDir), p.DisplayName, p);
                // "Program Files\Ledger Live\Ledger Wallet": data folders may use the outer name.
                foreach (var outer in OuterFolders(p.InstallDir)) Add(MatchKind.Vendor, outer, outer, p);
            }
            if (p.IconFile is not null && p.IconFile.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                Add(MatchKind.Program, Path.GetFileNameWithoutExtension(p.IconFile), p.DisplayName, p);
            if (p.Publisher.Length > 0) Add(MatchKind.Vendor, p.Publisher, p.Publisher, p);
        }
        foreach (var n in portable ?? Array.Empty<string>()) Add(MatchKind.Portable, n, n, null);
        foreach (var n in store ?? Array.Empty<string>())
        {
            Add(MatchKind.Store, n, n, null);
            Add(MatchKind.Store, n[(n.IndexOf('.') + 1)..], n, null);
        }
    }

    private static IEnumerable<string> OuterFolders(string dir)
    {
        var root = KnownLocations.Roots.Where(r => PathUtil.IsInside(dir, r.Path)).MaxBy(r => r.Path.Length);
        if (root is null) return Array.Empty<string>();
        return Path.GetRelativePath(root.Path, dir).Split('\\').SkipLast(1).Where(n => !KnownLocations.IsSystemName(n));
    }

    private void Add(MatchKind kind, string name, string text, RegistryProgram? program)
    {
        var tokens = Tokens(name);
        var norm = string.Concat(tokens);
        if (IsUsableKey(norm)) _candidates.Add(new(kind, text, program, tokens, norm));
    }

    public NameMatch? Find(string folderName)
    {
        var tokens = Tokens(folderName);
        var norm = string.Concat(tokens);
        if (!IsUsableKey(norm)) return null;

        // In reverse domain names ("llc.itdev.incy") the product comes last.
        bool productLast = folderName.Count(ch => ch == '.') >= 2 && !folderName.Contains(' ');
        NameMatch? best = null;
        foreach (var c in _candidates)
        {
            int score = Score(tokens, norm, c, productLast);
            // Sub-folder names of portable programs are too random for substring matches.
            if (c.Kind is MatchKind.Portable or MatchKind.Store && score < Confident) continue;
            if (score > 0 && (best is null || score > best.Score || (score == best.Score && c.Kind < best.Kind)))
                best = new(c.Kind, c.Text, c.Program, score);
        }
        return best;
    }

    private static int Score(string[] tokens, string norm, Candidate c, bool productLast)
    {
        int penalty = c.Kind == MatchKind.Vendor ? 5 : 0;
        if (norm == c.Norm) return 100 - penalty;
        if (norm.Length >= 3 && ContainsRun(c.Tokens, tokens)) return (tokens[0] == c.Tokens[0] ? 80 : 70) - penalty;
        // "Ledger Live Desktop" is Ledger Live, but "Ice Code Games" is not VS Code: one word counts only at the start.
        if (c.Norm.Length >= 4 && ContainsRun(tokens, c.Tokens) && (c.Tokens.Length > 1 || tokens[productLast ? ^1 : 0] == c.Tokens[0])) return 70 - penalty;
        if (norm.Length >= 5 && c.Norm.Contains(norm)) return 50 - penalty;
        if (c.Norm.Length >= 5 && norm.Contains(c.Norm)) return 50 - penalty;
        return 0;
    }

    /// <summary>True when <paramref name="part"/> occurs in <paramref name="whole"/> as consecutive whole words.</summary>
    private static bool ContainsRun(string[] whole, string[] part)
    {
        for (int i = 0; i + part.Length <= whole.Length; i++)
            if (whole.AsSpan(i, part.Length).SequenceEqual(part)) return true;
        return false;
    }
}
