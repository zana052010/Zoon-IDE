using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;
using Zoon.App.ViewModels;
using Zoon.App.Views;
using Zoon.Compilers.DependencyInjection;
using Zoon.Core.DependencyInjection;
using Zoon.Debugger.Session;
using Zoon.Git.Services;
using Zoon.Lsp.Orchestration;
using Zoon.Plugins.Testing;
using Zoon.Terminal.Pty;
using Zoon.WebStudio.Colors;

namespace Zoon.App;

public partial class App : Application
{
    public IServiceProvider? Services { get; private set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var collection = new ServiceCollection();
        collection.AddZoonCore();
        collection.AddZoonCompilers();
        collection.AddZoonTerminal();
        collection.AddZoonLsp();
        collection.AddZoonWebStudio();
        collection.AddZoonDebugger();
        collection.AddZoonGit();
        collection.AddZoonPlugins();
        collection.AddSingleton<MainWindowViewModel>();
        Services = collection.BuildServiceProvider();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = Services.GetRequiredService<MainWindowViewModel>();
            desktop.ShutdownRequested += (_, _) => vm.Dispose();
            var mainWindow = new MainWindow { DataContext = vm };
            desktop.MainWindow = mainWindow;

            if (desktop.Args is { Length: > 0 })
            {
                var targetArg = desktop.Args.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a) && !a.StartsWith('-'));
                if (!string.IsNullOrWhiteSpace(targetArg))
                {
                    if (Directory.Exists(targetArg))
                    {
                        _ = vm.OpenWorkspaceDirectoryAsync(Path.GetFullPath(targetArg));
                    }
                    else if (File.Exists(targetArg))
                    {
                        _ = vm.OpenExternalFileAsync(Path.GetFullPath(targetArg));
                    }
                }
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
