using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace BarsTune;

public partial class App : Application
{
    private static readonly string ErrorLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BarsTune",
        "error.log");

    private Mutex? _instanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Два экземпляра одновременно писали бы journal.json/applied.json и мешали друг другу.
        _instanceMutex = new Mutex(initiallyOwned: true, @"Local\BarsTune.SingleInstance", out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show("BarsTune уже запущен.", "BarsTune",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception exception)
                Report(exception);
        };
    }

    private void OnUnhandled(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Report(e.Exception);
        e.Handled = true;
    }

    private static void Report(Exception exception)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ErrorLogPath)!);
            File.AppendAllText(ErrorLogPath,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // журнал ошибок не должен мешать работе
        }

        MessageBox.Show(exception.Message, "BarsTune — ошибка",
            MessageBoxButton.OK, MessageBoxImage.Error);
    }
}
