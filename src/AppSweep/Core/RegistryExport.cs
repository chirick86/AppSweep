using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace AppSweep.Core;

/// <summary>Turns registry keys and single values into .reg text.</summary>
public static class RegistryExport
{
    public const string Header = "Windows Registry Editor Version 5.00\r\n\r\n";

    /// <summary>Text for one item, without the header. Throws when it cannot be exported.</summary>
    public static string Export(LeftoverItem item) =>
        item.Kind == LeftoverKind.RegistryKey ? Key(item.HiveText, item.Path) : Value(item.Hive, item.Path, item.ValueName!);

    public static void Write(string file, string body) => File.WriteAllText(file, Header + body, Encoding.Unicode);

    private static string Key(string hive, string path)
    {
        var file = Path.GetTempFileName();
        try
        {
            if (Reg("export", $@"{hive}\{path}", file, "/y", "/reg:64") != 0) throw new IOException($"Could not export {hive}\\{path}");
            var text = File.ReadAllText(file);
            if (!text.StartsWith(Header, StringComparison.Ordinal)) throw new IOException($"Unexpected export of {hive}\\{path}");
            return text[Header.Length..];
        }
        finally { File.Delete(file); }
    }

    /// <summary>Only the value itself: restoring it must not roll back its neighbours (autostart, firewall rules).</summary>
    private static string Value(RegistryHive hive, string path, string name)
    {
        using var root = RegistryScanner.OpenHive(hive);
        using var key = RegistryScanner.TryOpen(root, path) ?? throw new IOException("Registry key is not readable");
        var value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)
            ?? throw new IOException("Registry value is not readable");
        string data = key.GetValueKind(name) switch
        {
            RegistryValueKind.String => Hex("(1)", Encoding.Unicode.GetBytes(value + "\0")),
            RegistryValueKind.ExpandString => Hex("(2)", Encoding.Unicode.GetBytes(value + "\0")),
            RegistryValueKind.MultiString => Hex("(7)", Encoding.Unicode.GetBytes(string.Concat(((string[])value).Select(s => s + "\0")) + "\0")),
            RegistryValueKind.DWord => "dword:" + ((int)value).ToString("x8", CultureInfo.InvariantCulture),
            RegistryValueKind.QWord => Hex("(b)", BitConverter.GetBytes((long)value)),
            RegistryValueKind.Binary => Hex("", (byte[])value),
            var other => throw new IOException($"Unsupported registry value type {other}"),
        };
        var hiveName = hive == RegistryHive.LocalMachine ? "HKEY_LOCAL_MACHINE" : "HKEY_CURRENT_USER";
        var escaped = name.Replace(@"\", @"\\").Replace("\"", "\\\"");
        return $"[{hiveName}\\{path}]\r\n\"{escaped}\"={data}\r\n\r\n";
    }

    private static string Hex(string type, byte[] bytes) => $"hex{type}:" + string.Join(",", bytes.Select(b => b.ToString("x2")));

    public static bool Import(string file) => Reg("import", file, "/reg:64") == 0;

    private static int Reg(params string[] args)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "reg.exe")) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new IOException("reg.exe did not start");
        p.WaitForExit();
        return p.ExitCode;
    }
}
