using System.Windows;
using OfficeChat.Models;
using OfficeChat.Services;

namespace OfficeChat.Views;

public partial class ShipmentWindow : Window, IStackedPopup
{
    private readonly Action<Supplier, string> _open;
    private string _target = "";
    private readonly Dictionary<string, bool> _orders = new();
    public Supplier Supplier { get; }
    public bool IsClosing { get; private set; }

    public ShipmentWindow(Supplier supplier, Action<Supplier, string> open)
    {
        InitializeComponent();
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
            $"№{o.Number} · {o.SumText} · {o.StatusText}" + (_orders[o.External] ? " · прошло 50 мин" : "")));
        Total.Text = Money.Format(pending.Sum(o => o.ToPay));
    }

    public void FadeOutAndClose()
    {
        if (IsClosing) return;
        IsClosing = true;
        Close();
    }

    private void Dismiss_Click(object sender, RoutedEventArgs e) => FadeOutAndClose();

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        FadeOutAndClose();
        _open(Supplier, _target);
    }
}
