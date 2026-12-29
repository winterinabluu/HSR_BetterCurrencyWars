using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CurrencyWars.Core;

namespace CurrencyWars.App;

public partial class App : System.Windows.Application
{
    internal static readonly string DataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BetterCurrencyWars");
    internal static readonly string VersionsDirectory = Path.Combine(DataDirectory, "versions");
    internal static Version InstalledVersion => typeof(App).Assembly.GetName().Version!;
    private static string? _failedRedirect;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--maa-ocr-server", var catalog])
        {
            Shutdown(await OpeningOcrCommand.RunServerAsync(catalog));
            return;
        }
        if (e.Args is ["--maa-ocr", .. var arguments])
        {
            Shutdown(await OpeningOcrCommand.RunAsync(arguments, mergedCatalog: true));
            return;
        }

        if (e.Args is ["--update-launch", var name] && Guid.TryParseExact(name, "N", out var id))
        {
            await ShowPendingWindowAsync(id);
            return;
        }

        if (!e.Args.Contains("--skip-update-redirect", StringComparer.Ordinal) && await TryOpenSelectedVersionAsync())
        {
            Shutdown();
            return;
        }

        MainWindow = new MainWindow();
        MainWindow.Show();
    }

    private static string LaunchSignal(Guid id, string state) => $"BetterCurrencyWars-{id:N}-{state}";

    private async Task ShowPendingWindowAsync(Guid id)
    {
        try
        {
            using var ready = EventWaitHandle.OpenExisting(LaunchSignal(id, "ready"));
            using var accepted = EventWaitHandle.OpenExisting(LaunchSignal(id, "accepted"));
            var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Do not take focus or allow input before the previous instance commits the switch.
            MainWindow = new MainWindow { IsEnabled = false, ShowActivated = false, Opacity = 0 };
            MainWindow.ContentRendered += (_, _) => rendered.TrySetResult();
            MainWindow.Show();
            await rendered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            ready.Set();
            if (!await Task.Run(() => accepted.WaitOne(TimeSpan.FromSeconds(45))))
            {
                Shutdown();
                return;
            }
            MainWindow.Opacity = 1;
            MainWindow.IsEnabled = true;
            MainWindow.Activate();
        }
        catch (Exception error) when (error is WaitHandleCannotBeOpenedException or UnauthorizedAccessException or TimeoutException)
        {
            Trace.TraceWarning("Update handoff was interrupted: {0}", error.Message);
            Shutdown();
        }
    }

    internal static async Task LaunchVersionAsync(string exe, bool select, CancellationToken cancellationToken)
    {
        Guid id = Guid.NewGuid();
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, LaunchSignal(id, "ready"));
        using var accepted = new EventWaitHandle(false, EventResetMode.ManualReset, LaunchSignal(id, "accepted"));
        Process? child = null;

        async Task StartAndWaitForWindow()
        {
            cancellationToken.ThrowIfCancellationRequested();
            child = Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exe)!,
                ArgumentList = { "--update-launch", id.ToString("N") }
            }) ?? throw new InvalidOperationException("无法启动新版程序。");
            var watch = Stopwatch.StartNew();
            while (!ready.WaitOne(0) && !child.HasExited)
            {
                if (watch.Elapsed >= TimeSpan.FromSeconds(30))
                {
                    throw new TimeoutException("新版窗口未能及时打开，继续使用原版本。");
                }
                await Task.Delay(80, cancellationToken);
            }
            if (child.HasExited)
            {
                throw new InvalidOperationException("新版启动时提前退出，继续使用原版本。");
            }
        }

        try
        {
            if (select)
            {
                await GitHubUpdates.SelectVersionAsync(VersionsDirectory, exe, StartAndWaitForWindow,
                    cancellationToken, _failedRedirect);
            }
            else
            {
                await StartAndWaitForWindow();
            }
            accepted.Set();
        }
        catch
        {
            if (child is { HasExited: false })
            {
                child.Kill();
            }
            throw;
        }
        finally
        {
            child?.Dispose();
        }
    }

    private static async Task<bool> TryOpenSelectedVersionAsync()
    {
        string? exe = null;
        try
        {
            exe = GitHubUpdates.NewerExecutable(VersionsDirectory, InstalledVersion);
            if (exe is null)
            {
                return false;
            }
            await LaunchVersionAsync(exe, select: false, CancellationToken.None);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException
            or Win32Exception or InvalidOperationException or TimeoutException or WaitHandleCannotBeOpenedException)
        {
            _failedRedirect = exe;
            Trace.TraceWarning("Cannot open the selected update: {0}", error.Message);
            return false;
        }
    }
}
