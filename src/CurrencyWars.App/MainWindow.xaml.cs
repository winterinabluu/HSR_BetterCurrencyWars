using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using CurrencyWars.Core;
using Native = CurrencyWars.App.WindowsGameScreen.Native;

namespace CurrencyWars.App;

public partial class MainWindow : Window
{
    private const int StopHotKeyId = 1;
    private static readonly string DataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BetterCurrencyWars");
    private static readonly string SettingsPath = Path.Combine(DataDirectory, "settings.json");
    private static readonly string DiagnosticDirectory = Path.Combine(DataDirectory, "diagnostics");
    private CancellationTokenSource? _run;
    private bool _closing;
    private bool _closeAfterStop;
    private bool _hotKeyRegistered;
    private HwndSource? _windowSource;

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
            RequestStop();
            handled = true;
        }

        return IntPtr.Zero;
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(RoundLimitBox.Text, out int rounds))
        {
            SetStatus("最多尝试轮数请输入 1 到 999。");
            return;
        }

        var settings = new OpeningSettings
        {
            RequiredModifiers = string.Join("\n", RequiredPicker.SelectedTerms),
            ExcludedModifiers = string.Join("\n", ExcludedPicker.SelectedTerms),
            TargetInvestments = string.Join("\n", InvestmentPicker.SelectedTerms),
            RequireAllModifiers = AllBox.IsChecked == true,
            BackgroundMode = BackgroundModeBox.IsChecked == true,
            UseForegroundFramePool = ForegroundFramePoolBox.IsChecked == true,
            MaxRounds = rounds
        };
        try
        {
            settings.Validate();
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
        if (_run is not null)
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
        SetRunning(true);
        LogBox.Clear();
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
                    message =>
                    {
                        if (!cancellation.IsCancellationRequested)
                        {
                            SetStatus(message);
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
            SetStatus("诊断截图和 OCR 文字已保存。");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            SetStatus("已停止。");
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
            _run = null;
            if (_closeAfterStop)
            {
                _ = Dispatcher.BeginInvoke(new Action(Close));
            }
            else if (!_closing)
            {
                SetRunning(false);
            }
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => RequestStop();

    private void RequestStop()
    {
        if (_run is { IsCancellationRequested: false } run)
        {
            StopButton.IsEnabled = false;
            SetStatus("正在停止。");
            run.Cancel();
        }
    }

    private void OpenDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(DiagnosticDirectory);
            Process.Start(new ProcessStartInfo(DiagnosticDirectory) { UseShellExecute = true });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            AppendLog($"打开诊断目录失败 · {error.Message}");
        }
    }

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
        StartButton.IsEnabled = !running;
        InspectButton.IsEnabled = !running;
        SettingsPanel.IsEnabled = !running;
        StopButton.IsEnabled = running;
    }

    private void SetStatus(string message)
    {
        if (!_closing)
        {
            StatusText.Text = message;
            AppendLog(message);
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
