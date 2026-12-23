using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using OfficeChat.Services;

namespace OfficeChat.Mobile;

/// <summary>Приложение для телефона: один экран (<see cref="ShellView"/>), внутри — переходы между страницами.</summary>
public partial class MobileApp : Application
{
    public static void SetLight(bool light)
    {
        if (Current is not MobileApp app) return;
        app.RequestedThemeVariant = light ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
        void Set(string key, string night, string day)
        {
            if (app.Resources[key] is Avalonia.Media.SolidColorBrush brush)
                brush.Color = Avalonia.Media.Color.Parse(light ? day : night);
        }
        Set("CanvasBrush", "#10141D", "#F5F7FB");
        Set("InkBrush", "#EFF4FC", "#172238");
        Set("AccentBrush", "#55DEC2", "#087C70");
        Set("SidebarBrush", "#161C28", "#FFFFFF");
        Set("MutedTextBrush", "#ACBBD2", "#52647D");
        Set("LineBrush", "#303D51", "#DCE3EF");
        Set("OutgoingBrush", "#173F40", "#D9F4EF");
        Set("IncomingBrush", "#1C2432", "#E6EBF3");
    }

    public override void Initialize()
    {
        // Программа на русском: даты (месяцы в выборе даты) — тоже, как бы ни был настроен телефон.
        var russian = System.Globalization.CultureInfo.GetCultureInfo("ru-RU");
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = russian;
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = russian;
        System.Globalization.CultureInfo.CurrentCulture = russian;
        System.Globalization.CultureInfo.CurrentUICulture = russian;
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        switch (ApplicationLifetime)
        {
            case ISingleViewApplicationLifetime single:
                // Android: окно приложения может пересоздаваться (поворот, возврат из фона), сеанс — остаётся.
                single.MainView = new ShellView();
                break;
            case IClassicDesktopStyleApplicationLifetime desktop:
                // Проверка на компьютере: окно размером с телефон.
                desktop.MainWindow = new Window
                {
                    Title = "OfficeChat — телефон",
                    Width = 400,
                    Height = 780,
                    Content = new ShellView(),
                };
                desktop.Exit += (_, _) => MobileSession.Stop();
                break;
        }
        base.OnFrameworkInitializationCompleted();
    }
}
