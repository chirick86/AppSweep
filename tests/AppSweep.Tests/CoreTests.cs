using System.IO;
using AppSweep.Core;
using Microsoft.Win32;
using Xunit;

namespace AppSweep.Tests;

public class CoreTests
{
    private static RegistryProgram Program(string name, string publisher = "", string? dir = null) => new()
    {
        Hive = RegistryHive.CurrentUser, KeyPath = @"Software\Test\" + name, DisplayName = name, Publisher = publisher, InstallDir = dir,
    };

    private static AppEntry Row(string name, string version = "", string publisher = "Vendor", DateTime? installed = null, long? size = null) => new()
    {
        Name = name, Version = version, Publisher = publisher, IsProgramRow = true, Program = Program(name, publisher), InstallDate = installed, Size = size,
    };

    private static AppEntry DataRow(string name, DateTime modified, LocationKind location = LocationKind.RoamingAppData, string owner = "") => new()
    {
        Name = name, Path = @"C:\Zqx\" + name, Status = EntryStatus.NoRegistry, Location = location, LastModified = modified, MatchedTo = owner,
    };

    private static string[] Shown(PresetKind kind, params AppEntry[] rows) =>
        rows.Where(Presets.Filter(kind, rows, new AppSettings(), DateTime.Now)).Select(e => e.Name).ToArray();

    [Fact]
    public void OrphansHaveNoOwnerAndAreNotFresh()
    {
        var old = DateTime.Now.AddDays(-100);
        Assert.Equal(new[] { "gone" }, Shown(PresetKind.Orphans, DataRow("gone", old), DataRow("fresh", DateTime.Now), DataRow("owned", old, owner: "Shortcut: X"),
            DataRow("profile", old, LocationKind.UserProfile), Row("program")));
    }

    [Fact]
    public void SeveralVersionsIgnoresSequelsAndArchitectures()
    {
        Assert.Equal(2, Shown(PresetKind.Versions, Row("Tool 1.0", "1.0"), Row("Tool 2.1", "2.1")).Length);
        Assert.Equal(2, Shown(PresetKind.Versions, Row("Kontakt 7", "7.1"), Row("Kontakt 8", "8.0")).Length);
        Assert.Empty(Shown(PresetKind.Versions, Row("Portal", "1.0"), Row("Portal 2", "1.0.5")));
        Assert.Empty(Shown(PresetKind.Versions, Row("Lib x86", "1.0"), Row("Lib x64", "1.1")));
        Assert.Empty(Shown(PresetKind.Versions, Row("Tool", "1.0"), Row("Tool", "1.0")));
        Assert.Empty(Shown(PresetKind.Versions, Row("Tool", "1.0", "One"), Row("Tool", "2.0", "Two")));
    }

    [Fact]
    public void LargestAndRecentUseSizeAndDate()
    {
        Assert.Equal(new[] { "big" }, Shown(PresetKind.Largest, Row("big", size: 2L << 30), Row("small", size: 5), Row("unknown")));
        Assert.Equal(new[] { "new" }, Shown(PresetKind.Recent, Row("new", installed: DateTime.Now.AddDays(-3)), Row("old", installed: DateTime.Now.AddDays(-90)), Row("unknown")));
    }

    [Fact]
    public void UnusedNeedsProof()
    {
        var usage = UsageData.Read();
        AppEntry Used(string name, string? exe, DateTime? loaded)
        {
            var e = Row(name);
            e.SetUsage(new FolderStats(1, null, exe, null, loaded), usage);
            return e;
        }
        var old = DateTime.Now.AddDays(-300);
        var stale = Used("stale", "a.exe", old);
        Assert.Equal(new[] { "stale" }, Shown(PresetKind.Unused, stale, Used("read recently", "a.exe", DateTime.Now), Used("no data", "a.exe", null), Used("no exe", null, old)));
        Assert.StartsWith("Not since ", stale.LastUsedText);
        Assert.Equal("Unknown", Used("no data", "a.exe", null).LastUsedText);
    }

    [Fact]
    public void Rot13DecodesUserAssist() => Assert.Equal(@"C:\App 1\a.exe", UsageData.Rot13(@"P:\Ncc 1\n.rkr"));

    [Fact]
    public void FindsFileInCommand()
    {
        Assert.Equal(@"C:\Zqx App\a.exe", CommandFile.Extract("\"C:\\Zqx App\\a.exe\" --min"));
        Assert.Equal(@"C:\Zqx App\a.exe", CommandFile.Extract(@"C:\Zqx App\a.exe /tray"));
        Assert.Equal(@"C:\Zqx App\a.exe", CommandFile.Extract(@"C:\Zqx App\a.exe,1"));
        Assert.Null(CommandFile.Extract("a.exe /tray"));
        Assert.Null(CommandFile.Extract(""));
    }

