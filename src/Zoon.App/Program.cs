using Avalonia;

namespace Zoon.App;

public static class Program
{
    [STAThread]
    public static void Main(string[] args) => BuildAvaloniaApp()
        .StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new X11PlatformOptions
            {
                // Avoid broken xdg-desktop-portal-gnome FileChooser on Niri/Wayland;
                // Zoon also uses its built-in Liquid Glass folder browser on Linux.
                UseDBusFilePicker = false
            })
            .WithInterFont()
            .LogToTrace();
}
