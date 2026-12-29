using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using CurrencyWars.Core;
using Native = CurrencyWars.App.WindowsGameScreen.Native;

namespace CurrencyWars.App;

public partial class MainWindow : Window
{
    private const int StopHotKeyId = 1;
    private static readonly string DataDirectory = App.DataDirectory;
    private static readonly string SettingsPath = Path.Combine(DataDirectory, "settings.json");
    private static readonly string DiagnosticDirectory = Path.Combine(DataDirectory, "diagnostics");
    private CancellationTokenSource? _run;
    private bool _closing;
    private bool _closeAfterStop;
    private bool _hotKeyRegistered;
    private HwndSource? _windowSource;
    private string? _openingDiagnosticPath;
    private HotKeyStop? _hotKeyStop;
    private sealed record HotKeyStop(DateTimeOffset Time, long ForegroundWindow);

    public MainWindow()
    {
        InitializeComponent();
        LoadSettings();
        Loaded += async (_, _) =>
        {
            if (_catalogPreferences.AutoSync)
            {
                await SyncCatalogAsync();
            }
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _windowSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        _windowSource?.AddHook(WindowMessage);
    }

    private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x0312 && wParam.ToInt32() == StopHotKeyId)
        {
            RequestStop(fromHotKey: true);
            handled = true;
        }

