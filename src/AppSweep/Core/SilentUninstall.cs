using System.IO;
using System.Text.RegularExpressions;

namespace AppSweep.Core;

/// <summary>Finds a command that removes a program without questions. Unknown installers get none and stay interactive.</summary>
public static partial class SilentUninstall
{
    [GeneratedRegex(@"^unins\d{3}\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex InnoSetup();

    public static UninstallCommand? For(RegistryProgram program, bool elevated)
    {
        // The publisher's own silent command beats any guess.
        if (program.QuietUninstall is { IsAvailable: true, IsMsi: false } quiet) return quiet;
        if (program.Uninstall is not { IsAvailable: true } cmd) return null;

        if (cmd.IsMsi)
            // Without elevation "/qn" fails at once instead of showing the UAC prompt; "/passive" shows it.
            return cmd.Arguments.StartsWith("/X{", StringComparison.OrdinalIgnoreCase)
                ? cmd with { Arguments = $"{cmd.Arguments} {(elevated ? "/qn" : "/passive")} /norestart" } : null;

        var name = Path.GetFileName(cmd.File);
        if (name.Equals("winget.exe", StringComparison.OrdinalIgnoreCase)) return Add(cmd, "--silent --disable-interactivity");
        if (InnoSetup().IsMatch(name)) return Add(cmd, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART");
        // "/S" has to come before "_?=", which must stay last.
        if (IsNsis(cmd.File)) return cmd with { Arguments = ("/S " + cmd.Arguments).Trim() };
        return null;
    }

    private static UninstallCommand Add(UninstallCommand cmd, string arguments) =>
        cmd with { Arguments = $"{cmd.Arguments} {arguments}".Trim() };

    /// <summary>NSIS uninstallers carry this signature right after the small program stub.</summary>
    public static bool IsNsis(string file)
    {
        if (!file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[(int)Math.Min(s.Length, 2 << 20)];
            s.ReadExactly(buffer);
            return buffer.AsSpan().IndexOf("NullsoftInst"u8) >= 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
