using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using OfficeChat.Models;
using OfficeChat.Services;

namespace OfficeChat.Views;

public partial class ShipmentWindow : Window, IStackedPopup
{
    private readonly Action<Supplier, string> _open;
    private readonly CashService _cash;
    private string _target = "";
    private readonly Dictionary<string, bool> _orders = new();
    public Supplier Supplier { get; }
    public bool IsClosing { get; private set; }

    public ShipmentWindow(Window owner, CashService cash, Supplier supplier, Action<Supplier, string> open)
    {
        ShipmentSettingsWindow.UseTheme(this, owner);
        InitializeComponent();
        _cash = cash;
        Supplier = supplier;
        _open = open;
    }

    public void Add(ExternalOrder order, bool repeat)
    {
        _orders[order.External] = repeat;
        _target = order.External;
        Refresh();
    }

    public void Refresh()
    {
        var pending = Supplier.PendingOrders.Where(o => _orders.ContainsKey(o.External) && CashService.IsShipment(o)).ToList();
        if (pending.Count == 0) { FadeOutAndClose(); return; }
        if (!pending.Any(o => o.External == _target)) _target = pending[0].External;
        SupplierName.Text = "КАССА   ·   " + Supplier.Name;
        Headline.Text = pending.Any(o => _orders[o.External])
            ? "Напоминание · оплата не внесена"
            : "Подготовьте деньги за товар";
        Orders.Text = string.Join(Environment.NewLine, pending.Select(o =>
            $"№{o.Number} · {Money.Format(o.ToPay)} · {o.Status}" +
            (o.ToPay != o.Sum ? $" (накладная {o.SumText})" : "")));
        Stale.Visibility = Supplier.SiteBalanceStale ? Visibility.Visible : Visibility.Collapsed;
        Total.Text = Money.Format(pending.Sum(o => o.ToPay));
    }

    public void FadeOutAndClose()
    {
        if (IsClosing) return;
        IsClosing = true;
        Close();
    }

    private void Dismiss_Click(object sender, RoutedEventArgs e) => FadeOutAndClose();

    private void Snooze_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (Button)sender, Placement = PlacementMode.Bottom };
        foreach (var minutes in new[] { 10, 30, 60 })
        {
            var item = new MenuItem { Header = $"На {minutes} мин" };
            item.Click += (_, _) =>
            {
                if (IsClosing) return;
                _cash.SnoozeShipments(Supplier, _orders.Keys, minutes);
                FadeOutAndClose();
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        FadeOutAndClose();
        _open(Supplier, _target);
    }
}
