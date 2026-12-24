using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace AppSweep.Core;

public static class RestorePoint
{
    // Windows silently skips a restore point when another one is younger than 24 hours,
    // so that limit is lifted for the moment and put back afterwards.
    public const string Script = """
        $ErrorActionPreference = 'Stop'
        $key = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore'
        $name = 'SystemRestorePointCreationFrequency'
        function Get-Last { (Get-ComputerRestorePoint | Select-Object -Last 1).SequenceNumber }
        try {
            $before = Get-Last
            $old = (Get-Item $key).GetValue($name)
            Set-ItemProperty $key $name 0 -Type DWord
            try { Checkpoint-Computer -Description 'AppSweep: before removal' -RestorePointType APPLICATION_UNINSTALL }
            finally {
                if ($null -eq $old) { Remove-ItemProperty $key $name } else { Set-ItemProperty $key $name $old -Type DWord }
            }
            $after = Get-Last
            if ($after -and $after -ne $before) { exit 0 } else { exit 3 }
        }
        catch {
            if ((Get-Item $key).GetValue('RPSessionInterval') -eq 0) { exit 4 }
            exit 2
        }
        """;

    /// <summary>Creates a system restore point; asks for elevation when needed. Returns null on success or the reason of failure.</summary>
    public static async Task<string?> CreateAsync()
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            Arguments = "-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(Script)),
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return "PowerShell did not start.";
            await p.WaitForExitAsync();
            return p.ExitCode switch
            {
                0 => null,
                4 => "System Protection is turned off for this computer. Turn it on in Windows: \"Create a restore point\" → Configure.",
                3 => "Windows reported success but no new restore point appeared.",
                _ => "Windows refused to create it. Check that System Protection is turned on for the system drive.",
            };
        }
        catch (Win32Exception e) { return e.NativeErrorCode == 1223 ? "Administrator permission was declined." : e.Message; }
    }
}
