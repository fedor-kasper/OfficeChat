using OfficeChat.Models;

namespace OfficeChat.Services;

public sealed record ShipmentRule(bool Enabled = true, bool Sound = true, bool Repeat = true, int DelayMinutes = 50);

/// <summary>Настройки этого рабочего места. В журнал операций и в сеть не попадают.</summary>
public sealed record ShipmentSettings
{
    public bool Enabled { get; init; } = true;
    public bool Quiet { get; init; }
    public TimeOnly QuietFrom { get; init; } = new(22, 0);
    public TimeOnly QuietUntil { get; init; } = new(8, 0);
    public ShipmentRule Defaults { get; init; } = new();
    public Dictionary<Guid, ShipmentRule> Suppliers { get; init; } = new();

    public ShipmentRule For(Guid supplier) => Suppliers.GetValueOrDefault(supplier) ?? Defaults;
    public bool IsQuiet(TimeOnly localTime) => Quiet && localTime.IsBetween(QuietFrom, QuietUntil);
    internal bool Valid => Defaults is { Enabled: true, DelayMinutes: >= 1 and <= 1440 } &&
        Suppliers != null && Suppliers.Values.All(r => r is { DelayMinutes: >= 1 and <= 1440 }) &&
        (!Quiet || QuietFrom != QuietUntil);
}

// Нет записи — новая отгрузка. null — уже обработана. Без SentAt — ждёт окончания тихих часов.
internal sealed record ShipmentSchedule(DateTimeOffset? SentAt = null, DateTimeOffset? SnoozedUntil = null);

public sealed partial class CashService
{
    private readonly Dictionary<Guid, Dictionary<string, ShipmentSchedule?>> _alerts = new();
    private bool _wasQuiet;
    public ShipmentSettings Notifications { get; private set; }
    public event Action? NotificationSettingsChanged;

    public bool NotificationsEnabled(Supplier supplier) => Notifications.Enabled && Notifications.For(supplier.Id).Enabled;
    public bool QuietNow => Notifications.IsQuiet(TimeOnly.FromDateTime(DateTime.Now));

    public void SetNotifications(ShipmentSettings settings)
    {
        if (!settings.Valid) throw new ArgumentOutOfRangeException(nameof(settings));
        var copy = settings with { Suppliers = new(settings.Suppliers) };
        _store.SaveNotificationData("settings", copy);
        Notifications = copy;
        // Отмена действует и для ещё не загруженных после перезапуска отчётов.
        foreach (var supplier in Suppliers)
        {
            var rule = copy.For(supplier.Id);
            if (NotificationsEnabled(supplier) && rule.Repeat) continue;
            var state = _alerts.GetValueOrDefault(supplier.Id) ?? _store.Alerts(supplier.Id);
            if (state == null) continue;
            var changed = false;
            foreach (var (key, schedule) in state)
            {
                if (schedule == null) continue;
                if (NotificationsEnabled(supplier) && (schedule.SentAt == null || schedule.SnoozedUntil != null)) continue;
                state[key] = null;
                changed = true;
            }
            if (changed) _store.SaveNotificationData(supplier.Id.ToString(), state);
        }
        NotificationSettingsChanged?.Invoke();
        CheckShipmentReminders(DateTimeOffset.UtcNow);
    }

    public void SnoozeShipments(Supplier supplier, IEnumerable<string> orders, int minutes)
    {
        if (minutes is < 1 or > 1440) throw new ArgumentOutOfRangeException(nameof(minutes));
        if (_disposed || !_settings.CashMode || _siteStop.IsCancellationRequested || !NotificationsEnabled(supplier) ||
            !_alerts.TryGetValue(supplier.Id, out var state)) return;
        var now = DateTimeOffset.UtcNow;
        var selected = orders.ToHashSet();
        foreach (var order in supplier.PendingOrders.Where(o => selected.Contains(o.External) && IsShipment(o)))
            state[order.External] = new(now, now.AddMinutes(minutes));
        _store.SaveNotificationData(supplier.Id.ToString(), state);
    }

    private void ObserveShipments(Supplier supplier, DateTimeOffset now)
    {
        if (!_settings.CashMode || ShipmentDue == null || !Suppliers.Contains(supplier)) return;
        var saved = _alerts.GetValueOrDefault(supplier.Id) ?? _store.Alerts(supplier.Id);
        var state = _alerts[supplier.Id] = saved ?? new();
        var changed = saved == null;
        foreach (var order in supplier.PendingOrders.Where(IsShipment))
        {
            if (state.ContainsKey(order.External)) continue;
            changed = true;
            var historical = saved == null && order.Date < now.LocalDateTime.Date &&
                (order.ForumStatus == 100 || order.Status is "Получен" or "Выдан" or "Продан" or "Отгружен");
            // Выключенные уведомления пропускаем, в тихие часы откладываем.
            state[order.External] = historical || !NotificationsEnabled(supplier) ? null : new ShipmentSchedule();
        }
        ProcessShipments(supplier, state, now, changed);
    }

    public void CheckShipmentReminders(DateTimeOffset now)
    {
        if (_disposed || !_settings.CashMode || _siteStop.IsCancellationRequested || ShipmentDue == null) return;
        var quiet = Notifications.IsQuiet(TimeOnly.FromDateTime(now.LocalDateTime));
        if (_wasQuiet != quiet)
        {
            _wasQuiet = quiet;
            NotificationSettingsChanged?.Invoke();
        }
        foreach (var supplier in Suppliers)
            if (_alerts.TryGetValue(supplier.Id, out var state)) ProcessShipments(supplier, state, now, false);
    }

    private void ProcessShipments(Supplier supplier, Dictionary<string, ShipmentSchedule?> state,
        DateTimeOffset now, bool changed)
    {
        var rule = Notifications.For(supplier.Id);
        var quiet = Notifications.IsQuiet(TimeOnly.FromDateTime(now.LocalDateTime));
        foreach (var (key, schedule) in state)
        {
            if (schedule == null) continue;
            var order = supplier.PendingOrders.FirstOrDefault(o => o.External == key && IsShipment(o));
            if (order == null || !NotificationsEnabled(supplier))
            {
                state[key] = null;
                changed = true;
                continue;
            }
            if (quiet) continue;
            var due = schedule.SnoozedUntil ?? schedule.SentAt?.AddMinutes(rule.DelayMinutes);
            if (due > now) continue;
            var repeat = schedule.SentAt.HasValue;
            state[key] = !repeat && rule.Repeat ? new ShipmentSchedule(now) : null;
            changed = true;
            ShipmentDue?.Invoke(supplier, order, repeat);
        }
        if (changed) _store.SaveNotificationData(supplier.Id.ToString(), state);
    }
}
