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

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--maa-ocr", .. var arguments])
        {
            Shutdown(await OpeningOcrCommand.RunAsync(arguments, mergedCatalog: true));
            return;
        }

        if (!e.Args.Contains("--skip-update-redirect", StringComparer.Ordinal) && TryOpenSelectedVersion())
        {
            Shutdown();
            return;
        }

        MainWindow = new MainWindow();
        MainWindow.Show();
    }

    internal static void LaunchVersion(string exe)
    {
        using var process = Process.Start(new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exe)!
        }) ?? throw new InvalidOperationException("无法启动新版程序。");
    }

    private static bool TryOpenSelectedVersion()
    {
        try
        {
            string? exe = GitHubUpdates.NewerExecutable(VersionsDirectory, InstalledVersion);
            if (exe is null)
            {
                return false;
            }
            LaunchVersion(exe);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException
            or Win32Exception or InvalidOperationException)
        {
            Trace.TraceWarning("Cannot open the selected update: {0}", error.Message);
            return false;
        }
    }
}
