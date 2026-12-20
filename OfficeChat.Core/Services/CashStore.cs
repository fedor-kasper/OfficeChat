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
            CREATE TABLE IF NOT EXISTS forum_orders (link TEXT PRIMARY KEY, json TEXT NOT NULL);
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

    public void Dispose() => _db.Dispose();
}
