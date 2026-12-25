using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using CurrencyWars.Core;

namespace CurrencyWars.Tests;

public class GitHubUpdatesTests
{
    private const string AssetUrl = "https://github.com/winterinabluu/HSR_BetterCurrencyWars/releases/download/v1.0.0/BetterCurrencyWars-v1.0.0-win-x64.zip";

    [Fact]
    public async Task CheckUsesOnlyNewerStableReleaseWithExpectedAsset()
    {
        using var client = new HttpClient(new ResponseHandler(() => new StringContent(Release(AssetUrl))));
        var updates = new GitHubUpdates(client);
        var update = await updates.CheckAsync(new Version(0, 9, 0, 0), CancellationToken.None);
        Assert.NotNull(update);
        Assert.Equal(new Version(1, 0, 0), update.Version);
        Assert.Equal(AssetUrl, update.Download.AbsoluteUri);
        Assert.Null(await updates.CheckAsync(new Version(1, 0, 0, 0), CancellationToken.None));
    }

    [Theory]
    [InlineData("https://example.com/BetterCurrencyWars-v1.0.0-win-x64.zip", "sha256:")]
    [InlineData(AssetUrl, "")]
    public async Task CheckRejectsWrongOriginOrMissingDigest(string url, string prefix)
    {
        using var client = new HttpClient(new ResponseHandler(() => new StringContent(Release(url, prefix))));
        var updates = new GitHubUpdates(client);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            updates.CheckAsync(new Version(0, 9, 0), CancellationToken.None));
    }

    [Fact]
    public async Task InstallSelectsNewVersionWithoutOverwritingPriorVersion()
    {
        using var directory = new TemporaryDirectory();
        var old = Path.Combine(directory.Path, "previous");
        Directory.CreateDirectory(old);
        await File.WriteAllTextAsync(Path.Combine(old, "keep.txt"), "old");
        byte[] bytes = Package();
        using var client = new HttpClient(new ResponseHandler(() => new ByteArrayContent(bytes)));
        var updates = new GitHubUpdates(client);
        string exe = await updates.InstallAsync(Metadata(bytes), directory.Path, CancellationToken.None);

        Assert.True(File.Exists(exe));
        Assert.Null(GitHubUpdates.NewerExecutable(directory.Path, new Version(0, 9, 0)));
        GitHubUpdates.SelectVersion(directory.Path, exe);
        Assert.Equal(exe, GitHubUpdates.NewerExecutable(directory.Path, new Version(0, 9, 0)));
        Assert.Null(GitHubUpdates.NewerExecutable(directory.Path, new Version(1, 0, 0, 0)));
        Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(old, "keep.txt")));
    }

    [Theory]
    [InlineData("digest")]
    [InlineData("traversal")]
    [InlineData("wrong-version")]
    public async Task FailedInstallLeavesPreviousSelectionUntouched(string failure)
    {
        using var directory = new TemporaryDirectory();
        string pointer = Path.Combine(directory.Path, "current.txt");
        await File.WriteAllTextAsync(pointer, "previous");
        byte[] bytes = Package(failure == "traversal" ? "../escaped.exe" : null);
        var metadata = Metadata(bytes);
        if (failure == "digest")
        {
            metadata = metadata with { Sha256 = new string('0', 64) };
        }
        if (failure == "wrong-version")
        {
            metadata = metadata with { Version = new Version(1, 0, 1) };
        }
        using var client = new HttpClient(new ResponseHandler(() => new ByteArrayContent(bytes)));
        var updates = new GitHubUpdates(client);
        var error = await Record.ExceptionAsync(() => updates.InstallAsync(metadata, directory.Path, CancellationToken.None));
        Assert.True(error is IOException or InvalidDataException, error?.ToString());
        Assert.Equal("previous", await File.ReadAllTextAsync(pointer));
        Assert.Empty(Directory.GetDirectories(directory.Path));
        Assert.False(File.Exists(Path.Combine(directory.Path, "escaped.exe")));
    }

    private static string Release(string url, string prefix = "sha256:") => JsonSerializer.Serialize(new
    {
        tag_name = "v1.0.0",
        draft = false,
        prerelease = false,
        assets = new[] { new
        {
            name = "BetterCurrencyWars-v1.0.0-win-x64.zip",
            browser_download_url = url,
            size = 12345,
            digest = prefix + new string('a', 64)
        } }
    });

    private static GitHubUpdate Metadata(byte[] bytes) =>
        new(new Version(1, 0, 0), new Uri(AssetUrl), bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));

    private static byte[] Package(string? extra = null)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            archive.CreateEntryFromFile(typeof(GitHubUpdates).Assembly.Location, "CurrencyWars.App.dll");
            foreach (var name in new[]
            {
                "CurrencyWars.App.exe", "CurrencyWars.App.deps.json", "CurrencyWars.App.runtimeconfig.json",
                "CurrencyWars.Core.dll", "Microsoft.Windows.SDK.NET.dll", "WinRT.Runtime.dll",
                "Maa/live_smoke.py", "Maa/page_reader.py", "Maa/probe.py", "Maa/requirements.txt",
                "Profiles/opening.zh-CN.json", "Profiles/terms.zh-CN.json"
            })
            {
                archive.CreateEntry(name);
            }
            if (extra is not null)
            {
                archive.CreateEntry(extra);
            }
        }
        return stream.ToArray();
    }

    private sealed class ResponseHandler(Func<HttpContent> payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = payload() });
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("CurrencyWars-update-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
