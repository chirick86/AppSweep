using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace AppSweep.Core;

/// <summary>A parsed UninstallString, with a check that the thing it launches still exists.</summary>
public sealed partial record UninstallCommand(string File, string Arguments, bool IsAvailable, bool IsMsi)
{
    [GeneratedRegex(@"\{[0-9A-Fa-f]{8}(-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}\}")]
    private static partial Regex GuidPattern();

    [GeneratedRegex(@"\.(exe|bat|cmd|com)(?=$|[\s"",])", RegexOptions.IgnoreCase)]
    private static partial Regex ExecutablePattern();

    public override string ToString() => $"\"{File}\" {Arguments}".TrimEnd();

    public static UninstallCommand? Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var (file, args) = Split(Environment.ExpandEnvironmentVariables(raw).Trim());
        var name = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();

        if (name == "msiexec")
        {
            var guid = GuidPattern().Match(args);
            if (guid.Success)
                // Many packages register "/I{GUID}" (repair/modify); "/X" always means uninstall.
                return new(SystemFile("msiexec.exe"), "/X" + guid.Value, Native.IsMsiInstalled(guid.Value), true);
            return new(SystemFile("msiexec.exe"), args, true, true);
        }

        if (!Path.IsPathRooted(file)) file = FindOnPath(file) ?? file;
        bool available = System.IO.File.Exists(file);
        if (available && name == "rundll32")
        {
            var dll = args.StartsWith('"') ? args.Split('"')[1] : args.Split(',')[0].Trim();
            if (Path.IsPathRooted(dll)) available = System.IO.File.Exists(dll);
        }
        return new(file, args, available, false);
    }

    private static (string File, string Args) Split(string s)
    {
        if (s[0] == '"')
        {
            int end = s.IndexOf('"', 1);
            return end < 0 ? (s.Trim('"'), "") : (s[1..end], s[(end + 1)..].Trim());
        }
        // Unquoted paths often contain spaces: prefer the first cut that is an existing file.
        var cuts = ExecutablePattern().Matches(s).Select(m => m.Index + m.Length).ToList();
        foreach (var cut in cuts.Where(c => System.IO.File.Exists(s[..c])).Concat(cuts.Take(1)))
            return (s[..cut], s[cut..].Trim());
        int space = s.IndexOf(' ');
        return space < 0 ? (s, "") : (s[..space], s[(space + 1)..].Trim());
    }

    private static string SystemFile(string name) => Path.Combine(Environment.SystemDirectory, name);

    private static string? FindOnPath(string file)
    {
        if (!Path.HasExtension(file)) file += ".exe";
        // winget lives in %LocalAppData%\Microsoft\WindowsApps, which is on PATH.
        var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(d => d.Trim().Trim('"')).Where(Path.IsPathFullyQualified);
        return new[] { Environment.SystemDirectory, KnownLocations.Windows }.Concat(path)
            .Append(Path.Combine(KnownLocations.LocalAppData, "Microsoft", "WindowsApps"))
            .Select(d => Path.Combine(d, file)).FirstOrDefault(System.IO.File.Exists);
    }

    /// <summary>Uses the shell so that uninstallers which need elevation can show the UAC prompt.</summary>
    public Process? Start(bool hidden = false) => Process.Start(new ProcessStartInfo(File, Arguments)
    {
        UseShellExecute = true,
        // Hides consoles (winget, scripts); setup windows and the UAC prompt are not affected.
        WindowStyle = hidden ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal,
        WorkingDirectory = Path.GetDirectoryName(File) is { Length: > 0 } d && Directory.Exists(d) ? d : "",
    });
}
