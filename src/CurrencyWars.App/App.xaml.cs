using System.Windows;

namespace CurrencyWars.App;

public partial class App : System.Windows.Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--maa-ocr", .. var arguments])
        {
            Shutdown(await OpeningOcrCommand.RunAsync(arguments, mergedCatalog: true));
            return;
        }

        MainWindow = new MainWindow();
        MainWindow.Show();
    }
}
