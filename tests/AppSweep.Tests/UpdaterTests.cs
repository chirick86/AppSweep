using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using AppSweep.Core;
using Xunit;

namespace AppSweep.Tests;

public sealed class UpdaterTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("AppSweepUpdate").FullName;
    private string Exe => Path.Combine(_dir, "AppSweep.exe");

    public void Dispose() => Directory.Delete(_dir, true);

    private static string Release(string tag, string asset = "AppSweep.exe") =>
        $$"""{"tag_name":"{{tag}}","assets":[{"name":"notes.txt","browser_download_url":"https://x/n"},{"name":"{{asset}}","browser_download_url":"https://x/a","digest":"sha256:AB12"}]}""";

    [Theory]
    [InlineData("v26.12.25", true)]
    [InlineData("v26.12.24.1", true)]
    [InlineData("v27.01.05", true)]
    [InlineData("v26.12.24", false)]
    [InlineData("v26.12.23.4", false)]
    [InlineData("nightly", false)]
    public void OnlyNewerReleasesAreOffered(string tag, bool offered) =>
        Assert.Equal(offered, Updater.Parse(Release(tag), new Version(26, 12, 24, 0)) is not null);

    [Fact]
    public void ReleaseIsReadCompletely()
    {
        Assert.Equal(new UpdateInfo(new Version(27, 1, 5, 0), "27.01.05", "https://x/a", "AB12"), Updater.Parse(Release("v27.01.05"), new Version(1, 0)));
        Assert.Null(Updater.Parse(Release("v27.01.05", "Other.exe"), new Version(1, 0)));
        Assert.Null(Updater.Parse("""{"message":"Not Found"}""", new Version(1, 0)));
    }

    [Fact]
    public async Task InstallReplacesTheProgram()
    {
        File.WriteAllText(Exe, "old");
        var payload = File.ReadAllBytes(typeof(Updater).Assembly.Location); // any file with version information
        await Updater.InstallAsync(new(Updater.Current, "test", Serve(payload), Convert.ToHexString(SHA256.HashData(payload))), Exe);
        Assert.Equal(payload, File.ReadAllBytes(Exe));
        Assert.Equal("old", File.ReadAllText(Exe + ".old"));
        await Updater.CleanUpAsync(Exe);
        Assert.Equal(new[] { Exe }, Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task DamagedOrWrongDownloadChangesNothing()
    {
        File.WriteAllText(Exe, "old");
        var payload = File.ReadAllBytes(typeof(Updater).Assembly.Location);
        await Assert.ThrowsAsync<InvalidDataException>(() => Updater.InstallAsync(new(Updater.Current, "test", Serve(payload), new string('0', 64)), Exe));
        await Assert.ThrowsAsync<InvalidDataException>(() => Updater.InstallAsync(new(new Version(99, 1, 1, 0), "99.1.1", Serve(payload), null), Exe));
        Assert.Equal("old", File.ReadAllText(Exe));
        Assert.Equal(new[] { Exe }, Directory.GetFiles(_dir));
    }

    [Fact]
    public void FailedSwapBringsTheProgramBack()
    {
        File.WriteAllText(Exe, "old");
        Assert.Throws<FileNotFoundException>(() => Updater.Replace(Exe, Exe + ".new"));
        Assert.Equal("old", File.ReadAllText(Exe));
    }

    /// <summary>Answers one request on a free local port.</summary>
    private static string Serve(byte[] body)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _ = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            listener.Stop();
            var stream = client.GetStream();
            await stream.ReadAsync(new byte[8192]);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
            await stream.WriteAsync(body);
        });
        return $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
    }
}
