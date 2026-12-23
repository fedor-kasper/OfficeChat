using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OfficeChat.Models;

namespace OfficeChat.Services;

/// <summary>Журнал кассы на диске (cash.db в папке данных): только добавление записей.</summary>
public sealed class CashStore : IDisposable
{
    private readonly SqliteConnection _db;

    public CashStore(string? path = null)
    {
        path ??= Path.Combine(SettingsService.DataFolder, "cash.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        _db.Open();
        using var create = _db.CreateCommand();
        create.CommandText = """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS cash_local (
                supplier TEXT PRIMARY KEY, manual INTEGER NOT NULL DEFAULT 0, alerts TEXT
            );
            CREATE TABLE IF NOT EXISTS cash_notifications (id TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS forum_orders (link TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS cash_site_cache (
                supplier TEXT PRIMARY KEY, link TEXT NOT NULL, data BLOB NOT NULL
            );
            CREATE TABLE IF NOT EXISTS operations (
                id      TEXT PRIMARY KEY,
                device  TEXT NOT NULL,
                seq     INTEGER NOT NULL,
                json    TEXT NOT NULL,
                UNIQUE (device, seq)
            );
            """;
        create.ExecuteNonQuery();
    }

    public List<CashOperation> LoadAll()
    {
        var result = new List<CashOperation>();
        using var command = _db.CreateCommand();
        command.CommandText = "SELECT json FROM operations";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            try
            {
                if (JsonSerializer.Deserialize<CashOperation>(reader.GetString(0)) is { } op) result.Add(op);
            }
            catch (JsonException ex)
            {
                Log.Warn("Повреждённая запись кассы в базе — пропускаем", ex);
            }
        }
        return result;
    }

    /// <summary>Добавить запись. false — такая уже есть (тот же Id или тот же номер с того же компьютера).</summary>
    public bool Add(CashOperation op)
    {
        using var command = _db.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO operations (id, device, seq, json) VALUES ($id, $device, $seq, $json)";
        command.Parameters.AddWithValue("$id", op.Id.ToString());
        command.Parameters.AddWithValue("$device", op.DeviceId.ToString());
        command.Parameters.AddWithValue("$seq", op.Seq);
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(op));
        return command.ExecuteNonQuery() > 0;
    }

    public List<ExternalOrder> ForumOrders(Guid link)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT json FROM forum_orders WHERE link=$link";
        cmd.Parameters.AddWithValue("$link", link.ToString());
        return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<List<ExternalOrder>>(json) ?? [] : [];
    }

    public void SaveForumOrders(Guid link, List<ExternalOrder> orders)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO forum_orders(link,json) VALUES($link,$json)";
        cmd.Parameters.AddWithValue("$link", link.ToString());
        cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(orders));
        cmd.ExecuteNonQuery();
    }

    public byte[]? SiteCache(Guid supplier, Guid link)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT data FROM cash_site_cache WHERE supplier=$id AND link=$link";
        cmd.Parameters.AddWithValue("$id", supplier.ToString());
        cmd.Parameters.AddWithValue("$link", link.ToString());
        return cmd.ExecuteScalar() as byte[];
    }

    public void SaveSiteCache(Guid supplier, Guid link, byte[] data)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO cash_site_cache(supplier,link,data) VALUES($id,$link,$data)";
        cmd.Parameters.AddWithValue("$id", supplier.ToString());
        cmd.Parameters.AddWithValue("$link", link.ToString());
        cmd.Parameters.AddWithValue("$data", data);
        cmd.ExecuteNonQuery();
    }

    public bool ManualEntry(Guid supplier)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT manual FROM cash_local WHERE supplier=$id";
        cmd.Parameters.AddWithValue("$id", supplier.ToString());
        return cmd.ExecuteScalar() is 1L;
    }

    public void SetManualEntry(Guid supplier, bool enabled)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO cash_local(supplier,manual) VALUES($id,$enabled)
            ON CONFLICT(supplier) DO UPDATE SET manual=excluded.manual
            """;
        cmd.Parameters.AddWithValue("$id", supplier.ToString());
        cmd.Parameters.AddWithValue("$enabled", enabled);
        cmd.ExecuteNonQuery();
    }

    internal T? NotificationData<T>(string id) where T : class
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT json FROM cash_notifications WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        if (cmd.ExecuteScalar() is not string json) return null;
        try { return JsonSerializer.Deserialize<T>(json); }
        catch (JsonException ex) { Log.Warn("Касса: повреждены локальные настройки уведомлений", ex); return null; }
    }

    internal Dictionary<string, ShipmentSchedule?>? Alerts(Guid supplier)
    {
        if (NotificationData<Dictionary<string, ShipmentSchedule?>>(supplier.ToString()) is { } current)
            return current;
        // До появления настроек хранили только срок повтора, всегда через 50 минут.
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT alerts FROM cash_local WHERE supplier=$id";
        cmd.Parameters.AddWithValue("$id", supplier.ToString());
        if (cmd.ExecuteScalar() is not string json) return null;
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset?>>(json)?
                .ToDictionary(p => p.Key, p => p.Value is { } due ? new ShipmentSchedule(due.AddMinutes(-50)) : null);
        }
        catch (JsonException ex) { Log.Warn("Касса: повреждены сроки уведомлений", ex); return null; }
    }

    internal void SaveNotificationData<T>(string id, T data)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO cash_notifications(id,json) VALUES($id,$json)";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(data));
        cmd.ExecuteNonQuery();
    }

    public void Dispose() => _db.Dispose();
}