    [Fact]
    public void OnlyCertainlyMissingFilesAreGone()
    {
        var temp = Path.GetTempPath();
        Assert.True(CommandFile.IsGone(Path.Combine(temp, "zqx-none", "a.exe")));
        Assert.False(CommandFile.IsGone(Environment.ProcessPath));
        Assert.False(CommandFile.IsGone(null));
        Assert.False(CommandFile.IsGone(@"\\server\share\a.exe"));
        Assert.False(CommandFile.IsGone(Path.Combine(KnownLocations.Windows, "zqx-none.exe")));
        var free = "DEFGHIJKLMNOPQRSTUVWXYZ".First(c => !Directory.Exists(c + @":\") && DriveInfo.GetDrives().All(d => d.Name[0] != c));
        Assert.False(CommandFile.IsGone(free + @":\zqx\a.exe"));
    }

    [Fact]
    public void EmptyFolderIsRecognised()
    {
        var dir = Directory.CreateTempSubdirectory("zqx").FullName;
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        Assert.True(FolderStats.Read(dir, default).IsEmpty);
        File.WriteAllText(Path.Combine(dir, "sub", "f"), "");
        Assert.False(FolderStats.Read(dir, default).IsEmpty);
        Directory.Delete(dir, true);
    }

    private static Dictionary<string, string> Palette(string name, [System.Runtime.CompilerServices.CallerFilePath] string here = "")
    {
        var file = Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "AppSweep", $"Colors.{name}.xaml");
        return System.Xml.Linq.XDocument.Load(file).Root!.Elements().ToDictionary(e => e.Attributes().First(a => a.Name.LocalName == "Key").Value, e => e.Attribute("Color")!.Value);
    }

    private static double Contrast(string a, string b)
    {
        static double Light(string c) => new[] { 0.2126, 0.7152, 0.0722 }.Select((w, i) =>
        {
            double v = Convert.ToInt32(c.Substring(1 + i * 2, 2), 16) / 255.0;
            return w * (v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4));
        }).Sum();
        double x = Light(a), y = Light(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    [Theory]
    [InlineData("Dark")]
    [InlineData("Light")]
    public void TextIsReadableInBothThemes(string theme)
    {
        var c = Palette(theme);
        Assert.Equal(Palette("Dark").Keys, c.Keys);
        var rows = new[] { "Bg", "OldRow", "NoUninstallerRow", "NoRegistryRow", "Hover", "Selected" };
        var pairs = rows.Select(r => ("Text", r)).Concat(rows.Take(4).SelectMany(r => new[] { ("Dim", r), ("NoUninstallerMark", r) }))
            .Concat(new[] { ("Text", "Panel"), ("Text", "Control"), ("Muted", "Bg"), ("Muted", "Panel"), ("Muted", "Control"), ("Accent", "Panel"), ("OnAccent", "Accent"), ("OnActive", "Active"), ("OnDanger", "Danger") });
        Assert.All(pairs, p => Assert.True(Contrast(c[p.Item1], c[p.Item2]) >= 4.5, $"{p.Item1} on {p.Item2}: {Contrast(c[p.Item1], c[p.Item2]):0.0}"));
    }

    [Fact]
    public void ParsesUnquotedPathWithSpaces()
    {
        var dir = Directory.CreateTempSubdirectory("app sweep.exe dir ").FullName;
        var exe = Path.Combine(dir, "un ins.exe");
        File.WriteAllText(exe, "");
        var c = UninstallCommand.Parse($"{exe} /S --x")!;
        Assert.Equal((exe, "/S --x", true), (c.File, c.Arguments, c.IsAvailable));
        Directory.Delete(dir, true);
        Assert.False(UninstallCommand.Parse($"\"{exe}\" /S")!.IsAvailable);
    }

    [Fact]
    public void MsiRepairCommandBecomesUninstall()
    {
        var c = UninstallCommand.Parse("MsiExec.exe /I{00000000-1111-2222-3333-444444444444}")!;
        Assert.Equal("/X{00000000-1111-2222-3333-444444444444}", c.Arguments);
        Assert.False(c.IsAvailable);
    }

    [Theory]
    [InlineData("Spotify", "Spotify", "")]
    [InlineData("obs-studio", "OBS Studio", "")]
    [InlineData("vlc", "VLC media player", "")]
    [InlineData("Code", "Microsoft Visual Studio Code", "")]
    [InlineData("yandexmusic-updater", "Yandex Music 5.1.0", "")]
    [InlineData("llc.itdev.incy", "incy", "")]
    [InlineData("Adobe", "Photoshop", "Adobe Inc.")]
    [InlineData("Valve Corporation", "Something", "Valve Corporation")]
    public void LinksFolderToProgram(string folder, string program, string publisher) =>
        Assert.NotNull(new NameMatcher(new[] { Program(program, publisher) }).Find(folder));

    [Fact]
    public void LinksDataToOuterInstallFolder()
    {
        var p = Program("Ledger Wallet 4.32.1", "", KnownLocations.Roots.First(r => r.Kind == LocationKind.ProgramFiles).Path + @"\Ledger Live\Ledger Wallet");
        var m = new NameMatcher(new[] { p });
        Assert.NotNull(m.Find("Ledger Live"));
        Assert.NotNull(m.Find("ledger-live-desktop-updater"));
    }

    [Fact]
    public void FindsCommandOnPath() => Assert.True(UninstallCommand.Parse("\"cmd\" /c echo")!.IsAvailable);

    [Theory]
    [InlineData("Ice Code Games", "Microsoft Visual Studio Code")]
    [InlineData("XLN Audio", "Audio")]
    [InlineData("Games", "Rockstar Games Launcher")]
    [InlineData("Factorio", "Spotify")]
    [InlineData("R-TT", "Start Tool")]
    public void DoesNotLinkUnrelated(string folder, string program) =>
        Assert.Null(new NameMatcher(new[] { Program(program) }).Find(folder));

    [Fact]
    public void KnowsSilentCommands()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        string Exe(string name, string content = "")
        {
            File.WriteAllText(Path.Combine(dir, name), content);
            return Path.Combine(dir, name);
        }
        static string? Args(RegistryProgram p, bool admin = false) => SilentUninstall.For(p, admin)?.Arguments;
        static RegistryProgram P(UninstallCommand cmd, string? quiet = null) => new()
        {
            Hive = RegistryHive.CurrentUser, KeyPath = "x", DisplayName = "x", Uninstall = cmd, QuietUninstall = UninstallCommand.Parse(quiet),
        };
        UninstallCommand Cmd(string file, string args = "") => new(file, args, true, false);
        var plain = Exe("remove.exe");

        Assert.Equal("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART", Args(P(Cmd(Exe("unins000.exe")))));
        Assert.Equal(@"/S /allusers _?=C:\X", Args(P(Cmd(Exe("Uninstall.exe", "MZ..NullsoftInst.."), @"/allusers _?=C:\X"))));
        Assert.Null(Args(P(Cmd(plain))));
        Assert.Equal("/quiet", Args(P(Cmd(plain), $"\"{plain}\" /quiet")));
        Assert.Null(Args(P(Cmd(plain), $"\"{dir}\\gone.exe\" /quiet")));
        var msi = P(new("msiexec.exe", "/X{1}", true, true));
        Assert.Equal("/X{1} /qn /norestart", Args(msi, admin: true));
        Assert.Equal("/X{1} /passive /norestart", Args(msi));
        Directory.Delete(dir, true);
    }

    [Fact]
    public void ProcessTreeSeesGrandchildren()
    {
        // The first cmd ends at once, like uninstallers that continue from a temp copy.
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c start /b ping -n 4 127.0.0.1")
            { CreateNoWindow = true, UseShellExecute = false })!;
        var tree = new ProcessTree(p);
        Assert.True(tree.IsAlive());
        Assert.True(p.WaitForExit(2500));
        Assert.True(tree.IsAlive());
        Assert.True(SpinWait.SpinUntil(() => !tree.IsAlive(), 10000));
    }

