using System.IO;
using Microsoft.Win32;

namespace AppSweep.Core;

public static class WindowsInstaller
{
    /// <summary>Exit code of msiexec when another installation is running.</summary>
    public const int AlreadyRunning = 1618;

    /// <summary>Windows Installer handles one installation at a time and refuses all others meanwhile.</summary>
    public static bool IsBusy()
    {
        try
        {
            if (!Mutex.TryOpenExisting(@"Global\_MSIExecute", out var mutex)) return false;
            using (mutex)
            {
                try { if (!mutex.WaitOne(0)) return true; }
                catch (AbandonedMutexException) { /* taken over */ }
                mutex.ReleaseMutex();
                return false;
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return RegistryScanner.Exists(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\InProgress");
        }
    }
}