        return IntPtr.Zero;
    }

    private OpeningSettings ReadSettings(int rounds) => new()
    {
        RequiredModifiers = string.Join("\n", RequiredPicker.SelectedTerms),
        ExcludedModifiers = string.Join("\n", ExcludedPicker.SelectedTerms),
        TargetInvestments = string.Join("\n", InvestmentPicker.SelectedTerms),
        RequireAllModifiers = AllBox.IsChecked == true,
        BackgroundMode = BackgroundModeBox.IsChecked == true,
        UseForegroundFramePool = ForegroundFramePoolBox.IsChecked == true,
        MaxRounds = rounds
    };

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_run is not null || _updateOperation is not null)
        {
            return;
        }
        RunTab.IsChecked = true;
        if (!int.TryParse(RoundLimitBox.Text, out int rounds))
        {
            SetStatus("最多尝试轮数请输入 1 到 999。");
            RoundLimitBox.Focus();
            return;
        }

        var settings = ReadSettings(rounds);
        try
        {
            settings.Validate();
            if (settings.RequiresModifierCountConfirmation
                && MessageBox.Show(this,
                    $"每轮只有 {OpeningSettings.ModifierSlots} 个敌人词条，所选目标无法全部命中。继续将重复结算，最多尝试 {rounds} 轮。仍要开始吗？",
                    "目标超过词条数量", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                    != MessageBoxResult.Yes)
            {
                SetStatus("已取消开始。请减少目标敌人词条，或改用「任意命中」。");
                return;
            }
            SaveSettings(settings);
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        {
            SetStatus(error.Message);
            return;
        }

        await RunAsync(settings);
    }

    private async void Inspect_Click(object sender, RoutedEventArgs e) => await RunAsync(null);

    private async Task RunAsync(OpeningSettings? settings)
    {
        if (_run is not null || _updateOperation is not null)
        {
            return;
        }

        var handle = new WindowInteropHelper(this).Handle;
        _hotKeyRegistered = Native.RegisterHotKey(handle, StopHotKeyId, 0x4000, 0x77);
        if (!_hotKeyRegistered && settings is not null)
        {
            SetStatus("F8 已被其他程序占用。释放 F8 后可以开始。");
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _run = cancellation;
        _openingDiagnosticPath = null;
        _hotKeyStop = null;
        bool focusWasOnStart = StartButton.IsKeyboardFocused;
        SetRunning(true);
        if (focusWasOnStart)
        {
            StopButton.Focus();
        }
        LogBox.Clear();
        RoundText.Text = settings is null ? "截图诊断" : $"第 0 / {settings.MaxRounds} 轮";
        StageText.Text = settings is null ? "截图诊断" : "正在连接游戏";
        SetStatus(settings is null
            ? "正在激活游戏窗口。"
            : settings.BackgroundMode ? "正在准备 MaaFramework 后台流程（测试版）。"
            : settings.ForegroundFramePoolEnabled ? "正在准备 MaaFramework 前台流程（FramePool）。"
            : "正在准备 MaaFramework 前台流程。");

        WindowsGameScreen? game = null;
        try
        {
            if (settings is not null)
            {
                var catalog = _catalog with
                {
                    Revision = Math.Max(1, _catalog.Revision),
                    Modifiers = ModifierTerms(_catalog.Modifiers, OpeningSettings.Parse(_catalogPreferences.CustomModifiers),
                        OpeningSettings.Parse(settings.RequiredModifiers), OpeningSettings.Parse(settings.ExcludedModifiers)),
                    Investments = OpeningCatalog.Merge(_catalog.Investments, OpeningSettings.Parse(_catalogPreferences.CustomInvestments),
                        OpeningSettings.Parse(settings.TargetInvestments))
                };
                string outcome = await MaaOpeningProcess.RunAsync(settings, catalog, DataDirectory, DiagnosticDirectory,
                    update =>
                    {
                        _openingDiagnosticPath = update.DiagnosticPath ?? _openingDiagnosticPath;
                        if (!cancellation.IsCancellationRequested)
                        {
                            ApplyRunUpdate(update, settings.MaxRounds);
                        }
                    }, cancellation.Token);
                SetStatus(outcome);
                if (outcome.StartsWith("已命中", StringComparison.Ordinal))
                {
                    System.Media.SystemSounds.Asterisk.Play();
                }
                return;
            }

            game = WindowsGameScreen.Connect();
            await Task.Delay(500, cancellation.Token);
            string? pause = null;
            while ((await game.ReadAsync(cancellation.Token)).PauseReason is { } reason)
            {
                if (reason != pause)
                {
                    SetStatus(reason);
                    pause = reason;
                }
                await Task.Delay(350, cancellation.Token);
            }
            game.SaveDiagnostics(DiagnosticDirectory);
            _openingDiagnosticPath = DiagnosticDirectory;
            SetStatus("诊断截图和 OCR 文字已保存。");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            SetStatus(_hotKeyStop is null ? "已停止。" : "已停止（全局 F8）。");
        }
        catch (Exception error)
        {
            SetStatus($"已停止 · {error.Message}");
            if (game is not null)
            {
                try
                {
                    game.SaveDiagnostics(DiagnosticDirectory);
                }
                catch (Exception diagnosticError)
                {
                    AppendLog($"保存诊断失败 · {diagnosticError.Message}");
                }
            }
        }
        finally
        {
            game?.Dispose();
            ReleaseHotKey(handle);
            SaveHotKeyStop();
            _run = null;
            if (_closeAfterStop)
            {
                _ = Dispatcher.BeginInvoke(new Action(Close));
            }
            else if (!_closing)
            {
                SetRunning(false);
                if (DiagnosticsTab.IsChecked == true)
                {
                    DiagnosticsView.Refresh(DiagnosticDirectory, _openingDiagnosticPath);
                }
            }
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => RequestStop();

    private void RequestStop(bool fromHotKey = false)
    {
        if (_run is { IsCancellationRequested: false } run)
        {
            if (fromHotKey)
            {
                _hotKeyStop = new(DateTimeOffset.Now, Native.GetForegroundWindow().ToInt64());
            }
            StopButton.IsEnabled = false;
            SetStatus(fromHotKey ? "正在停止（全局 F8）。" : "正在停止。");
            run.Cancel();
        }
    }

    private void SaveHotKeyStop()
    {
        if (_hotKeyStop is not { } stop || _openingDiagnosticPath is not { } folder)
        {
            return;
        }
        try
        {
            WriteLocalFile(Path.Combine(folder, "stop-request.json"), JsonSerializer.Serialize(new
            {
                source = "F8",
                time = stop.Time,
                foregroundWindow = stop.ForegroundWindow
            }));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            AppendLog($"保存 F8 停止记录失败 · {error.Message}");
        }
    }

    private void ShowDiagnostics_Click(object sender, RoutedEventArgs e) => DiagnosticsTab.IsChecked = true;

    private void DiagnosticsTab_Checked(object sender, RoutedEventArgs e) =>
        DiagnosticsView.Refresh(DiagnosticDirectory, _openingDiagnosticPath);

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel)
        {
            return;
        }
        if (_run is not null)
        {
            e.Cancel = true;
            _closeAfterStop = true;
            RequestStop();
            return;
        }
        if (_updateOperation is not null)
        {
            e.Cancel = true;
            _closeAfterUpdate = true;
            _updateOperation.Cancel();
            return;
        }

        _closing = true;
        ReleaseHotKey(new WindowInteropHelper(this).Handle);
        _windowSource?.RemoveHook(WindowMessage);
    }

    private void ReleaseHotKey(IntPtr handle)
    {
        if (_hotKeyRegistered)
        {
            Native.UnregisterHotKey(handle, StopHotKeyId);
            _hotKeyRegistered = false;
        }
    }

    private void SetRunning(bool running)
    {
        bool idle = !running && _updateOperation is null;
        StartButton.IsEnabled = idle;
        InspectButton.IsEnabled = idle;
        UpdateButton.IsEnabled = idle;
        SettingsPanel.IsEnabled = idle;
        CatalogPanel.IsEnabled = idle;
        StopButton.IsEnabled = running;
        if (idle)
        {
            ApplyPendingCatalog();
        }
    }

    private void ApplyRunUpdate(OpeningUpdate update, int maxRounds)
    {
        if (update.Page is { } page)
        {
            StageText.Text = page;
        }
        if (update.Round is { } round)
        {
            RoundText.Text = $"第 {round} / {maxRounds} 轮 · {StageText.Text}";
        }
        SetStatus(update.Message, update.Round);
    }

    private void Workbench_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyWorkbenchLayout(e.NewSize.Width);

    private void ApplyWorkbenchLayout(double width)
    {
        bool narrow = width < 760;
        DockPanel.SetDock(Navigation, narrow ? Dock.Top : Dock.Left);
        Navigation.BorderThickness = narrow ? new Thickness(0, 0, 0, 1) : new Thickness(0, 0, 1, 0);
        Navigation.Padding = narrow ? new Thickness(12, 8, 12, 4) : new Thickness(16, 18, 16, 18);
        Brand.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        NavigationItems.Orientation = narrow ? Orientation.Horizontal : Orientation.Vertical;
        MonitorColumn.Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetRow(Monitor, narrow ? 2 : 1);
        Grid.SetColumn(Monitor, narrow ? 0 : 1);
        Monitor.Margin = narrow ? new Thickness(0, 14, 0, 0) : new Thickness(14, 0, 0, 0);
    }

    private void CaptureMode_Changed(object sender, RoutedEventArgs e)
    {
        ModeText.Text = BackgroundModeBox?.IsChecked == true
            ? "后台 · FramePool + 消息点击"
            : ForegroundFramePoolBox?.IsChecked == true ? "前台 · FramePool" : "前台 · DXGI";
    }

    private void SetStatus(string message, int? round = null)
    {
        if (!_closing)
        {
            StatusText.Text = message;
            AppendLog(round is { } number ? $"第 {number} 轮 · {message}" : message);
        }
    }

    private void AppendLog(string message)
    {
        if (_closing)
        {
            return;
        }

        if (LogBox.LineCount > 300)
        {
            int start = LogBox.GetCharacterIndexFromLineIndex(LogBox.LineCount - 200);
            if (start > 0)
            {
                LogBox.Text = LogBox.Text[start..];
            }
        }

        LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        LogBox.ScrollToEnd();
    }

    private void LoadSettings()
    {
        var settings = new OpeningSettings();
        try
        {
            if (File.Exists(SettingsPath))
            {
                settings = JsonSerializer.Deserialize<OpeningSettings>(File.ReadAllText(SettingsPath)) ?? settings;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            SetStatus($"读取上次的筛选条件失败 · {error.Message}");
        }

        LoadCatalog(settings);
        AllBox.IsChecked = settings.RequireAllModifiers;
        AnyBox.IsChecked = !settings.RequireAllModifiers;
        BackgroundModeBox.IsChecked = settings.BackgroundMode;
        ForegroundFramePoolBox.IsChecked = settings.UseForegroundFramePool;
        RoundLimitBox.Text = settings.MaxRounds.ToString();
    }

    private static void SaveSettings(OpeningSettings settings) =>
        WriteLocalFile(SettingsPath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));

    private static void WriteLocalFile(string path, string content)
    {
        Directory.CreateDirectory(DataDirectory);
        string stagingPath = Path.Combine(DataDirectory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(stagingPath, content);
            File.Move(stagingPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(stagingPath))
            {
                File.Delete(stagingPath);
            }
        }
    }
}
