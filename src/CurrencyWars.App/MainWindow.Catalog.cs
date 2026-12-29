using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using CurrencyWars.Core;

namespace CurrencyWars.App;

public partial class MainWindow
{
    private const string CatalogUrl = "https://raw.githubusercontent.com/winterinabluu/HSR_BetterCurrencyWars/main/src/CurrencyWars.App/Profiles/terms.zh-CN.json";
    private static string CatalogCachePath => Path.Combine(DataDirectory, "terms-cache.json");
    private static string CatalogPreferencesPath => Path.Combine(DataDirectory, "terms-settings.json");
    private static readonly HttpClient CatalogHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(8),
        MaxResponseContentBufferSize = 128 * 1024
    };

    private sealed record CatalogPreferences(bool AutoSync = false, string CustomModifiers = "", string CustomInvestments = "");

    private CatalogPreferences _catalogPreferences = new();
    private OpeningCatalog _catalog = new(0, [], []);
    private OpeningCatalog? _pendingCatalog;
    private string[] _builtInInvestments = [];
    private bool _syncing;

    private void LoadCatalog(OpeningSettings settings)
    {
        var builtIn = OpeningCatalog.TryLoad(Path.Combine(AppContext.BaseDirectory, "Profiles", "terms.zh-CN.json"),
            error => AppendLog($"读取内置词条库失败 · {error.Message}"));
        if (builtIn is not null)
        {
            _catalog = builtIn;
            _builtInInvestments = builtIn.Investments;
        }
        if (File.Exists(CatalogCachePath)
            && OpeningCatalog.TryLoad(CatalogCachePath, error => AppendLog($"读取缓存词条库失败 · {error.Message}")) is { } cached
            && cached.Revision >= _catalog.Revision)
        {
            _catalog = cached;
        }

        try
        {
            if (File.Exists(CatalogPreferencesPath))
            {
                _catalogPreferences = JsonSerializer.Deserialize<CatalogPreferences>(
                    File.ReadAllText(CatalogPreferencesPath)) ?? _catalogPreferences;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            AppendLog($"读取手动补充失败 · {error.Message}");
        }

        CustomModifiersBox.Text = _catalogPreferences.CustomModifiers;
        CustomInvestmentsBox.Text = _catalogPreferences.CustomInvestments;
        AutoSyncBox.IsChecked = _catalogPreferences.AutoSync;
        ApplyCatalog(settings);
    }

    private void ApplyCatalog(OpeningSettings? settings = null)
    {
        string[] modifiers = ModifierTerms(_catalog.Modifiers, OpeningSettings.Parse(_catalogPreferences.CustomModifiers));
        string[] investments = OpeningCatalog.Merge(_catalog.Investments, OpeningSettings.Parse(_catalogPreferences.CustomInvestments));
        string[] required = settings is null ? RequiredPicker.SelectedTerms : OpeningSettings.Parse(settings.RequiredModifiers);
        string[] excluded = settings is null ? ExcludedPicker.SelectedTerms : OpeningSettings.Parse(settings.ExcludedModifiers);
        string[] allowedRequired = ModifierTerms(required);
        string[] allowedExcluded = ModifierTerms(excluded);
        RequiredPicker.SetTerms(modifiers, allowedRequired);
        ExcludedPicker.SetTerms(modifiers, allowedExcluded);
        InvestmentPicker.SetTerms(investments, settings is null ? null : OpeningSettings.Parse(settings.TargetInvestments));
        CatalogStatus.Text = _catalog.Revision == 0
            ? "内置词条库和缓存均不可用，请点击「立即同步」或重新安装。"
            : $"词条库第 {_catalog.Revision} 版 · {modifiers.Length} 个局外词条 · {investments.Length} 个投资环境";
        if (allowedRequired.Length != required.Length || allowedExcluded.Length != excluded.Length)
        {
            CatalogStatus.Text += " · 已移除误选为敌人词条的投资环境";
        }
    }

    private string[] ModifierTerms(params IEnumerable<string>[] lists) =>
        _catalog.ExcludeInvestments(OpeningCatalog.Merge(lists), _builtInInvestments);

    private async void SyncNow_Click(object sender, RoutedEventArgs e) => await SyncCatalogAsync();

    private async void AutoSync_Click(object sender, RoutedEventArgs e)
    {
        bool enabled = AutoSyncBox.IsChecked == true;
        if (!SavePreferences(_catalogPreferences with { AutoSync = enabled }))
        {
            AutoSyncBox.IsChecked = _catalogPreferences.AutoSync;
            return;
        }

        if (enabled)
        {
            await SyncCatalogAsync();
        }
    }

    private void SaveCustomTerms_Click(object sender, RoutedEventArgs e)
    {
        var modifiers = OpeningSettings.Parse(CustomModifiersBox.Text);
        var investments = OpeningSettings.Parse(CustomInvestmentsBox.Text);
        if (modifiers.Length > 1000 || investments.Length > 1000
            || modifiers.Concat(investments).Any(term => term.Length > 80))
        {
            CatalogStatus.Text = "每类最多补充 1000 项，每项最多 80 个字符。";
            return;
        }

        string[] allowedModifiers = ModifierTerms(modifiers);
        if (SavePreferences(_catalogPreferences with
        {
            CustomModifiers = string.Join("\n", allowedModifiers),
            CustomInvestments = string.Join("\n", investments)
        }))
        {
            CustomModifiersBox.Text = _catalogPreferences.CustomModifiers;
            ApplyCatalog();
            if (allowedModifiers.Length != modifiers.Length)
            {
                CatalogStatus.Text += " · 投资环境请填写在投资补充栏";
            }
        }
    }

    private bool SavePreferences(CatalogPreferences preferences)
    {
        try
        {
            WriteLocalFile(CatalogPreferencesPath, JsonSerializer.Serialize(preferences));
            _catalogPreferences = preferences;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            CatalogStatus.Text = $"保存词条库设置失败 · {error.Message}";
            return false;
        }
    }

    private async Task SyncCatalogAsync()
    {
        if (_syncing)
        {
            return;
        }

        _syncing = true;
        SyncNowButton.IsEnabled = false;
        CatalogStatus.Text = "正在同步项目词条库。";
        try
        {
            string json = await CatalogHttp.GetStringAsync(CatalogUrl);
            if (_closing)
            {
                return;
            }

            var latest = OpeningCatalog.Parse(json);
            if (latest.Revision < _catalog.Revision)
            {
                CatalogStatus.Text = $"当前词条库第 {_catalog.Revision} 版，已保留较新的本地版本。";
                return;
            }

            WriteLocalFile(CatalogCachePath, json);
            _pendingCatalog = latest;
            ApplyPendingCatalog();
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException
            or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            if (!_closing)
            {
                CatalogStatus.Text = $"同步失败，继续使用本地词条库 · {error.Message}";
            }
        }
        finally
        {
            _syncing = false;
            if (!_closing)
            {
                SyncNowButton.IsEnabled = true;
            }
        }
    }

    private void ApplyPendingCatalog()
    {
        if (_pendingCatalog is not { } latest)
        {
            return;
        }
        // Startup synchronization can finish after the controls have been locked.
        if (_run is not null || _updateOperation is not null)
        {
            CatalogStatus.Text = "词条库已同步，当前操作结束后更新筛选列表。";
            return;
        }
        _pendingCatalog = null;
        _catalog = latest;
        ApplyCatalog();
        CatalogStatus.Text = $"同步完成 · {CatalogStatus.Text}";
    }
}
