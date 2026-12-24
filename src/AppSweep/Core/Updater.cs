using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace AppSweep.Core;

/// <param name="Sha256">Hash published by GitHub, or null when the answer has none.</param>
public sealed record UpdateInfo(Version Version, string Text, string DownloadUrl, string? Sha256);

/// <summary>
/// Updates AppSweep from its GitHub releases. The new .exe is downloaded next to the running one and takes its name;
/// Windows allows renaming a running program, so no separate updater is needed. The old file is deleted at the next start.
/// </summary>
public static class Updater
{
    public const string Repository = "https://github.com/chirick86/AppSweep";
    private const string LatestRelease = "https://api.github.com/repos/chirick86/AppSweep/releases/latest";
    private const string AssetName = "AppSweep.exe", NewSuffix = ".new", OldSuffix = ".old";

    public static Version Current { get; } = Normalize(typeof(Updater).Assembly.GetName().Version!);

    /// <summary>The version as in the release tag: 27.01.05, not 27.1.5.</summary>
    public static string CurrentText { get; } =
        typeof(Updater).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? Current.ToString();

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var http = new HttpClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("AppSweep/" + Current); // GitHub refuses requests without it
        return http;
    }

    /// <summary>The latest release when it is newer than this program, otherwise null.</summary>
    public static async Task<UpdateInfo?> CheckAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var answer = await Http.GetAsync(LatestRelease, limit.Token);
        if (answer.StatusCode == HttpStatusCode.NotFound) return null; // no releases
        answer.EnsureSuccessStatusCode();
        return Parse(await answer.Content.ReadAsStringAsync(limit.Token), Current);
    }

    /// <summary>Reads GitHub's description of a release. Null when it is not newer or has no AppSweep.exe.</summary>
    public static UpdateInfo? Parse(string json, Version current)
    {
        using var doc = JsonDocument.Parse(json);
        var text = (Text(doc.RootElement, "tag_name") ?? "").TrimStart('v', 'V');
        if (!Version.TryParse(text, out var parsed) || Normalize(parsed) is var version && version <= Normalize(current)) return null;
        if (!doc.RootElement.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
        foreach (var asset in assets.EnumerateArray())
        {
            if (!AssetName.Equals(Text(asset, "name"), StringComparison.OrdinalIgnoreCase)) continue;
            if (Text(asset, "browser_download_url") is not { } url) return null;
            const string prefix = "sha256:";
            var digest = Text(asset, "digest");
            return new(version, text, url, digest?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true ? digest[prefix.Length..] : null);
        }
        return null;
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>26.12.24 and 26.12.24.0 are the same version, but Version does not think so.</summary>
    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));

    /// <summary>Downloads the update, checks it and puts it in place of <paramref name="exe"/>. That file is unchanged after an error.</summary>
    public static async Task InstallAsync(UpdateInfo update, string exe, IProgress<double>? progress = null)
    {
        var fresh = exe + NewSuffix;
        try
        {
            await DownloadAsync(update.DownloadUrl, fresh, progress);
            await Task.Run(() => Verify(update, fresh));
            Replace(exe, fresh);
        }
        catch
        {
            TryDelete(fresh);
            throw;
        }
    }

    private static async Task DownloadAsync(string url, string target, IProgress<double>? progress)
    {
        using var answer = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        answer.EnsureSuccessStatusCode();
        var total = answer.Content.Headers.ContentLength;
        await using var source = await answer.Content.ReadAsStreamAsync();
        await using var file = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
        var buffer = new byte[81920];
        long done = 0;
        while (true)
        {
            // The client's own time limit ends with the headers.
            using var stalled = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            int read = await source.ReadAsync(buffer, stalled.Token);
            if (read == 0) break;
            await file.WriteAsync(buffer.AsMemory(0, read));
            done += read;
            if (total > 0) progress?.Report((double)done / total.Value);
        }
    }

    private static void Verify(UpdateInfo update, string file)
    {
        if (update.Sha256 is not null)
        {
            using var stream = File.OpenRead(file);
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(update.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The downloaded file is damaged.");
        }
        var info = FileVersionInfo.GetVersionInfo(file);
        if (new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart) != update.Version)
            throw new InvalidDataException($"The downloaded file is not AppSweep {update.Text}.");
    }

    /// <summary>Swaps the files; the old one stays as .old because it may still be running.</summary>
    public static void Replace(string exe, string fresh)
    {
        var old = exe + OldSuffix;
        File.Delete(old);
        File.Move(exe, old);
        try { File.Move(fresh, exe); }
        catch
        {
            File.Move(old, exe);
            throw;
        }
    }

    /// <summary>Deletes what an update has left. The previous version may need a moment to close.</summary>
    public static async Task CleanUpAsync(string exe)
    {
        for (int i = 0; i < 20 && !(TryDelete(exe + OldSuffix) & TryDelete(exe + NewSuffix)); i++) await Task.Delay(500);
    }

    private static bool TryDelete(string file)
    {
        try { File.Delete(file); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
