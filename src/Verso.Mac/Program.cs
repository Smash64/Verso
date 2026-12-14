using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace Verso.Mac;

public sealed class App : Application
{
    [STAThread]
    public static int Main(string[] args)
    {
        var builder = AppBuilder.Configure<App>().UseSkia();
        if (OperatingSystem.IsMacOS())
        {
            builder.UseAvaloniaNative();
            if (System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64
                || args.Contains("--software-rendering"))
                builder.With(new AvaloniaNativePlatformOptions { RenderingMode = [AvaloniaNativeRenderingMode.Software] });
        }
        else builder.UseWin32();
        return builder.StartWithClassicDesktopLifetime(args);
    }

    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Light;
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var smoke = desktop.Args is ["--smoke-test", _, _];
            var root = smoke ? Directory.CreateTempSubdirectory("Verso-test-").FullName :
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "Library", "Application Support", "Verso");
            var window = new Workspace(root);
            desktop.MainWindow = window;
            if (smoke) window.Opened += async (_, _) =>
            {
                try
                {
                    await window.CheckAsync(desktop.Args![1],desktop.Args[2]);
                    desktop.Shutdown(0);
                }
                catch (Exception ex) { Console.Error.WriteLine(ex); desktop.Shutdown(1); }
            };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
