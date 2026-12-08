using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;

namespace Ginga;

internal sealed class Program : Application
{
    [STAThread]
    public static void Main() =>
        AppBuilder.Configure<Program>().UsePlatformDetect().StartWithClassicDesktopLifetime([]);

    public override void Initialize()
    {
        Styles.Add(new Avalonia.Themes.Fluent.FluentTheme());
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new TerminalWindow();

        base.OnFrameworkInitializationCompleted();
    }
}
