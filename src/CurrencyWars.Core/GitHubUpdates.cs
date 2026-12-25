using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace CurrencyWars.Core;

public sealed record GitHubUpdate(Version Version, Uri Download, long Size, string Sha256);

public sealed class GitHubUpdates(HttpClient client)
{
    private const string Repository = "winterinabluu/HSR_BetterCurrencyWars";
    private const long MaxDownload = 100L * 1024 * 1024;
    private const long MaxExpanded = 256L * 1024 * 1024;
    private const string ExecutableName = "CurrencyWars.App.exe";
    private const string AssemblyFile = "CurrencyWars.App.dll";
    private const string CurrentFile = "current.txt";

    private static readonly string[] RequiredFiles =
    [
        ExecutableName, AssemblyFile, "CurrencyWars.App.deps.json", "CurrencyWars.App.runtimeconfig.json",
        "CurrencyWars.Core.dll", "Microsoft.Windows.SDK.NET.dll", "WinRT.Runtime.dll",
        "Maa/live_smoke.py", "Maa/page_reader.py", "Maa/probe.py", "Maa/requirements.txt",
        "Profiles/opening.zh-CN.json", "Profiles/terms.zh-CN.json"
    ];

    public async Task<GitHubUpdate?> CheckAsync(Version installed, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(
            $"https://api.github.com/repos/{Repository}/releases/latest", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        response.EnsureSuccessStatusCode();
        using var release = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        var root = release.RootElement;
        string? tag = root.GetProperty("tag_name").GetString();
        if (tag is null || !tag.StartsWith('v') || !Version.TryParse(tag[1..], out Version? version)
            || version.Build < 0 || version.Revision != -1 || tag != $"v{version}")
        {
            throw new InvalidDataException("最新 Release 的版本号不符合 v主版本.次版本.修订号 格式。");
        }
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean()
            || version <= ProductVersion(installed))
        {
            return null;
        }

        string name = $"BetterCurrencyWars-{tag}-win-x64.zip";
        var download = new Uri($"https://github.com/{Repository}/releases/download/{tag}/{name}");
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != name)
            {
                continue;
            }
            if (asset.GetProperty("browser_download_url").GetString() == download.AbsoluteUri
                && asset.GetProperty("size").TryGetInt64(out long size)
                && size is > 0 and <= MaxDownload
                && asset.TryGetProperty("digest", out var digestValue)
                && digestValue.GetString() is { Length: 71 } digest
                && digest.StartsWith("sha256:", StringComparison.Ordinal)
                && digest[7..].All(Uri.IsHexDigit))
            {
                return new(version, download, size, digest[7..]);
            }
            break;
        }
        throw new InvalidDataException($"发现 {tag}，但没有可校验的 Windows x64 更新包。");
    }

    public async Task<string> InstallAsync(GitHubUpdate update, string versions, CancellationToken cancellationToken)
    {
        versions = Path.GetFullPath(versions);
        Directory.CreateDirectory(versions);
        string token = Guid.NewGuid().ToString("N");
        string staging = Path.Combine(versions, $".download-{token}");
        string package = Path.Combine(staging, "update.zip");
        string contents = Path.Combine(staging, "contents");
        Directory.CreateDirectory(contents);
        try
        {
            await DownloadAsync(update, package, cancellationToken);
            using (var archive = ZipFile.OpenRead(package))
            {
                if (archive.Entries.Count > 500 || archive.Entries.Sum(entry => entry.Length) > MaxExpanded)
                {
                    throw new InvalidDataException("更新包解压后超出大小限制。");
                }
                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (entry.FullName.Contains(':') || entry.FullName.Contains('\\'))
                    {
                        throw new InvalidDataException("更新包含不受支持的文件路径。");
                    }
                }
                archive.ExtractToDirectory(contents);
            }
            if (RequiredFiles.Any(path => !File.Exists(Path.Combine(contents, path)))
                || ReadVersion(contents) != update.Version)
            {
                throw new InvalidDataException("更新包缺少运行文件或程序版本不匹配。");
            }
            cancellationToken.ThrowIfCancellationRequested();
            string installed = Path.Combine(versions, $"{update.Version}-{token}");
            Directory.Move(contents, installed);
            return Path.Combine(installed, ExecutableName);
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
    }

    public static string? NewerExecutable(string versions, Version installed)
    {
        string pointer = Path.Combine(versions, CurrentFile);
        if (!File.Exists(pointer))
        {
            return null;
        }
        string name = File.ReadAllText(pointer).Trim();
        if (name.Length is 0 or > 80 || name == "." || name == ".."
            || name.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '-')))
        {
            return null;
        }
        string folder = Path.Combine(versions, name);
        string exe = Path.Combine(folder, ExecutableName);
        return File.Exists(exe) && ReadVersion(folder) > ProductVersion(installed) ? exe : null;
    }

    public static void SelectVersion(string versions, string executable)
    {
        var installed = Directory.GetParent(executable) ?? throw new InvalidDataException("找不到已安装的版本。");
        using var selectionLock = new FileStream(Path.Combine(versions, "current.lock"),
            FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        if (ReadVersion(installed.FullName) is not { } version || NewerExecutable(versions, version) is not null)
        {
            throw new InvalidDataException("本机已选用更新版本，请重新打开程序。");
        }
        string staging = Path.Combine(versions, $".current-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(staging, installed.Name);
            File.Move(staging, Path.Combine(versions, CurrentFile), overwrite: true);
        }
        finally
        {
            File.Delete(staging);
        }
    }

    private async Task DownloadAsync(GitHubUpdate update, string package, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(update.Download, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var file = File.Create(package);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        long total = 0;
        int count;
        while ((count = await source.ReadAsync(buffer, cancellationToken)) != 0)
        {
            total += count;
            if (total > update.Size)
            {
                throw new InvalidDataException("下载文件大于 GitHub 记录的长度。");
            }
            hash.AppendData(buffer, 0, count);
            await file.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
        }
        if (total != update.Size || !Convert.ToHexString(hash.GetHashAndReset())
            .Equals(update.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("更新包的长度或 SHA-256 校验不一致。");
        }
    }

    private static Version ProductVersion(Version version) =>
        new(version.Major, version.Minor, Math.Max(0, version.Build));

    private static Version? ReadVersion(string folder) =>
        AssemblyName.GetAssemblyName(Path.Combine(folder, AssemblyFile)).Version is { } version ? ProductVersion(version) : null;
}