    [Fact]
    public void ProtectsImportantFolders()
    {
        foreach (var r in KnownLocations.Roots) Assert.True(KnownLocations.IsProtected(r.Path), r.Path);
        foreach (var p in new[]
                 {
                     null, "", "relative", @"C:\", @"C:\Windows\System32", @"C:\Users", KnownLocations.UserProfile,
                     KnownLocations.LocalAppData + @"\Microsoft", KnownLocations.LocalAppData + @"\Foo\..",
                     @"C:\Program Files\Common Files", @"C:\Program Files\VstPlugins", @"\\server\share\x", Path.GetTempPath(),
                 })
            Assert.True(KnownLocations.IsProtected(p), p);
        Assert.False(KnownLocations.IsProtected(KnownLocations.LocalAppData + @"\SomeApp"));
        Assert.False(KnownLocations.IsProtected(@"D:\Games\Foo"));
    }

    [Theory]
    [InlineData(@"Software", true)]
    [InlineData(@"Software\", true)]
    [InlineData(@"Software\Microsoft", true)]
    [InlineData(@"Software\WOW6432Node\Microsoft", true)]
    [InlineData(@"Software\Microsoft\Windows\CurrentVersion\Run", true)]
    [InlineData(@"Software\Microsoft\Windows\CurrentVersion\Uninstall", true)]
    [InlineData(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\", true)]
    [InlineData(@"Software\Classes\CLSID", true)]
    [InlineData(@"Software\Classes\Directory\shell", true)]
    [InlineData(@"SYSTEM\CurrentControlSet\Services", true)]
    [InlineData(@"SYSTEM\CurrentControlSet\Control\X", true)]
    [InlineData(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\Foo", false)]
    [InlineData(@"Software\Classes\CLSID\{1}", false)]
    [InlineData(@"Software\Vendor\Product", false)]
    public void ProtectsRegistryKeys(string path, bool expected) => Assert.Equal(expected, Remover.IsProtectedKey(path));

    [Fact]
    public void ExclusionPatterns()
    {
        Assert.True(AppSettings.Matches("steam", @"C:\X\Steam", "Steam Client"));
        Assert.False(AppSettings.Matches("steam", @"C:\X\SteamTools", null));
        Assert.True(AppSettings.Matches("GPSoftware", @"C:\X\GPSoftware\Directory Opus", "Directory Opus", "GPSoftware"));
        Assert.True(AppSettings.Matches("Discord", null, "Something", "Discord Inc."));
        Assert.False(AppSettings.Matches("Steam", @"C:\X\Steam\steamapps\common\Game", "Game", "Studio"));
        Assert.True(AppSettings.Matches("Steam*", @"C:\X\SteamTools", null));
        Assert.True(AppSettings.Matches(@"C:\X", @"C:\X\Foo", null));
        Assert.False(AppSettings.Matches(@"C:\X", @"C:\XY", null));
        Assert.True(new AppSettings { Exclusions = { @"C:\X\Foo\Bar" } }.ContainsExcludedPath(@"C:\X\Foo"));
    }

    [Theory]
    [InlineData("NVIDIA Graphics Driver 581.80", "NVIDIA Corporation", true)]
    [InlineData("AMD Software", "Advanced Micro Devices, Inc.", true)]
    [InlineData("Intel(R) Graphics Driver", "Intel Corporation", true)]
    [InlineData("IntelliCAD", "ITC", false)]
    [InlineData("IntelliJ IDEA", "JetBrains s.r.o.", false)]
    [InlineData("Microsoft Edge", "Microsoft Corporation", true)]
    [InlineData("Microsoft Edge WebView2 Runtime", "Microsoft Corporation", true)]
    [InlineData("Microsoft Visual C++ 2022 X64 Minimum Runtime - 14.44.35211", "Microsoft Corporation", true)]
    [InlineData("Microsoft Visual Studio Code (User)", "Microsoft Corporation", false)]
    [InlineData("Microsoft DirectX Runtime", "Microsoft Corporation", true)]
    [InlineData("Microsoft .NET Runtime - 8.0.34 (x64)", "Microsoft Corporation", true)]
    [InlineData("Microsoft Windows Desktop Runtime - 8.0.34 (x64)", "Microsoft Corporation", true)]
    [InlineData("Microsoft ASP.NET Core 8.0.34 - Shared Framework (x64)", "Microsoft Corporation", true)]
    [InlineData("Microsoft OneDrive", "Microsoft Corporation", false)]
    [InlineData("Steam", "Valve Corporation", false)]
    [InlineData("Discord", "Discord Inc.", false)]
    [InlineData("Python 3.13.17 (64-bit)", "Python Software Foundation", false)]
    public void DefaultExclusionsAreNotTooBroad(string name, string publisher, bool hidden) =>
        Assert.Equal(hidden, new AppSettings().IsExcluded(@"D:\Games\" + name, name, publisher));

    [Fact]
    public void OldBackupsAreDeletedByNameAndNothingElse()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var reg = Path.Combine(dir, "registry");
        string[] old = { "AppSweep-20260101-120000.zip", "AppSweep-20260101-120000.zip.partial" };
        string[] kept = { "AppSweep-20260225-120000.zip", "AppSweep-20260101-120000 copy.zip", "AppSweep-notes.zip", "my-20260101-120000.zip" };
        foreach (var f in old.Concat(kept)) File.WriteAllText(Path.Combine(dir, f), "x");
        foreach (var d in new[] { "20260101-120000", "20260225-120000", "mine" }) Directory.CreateDirectory(Path.Combine(reg, d));
        File.WriteAllText(Path.Combine(reg, "20260101-120000", "001.reg"), "x");

        Assert.Equal(3, BackupCleanup.DeleteOld(dir, reg, 30, new DateTime(2026, 3, 1)));

        Assert.Equal(kept.Order(), Directory.GetFiles(dir).Select(f => Path.GetFileName(f)!).Order());
        Assert.Equal(new[] { "20260225-120000", "mine" }, Directory.GetDirectories(reg).Select(d => Path.GetFileName(d)!).Order());
        Assert.True(new AppSettings().DeleteOldBackups);
        Assert.Equal(30, new AppSettings().BackupDays);
        Directory.Delete(dir, true);
    }

    [Fact]
    public void NestedFoldersAreCountedOnce() => Assert.Equal(118, PathUtil.TotalSize(new (string?, long?)[]
    {
        (@"C:\V\P", 100), (@"C:\v", 105), (@"C:\V", null), (@"C:\V2", 10), (@"D:\X", null), (@"D:\X\Y", 1), (null, 2),
    }));

    [Fact]
    public void ClosesOnlyProcessesInsideTheFolders()
    {
        var dir = Directory.CreateTempSubdirectory("appsweep-run").FullName;
        System.Diagnostics.Process Start(string sub)
        {
            var exe = Path.Combine(Directory.CreateDirectory(Path.Combine(dir, sub)).FullName, "zqxping.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), exe);
            return System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "-n 60 127.0.0.1") { CreateNoWindow = true })!;
        }
        using var inside = Start("a");
        using var outside = Start("ab");
        try
        {
            Assert.Empty(ProcessCloser.Close(new[] { Path.Combine(dir, "a") }, default));
            Assert.True(inside.WaitForExit(2000));
            Assert.False(outside.HasExited);
        }
        finally
        {
            if (!inside.HasExited) inside.Kill();
            outside.Kill();
            outside.WaitForExit();
        }
        Directory.Delete(dir, true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BlockingProgramIsClosedUnlessItIsPartOfWindows(bool own)
    {
        var dir = Directory.CreateTempSubdirectory("appsweep-lock").FullName;
        var target = Directory.CreateDirectory(Path.Combine(dir, "target")).FullName;
        string Tool(string name)
        {
            var system = Path.Combine(Environment.SystemDirectory, name);
            if (!own) return system;
            var copy = Path.Combine(dir, "zqx" + name);
            File.Copy(system, copy);
            return copy;
        }
        var ping = Tool("ping.exe");
        using var cmd = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Tool("cmd.exe"),
            $"/c \"\"{ping}\" -n 60 127.0.0.1 > \"{target}\\log.txt\"\"") { CreateNoWindow = true })!;
        try
        {
            Thread.Sleep(1000);
            Assert.False(cmd.HasExited);
            var item = new LeftoverItem { Kind = LeftoverKind.Folder, Path = target, Reason = "" };
            Assert.False(new Remover(false).Remove(item));
            Assert.Equal(own, new Remover(false, closeBlockers: true).Remove(item));
            Assert.Equal(own, !Directory.Exists(target));
            if (!own) Assert.StartsWith("In use by", item.Result);
        }
        finally
        {
            if (!cmd.HasExited) cmd.Kill(entireProcessTree: true);
            cmd.WaitForExit();
        }
    }

    [Fact]
    public void ProfileFoldersAreHandledWithCare()
    {
        string P(string name) => Path.Combine(KnownLocations.UserProfile, name);
        foreach (var n in new[] { ".ssh", ".config", "Documents", "Saved Games", "OneDrive - Work", "AppData" }) Assert.True(KnownLocations.IsProtected(P(n)), n);
        Assert.False(KnownLocations.IsProtected(P(".mitmproxy")));
        Assert.False(KnownLocations.IsPersonal(P(".mitmproxy")));
        Assert.True(KnownLocations.IsPersonal(P("Project Backups")));
        Assert.True(KnownLocations.IsPersonal(P(@"Project Backups\App")));
        Assert.False(KnownLocations.IsPersonal(P(@"AppData\Local\App")));
        Assert.False(KnownLocations.IsPersonal(@"D:\App"));
        Assert.True(AppSettings.Matches("Cursor", P(".cursor"), ".cursor"));
        Assert.False(AppSettings.Matches("Cursor", P(".cursors"), ".cursors"));
    }

    [Fact]
    public void DataStaysNextToProgramUnlessReadOnly()
    {
        var program = Directory.CreateTempSubdirectory().FullName;
        var other = Directory.CreateTempSubdirectory().FullName;
        const string readOnly = @"C:\Windows\System32\config";
        Assert.Equal(program, AppPaths.Choose(program, null));
        Assert.Equal(other, AppPaths.Choose(program, other));
        File.WriteAllText(Path.Combine(program, "settings.json"), "{}");
        Assert.Equal(program, AppPaths.Choose(program, other));
        Assert.Single(Directory.GetFileSystemEntries(program));
        if (Environment.IsPrivilegedProcess) return;
        Assert.Null(AppPaths.Choose(readOnly, null));
        Assert.Null(AppPaths.Choose(readOnly, @"C:\no such folder"));
        Assert.Equal(other, AppPaths.Choose(readOnly, other));
    }

    [Fact]
    public void MigrationMovesOldFilesAndKeepsUnknownOnes()
    {
        var from = Directory.CreateTempSubdirectory().FullName;
        var to = Directory.CreateTempSubdirectory().FullName;
        Directory.CreateDirectory(Path.Combine(from, "RegistryBackups", "1"));
        File.WriteAllText(Path.Combine(from, "settings.json"), "old");
        File.WriteAllText(Path.Combine(from, "RegistryBackups", "1", "001.reg"), "r");
        File.WriteAllText(Path.Combine(from, "mine.txt"), "m");
        AppPaths.Migrate(from, to);
        Assert.Equal("old", File.ReadAllText(Path.Combine(to, "settings.json")));
        Assert.True(File.Exists(Path.Combine(to, "backups", "registry", "1", "001.reg")));
        Assert.Equal(new[] { Path.Combine(from, "mine.txt") }, Directory.GetFileSystemEntries(from));

        File.Delete(Path.Combine(from, "mine.txt"));
        File.WriteAllText(Path.Combine(from, "settings.json"), "older");
        AppPaths.Migrate(from, to);
        Assert.Equal("old", File.ReadAllText(Path.Combine(to, "settings.json")));
        Assert.True(File.Exists(Path.Combine(from, "settings.json")));
        File.Delete(Path.Combine(from, "settings.json"));
        AppPaths.Migrate(from, to);
        Assert.False(Directory.Exists(from));
    }

    [Fact]
    public void SettingsRoundTripAndSurviveDamage()
    {
        var file = Path.Combine(Directory.CreateTempSubdirectory().FullName, "s.json");
        var s = AppSettings.Load(file);
        s.Exclusions = new() { "Only" };
        s.HiddenLocations = new() { LocationKind.ProgramData };
        s.Save();
        var back = AppSettings.Load(file);
        Assert.Equal(new[] { "Only" }, back.Exclusions);
        Assert.Contains(LocationKind.ProgramData, back.HiddenLocations);
        File.WriteAllText(file, "{ nope");
        Assert.NotEmpty(AppSettings.Load(file).Exclusions);
        Assert.True(File.Exists(file + ".broken"));
    }
}

/// <summary>Creates a fake program in the real HKCU and AppData, removes it and checks what is left.</summary>
public sealed class RemovalTests : IDisposable
{
    private const string Name = "Zqxsweeptest";
    private const string Uninstall = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\";
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly string _local = Path.Combine(KnownLocations.LocalAppData, "Programs", Name);
    private readonly string _data = Path.Combine(KnownLocations.LocalAppData, Name);
    private readonly string _dotted = Path.Combine(KnownLocations.UserProfile, "." + Name);
    private readonly string _personal = Path.Combine(KnownLocations.UserProfile, Name);
    private readonly string _vendor = Path.Combine(KnownLocations.LocalAppData, "Zqxvendor");
    private readonly string _backup = Directory.CreateTempSubdirectory("appsweep-backup").FullName;
    private readonly AppSettings _settings = new() { Exclusions = new() };

    public RemovalTests()
    {
        Cleanup();
        foreach (var d in new[] { _local, _data, Path.Combine(_vendor, Name) })
        {
            Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, "file.txt"), "x");
        }
        File.WriteAllText(Path.Combine(_local, Name + ".exe"), "");
        File.SetAttributes(Path.Combine(_data, "file.txt"), FileAttributes.ReadOnly);
        using var u = Registry.CurrentUser.CreateSubKey(Uninstall + Name);
        u.SetValue("DisplayName", Name + " 1.2.3");
        u.SetValue("Publisher", "Zqxvendor LLC");
        u.SetValue("InstallLocation", _local);
        u.SetValue("UninstallString", $"\"{_local}\\missing.exe\"");
        using var s = Registry.CurrentUser.CreateSubKey(@"Software\Zqxvendor\" + Name);
        s.SetValue("a", "b");
        using var c = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{Name}.doc\shell\open\command");
        c.SetValue("", $"\"{_local}\\{Name}.exe\" \"%1\"");
        using var r = Registry.CurrentUser.CreateSubKey(Run);
        r.SetValue(Name, $"\"{_local}\\{Name}.exe\" --tray");
    }

    private void Cleanup()
    {
        foreach (var d in new[] { _local, _data, _vendor, _dotted, _personal })
            if (Directory.Exists(d))
            {
                foreach (var f in Directory.GetFiles(d, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(d, true);
            }
        foreach (var k in new[] { Uninstall + Name, Uninstall + Name + "2", @"Software\Zqxvendor", $@"Software\Classes\{Name}.doc" })
            Registry.CurrentUser.DeleteSubKeyTree(k, false);
        using var r = Registry.CurrentUser.CreateSubKey(Run);
        r.DeleteValue(Name, false);
    }

    public void Dispose()
    {
        Cleanup();
        Directory.Delete(_backup, true);
    }

    private static RegistryProgram Target() => RegistryScanner.ReadPrograms().Single(p => p.KeyPath == Uninstall + Name);

    private static RemovalRequest Request(RegistryProgram p) => new(Name, p, Array.Empty<string>(), p.Uninstall, true);

    [Fact]
    public void ScanMarksBrokenProgramAndItsData()
    {
        var rows = AppScanner.Scan(_settings);
        Assert.Equal(EntryStatus.BrokenUninstaller, rows.Single(e => e.Path == _local).Status);
        Assert.Equal(Name + " 1.2.3", rows.Single(e => e.Path == _data).MatchedTo);
    }

    [Fact]
    public void RemovesEverythingWithBackup()
    {
        var report = LeftoverFinder.Find(Request(Target()), _settings, default);
        var picked = report.Items.Where(i => i.IsChecked).ToList();
        // Nothing outside the fake program may ever be selected.
        Assert.All(picked, i => Assert.Contains("zqx", i.Display, StringComparison.OrdinalIgnoreCase));

        var remover = new Remover(useRecycleBin: false, _backup);
        foreach (var i in picked) Assert.True(remover.Remove(i), i.Display + ": " + i.Result);

        Assert.False(Directory.Exists(_local));
        Assert.False(Directory.Exists(_data));
        Assert.False(Directory.Exists(_vendor));
        Assert.False(RegistryScanner.Exists(RegistryHive.CurrentUser, Uninstall + Name));
        Assert.False(RegistryScanner.Exists(RegistryHive.CurrentUser, @"Software\Zqxvendor"));
        Assert.False(RegistryScanner.Exists(RegistryHive.CurrentUser, $@"Software\Classes\{Name}.doc"));
        using (var r = Registry.CurrentUser.OpenSubKey(Run)) Assert.Null(r!.GetValue(Name));
        Assert.NotEmpty(Directory.GetFiles(remover.BackupPath!, "*.reg"));
    }

    [Fact]
    public void SharedVendorAndSiblingProgramAreKept()
    {
        using (var k = Registry.CurrentUser.CreateSubKey(Uninstall + Name + "2"))
        {
            k.SetValue("DisplayName", "Other thing");
            k.SetValue("Publisher", "Zqxvendor");
            k.SetValue("InstallLocation", _data);
        }
        var items = LeftoverFinder.Find(Request(Target()), _settings, default).Items;
        Assert.DoesNotContain(items, i => i.Path == _vendor || i.Path == @"Software\Zqxvendor");
        Assert.False(items.Single(i => i.Path == _data).IsChecked);
    }

    [Fact]
    public void NothingIsPreselectedWhileStillInstalled()
    {
        File.WriteAllText(Path.Combine(_local, "missing.exe"), "");
        var report = LeftoverFinder.Find(Request(Target()), _settings, default);
        Assert.True(report.StillRegistered);
        Assert.DoesNotContain(report.Items, i => i.IsChecked);
    }

    [Fact]
    public void DataFolderDoesNotTakeUnregisteredProgramWithIt()
    {
        Registry.CurrentUser.DeleteSubKeyTree(Uninstall + Name);
        var items = LeftoverFinder.Find(new(Name, null, new[] { _data }, null, true), _settings, default).Items;
        Assert.True(items.Single(i => i.Path == _data).IsChecked);
        Assert.False(items.Single(i => i.Path == _local).IsChecked);
    }

    /// <summary>Moves the fake program to "Zqxvendor\\Zqxsweeptest", where nothing else is.</summary>
    private void InstallBelowVendor()
    {
        using var u = Registry.CurrentUser.CreateSubKey(Uninstall + Name);
        u.SetValue("InstallLocation", Path.Combine(_vendor, Name));
    }

    [Fact]
    public void VendorFolderWithOneProgramIsNotListedTwice()
    {
        InstallBelowVendor();
        var rows = AppScanner.Scan(_settings);
        Assert.Contains(rows, e => e.IsProgramRow && e.Path == Path.Combine(_vendor, Name));
        Assert.DoesNotContain(rows, e => e.Path == _vendor);

        var extra = Path.Combine(_vendor, "notes.txt");
        File.WriteAllText(extra, "x");
        File.SetAttributes(extra, FileAttributes.Hidden);
        Assert.Contains(AppScanner.Scan(_settings), e => e.Path == _vendor);
        Assert.Null(KnownLocations.WrapperOf(Path.Combine(_vendor, Name)));
    }

    [Fact]
    public void VendorFolderIsRemovedWithItsOnlyProgramAndCountedOnce()
    {
        InstallBelowVendor();
        var p = Target();
        // Both orders of the rows, and a vendor folder that the uninstaller has left empty.
        var program = Request(p);
        var folder = new RemovalRequest("v", null, new[] { _vendor }, null, false, p);
        foreach (var requests in new[] { new[] { program }, new[] { program, folder }, new[] { folder, program } })
        {
            var folders = LeftoverFinder.Find(requests, _settings, planned: true, null, default).Items
                .Where(i => i.Kind == LeftoverKind.Folder && i.IsChecked && PathUtil.IsInside(i.Path, _vendor)).ToList();
            Assert.Equal(_vendor, Assert.Single(folders).Path);
        }
        Directory.Delete(Path.Combine(_vendor, Name), true);
        Assert.Equal(_vendor, KnownLocations.WrapperOf(p.InstallDir));
    }

    [Fact]
    public void OwnersOfFoldersCanBeAddedToTheBatch()
    {
        File.WriteAllText(Path.Combine(_local, "missing.exe"), "");
        var p = Target();
        var data = new RemovalRequest("d", null, new[] { _data }, null, false, p, InUse: true);
        var store = new RemovalRequest("s", null, new[] { _vendor }, null, false, InUse: true);
        var requests = new[] { data, store };
        Assert.Equal(p.Id, Assert.Single(BatchRemoval.MissingOwners(requests, _settings)).Id);
        Assert.Equal(2, BatchRemoval.CountInUse(requests));

        var all = requests.Append(RemovalRequest.For(p)).ToList();
        Assert.Empty(BatchRemoval.MissingOwners(all, _settings));
        Assert.Equal(1, BatchRemoval.CountInUse(all));

        _settings.Exclusions.Add(Name + "*");
        Assert.Empty(BatchRemoval.MissingOwners(requests, _settings));
    }

    [Fact]
    public void ProfileLeftoversAreFoundButPersonalOnesAreNotSelected()
    {
        foreach (var d in new[] { _dotted, _personal }) Directory.CreateDirectory(d);
        var p = Target();
        var found = LeftoverFinder.Find(Request(p), _settings, default).Items;
        Assert.True(found.Single(i => i.Path == _dotted).IsChecked);
        Assert.False(found.Single(i => i.Path == _personal).IsChecked);
        // Checked by the user in the list.
        var chosen = new RemovalRequest("x", null, new[] { _personal }, null, false, p);
        Assert.True(LeftoverFinder.Find(chosen, _settings, default).Items.Single(i => i.Path == _personal).IsChecked);
        var rows = AppScanner.Scan(_settings);
        Assert.True(rows.Single(e => e.Path == _personal).MayBePersonal);
        Assert.False(rows.Single(e => e.Path == _dotted).MayBePersonal);
    }

    private List<LeftoverItem> PickedForTarget() =>
        LeftoverFinder.Find(Request(Target()), _settings, default).Items.Where(i => i.IsChecked).ToList();

    [Fact]
    public void ArchiveRestoresFilesAndRegistryExactly()
    {
        Directory.CreateDirectory(Path.Combine(_data, "empty"));
        var file = Path.Combine(_data, "sub дир [1]", "файл #1.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "content");
        var time = new DateTime(2020, 5, 6, 7, 8, 10);
        File.SetLastWriteTime(file, time);
        string run;
        using (var r = Registry.CurrentUser.OpenSubKey(Run)) run = (string)r!.GetValue(Name)!;

        var picked = PickedForTarget();
        var made = BackupArchive.Create(_backup, picked, new[] { Name }, null, default);
        Assert.Empty(made.Errors);
        Assert.Empty(Directory.GetFiles(_backup, "*.partial"));
        var remover = new Remover(false, _backup, backupRegistry: false);
        foreach (var i in picked) Assert.True(remover.Remove(i), i.Display + ": " + i.Result);
        Assert.Null(remover.BackupPath);

        // A neighbour value changed after the backup must survive the restore.
        const string other = Name + "-other";
        using (var r = Registry.CurrentUser.OpenSubKey(Run, true)) r!.SetValue(other, "new");
        try
        {
            var result = BackupArchive.Restore(made.File, false, null, default);
            Assert.Empty(result.Errors);
            Assert.True(result.RegistryRestored);
            Assert.Equal("content", File.ReadAllText(file));
            Assert.Equal(time, File.GetLastWriteTime(file));
            Assert.True(Directory.Exists(Path.Combine(_data, "empty")));
            Assert.True((File.GetAttributes(Path.Combine(_data, "file.txt")) & FileAttributes.ReadOnly) != 0);
            Assert.Equal(Name + " 1.2.3", Target().DisplayName);
            using var r = Registry.CurrentUser.OpenSubKey(Run);
            Assert.Equal(run, r!.GetValue(Name));
            Assert.Equal("new", r.GetValue(other));
        }
        finally { using var r = Registry.CurrentUser.OpenSubKey(Run, true); r!.DeleteValue(other, false); }

        File.WriteAllText(file, "newer");
        BackupArchive.Restore(made.File, false, null, default);
        Assert.Equal("newer", File.ReadAllText(file));
        BackupArchive.Restore(made.File, true, null, default);
        Assert.Equal("content", File.ReadAllText(file));
    }

    [Fact]
    public void LockedFileMarksItsFolderAsIncomplete()
    {
        using var locked = new FileStream(Path.Combine(_local, "file.txt"), FileMode.Open, FileAccess.Read, FileShare.None);
        var made = BackupArchive.Create(_backup, PickedForTarget(), Array.Empty<string>(), null, default);
        Assert.Contains(made.Incomplete, i => i.Path == _local);
        Assert.DoesNotContain(made.Incomplete, i => i.Path == _data);
    }

    [Fact]
    public void CancelledBackupLeavesNoFile()
    {
        var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => BackupArchive.Create(_backup, PickedForTarget(), Array.Empty<string>(), null, cts.Token));
        Assert.Empty(Directory.GetFiles(_backup));
    }

    [Theory]
    [InlineData("files/C/Users/x/a.txt", @"C:\Users\x\a.txt")]
    [InlineData("files/C/Users/../Windows/a.dll", null)]
    [InlineData("files/C/Windows/a.dll", null)]
    [InlineData("files/C/x/a.txt:stream", null)]
    [InlineData("files///server/share", null)]
    [InlineData("other/C/x", null)]
    public void RestoreAcceptsOnlySafePaths(string entry, string? expected) => Assert.Equal(expected, BackupArchive.TargetPath(entry));

    [Fact]
    public void BatchKeepsDataWhenUninstallWasCancelled()
    {
        File.WriteAllText(Path.Combine(_local, "missing.exe"), "");
        var orphan = Path.Combine(KnownLocations.LocalAppData, "Zqxvendor");
        var p = Target();
        var requests = new[] { Request(p), new RemovalRequest("d", null, new[] { _data }, null, false, p), new("o", null, new[] { orphan }, null, true) };
        var picked = BatchRemoval.Plan(requests, _settings, null, default).Items.Where(i => i.IsChecked).ToList();
        Assert.Equal(LeftoverKind.Program, picked[0].Kind);
        Assert.Contains(picked, i => i.Path == _local);
        var rest = picked.Skip(1).ToList();

        var kept = BatchRemoval.DropClaimed(rest, requests, new HashSet<string> { p.Id }, _settings, default);
        Assert.DoesNotContain(kept, i => i.Path == _local || i.Path == _data || i.Path == Uninstall + Name);
        Assert.Same(rest, BatchRemoval.DropClaimed(rest, requests, new HashSet<string>(), _settings, default));
    }

    [Fact]
    public void ExcludedFolderIsNeverOffered()
    {
        _settings.Exclusions.Add(_data);
        Assert.DoesNotContain(LeftoverFinder.Find(Request(Target()), _settings, default).Items, i => i.Path == _data);
    }

    [Fact]
    public void RecycleBinWorks()
    {
        var item = new LeftoverItem { Kind = LeftoverKind.Folder, Path = _data, Reason = "" };
        var ok = false;
        var t = new Thread(() => ok = new Remover(true, _backup).Remove(item));
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        Assert.True(ok, item.Result);
        Assert.False(Directory.Exists(_data));
    }

    /// <summary>Not an assertion about this machine; prints the real scan when APPSWEEP_DUMP is set.</summary>
    [Fact]
    public void DumpRealScan()
    {
        if (Environment.GetEnvironmentVariable("APPSWEEP_DUMP") is not { Length: > 0 } file) return;
        var w = System.Diagnostics.Stopwatch.StartNew();
        var rows = AppScanner.Scan(new AppSettings());
        File.WriteAllLines(file, rows.Select(e => $"{e.Status}\t{e.Location}\t{e.IsProgramRow}\t{e.IsComponent}\t{e.Name}\t{e.MatchedTo}\t{e.Path}\t{e.Program?.Uninstall}")
            .Prepend($"scan {w.ElapsedMilliseconds} ms"));
    }
}
