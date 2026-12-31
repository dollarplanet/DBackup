using Avalonia;

namespace BackupManager.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        using var singleInstance = SingleInstance.TryAcquire();
        if (singleInstance is null)
        {
            return 0;
        }

        App.SingleInstance = singleInstance;
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
