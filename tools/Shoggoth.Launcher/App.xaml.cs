using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Threading;

namespace Shoggoth.Launcher;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // M-17 (волна 4): необработанное исключение UI-потока не должно ронять
        // лаунчер в WER-диалог — логируем в файл и показываем в журнале окна.
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // Параллельные потоки (пулы .NET) — только файл: UI-окно может быть уже
        // закрыто, а трассировка нужна для отладки «почему лаунчер упал ночью».
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            LogToFile(args.ExceptionObject as Exception);

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogToFile(args.Exception);
            args.SetObserved(); // фоновые задачи не роняют процесс
        };
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogToFile(e.Exception);

        var window = Application.Current?.Windows.OfType<MainWindow>().FirstOrDefault();
        window?.ReportError($"Необработанное исключение UI: {e.Exception.Message}");

        e.Handled = true; // лаунчер продолжает работать
    }

    private static void LogToFile(Exception? exception)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "launcher-error.log");
            File.AppendAllText(path,
                $"[{DateTime.UtcNow:O}] {exception}{Environment.NewLine}");
        }
        catch
        {
            // логирование не должно ронять процесс
        }
    }
}
