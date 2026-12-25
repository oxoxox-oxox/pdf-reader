using System.Windows;

namespace PdfReader.App;

public partial class App : Application
{
    private SingleInstanceBridge? _instanceBridge;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(
                $"发生未处理的错误：\n{args.Exception.Message}",
                "PDF 阅读器",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            args.Handled = true;
        };

        _instanceBridge = new SingleInstanceBridge();
        if (!_instanceBridge.TryAcquirePrimary())
        {
            if (SingleInstanceBridge.TrySendArgsToPrimary(e.Args))
            {
                Shutdown();
                return;
            }
        }

        var mainWindow = new MainWindow();
        MainWindow = mainWindow;
        mainWindow.Show();

        _instanceBridge.StartListening(files =>
        {
            Dispatcher.BeginInvoke(() => mainWindow.HandleExternalOpenFiles(files));
        });

        if (e.Args.Length > 0)
        {
            mainWindow.HandleExternalOpenFiles(e.Args);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instanceBridge?.Dispose();
        base.OnExit(e);
    }
}
