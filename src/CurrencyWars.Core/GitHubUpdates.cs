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
            if (UsableVersion(contents) != update.Version)
            {
                throw new InvalidDataException("更新包运行文件或随包说明不完整，或程序版本不匹配。");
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
        var selected = ReadSelection(versions);
        return selected is { } current && current.Version > ProductVersion(installed)
            ? Path.Combine(current.Folder, ExecutableName) : null;
    }

    private static (string Folder, Version Version)? ReadSelection(string versions)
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
        return UsableVersion(folder) is { } version ? (folder, version) : null;
    }

    public static async Task SelectVersionAsync(string versions, string executable, Func<Task> startAndWaitForWindow,
        CancellationToken cancellationToken, string? failedRedirect = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        versions = Path.TrimEndingDirectorySeparator(Path.GetFullPath(versions));
        var installed = Directory.GetParent(executable) ?? throw new InvalidDataException("找不到已安装的版本。");
        if (!string.Equals(installed.Parent?.FullName, versions, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetFileName(executable), ExecutableName, StringComparison.OrdinalIgnoreCase)
            || UsableVersion(installed.FullName) is not { } version)
        {
            throw new InvalidDataException("新版目录不完整，请重新下载更新。");
        }

        // Reserve the pointer before spawning a process. A competing updater must never launch a second window.
        using var selectionLock = LockSelection(versions);
        if (ReadSelection(versions) is { } current && (current.Version > version
            || (current.Version == version && !string.Equals(Path.Combine(current.Folder, ExecutableName),
                failedRedirect, StringComparison.OrdinalIgnoreCase))))
        {
            throw new InvalidOperationException("本机已选用此版本或更新版本，请重新打开程序。");
        }
        await startAndWaitForWindow();
        cancellationToken.ThrowIfCancellationRequested();
        if (UsableVersion(installed.FullName) != version)
        {
            throw new InvalidDataException("新版运行文件已变化，继续使用原版本。");
        }
        string staging = Path.Combine(versions, $".current-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(staging, installed.Name);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(staging, Path.Combine(versions, CurrentFile), overwrite: true);
        }
        finally
        {
            File.Delete(staging);
        }
    }

    private static FileStream LockSelection(string versions)
    {
        try
        {
            return new FileStream(Path.Combine(versions, "current.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
        {
            throw new InvalidOperationException("另一个窗口正在切换版本，请稍后重试。", error);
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

    private static Version? UsableVersion(string folder)
    {
        bool NonEmpty(string name) => new FileInfo(Path.Combine(folder, name)) is { Exists: true, Length: > 0 };
        try
        {
            if (!RequiredFiles.All(NonEmpty)
                || AssemblyName.GetAssemblyName(Path.Combine(folder, AssemblyFile)).Version is not { } assemblyVersion)
            {
                return null;
            }
            Version version = ProductVersion(assemblyVersion);
            if ((version >= new Version(0, 2, 2) && !NonEmpty("第三方组件.md"))
                || (version >= new Version(0, 3, 0) && !NonEmpty("Maa/ocr_worker.py")))
            {
                return null;
            }
            foreach (string name in RequiredFiles.Where(name => name.EndsWith(".json", StringComparison.Ordinal)))
            {
                using var stream = File.OpenRead(Path.Combine(folder, name));
                using var json = JsonDocument.Parse(stream);
                if (json.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }
            }
            return version;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException or JsonException)
        {
            // An incomplete selected folder must not prevent repairing it from an older entry point.
            return null;
        }
    }
}
