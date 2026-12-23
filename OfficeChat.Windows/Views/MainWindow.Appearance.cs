using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using OfficeChat.Services;

namespace OfficeChat.Views;

public sealed class ContactInitials : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        string.Concat((value as string ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Take(2).Select(word => System.Globalization.StringInfo.GetNextTextElement(word))).ToUpper(culture);

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}

public partial class MainWindow
{
    private bool _initializingLook;
    private static readonly string[] Accents = ["#55DEC2", "#89AEFF", "#B6A1FF"];
    private static readonly string[] LightAccents = ["#087C70", "#255CD0", "#7441D3"];
    private void ApplyLook()
    {
        bool light = _settings.LightWorkspace;
        int index = Math.Clamp(_settings.AccentIndex, 0, 2);
#pragma warning disable WPF0001
        ThemeMode = light ? ThemeMode.Light : ThemeMode.Dark;
#pragma warning restore WPF0001
        void ColorKey(string name, string dark, string day)
        {
            var c = (Color)ColorConverter.ConvertFromString(light ? day : dark);
            if (Resources[name] is SolidColorBrush brush && !brush.IsFrozen) brush.Color = c;
            else Resources[name] = new SolidColorBrush(c);
        }
        ColorKey("Canvas", "#10141D", "#F1F4F9");
        ColorKey("Rail", "#0B0F17", "#E3E9F3");
        ColorKey("Panel", "#161C28", "#FFFFFF");
        ColorKey("Card", "#1C2432", "#FFFFFF");
        ColorKey("Raised", "#252F40", "#EAF0F7");
        ColorKey("Line", "#2B3547", "#DCE3EF");
        ColorKey("Ink", "#EFF4FC", "#172238");
        ColorKey("Soft", "#A2B0C7", "#52647D");
        ColorKey("Good", "#64DFB0", "#087253");
        ColorKey("Bad", "#FF8798", "#BE3046");
        ColorKey("Warn", "#FFC578", "#93540A");
        ColorKey("Warm", "#352B23", "#FFF4DC");
        ColorKey("Accent", Accents[index], LightAccents[index]);
        ColorKey("OnAccent", "#081A21", "#FFFFFF");
        ColorKey("Tint", new[]{"#173F40","#233960","#392F57"}[index], new[]{"#D9F4EF","#DEEAFE","#EDE4FF"}[index]);
        Resources["RowMargin"] = _settings.CompactRows ? new Thickness(5,1,5,1) : new Thickness(5,4,5,4);
        Resources["BodySize"] = _settings.LargeChatText ? 17d : 14d;
        _initializingLook = true;
        LightSwitch.IsChecked = light;
        CompactSwitch.IsChecked = _settings.CompactRows;
        LargeSwitch.IsChecked = _settings.LargeChatText;
        MotionSwitch.IsChecked = !_settings.ReduceMotion;
        MintChoice.Content = index == 0 ? "✓" : "";
        BlueChoice.Content = index == 1 ? "✓" : "";
        VioletChoice.Content = index == 2 ? "✓" : "";
        _initializingLook = false;
    }

    private void Look_Click(object sender, RoutedEventArgs e)
    {
        if (_initializingLook) return;
        if (sender is Button { Tag: string tag }) _settings.AccentIndex = int.Parse(tag);
        _settings.LightWorkspace = LightSwitch.IsChecked == true;
        _settings.CompactRows = CompactSwitch.IsChecked == true;
        _settings.LargeChatText = LargeSwitch.IsChecked == true;
        _settings.ReduceMotion = MotionSwitch.IsChecked != true;
        ApplyLook();
        SettingsService.Save(_settings);
    }

    private void Enter(FrameworkElement view)
    {
        if (_settings.ReduceMotion || !SystemParameters.ClientAreaAnimation) return;
        var duration = TimeSpan.FromMilliseconds(175);
        var slide = new TranslateTransform();
        view.RenderTransform = slide;
        slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(7, 0, duration)
            { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
        view.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 1, duration) { FillBehavior = FillBehavior.Stop });
    }

    private void Appearance_Click(object sender, RoutedEventArgs e)
    {
        var open = LookPanel.Visibility != Visibility.Visible;
        LookPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open) Enter(LookCard);
    }

    private void Navigate(bool cash)
    {
        cash &= _settings.CashMode;
        CashSidebar.Visibility = cash ? Visibility.Visible : Visibility.Collapsed;
        PeopleSidebar.Visibility = cash ? Visibility.Collapsed : Visibility.Visible;
        ChatNav.SetResourceReference(BackgroundProperty, cash ? "Rail" : "Tint");
        CashNav.SetResourceReference(BackgroundProperty, cash ? "Tint" : "Rail");
        ChatNav.SetResourceReference(ForegroundProperty, cash ? "Soft" : "Accent");
        CashNav.SetResourceReference(ForegroundProperty, cash ? "Accent" : "Soft");
    }

    private void People_Click(object sender, RoutedEventArgs e)
    {
        Navigate(false);
        if (CashView.IsVisible && _timelines.Count > 0 && _chat.Contacts.Contains(_timelines[^1].Contact))
            ContactsList.SelectedItem = _timelines[^1].Contact;
        Enter(PeopleSidebar);
    }

    private void Suppliers_Click(object sender, RoutedEventArgs e)
    {
        Navigate(true);
        Enter(CashSidebar);
        if (SuppliersList.SelectedItem == null && SuppliersList.Items.Count > 0) SuppliersList.SelectedIndex = 0;
    }
}
