using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using CurrencyWars.Core;

namespace CurrencyWars.App;

public partial class MainWindow
{
    private static readonly HttpClient UpdateClient = CreateUpdateClient();

    private CancellationTokenSource? _updateOperation;
    private bool _closeAfterUpdate;

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_run is not null || _updateOperation is not null)
        {
            return;
        }
        using var operation = new CancellationTokenSource();
        _updateOperation = operation;
        SetRunning(false);
        bool openedNewVersion = false;
        try
        {
            var updater = new GitHubUpdates(UpdateClient);
            SetStatus("正在检查 GitHub Release。");
            GitHubUpdate? update = await updater.CheckAsync(App.InstalledVersion, operation.Token);
            if (update is null)
            {
                SetStatus("没有更新的正式版。");
                return;
            }
            if (MessageBox.Show(this, $"发现 v{update.Version}（{update.Size / 1024d / 1024d:0.0} MB）。\n\n" +
                    "新版包含 Microsoft Windows SDK 组件。请阅读随包《第三方组件.md》和适用的 Windows SDK 许可条款。\n" +
                    "https://aka.ms/WinSDKLicenseURL\n\n" +
                    "是否同意上述条款，保存当前筛选，下载安装并打开新版？",
                    "检查更新", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                SetStatus($"有新版 v{update.Version} 可用。");
                return;
            }

            if (!int.TryParse(RoundLimitBox.Text, out int rounds) || rounds is < 1 or > 999)
            {
                SetStatus("无法保存当前筛选，请将最多尝试轮数改为 1 到 999 后再更新。");
                return;
            }
            SaveSettings(ReadSettings(rounds));
            operation.CancelAfter(TimeSpan.FromMinutes(3));
            SetStatus($"正在下载并校验 v{update.Version}。");
            string executable = await Task.Run(
                () => updater.InstallAsync(update, App.VersionsDirectory, operation.Token), operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            SetStatus($"已完成校验，正在等待 v{update.Version} 窗口就绪。");
            await App.LaunchVersionAsync(executable, select: true, operation.Token);
            openedNewVersion = true;
        }
        catch (OperationCanceledException)
        {
            SetStatus(_closeAfterUpdate ? "已取消更新。" : "更新请求超时，请稍后重试。");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or JsonException
            or UnauthorizedAccessException or BadImageFormatException or Win32Exception or InvalidOperationException
            or KeyNotFoundException or FormatException or OverflowException or TimeoutException or WaitHandleCannotBeOpenedException)
        {
            SetStatus($"更新失败 · {error.Message}");
        }
        finally
        {
            _updateOperation = null;
            if (openedNewVersion || _closeAfterUpdate)
            {
                Close();
            }
            else
            {
                SetRunning(false);
            }
        }
    }

    private static HttpClient CreateUpdateClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(20),
            MaxResponseContentBufferSize = 512 * 1024
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("BetterCurrencyWars");
        return client;
    }
}
