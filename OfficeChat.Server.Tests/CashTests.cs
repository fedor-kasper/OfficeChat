using System.Net;
using OfficeChat.Models;
using OfficeChat.Services;
using Xunit;

namespace OfficeChat.Server.Tests;

public class CashTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "officechat-cash-" + Guid.NewGuid().ToString("N"));
    private readonly FakeNetwork _network = new();
    private readonly List<CashService> _services = new();

    public void Dispose()
    {
        foreach (var service in _services) service.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_folder, true); } catch (IOException) { }
    }

    private CashService Create(string name, string code = "магазин-1", ISupplierSite? site = null,
        Func<CashOperation, ISupplierSite?>? localSite = null)
    {
        var settings = new AppSettings { DisplayName = name, CashMode = true, CashCode = code };
        var service = new CashService(settings, Path.Combine(_folder, name + ".db"), () => _network.Join(), _network.Context, site)
            { AutoSync = false, LocalSite = localSite };
        service.Start();
        _services.Add(service);
        return service;
    }

    /// <summary>Несколько раундов обмена «я здесь», пока всё не разойдётся.</summary>
    private void Sync(int rounds = 3)
    {
        for (var i = 0; i < rounds; i++)
        {
            foreach (var service in _services) service.SyncNow();
            _network.Pump();
        }
    }

    [Theory]
    [InlineData("672.34", 67234L)]
    [InlineData("672,34", 67234L)]
    [InlineData("1 234", 123400L)]
    [InlineData("700 р", 70000L)]
    [InlineData("700руб.", 70000L)]
    [InlineData("0,5", 50L)]
    [InlineData("1.234", null)]
    [InlineData("-5", null)]
    [InlineData("abc", null)]
    [InlineData("", null)]
    public void Money_is_parsed_in_kopecks(string text, long? expected) => Assert.Equal(expected, Money.Parse(text));

    [Fact]
    public void Money_is_formatted_in_russian()
    {
        Assert.Equal("1 234,56 ₽", Money.Format(123456).Replace(' ', ' ').Replace(' ', ' '));
        Assert.Equal("+27,66 ₽", Money.FormatSigned(2766));
        Assert.Equal("−20,00 ₽", Money.FormatSigned(-2000));
    }

    [Fact]
    public void Delivery_return_payout_and_cancel_make_the_balance()
    {
        var cash = Create("Касса");
        var milk = cash.AddSupplier("Молочный завод");

        cash.RecordDelivery(milk, due: 67234, paid: 70000, "");   // излишек +27,66
        cash.RecordReturn(milk, 15000, "просрочка");             // возврат +150
        cash.RecordPayout(milk, 10000, "учли в накладной");      // погашение −100
        var wrong = cash.RecordDelivery(milk, 50000, 60000, "");  // ошибка +100…
        Assert.Equal(2766 + 15000 - 10000 + 10000, milk.Balance);

        cash.Cancel(milk.Entries.Single(e => e.Operation.Id == wrong.Id), "ошиблись суммой"); // …отменили
        Assert.Equal(2766 + 15000 - 10000, milk.Balance);
        Assert.Equal(4, milk.Entries.Count); // отменённая запись остаётся в истории
        Assert.Equal(milk.Balance, cash.Total);
        Assert.False(milk.CanRemove);
    }

    [Fact]
    public void Cash_and_card_methods_sync_with_exact_amounts()
    {
        var first = Create("Первый");
        var second = Create("Второй");
        var supplier = first.AddSupplier("Авторусь");
        first.RecordDelivery(supplier, 17202, 17202, "", "autorus:order:1", CashPaymentMethod.Card);
        first.RecordDelivery(supplier, 17202, 20000, "", "autorus:order:2", CashPaymentMethod.Cash);
        Sync();
        var received = Assert.Single(second.Suppliers);
        Assert.Equal(2798, received.Balance);
        Assert.Equal(CashPaymentMethod.Card, received.Entries.Single(e => e.Operation.External.EndsWith(":1")).Operation.PaymentMethod);
        Assert.Equal(CashPaymentMethod.Cash, received.Entries.Single(e => e.Operation.External.EndsWith(":2")).Operation.PaymentMethod);
    }

    [Fact]
    public void Journal_survives_restart()
    {
        var cash = Create("Касса");
        var bread = cash.AddSupplier("Хлебозавод");
        cash.RecordDelivery(bread, 98010, 100000, "");
        cash.Rename(bread, "Хлебозавод №1");
        cash.Dispose();
        _services.Remove(cash);

        var again = Create("Касса");
        var restored = Assert.Single(again.Suppliers);
        Assert.Equal("Хлебозавод №1", restored.Name);
        Assert.Equal(1990, restored.Balance);
    }

    [Fact]
    public void Computers_with_the_same_code_share_the_journal()
    {
        var first = Create("Касса 1");
        var second = Create("Касса 2");
        var other = Create("Чужая касса", code: "другой код");

        var milk = first.AddSupplier("Молочный завод");
        first.RecordDelivery(milk, 67234, 70000, "");
        Sync();

        var seen = Assert.Single(second.Suppliers);
        Assert.Equal("Молочный завод", seen.Name);
        Assert.Equal(2766, seen.Balance);
        Assert.Empty(other.Suppliers); // другой код — ничего не видно

        // Записи с обоих компьютеров, в том числе отмена чужой записи.
        second.RecordReturn(seen, 5000, "");
        second.Cancel(seen.Entries[0], "не та накладная");
        first.RecordPayout(milk, 1000, "");
        Sync();

        Assert.Equal(5000 - 1000, milk.Balance);
        Assert.Equal(milk.Balance, seen.Balance);
        Assert.All(new[] { first, second }, s => Assert.All(s.Peers, p => Assert.True(p.InSync)));
    }

    [Fact]
    public void Lost_packets_and_late_computers_catch_up()
    {
        var first = Create("Касса 1");
        var milk = first.AddSupplier("Молочный завод");
        for (var i = 0; i < 60; i++) first.RecordDelivery(milk, 10000, 10100, $"накладная {i}");

        // Второй компьютер включили позже, и сеть теряет каждый третий пакет.
        _network.DropEvery = 3;
        var second = Create("Касса 2");
        var third = Create("Касса 3");
        Sync(rounds: 10);

        Assert.All(new[] { second, third }, s => Assert.Equal(6000, Assert.Single(s.Suppliers).Balance));
    }

    // ---- Сайт поставщика ----

    [Fact]
    public async Task Muting_is_local_and_does_not_replay_shipments_or_hide_invoices()
    {
        var site = new FakeSite();
        var first = Create("desk", site: site);
        var other = Create("other", site: site);
        var supplier = first.AddSupplier("Фаворит");
        first.Link(supplier, "shop", "secret", DateTime.Today, FavoritSite.Id);
        Sync();
        var events = new List<string>();
        first.ShipmentDue += (_, order, _) => events.Add(order.Number);
        other.ShipmentDue += (_, _, _) => events.Add("other");
        first.SetNotifications(new ShipmentSettings
        {
            Suppliers = new() { [supplier.Id] = new(Enabled: false) }
        });
        site.Orders.Add(new("one", DateTime.Today, "Отгружен", 150));
        await first.RefreshSitesAsync();
        await other.RefreshSitesAsync();
        Assert.Equal("other", Assert.Single(events));
        Assert.Single(supplier.PendingOrders);
        first.SetNotifications(new());
        await first.RefreshSitesAsync();
        first.CheckShipmentReminders(DateTimeOffset.UtcNow.AddHours(2));
        Assert.Single(events);
        site.Orders.Add(new("two", DateTime.Today, "Отгружен", 155));
        await first.RefreshSitesAsync();
        Assert.Equal(new[] { "other", "two" }, events);
        first.SetNotifications(new() { Enabled = false });
        first.SetNotifications(new());
        first.CheckShipmentReminders(DateTimeOffset.UtcNow.AddHours(2));
        Assert.Equal(2, events.Count);
    }

    [Fact]
    public async Task Supplier_delay_and_sound_survive_restart_and_override_defaults()
    {
        var site = new FakeSite();
        var cash = Create("desk", site: site);
        var supplier = cash.AddSupplier("Поставщик");
        cash.Link(supplier, "shop", "secret", DateTime.Today);
        var events = new List<bool>();
        cash.ShipmentDue += (_, _, repeat) => events.Add(repeat);
        site.Orders.Add(new("one", DateTime.Today, "Отгружен", 150));
        await cash.RefreshSitesAsync();
        cash.SetNotifications(new()
        {
            Defaults = new(Repeat: false),
            Suppliers = new() { [supplier.Id] = new(Sound: false, DelayMinutes: 12) }
        });
        cash.Dispose();
        _services.Remove(cash);
        var restarted = Create("desk", site: site);
        restarted.ShipmentDue += (_, _, repeat) => events.Add(repeat);
        Assert.False(restarted.Notifications.For(supplier.Id).Sound);
        Assert.False(restarted.Notifications.For(Guid.NewGuid()).Repeat);
        Assert.Throws<ArgumentOutOfRangeException>(() => restarted.SetNotifications(new() { Defaults = new(DelayMinutes: 0) }));
        await restarted.RefreshSitesAsync();
        restarted.CheckShipmentReminders(DateTimeOffset.UtcNow.AddMinutes(11));
        Assert.False(Assert.Single(events));
        restarted.CheckShipmentReminders(DateTimeOffset.UtcNow.AddMinutes(13));
        restarted.CheckShipmentReminders(DateTimeOffset.UtcNow.AddHours(3));
        Assert.Equal(new[] { false, true }, events);
    }

    [Fact]
    public async Task Quiet_hours_defer_unpaid_shipments_and_snooze_replaces_the_automatic_repeat()
    {
        var site = new FakeSite();
        var cash = Create("desk", site: site);
        var supplier = cash.AddSupplier("Поставщик");
        cash.Link(supplier, "shop", "secret", DateTime.Today);
        var events = new List<(string, bool)>();
        cash.ShipmentDue += (_, o, repeat) => events.Add((o.Number, repeat));
        var clock = TimeOnly.FromDateTime(DateTime.Now);
        var settings = new ShipmentSettings
        {
            Quiet = true, QuietFrom = clock.AddHours(-1), QuietUntil = clock.AddHours(1),
            Defaults = new(DelayMinutes: 5)
        };
        cash.SetNotifications(settings);
        site.Orders.Add(new("paid", DateTime.Today, "Отгружен", 150));
        site.Orders.Add(new("open", DateTime.Today, "Отгружен", 200));
        await cash.RefreshSitesAsync();
        cash.RecordDelivery(supplier, 150, 150, "", site.Orders[0].External);
        Assert.Empty(events);
        cash.SetNotifications(settings with { Quiet = false });
        cash.CheckShipmentReminders(DateTimeOffset.UtcNow);
        Assert.Equal(("open", false), Assert.Single(events));
        cash.SnoozeShipments(supplier, [site.Orders[1].External], 15);
        cash.CheckShipmentReminders(DateTimeOffset.UtcNow.AddMinutes(7));
        Assert.Single(events);
        cash.CheckShipmentReminders(DateTimeOffset.UtcNow.AddMinutes(16));
        cash.CheckShipmentReminders(DateTimeOffset.UtcNow.AddHours(2));
        Assert.Equal(new[] { ("open", false), ("open", true) }, events);
    }

    [Fact]
    public void Overnight_quiet_time_ends_at_the_selected_minute()
    {
        var settings = new ShipmentSettings { Quiet = true, QuietFrom = new(22, 30), QuietUntil = new(7, 0) };
        Assert.True(settings.IsQuiet(new TimeOnly(22, 30)));
        Assert.True(settings.IsQuiet(new TimeOnly(1, 0)));
        Assert.False(settings.IsQuiet(new TimeOnly(7, 0)));
    }

    [Fact]
    public async Task Manual_snooze_survives_restart_even_when_automatic_repeats_are_disabled()
    {
        var site = new FakeSite();
        var cash = Create("desk", site: site);
        cash.SetNotifications(new() { Defaults = new(Repeat: false) });
        var events = new List<string>();
        cash.ShipmentDue += (_, order, _) => events.Add(order.Number);
        cash.Link(cash.AddSupplier("Поставщик"), "shop", "secret", DateTime.Today);
        var supplier = Assert.Single(cash.Suppliers);
        site.Orders.Add(new("one", DateTime.Today, "Отгружен", 150));
        site.Orders.Add(new("two", DateTime.Today, "Отгружен", 200));
        await cash.RefreshSitesAsync();
        Assert.Equal(2, events.Count);
        cash.SnoozeShipments(supplier, [site.Orders[0].External], 10);
        cash.Dispose();
        _services.Remove(cash);
        var restarted = Create("desk", site: site);
        restarted.ShipmentDue += (_, order, _) => events.Add(order.Number);
        await restarted.RefreshSitesAsync();
        restarted.CheckShipmentReminders(DateTimeOffset.UtcNow.AddMinutes(9));
        Assert.Equal(2, events.Count);
        restarted.CheckShipmentReminders(DateTimeOffset.UtcNow.AddMinutes(11));
        restarted.CheckShipmentReminders(DateTimeOffset.UtcNow.AddHours(3));
        Assert.Equal(new[] { "one", "two", "one" }, events);
    }

    [Fact]
    public async Task Old_alert_deadlines_are_kept_without_repeating_the_first_notification()
    {
        var site = new FakeSite();
        var cash = Create("desk", site: site);
        var supplier = cash.AddSupplier("Поставщик");
        cash.Link(supplier, "shop", "secret", DateTime.Today);
        site.Orders.Add(new("one", DateTime.Today, "Отгружен", 150));
        site.Orders.Add(new("two", DateTime.Today, "Отгружен", 200));
        await cash.RefreshSitesAsync();
        cash.Dispose();
        _services.Remove(cash);
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Combine(_folder, "desk.db")))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "INSERT OR REPLACE INTO cash_local(supplier,alerts) VALUES($id,$alerts)";
            command.Parameters.AddWithValue("$id", supplier.Id.ToString());
            command.Parameters.AddWithValue("$alerts", System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, DateTimeOffset?>
            {
                [site.Orders[0].External] = DateTimeOffset.UtcNow.AddMinutes(20),
                [site.Orders[1].External] = null
            }));
            command.ExecuteNonQuery();
        }
        var restarted = Create("desk", site: site);
        var events = new List<(string, bool)>();
        restarted.ShipmentDue += (_, order, repeat) => events.Add((order.Number, repeat));
        await restarted.RefreshSitesAsync();
        restarted.CheckShipmentReminders(DateTimeOffset.UtcNow.AddMinutes(19));
        Assert.Empty(events);
        restarted.CheckShipmentReminders(DateTimeOffset.UtcNow.AddMinutes(21));
        Assert.Equal(("one", true), Assert.Single(events));
    }

    [Fact]
    public async Task Cached_unpaid_shipment_can_remind_after_restart_before_next_site_response()
    {
        var site = new FakeSite();
        site.Orders.Add(new("one", DateTime.Today, "Отгружен", 150));
        var cash = Create("desk", site: site);
        cash.ShipmentDue += (_, _, _) => { };
        cash.Link(cash.AddSupplier("Поставщик"), "shop", "secret", DateTime.Today);
        await cash.RefreshSitesAsync();
        cash.Dispose();
        _services.Remove(cash);
        var restarted = Create("desk");
        var events = new List<bool>();
        restarted.ShipmentDue += (_, _, repeat) => events.Add(repeat);
        Assert.Single(Assert.Single(restarted.Suppliers).PendingOrders);
        restarted.CheckShipmentReminders(DateTimeOffset.UtcNow.AddMinutes(51));
        restarted.CheckShipmentReminders(DateTimeOffset.UtcNow.AddMinutes(60));
        Assert.True(Assert.Single(events));
    }

    [Fact]
    public async Task Shipment_reminds_once_after_restart_and_keeps_manual_entry_per_supplier()
    {
        var site = new FakeSite();
        site.Orders.Add(new("old", DateTime.Today.AddDays(-2), "Продан", 500) { ForumStatus = 100 });
        site.Orders.Add(new("ready", DateTime.Today, "Готов к погрузке", 700) { ForumStatus = 90 });
        site.Orders.Add(new("new", DateTime.Today, "Создан", 900));
        var events = new List<(string, bool)>();
        var cash = Create("desk", site: site);
        cash.ShipmentDue += (_, order, repeat) => events.Add((order.Number, repeat));
        var supplier = cash.AddSupplier("Форум");
        Assert.False(cash.ManualEntry(supplier));
        cash.SetManualEntry(supplier, true);
        Assert.False(cash.ManualEntry(cash.AddSupplier("Другой")));
        cash.Link(supplier, "shop", "secret", DateTime.Today.AddDays(-5));
        await cash.RefreshSitesAsync();
        cash.CheckShipmentReminders(DateTimeOffset.UtcNow.AddMinutes(49));
        Assert.Equal(("ready", false), Assert.Single(events));
        cash.Stop();
        cash.CheckShipmentReminders(DateTimeOffset.UtcNow.AddMinutes(51));
        Assert.Single(events);
        cash.Dispose();
        _services.Remove(cash);
        var restarted = Create("desk", site: site);
        restarted.ShipmentDue += (_, order, repeat) => events.Add((order.Number, repeat));
        await restarted.RefreshSitesAsync();
        Assert.True(restarted.ManualEntry(restarted.Suppliers.Single(s => s.Name == "Форум")));
        Assert.Single(events);
        restarted.CheckShipmentReminders(DateTimeOffset.UtcNow.AddMinutes(51));
        restarted.CheckShipmentReminders(DateTimeOffset.UtcNow.AddHours(2));
        Assert.Equal(new[] { ("ready", false), ("ready", true) }, events);
    }

    [Fact]
    public async Task Shipment_payment_sync_stops_both_reminders()
    {
        var site = new FakeSite();
        var first = Create("one", site: site);
        var second = Create("two", site: site);
        var notices = new List<string>();
        first.ShipmentDue += (_, _, _) => notices.Add("one");
        second.ShipmentDue += (_, _, _) => notices.Add("two");
        var supplier = first.AddSupplier("Фаворит");
        first.Link(supplier, "shop", "secret", DateTime.Today, FavoritSite.Id);
        Sync();
        var order = new ExternalOrder("1", DateTime.Today, "Отгружен", 300) { ExternalKey = "favorit:order:1" };
        site.Orders.Add(order);
        await first.RefreshSitesAsync();
        await second.RefreshSitesAsync();
        Assert.Equal(new[] { "one", "two" }, notices);
        first.RecordDelivery(supplier, 300, 300, "Оплачено", order.External);
        Sync();
        first.CheckShipmentReminders(DateTimeOffset.UtcNow.AddHours(1));
        second.CheckShipmentReminders(DateTimeOffset.UtcNow.AddHours(1));
        Assert.Equal(2, notices.Count);
    }

    private sealed class FakeSite : ISupplierSite
    {
        public List<ExternalOrder> Orders { get; } = new();
        public List<ExternalReturn> Returns { get; } = new();
        public long? Balance { get; set; }
        public int Calls { get; private set; }
        public string? Error { get; set; }
        public (string Login, string Password, DateTime Since)? Last { get; private set; }

        public Task<SiteData> FetchAsync(string login, string password, DateTime since, CancellationToken cancel, SiteDebug? debug = null)
        {
            Calls++;
            Last = (login, password, since);
            if (Error != null) throw new SiteException(Error);
            return Task.FromResult(new SiteData(Orders.ToList(), Returns.ToList()) { Balance = Balance });
        }
    }

    [Fact]
    public async Task Verified_STparts_session_updates_only_that_supplier_and_publishes_to_other_tills()
    {
        var other = new FakeSite { Balance = 101 };
        var st = new FakeSite { Balance = -200, Error = "STparts показывает форму входа" };
        var owner = Create("main", localSite: link => link.Name == SupplierInvoices.StParts ? st : other);
        var receiver = Create("viewer");
        owner.Link(owner.AddSupplier("Другой"), "trinity", "", DateTime.Today, SupplierInvoices.Trinity);
        var supplier = owner.AddSupplier("STparts");
        owner.Link(supplier, "stparts", "", DateTime.Today, SupplierInvoices.StParts);
        Assert.Contains("форму входа", supplier.SiteStatus);
        var before = other.Calls;
        st.Error = null;
        st.Orders.Add(new("ST1", DateTime.Today, "Отгружен", 300) { ExternalKey = "stparts:invoice:ST1", Remaining = 200 });
        await owner.RefreshConnectedSiteAsync(supplier);
        Sync();
        var seen = receiver.Suppliers.Single(s => s.Name == "STparts");
        Assert.Equal(200, Assert.Single(seen.PendingOrders).ToPay);
        Assert.Equal(-200, seen.SiteBalance);
        st.Orders.Clear();
        await owner.RefreshFromPanelAsync(supplier);
        Sync();
        Assert.Empty(seen.PendingOrders);
        Assert.Equal(before, other.Calls);
    }

    [Fact]
    public async Task Login_can_be_on_a_different_computer_for_each_supplier()
    {
        var a = new FakeSite { Balance = 101 };
        var b = new FakeSite { Balance = 202 };
        var first = Create("owner", localSite: link => link.Name == SupplierInvoices.Trinity ? a : null);
        var second = Create("browser", localSite: link => link.Name == SupplierInvoices.EuroAuto ? b : null);
        var receiver = Create("third");
        first.Link(first.AddSupplier("A"), "trinity", "", DateTime.Today, SupplierInvoices.Trinity);
        first.Link(first.AddSupplier("B"), "euro", "", DateTime.Today, SupplierInvoices.EuroAuto);
        Sync();
        await second.RefreshSitesAsync();
        Sync();
        await receiver.RefreshSitesAsync();
        foreach (var service in _services)
        {
            Assert.Equal(101, service.Suppliers.Single(s => s.Name == "A").SiteBalance);
            Assert.Equal(202, service.Suppliers.Single(s => s.Name == "B").SiteBalance);
        }
        Assert.Equal("", a.Last?.Password);
        Assert.Equal("", b.Last?.Password);
    }

    [Fact]
    public async Task Password_site_waits_for_its_origin_even_before_first_report()
    {
        var site = new FakeSite { Error = "Временно нет доступа" };
        var owner = Create("main", site: site);
        var other = Create("reader");
        owner.Link(owner.AddSupplier("Фаворит"), "example", "secret", DateTime.Today, FavoritSite.Id);
        Sync();
        var supplier = Assert.Single(other.Suppliers);
        await other.RefreshSitesAsync();
        Assert.Contains("Ждём обновления от кассы", supplier.SiteStatus);
        site.Error = null;
        site.Balance = 400;
        site.Orders.Add(new("42", DateTime.Today, "Отгружен", 333) { ExternalKey = "favorit:order:42" });
        await owner.RefreshSitesAsync();
        Sync();
        Assert.Equal(400, supplier.SiteBalance);
        Assert.Equal("42", Assert.Single(supplier.PendingOrders).Number);
    }

    [Fact]
    public async Task Browser_session_on_one_till_supplies_others_and_remote_payment_cancels_the_alert()
    {
        var site = new FakeSite { Balance = -12500 };
        var first = Create("source", site: site);
        var second = Create("receiver");
        var outside = Create("outside", code: "other");
        var events = new List<bool>();
        second.ShipmentDue += (_, _, repeat) => events.Add(repeat);
        var supplier = first.AddSupplier("STparts");
        first.Link(supplier, "stparts", "", DateTime.Today, SupplierInvoices.StParts);
        Sync();
        var seen = Assert.Single(second.Suppliers);
        Assert.True(seen.SiteLoaded);
        Assert.Empty(seen.PendingOrders);
        site.Orders.Add(new("ST001", DateTime.Today, "Отгружен", 55000)
            { Remaining = 12500, ExternalKey = "stparts:invoice:ST001" });
        var before = site.Calls;
        await second.RefreshFromPanelAsync(seen);
        Sync();
        Assert.Equal(before + 1, site.Calls);
        await second.RefreshSitesAsync();
        Assert.Equal(before + 1, site.Calls);
        Assert.Contains("Получено от", seen.SiteStatus);
        Assert.False(seen.SiteBalanceStale);
        Assert.Equal(-12500, seen.SiteBalance);
        var order = Assert.Single(seen.PendingOrders);
        Assert.Equal(55000, order.Sum);
        Assert.Equal(12500, order.ToPay);
        Assert.False(Assert.Single(events));
        Assert.Empty(outside.Suppliers);
        Assert.Empty(seen.Entries);
        second.RecordDelivery(seen, order.Sum, order.ToPay, "", order.External, CashPaymentMethod.Card);
        Sync();
        Assert.Empty(supplier.PendingOrders);
        Assert.Equal(-42500, supplier.Balance);
        await first.RefreshSitesAsync();
        Sync();
        second.CheckShipmentReminders(DateTimeOffset.UtcNow.AddHours(1));
        Assert.Single(events);
        Assert.Empty(seen.PendingOrders);
        Assert.Single(seen.Entries);
    }

    [Fact]
    public async Task Cached_browser_report_survives_restart_but_not_relink_and_does_not_repeat_alert()
    {
        var site = new FakeSite { Balance = 2300 };
        site.Orders.Add(new("001", DateTime.Today, "Отгружен", 150) { ExternalKey = "abstd:invoice:001" });
        var first = Create("publisher", site: site);
        var supplier = first.AddSupplier("АБС");
        first.Link(supplier, "0001", "", DateTime.Today, AbsReport.Id);
        var second = Create("desk");
        var events = new List<bool>();
        second.ShipmentDue += (_, _, repeat) => events.Add(repeat);
        Sync();
        Assert.False(Assert.Single(events));
        second.Dispose();
        _services.Remove(second);
        var restarted = Create("desk");
        restarted.ShipmentDue += (_, _, repeat) => events.Add(repeat);
        var restored = Assert.Single(restarted.Suppliers);
        Assert.True(restored.SiteBalanceStale);
        Assert.Single(restored.PendingOrders);
        Assert.Equal(2300, restored.SiteBalance);
        Sync();
        Assert.False(restored.SiteBalanceStale);
        Assert.Single(events);
        restarted.CheckShipmentReminders(DateTimeOffset.UtcNow.AddMinutes(51));
        Assert.Equal(new[] { false, true }, events);
        site.Error = "Сеанс завершён";
        await first.RefreshSitesAsync();
        Sync();
        Assert.True(restored.SiteBalanceStale);
        Assert.Single(restored.PendingOrders);
        first.Link(supplier, "0002", "", DateTime.Today, AbsReport.Id);
        Sync();
        Assert.False(restored.SiteLoaded);
        Assert.Empty(restored.PendingOrders);
        Assert.Null(restored.SiteBalance);
    }

    [Fact]
    public async Task Large_report_is_atomic_and_retries_dropped_packets_including_an_empty_replacement()
    {
        var site = new FakeSite();
        var first = Create("provider", site: site);
        var supplier = first.AddSupplier("Тринити");
        first.Link(supplier, "trinity", "", DateTime.Today, SupplierInvoices.Trinity);
        var second = Create("viewer");
        Sync();
        var seen = Assert.Single(second.Suppliers);
        var sizes = new List<int>();
        second.Changed += () => sizes.Add(seen.PendingOrders.Count);
        for (int n = 0; n < 800; n++)
        {
            var number = Guid.NewGuid().ToString("N");
            site.Orders.Add(new(number, DateTime.Today, "Отгружен", n + 1) { ExternalKey = "trinity-parts:invoice:" + number });
        }
        _network.Offline = true;
        await first.RefreshSitesAsync();
        Sync();
        Assert.Empty(seen.PendingOrders);
        _network.Offline = false;
        _network.DropEvery = 7;
        Sync(50);
        _network.DropEvery = 0;
        Sync();
        Assert.Equal(800, seen.PendingOrders.Count);
        Assert.All(sizes, count => Assert.True(count == 0 || count == 800));
        site.Orders.Clear();
        await first.RefreshSitesAsync();
        Sync();
        Assert.Empty(seen.PendingOrders);
        Assert.True(seen.SiteLoaded);
    }

    [Fact]
    public async Task Site_orders_wait_for_payment_and_credited_returns_go_to_balance()
    {
        var site = new FakeSite();
        var today = DateTime.Today;
        site.Orders.Add(new ExternalOrder("50000011", today.AddHours(13), "Выдан", 1250000));
        site.Orders.Add(new ExternalOrder("50000012", today.AddHours(11), "Выдан", 979980));
        site.Orders.Add(new ExternalOrder("50000013", today.AddHours(9), "Аннулирован", 0));
        site.Orders.Add(new ExternalOrder("50000014", today.AddDays(-3), "Выдан", 50000)); // до начала учёта
        site.Returns.Add(new ExternalReturn("60000011", today, "Поставлен на баланс", "Отказ клиента", "0", 123450));
        site.Returns.Add(new ExternalReturn("60000012", today, "Согласование", "Отказ клиента", "0", 99900));
        site.Returns.Add(new ExternalReturn("60000013", today.AddDays(-5), "Поставлен на баланс", "Отказ клиента", "0", 10000));

        var cash = Create("Касса", site: site);
        var forum = cash.AddSupplier("Форум-Авто");
        cash.SetBalance(forum, 500000, "начинаем учёт");            // корректировка: было 5000 ₽
        cash.Link(forum, "shop-1", "пароль!", today);
        await cash.RefreshSitesAsync();

        Assert.Equal(("shop-1", "пароль!", today), site.Last);
        Assert.Equal("пароль!", cash.PasswordOf(forum));
        Assert.DoesNotContain("пароль!", forum.Link!.Secret); // в журнале — только зашифрованный
        // Ожидают оплаты два заказа за сегодня; аннулированный и старый — нет.
        Assert.Equal(new[] { "50000012", "50000011" }, forum.PendingOrders.Select(o => o.Number));
        // Возврат «Поставлен на баланс» — сразу плюс к балансу; на согласовании и старый — нет.
        Assert.Equal(500000 + 123450, forum.Balance);

        // Оплатили заказ: по накладной 9 799,80, выдали 9 800 — он больше не ждёт.
        var order = forum.PendingOrders[0];
        cash.RecordDelivery(forum, order.Sum, 980000, "", order.External);
        Assert.Equal(500000 + 123450 + 20, forum.Balance);
        cash.SkipOrder(forum, forum.PendingOrders[0], "оплачен картой");
        Assert.Empty(forum.PendingOrders);

        // Повторное обновление не учитывает возврат второй раз.
        await cash.RefreshSitesAsync();
        Assert.Equal(500000 + 123450 + 20, forum.Balance);
        Assert.Empty(forum.PendingOrders);

        // Отменили запись об оплате — заказ снова ждёт.
        cash.Cancel(forum.Entries.Single(e => e.Operation.Kind == CashKind.Delivery), "не тот заказ");
        Assert.Single(forum.PendingOrders);
    }

    [Fact]
    public async Task Same_return_from_two_computers_counts_once()
    {
        var site = new FakeSite();
        var first = Create("Касса 1", site: site);
        var second = Create("Касса 2", site: site);
        var forum = first.AddSupplier("Форум-Авто");
        first.Link(forum, "shop-1", "secret", DateTime.Today);
        Sync();
        var seen = Assert.Single(second.Suppliers);
        Assert.Equal("secret", second.PasswordOf(seen)); // тот же код кассы — пароль расшифровывается и там

        // Возврат появился, когда связи между кассами не было: обе записали его.
        site.Returns.Add(new ExternalReturn("60000011", DateTime.Today, "Поставлен на баланс", "Отказ клиента", "0", 123450));
        _network.Offline = true;
        await first.RefreshSitesAsync();
        await second.RefreshSitesAsync();
        _network.Offline = false;
        Sync();

        Assert.Equal(123450, forum.Balance);
        Assert.Equal(123450, seen.Balance);
        Assert.Single(forum.Entries, e => e.IsDuplicate);
    }

    [Fact]
    public async Task Site_error_is_shown_to_the_cashier()
    {
        var site = new FakeSite { Error = "Сайт не пустил: проверьте логин и пароль" };
        var cash = Create("Касса", site: site);
        var forum = cash.AddSupplier("Форум-Авто");
        cash.Link(forum, "shop-1", "wrong", DateTime.Today);
        await cash.RefreshSitesAsync();
        Assert.Contains("проверьте логин и пароль", forum.SiteStatus);
    }

    [Fact]
    public void Balance_correction_sets_the_balance_from_that_moment()
    {
        var cash = Create("Касса");
        var milk = cash.AddSupplier("Молочный завод");
        cash.RecordReturn(milk, 10000, "");
        cash.SetBalance(milk, 250000, "сверка с поставщиком");
        cash.RecordDelivery(milk, 67234, 70000, "");
        Assert.Equal(250000 + 2766, milk.Balance);
        Assert.Equal(240000, milk.Entries[1].Delta);
    }

    [Fact]
    public void Forum_auto_pages_are_parsed()
    {
        const string archive = """
            <p>Страниц(139):&nbsp;<input type="text" name="page" value="1"></p>
            <h1>Архив заказов</h1><table><tbody>
            <tr><td class="th">Заказ</td><td class="th">Дата</td><td class="th">Статус заказа</td><td class="th">Сумма</td></tr>
            <tr class="w"><td class="td" align="center"><a href="https://itrade.forum-auto.ru/shop/paid_view.html?paid=1001">50000001</a></td><td class="td" align="center">20.11.2026 13:08:02</td><td class="td">Выдан</td><td class="td">12500.00</td><td class="td">MSK</td></tr>
            <tr class="w"><td class="td" align="center"><a href="https://itrade.forum-auto.ru/shop/paid_view.html?paid=1002">50000002</a></td><td class="td" align="center">17.11.2026 14:22:06</td><td class="td">Аннулирован</td><td class="td">0.00</td></tr>
            </tbody></table><table><tbody>
            <tr class="w"><td class="td" align="center"><a href="https://itrade.forum-auto.ru/shop/paid_view.html?did=50000003">50000003</a> </td><td class="td">17.11.2026 21:52:08</td><td class="td">Выдан</td><td class="td">0</td></tr>
            </tbody></table>
            """;
        var orders = ForumAutoParser.ParseOrders(archive);
        Assert.Equal(2, orders.Count); // документ без заказа (did=…) пропущен
        Assert.Equal(new ExternalOrder("50000001", new DateTime(2026, 11, 20, 13, 8, 2), "Выдан", 1250000), orders[0]);
        Assert.Equal(139, ForumAutoParser.PageCount(archive));
        Assert.False(ForumAutoParser.IsLoginPage(archive));

        const string returns = """
            <h1>Возвраты</h1><table><tbody><tr><td class="th">Ключ</td></tr>
            <tr class="w">    <td class="td"><a href="https://itrade.forum-auto.ru/shop/returns/60000001.html">60000001</a></td>    <td class="td">60000001</td>    <td class="td">20.11.2026</td>    <td class="td">Imsync Imsync</td>    <td class="td">Поставлен на баланс</td>    <td class="td">Отказ клиента</td>    <td class="td">0</td>    <td class="td">1234.5</td></tr>
            <tr class="w">    <td class="td"><a href="https://itrade.forum-auto.ru/shop/returns/60000002.html">60000002</a></td>    <td class="td">28 Ч</td>    <td class="td">04.12.2018</td>    <td class="td">Неизвестно </td>    <td class="td">Аннулирован</td>    <td class="td">Отказ клиента</td>    <td class="td">20</td>    <td class="td">999.99</td></tr>
            </tbody></table>
            """;
        var parsed = ForumAutoParser.ParseReturns(returns);
        Assert.Equal(2, parsed.Count);
        Assert.Equal(new ExternalReturn("60000001", new DateTime(2026, 11, 20), "Поставлен на баланс", "Отказ клиента", "0", 123450), parsed[0]);
        Assert.True(CashService.IsCreditedReturn(parsed[0]));
        Assert.False(CashService.IsCreditedReturn(parsed[1]));

        const string login = """<form><input type="hidden" name="csrf_token" value="abc123"><input type="password" name="password"></form>""";
        Assert.True(ForumAutoParser.IsLoginPage(login));
        Assert.Equal("abc123", ForumAutoParser.CsrfToken(login));
    }

    [Fact]
    public void Forum_auto_parser_tolerates_raw_markup()
    {
        // Как может отдавать сервер: заглавные теги, одинарные кавычки, незакрытые ячейки и строки, <br> в дате.
        const string archive = """
            <H1>Архив заказов</H1><TABLE>
            <TR class='w' onmouseover="hl(this)"><TD class=td align=center><A HREF='paid_view.html?paid=1001'>50000021</A>
            <TD class=td>21.11.2026<br>
            09:15:00<TD class=td>Выдан<TD class=td>15&nbsp;846.40<TD class=td>MSK
            <TR class='w'><TD><a href="/shop/paid_view.html?paid=1002">50000022</a><TD>20.11.2026 23:51<TD>Собран<TD>118.4
            </TABLE>
            """;
        var orders = ForumAutoParser.ParseOrders(archive);
        Assert.Equal(new[]
        {
            new ExternalOrder("50000021", new DateTime(2026, 11, 21, 9, 15, 0), "Выдан", 1584640),
            new ExternalOrder("50000022", new DateTime(2026, 11, 20, 23, 51, 0), "Собран", 11840),
        }, orders);
    }

    [Fact]
    public async Task Manual_delivery_closes_the_matching_site_order()
    {
        var site = new FakeSite();
        var cash = Create("Касса", site: site);
        var forum = cash.AddSupplier("Форум-Авто");
        // Поставку записали вручную, а заказ с сайта подтянулся позже — второй раз его не ждём.
        cash.RecordDelivery(forum, 1584640, 1560000, "");
        site.Orders.Add(new ExternalOrder("50000021", DateTime.Now.AddHours(-2), "Выдан", 1584640));
        site.Orders.Add(new ExternalOrder("50000022", DateTime.Now.AddHours(-1), "Выдан", 1584640)); // та же сумма — но ручная одна
        cash.Link(forum, "shop-1", "secret", DateTime.Today);
        await cash.RefreshSitesAsync();
        Assert.Equal(new[] { "50000022" }, forum.PendingOrders.Select(o => o.Number));
    }

    // ---- Сеть в памяти ----

    [Fact]
    public void Site_report_preserves_parse_errors_and_hides_credentials()
    {
        var debug = new SiteDebug();
        debug.HideSecret("test-password-123");
        debug.Line("error: test-password-123");
        debug.AddHtml("response.html", """
            <meta charset="windows-1251"><input value='csrf-secret-456' name='csrf_token'>
            <input name="password" value="test-password-123"><p>Архив заказов</p>
            """);
        ForumAutoParser.ParseOrders("""
            <table><tr><td><a href="paid_view.html?paid=1">12345</a></td>
            <td>21.11.2026</td><td>Выдан</td><td>не число</td></tr></table>
            """, debug);
        var path = debug.Save();
        try
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(path);
            var contents = zip.Entries.Select(e =>
            {
                using var reader = new StreamReader(e.Open());
                return reader.ReadToEnd();
            }).ToArray();
            var text = string.Join("\n", contents);
            Assert.DoesNotContain("test-password-123", text);
            Assert.DoesNotContain("csrf-secret-456", text);
            Assert.Contains("Архив заказов", text);
            Assert.Contains("не читается", text);
            Assert.Contains("charset=\"utf-8\"", text);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Site_report_explains_rejected_returns_and_pending_orders()
    {
        var site = new FakeSite();
        site.Orders.Add(new ExternalOrder("123", DateTime.Today, "Выдан", 10000));
        site.Returns.Add(new ExternalReturn("456", DateTime.Today, "Аннулирован", "", "0", 10000));
        var cash = Create("Диагностика", site: site);
        var supplier = cash.AddSupplier("Форум");
        cash.Link(supplier, "login", "password", DateTime.Today);
        var path = await cash.DebugSiteAsync(supplier);
        try
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(path);
            using var reader = new StreamReader(zip.GetEntry("report.txt")!.Open());
            var report = reader.ReadToEnd();
            Assert.Contains("статус не «на баланс»", report);
            Assert.Contains("ЖДЁТ ОПЛАТЫ", report);
            Assert.Single(supplier.PendingOrders);
            Assert.Equal(0, supplier.Balance);
        }
        finally { File.Delete(path); }
    }

    private sealed class FakeNetwork
    {
        private readonly List<FakeTransport> _members = new();
        private readonly Queue<Action> _queue = new();
        private int _counter;

        public int DropEvery { get; set; }
        /// <summary>Сеть «пропала»: пакеты никуда не доходят.</summary>
        public bool Offline { get; set; }
        public SynchronizationContext Context { get; }

        public FakeNetwork() => Context = new QueueContext(_queue);

        public ICashTransport Join()
        {
            var transport = new FakeTransport(this, new IPEndPoint(IPAddress.Loopback, 10000 + _members.Count));
            _members.Add(transport);
            return transport;
        }

        public void Deliver(byte[] data, FakeTransport from, FakeTransport to)
        {
            if (Offline || DropEvery > 0 && ++_counter % DropEvery == 0) return;
            to.Raise(data, from.EndPoint);
        }

        public void Broadcast(byte[] data, FakeTransport from)
        {
            foreach (var member in _members.Where(m => m != from && !m.Disposed)) Deliver(data, from, member);
        }

        public void Send(byte[] data, FakeTransport from, IPEndPoint to)
        {
            if (_members.FirstOrDefault(m => m.EndPoint.Equals(to) && !m.Disposed) is { } target) Deliver(data, from, target);
        }

        public void Pump()
        {
            for (var i = 0; _queue.Count > 0 && i < 100_000; i++) _queue.Dequeue()();
        }
    }

    private sealed class QueueContext(Queue<Action> queue) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => queue.Enqueue(() => d(state));
    }

    private sealed class FakeTransport(FakeNetwork network, IPEndPoint endPoint) : ICashTransport
    {
        public IPEndPoint EndPoint { get; } = endPoint;
        public bool Disposed { get; private set; }
        public event Action<byte[], IPEndPoint>? Received;
        public void Start() { }
        public void Broadcast(byte[] data) => network.Broadcast(data, this);
        public void Send(byte[] data, IPEndPoint to) => network.Send(data, this, to);
        public void Raise(byte[] data, IPEndPoint from) => Received?.Invoke(data, from);
        public void Dispose() => Disposed = true;
    }
}
