using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using OfficeChat.Models;
using OfficeChat.Services;

namespace OfficeChat.Views;

public partial class ShipmentSettingsWindow : Window
{
    private sealed class Scope(Guid? id, string name, ShipmentRule? rule) : INotifyPropertyChanged
    {
        public Guid? Id => id;
        public string Name => name;
        public ShipmentRule? Rule
        {
            get => rule;
            set { rule = value; PropertyChanged?.Invoke(this, new(nameof(Summary))); }
        }
        public string Summary => rule switch
        {
            null => "Как у всех",
            { Enabled: false } => "Выключены",
            _ => (rule.Sound ? "Со звуком" : "Без звука") +
                 (rule.Repeat ? $" · через {rule.DelayMinutes} мин" : " · без повтора")
        };
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly CashService _cash;
    private readonly Scope _defaults;
    private readonly List<Scope> _scopes;
    private Scope? _current;
    private bool _loading;

    internal static void UseTheme(Window window, Window owner)
    {
        foreach (object key in new object[] { "Canvas", "Panel", "Card", "Raised", "Ink", "Soft", "Bad",
            "Line", "Accent", "OnAccent", "Tint", "Warn", typeof(CheckBox), typeof(TextBox), typeof(Button),
            typeof(System.Windows.Controls.Primitives.ScrollBar) })
            if (owner.TryFindResource(key) is { } resource) window.Resources[key] = resource;
    }

    public ShipmentSettingsWindow(Window owner, CashService cash, Supplier? supplier = null)
    {
        Owner = owner;
        UseTheme(this, owner);
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height;
        _cash = cash;
        var saved = cash.Notifications;
        _defaults = new(null, "Общие настройки", saved.Defaults);
        _scopes = [_defaults, .. cash.Suppliers.Select(s => new Scope(s.Id, s.Name, saved.Suppliers.GetValueOrDefault(s.Id)))];
        Master.IsChecked = saved.Enabled;
        Quiet.IsChecked = saved.Quiet;
        From.Text = saved.QuietFrom.ToString("HH:mm", CultureInfo.InvariantCulture);
        Until.Text = saved.QuietUntil.ToString("HH:mm", CultureInfo.InvariantCulture);
        Scopes.ItemsSource = _scopes;
        Scopes.SelectedItem = _scopes.FirstOrDefault(s => s.Id == supplier?.Id) ?? _defaults;
        Scopes.ScrollIntoView(Scopes.SelectedItem);
        UpdateControls();
    }

    private void Scope_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || Scopes.SelectedItem is not Scope scope || scope == _current) return;
        if (_current != null && !ValidDelay())
        {
            Scopes.SelectedItem = _current;
            return;
        }
        _current = scope;
        DisplayRule();
    }

    private void DisplayRule()
    {
        if (_current == null) return;
        _loading = true;
        var rule = _current.Rule ?? _defaults.Rule!;
        ScopeTitle.Text = _current.Name;
        Active.Visibility = _current == _defaults ? Visibility.Collapsed : Visibility.Visible;
        Active.IsChecked = rule.Enabled;
        Sound.IsChecked = rule.Sound;
        Repeat.IsChecked = rule.Repeat;
        Delay.Text = rule.DelayMinutes.ToString();
        _loading = false;
        UpdateControls();
    }

    private static void Enable(UIElement element, bool on)
    {
        element.IsEnabled = on;
        element.Opacity = on ? 1 : 0.5;
    }

    private void UpdateControls()
    {
        Master.Content = Master.IsChecked == true ? "Включены" : "Выключены";
        Enable(Options, Master.IsChecked == true);
        Enable(Times, Quiet.IsChecked == true);
        Enable(RuleFields, Active.IsChecked == true);
        Enable(DelayRow, Repeat.IsChecked == true);
        Reset.Visibility = _current != _defaults && _current?.Rule != null ? Visibility.Visible : Visibility.Collapsed;
        Hint.Text = _current == _defaults ? "Действуют для всех поставщиков без отдельных настроек."
            : _current?.Rule == null ? "Действуют общие настройки. Изменения здесь коснутся только этого поставщика."
            : Active.IsChecked == true ? "Действуют отдельные настройки для этого поставщика."
            : "Накладные продолжат загружаться в кассу без всплывающих окон и звука.";
    }

    private void EditRule()
    {
        if (_loading || _current == null) return;
        var previous = _current.Rule ?? _defaults.Rule!;
        _current.Rule = new(Active.IsChecked == true, Sound.IsChecked == true, Repeat.IsChecked == true,
            int.TryParse(Delay.Text, out int value) && value is >= 1 and <= 1440 ? value : previous.DelayMinutes);
        Error.Text = "";
        UpdateControls();
    }

    private bool ValidDelay()
    {
        if (!Delay.IsEnabled || int.TryParse(Delay.Text, out int value) && value is >= 1 and <= 1440) return true;
        Error.Text = "Введите интервал от 1 до 1440 минут.";
        Delay.Focus();
        Delay.SelectAll();
        return false;
    }

    private void Rule_Click(object sender, RoutedEventArgs e) => EditRule();
    private void Delay_Changed(object sender, TextChangedEventArgs e) => EditRule();
    private void Master_Click(object sender, RoutedEventArgs e) => UpdateControls();
    private void Quiet_Click(object sender, RoutedEventArgs e) => UpdateControls();
    private void Listen_Click(object sender, RoutedEventArgs e) => System.Media.SystemSounds.Exclamation.Play();
    private void Preset_Click(object sender, RoutedEventArgs e) => Delay.Text = ((Button)sender).Content.ToString();

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null || _current == _defaults) return;
        _current.Rule = null;
        Error.Text = "";
        DisplayRule();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!ValidDelay()) return;
        var saved = _cash.Notifications;
        var from = saved.QuietFrom;
        var until = saved.QuietUntil;
        if (Quiet.IsChecked == true && Master.IsChecked == true &&
            (!TimeOnly.TryParseExact(From.Text.Trim(), "H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out from) ||
             !TimeOnly.TryParseExact(Until.Text.Trim(), "H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out until) ||
             from == until))
        {
            Error.Text = "Укажите разное время начала и конца в формате ЧЧ:ММ.";
            From.Focus();
            return;
        }
        var overrides = new Dictionary<Guid, ShipmentRule>(saved.Suppliers);
        foreach (var scope in _scopes)
            if (scope.Id is Guid id)
            {
                if (scope.Rule != null) overrides[id] = scope.Rule;
                else overrides.Remove(id);
            }
        try
        {
            _cash.SetNotifications(new ShipmentSettings
            {
                Enabled = Master.IsChecked == true, Defaults = _defaults.Rule!, Suppliers = overrides,
                Quiet = Quiet.IsChecked == true, QuietFrom = from, QuietUntil = until
            });
            DialogResult = true;
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            Error.Text = "Не удалось сохранить настройки на этом ПК. Повторите попытку.";
            Log.Warn("Касса: настройки уведомлений", ex);
        }
    }
}
