using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;

namespace Suixing;

internal class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--self-test"]) return Diagnostics.SelfTest();
        if (args is ["--tailnet-check"]) return Diagnostics.TailnetCheck().GetAwaiter().GetResult();
        if (args.Length == 2 && args[0] == "--bridge-check")
            return Diagnostics.ReadOnly(args[1]).GetAwaiter().GetResult();
        using var singleton = new Mutex(true, "org.suixing.mac.desktop.instance", out var first);
        if (!first) return 0;
        return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }
}
internal class App : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.MainWindow = new Workspace();
        base.OnFrameworkInitializationCompleted();
    }
}

