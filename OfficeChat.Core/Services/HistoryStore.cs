using System.IO;
using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OfficeChat.Models;

namespace OfficeChat.Services;

/// <summary>Сохранённый собеседник (без признака «в сети» — он известен только во время работы).</summary>
public sealed record StoredContact(Guid Id, string Name, string Machine, IPAddress Address);

/// <summary>
/// Служебный пакет в очереди на отправку конкретному собеседнику (правка, удаление и т. п.).
/// Хранится в базе, чтобы дойти, даже если собеседник появится в сети после перезапуска программы.
/// </summary>
public sealed record OutboxItem(long Seq, Guid PeerId, string PacketJson);

/// <summary>Запрос, который нужно отправить серверу (переживает перезапуск и отсутствие связи).</summary>
public sealed record ServerOutboxItem(long Seq, string Op, string Data);

/// <summary>Чужой служебный пакет, который мы храним и передадим получателю, когда он появится в сети.</summary>
public sealed record RelayItem(Guid Id, Guid TargetId, Guid OriginId, string PacketJson, string? PayloadPath = null);

/// <summary>Сообщение из истории вместе с перепиской (собеседник или группа) — для переноса на сервер.</summary>
public sealed record StoredMessage(Guid PeerId, ChatMessage Message);

/// <summary>
/// История переписки в локальной базе SQLite (%AppData%\OfficeChat\history.db).
/// Хранится всё: сообщения, их статусы, очередь неотправленных.
/// </summary>
public sealed class HistoryStore : IDisposable
{
    private readonly SqliteConnection _db;

    public HistoryStore(string? path = null)
    {
        path ??= Path.Combine(SettingsService.DataFolder, "history.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        _db.Open();
        Execute("""
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS contacts (
                id       TEXT PRIMARY KEY,
                name     TEXT NOT NULL,
                machine  TEXT NOT NULL,
                address  TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS messages (
                id                TEXT PRIMARY KEY,
                peer_id           TEXT NOT NULL,
                outgoing          INTEGER NOT NULL,
                text              TEXT NOT NULL,
                timestamp         INTEGER NOT NULL,
                broadcast         INTEGER NOT NULL,
                status            INTEGER NOT NULL,
                is_read           INTEGER NOT NULL,
                read_receipt_sent INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_messages_peer_time ON messages (peer_id, timestamp);
            """);

        // Колонка kind появилась вместе с мини-игрой — добавляем в базы, созданные раньше.
        using (var info = Command("SELECT 1 FROM pragma_table_info('messages') WHERE name = 'kind'"))
        {
            if (info.ExecuteScalar() == null)
                Execute("ALTER TABLE messages ADD COLUMN kind INTEGER NOT NULL DEFAULT 0");
        }
        // Колонки, появившиеся с изображениями и файлами, — добавляем в базы, созданные раньше.
        AddColumnIfMissing("file_name", "TEXT NOT NULL DEFAULT ''");
        AddColumnIfMissing("file_path", "TEXT NOT NULL DEFAULT ''");
        AddColumnIfMissing("file_size", "INTEGER NOT NULL DEFAULT 0");
        // Ответы и правка сообщений.
        AddColumnIfMissing("reply_to", "TEXT NOT NULL DEFAULT ''");
        AddColumnIfMissing("reply_author", "TEXT NOT NULL DEFAULT ''");
        AddColumnIfMissing("reply_text", "TEXT NOT NULL DEFAULT ''");
        AddColumnIfMissing("edited", "INTEGER NOT NULL DEFAULT 0");
        // Группы: кто автор входящего сообщения.
        AddColumnIfMissing("sender_id", "TEXT NOT NULL DEFAULT ''");
        AddColumnIfMissing("sender_name", "TEXT NOT NULL DEFAULT ''");
        AddColumnIfMissing("quiet", "INTEGER NOT NULL DEFAULT 0");
        AddColumnIfMissing("sticker", "INTEGER NOT NULL DEFAULT 0");

        Execute("""
            CREATE TABLE IF NOT EXISTS outbox (
                seq     INTEGER PRIMARY KEY AUTOINCREMENT,
                peer_id TEXT NOT NULL,
                packet  TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS groups (
                id      TEXT PRIMARY KEY,
                name    TEXT NOT NULL,
                members TEXT NOT NULL
            );
            -- Доставка своих сообщений в группе каждому участнику: 0 — ждёт, 1 — доставлено, 2 — прочитано.
            CREATE TABLE IF NOT EXISTS group_receipts (
                message_id TEXT NOT NULL,
                peer_id    TEXT NOT NULL,
                state      INTEGER NOT NULL,
                PRIMARY KEY (message_id, peer_id)
            );
            CREATE INDEX IF NOT EXISTS ix_group_receipts_peer ON group_receipts (peer_id, state);
            -- Группы, из которых мы вышли: их пакеты больше не принимаем.
            CREATE TABLE IF NOT EXISTS left_groups (id TEXT PRIMARY KEY);
            -- Напоминания: каждое целиком в JSON (полей много, искать по ним не нужно).
            CREATE TABLE IF NOT EXISTS reminders (id TEXT PRIMARY KEY, data TEXT NOT NULL);
            -- Удалённые напоминания: запоздавшая копия не должна вернуть их на доску.
            CREATE TABLE IF NOT EXISTS reminder_tombstones (id TEXT PRIMARY KEY, at INTEGER NOT NULL);
            -- Пересылка: чужие пакеты для тех, кто не в сети (delivered = 1 — уже передали, храним, чтобы не взять снова).
            CREATE TABLE IF NOT EXISTS relay (
                id        TEXT PRIMARY KEY,
                target    TEXT NOT NULL,
                origin    TEXT NOT NULL,
                packet    TEXT NOT NULL,
                received  INTEGER NOT NULL,
                delivered INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS ix_relay_target ON relay (target, delivered);
            -- Уже обработанные пакеты, которые могут прийти несколько раз (напрямую и через пересылку).
            CREATE TABLE IF NOT EXISTS seen_packets (id TEXT PRIMARY KEY, at INTEGER NOT NULL);
            -- Свои сообщения, копии которых отданы коллегам на пересылку (отмена должна догнать копии).
            CREATE TABLE IF NOT EXISTS relayed_messages (id TEXT PRIMARY KEY);
            -- Работа с сервером: что отправить (по порядку) и докуда обработан журнал событий.
            CREATE TABLE IF NOT EXISTS server_outbox (
                seq  INTEGER PRIMARY KEY AUTOINCREMENT,
                op   TEXT NOT NULL,
                data TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS state (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            -- Сообщения, перенесённые из переписки без аккаунта и ещё не выгруженные на сервер.
            CREATE TABLE IF NOT EXISTS import_queue (id TEXT PRIMARY KEY);
            """);
        // Id файла вложения на сервере (загружен — повторно не загружаем).
        AddColumnIfMissing("server_file", "TEXT NOT NULL DEFAULT ''");
        // Вложение (изображение) у пересылаемого пакета.
        AddColumnIfMissing("relay", "payload", "TEXT NOT NULL DEFAULT ''");
    }

    // ---- Контакты ----

    public List<StoredContact> LoadContacts()
    {
        using var cmd = Command("SELECT id, name, machine, address FROM contacts");
        using var reader = cmd.ExecuteReader();
        var result = new List<StoredContact>();
        while (reader.Read())
        {
            result.Add(new StoredContact(
                Guid.Parse(reader.GetString(0)),
                reader.GetString(1),
                reader.GetString(2),
                IPAddress.TryParse(reader.GetString(3), out var address) ? address : IPAddress.None));
        }
        return result;
    }

    public void SaveContact(Peer peer)
    {
        using var cmd = Command("""
            INSERT INTO contacts (id, name, machine, address) VALUES ($id, $name, $machine, $address)
            ON CONFLICT (id) DO UPDATE SET name = $name, machine = $machine, address = $address
            """);
        cmd.Parameters.AddWithValue("$id", peer.Id.ToString());
        cmd.Parameters.AddWithValue("$name", peer.Name);
        cmd.Parameters.AddWithValue("$machine", peer.Machine);
        cmd.Parameters.AddWithValue("$address", peer.Address.ToString());
        cmd.ExecuteNonQuery();
    }

    /// <summary>Удаляет собеседника вместе со всей перепиской.</summary>
    public void DeleteContact(Guid peerId)
    {
        DeleteConversation(peerId);
        using var cmd = Command("DELETE FROM contacts WHERE id = $peer");
        cmd.Parameters.AddWithValue("$peer", peerId.ToString());
        cmd.ExecuteNonQuery();
    }

    // ---- Группы ----

    public List<ChatGroup> LoadGroups()
    {
        using var cmd = Command("SELECT id, name, members FROM groups");
        using var reader = cmd.ExecuteReader();
        var result = new List<ChatGroup>();
        while (reader.Read())
        {
            result.Add(new ChatGroup
            {
                Id = Guid.Parse(reader.GetString(0)),
                Name = reader.GetString(1),
                // После переноса старых Id один человек мог оказаться в списке дважды.
                Members = (JsonSerializer.Deserialize<List<GroupMember>>(reader.GetString(2)) ?? new()).DistinctBy(m => m.Id).ToList(),
            });
        }
        return result;
    }

    public void SaveGroup(ChatGroup group)
    {
        using var cmd = Command("""
            INSERT INTO groups (id, name, members) VALUES ($id, $name, $members)
            ON CONFLICT (id) DO UPDATE SET name = $name, members = $members
            """);
        cmd.Parameters.AddWithValue("$id", group.Id.ToString());
        cmd.Parameters.AddWithValue("$name", group.Name);
        cmd.Parameters.AddWithValue("$members", JsonSerializer.Serialize(group.Members));
        cmd.ExecuteNonQuery();
    }

    /// <summary>Выход из группы: удаляем её с перепиской и запоминаем, чтобы не принимать её пакеты.</summary>
    public void LeaveGroup(Guid groupId)
    {
        DeleteConversation(groupId);
        using var cmd = Command("""
            DELETE FROM groups WHERE id = $id;
            INSERT OR IGNORE INTO left_groups (id) VALUES ($id);
            """);
        cmd.Parameters.AddWithValue("$id", groupId.ToString());
        cmd.ExecuteNonQuery();
    }

    /// <summary>Нас снова позвали в группу, из которой мы выходили.</summary>
    public void ForgetLeftGroup(Guid groupId)
    {
        using var cmd = Command("DELETE FROM left_groups WHERE id = $id");
        cmd.Parameters.AddWithValue("$id", groupId.ToString());
        cmd.ExecuteNonQuery();
    }

    public bool HasLeftGroup(Guid groupId)
    {
        using var cmd = Command("SELECT 1 FROM left_groups WHERE id = $id");
        cmd.Parameters.AddWithValue("$id", groupId.ToString());
        return cmd.ExecuteScalar() != null;
    }

    /// <summary>Своё сообщение в группе ждёт доставки каждому из этих участников.</summary>
    public void AddReceipts(Guid messageId, IEnumerable<Guid> peerIds)
    {
        using var tx = _db.BeginTransaction();
        using var cmd = Command("INSERT OR IGNORE INTO group_receipts (message_id, peer_id, state) VALUES ($msg, $peer, 0)");
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$msg", messageId.ToString());
        var peer = cmd.Parameters.Add("$peer", SqliteType.Text);
        foreach (var id in peerIds)
        {
            peer.Value = id.ToString();
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>Отметка «доставлено» (1) или «прочитано» (2) от участника. Только повышает состояние.</summary>
    public void SetReceipt(Guid messageId, Guid peerId, int state)
    {
        using var cmd = Command(
            "UPDATE group_receipts SET state = $state WHERE message_id = $msg AND peer_id = $peer AND state < $state");
        cmd.Parameters.AddWithValue("$msg", messageId.ToString());
        cmd.Parameters.AddWithValue("$peer", peerId.ToString());
        cmd.Parameters.AddWithValue("$state", state);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Скольким участникам адресовано, доставлено и прочитано своё сообщение в группе.</summary>
    public (int Total, int Delivered, int Read) ReceiptCounts(Guid messageId)
    {
        using var cmd = Command("""
            SELECT count(*), coalesce(sum(state >= 1), 0), coalesce(sum(state >= 2), 0)
            FROM group_receipts WHERE message_id = $msg
            """);
        cmd.Parameters.AddWithValue("$msg", messageId.ToString());
        using var reader = cmd.ExecuteReader();
        reader.Read();
        return (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
    }

    /// <summary>Участники, до которых сообщение уже дошло (им нужно отправлять правку или удаление).</summary>
    public List<Guid> DeliveredTo(Guid messageId)
    {
        using var cmd = Command("SELECT peer_id FROM group_receipts WHERE message_id = $msg AND state >= 1");
        cmd.Parameters.AddWithValue("$msg", messageId.ToString());
        using var reader = cmd.ExecuteReader();
        var result = new List<Guid>();
        while (reader.Read()) result.Add(Guid.Parse(reader.GetString(0)));
        return result;
    }

    /// <summary>Свои сообщения в группах, ещё не доставленные этому участнику, — по порядку.</summary>
    public List<(Guid MessageId, Guid GroupId)> PendingGroupDeliveries(Guid peerId)
    {
        using var cmd = Command("""
            SELECT r.message_id, m.peer_id FROM group_receipts r JOIN messages m ON m.id = r.message_id
            WHERE r.peer_id = $peer AND r.state = 0 ORDER BY m.timestamp
            """);
        cmd.Parameters.AddWithValue("$peer", peerId.ToString());
        using var reader = cmd.ExecuteReader();
        var result = new List<(Guid, Guid)>();
        while (reader.Read()) result.Add((Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1))));
        return result;
    }

    /// <summary>Участники, которым ещё есть что доставить из групп.</summary>
    public List<Guid> PeersWithPendingGroupDeliveries()
    {
        using var cmd = Command("SELECT DISTINCT peer_id FROM group_receipts WHERE state = 0");
        using var reader = cmd.ExecuteReader();
        var result = new List<Guid>();
        while (reader.Read()) result.Add(Guid.Parse(reader.GetString(0)));
        return result;
    }

    // ---- Напоминания ----

    public List<string> LoadReminders()
    {
        using var cmd = Command("SELECT data FROM reminders");
        using var reader = cmd.ExecuteReader();
        var result = new List<string>();
        while (reader.Read()) result.Add(reader.GetString(0));
        return result;
    }

    public void SaveReminder(Guid id, string json)
    {
        using var cmd = Command("""
            INSERT INTO reminders (id, data) VALUES ($id, $data)
            ON CONFLICT (id) DO UPDATE SET data = $data
            """);
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.Parameters.AddWithValue("$data", json);
        cmd.ExecuteNonQuery();
    }

    public void DeleteReminder(Guid id)
    {
        using var cmd = Command("DELETE FROM reminders WHERE id = $id");
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.ExecuteNonQuery();
    }

    public void AddReminderTombstone(Guid id)
    {
        using var cmd = Command("INSERT OR IGNORE INTO reminder_tombstones (id, at) VALUES ($id, $at)");
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.Parameters.AddWithValue("$at", DateTime.UtcNow.Ticks);
        cmd.ExecuteNonQuery();
    }

    public bool IsReminderDeleted(Guid id)
    {
        using var cmd = Command("SELECT 1 FROM reminder_tombstones WHERE id = $id");
        cmd.Parameters.AddWithValue("$id", id.ToString());
        return cmd.ExecuteScalar() != null;
    }

    // ---- Пересылка за других ----

    /// <summary>Сохранить пакет для пересылки. false — такой уже есть (или уже передан).</summary>
    public bool AddRelay(RelayItem item)
    {
        using var cmd = Command("""
            INSERT OR IGNORE INTO relay (id, target, origin, packet, received, payload)
            VALUES ($id, $target, $origin, $packet, $received, $payload)
            """);
        cmd.Parameters.AddWithValue("$payload", item.PayloadPath ?? "");
        cmd.Parameters.AddWithValue("$id", item.Id.ToString());
        cmd.Parameters.AddWithValue("$target", item.TargetId.ToString());
        cmd.Parameters.AddWithValue("$origin", item.OriginId.ToString());
        cmd.Parameters.AddWithValue("$packet", item.PacketJson);
        cmd.Parameters.AddWithValue("$received", DateTime.UtcNow.Ticks);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>Ещё не переданные пакеты (всем или одному получателю) — в порядке получения.</summary>
    public List<RelayItem> PendingRelays(Guid? targetId = null)
    {
        using var cmd = Command(targetId == null
            ? "SELECT id, target, origin, packet, payload FROM relay WHERE delivered = 0 ORDER BY rowid"
            : "SELECT id, target, origin, packet, payload FROM relay WHERE delivered = 0 AND target = $target ORDER BY rowid");
        if (targetId != null) cmd.Parameters.AddWithValue("$target", targetId.Value.ToString());
        using var reader = cmd.ExecuteReader();
        var result = new List<RelayItem>();
        while (reader.Read())
            result.Add(new RelayItem(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)),
                Guid.Parse(reader.GetString(2)), reader.GetString(3), reader.GetString(4) is { Length: > 0 } p ? p : null));
        return result;
    }

    public void MarkRelayDelivered(Guid id)
    {
        using var cmd = Command("UPDATE relay SET delivered = 1 WHERE id = $id");
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.ExecuteNonQuery();
    }

    /// <summary>Отметить пакет обработанным. false — он уже был (повтор).</summary>
    public bool MarkSeen(Guid packetId)
    {
        using var cmd = Command("INSERT OR IGNORE INTO seen_packets (id, at) VALUES ($id, $at)");
        cmd.Parameters.AddWithValue("$id", packetId.ToString());
        cmd.Parameters.AddWithValue("$at", DateTime.UtcNow.Ticks);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>Пакет уже обрабатывали (или это удалённое до прихода сообщение).</summary>
    public bool WasSeen(Guid packetId)
    {
        using var cmd = Command("SELECT 1 FROM seen_packets WHERE id = $id");
        cmd.Parameters.AddWithValue("$id", packetId.ToString());
        return cmd.ExecuteScalar() != null;
    }

    public void MarkHandedToRelays(Guid messageId)
    {
        using var cmd = Command("INSERT OR IGNORE INTO relayed_messages (id) VALUES ($id)");
        cmd.Parameters.AddWithValue("$id", messageId.ToString());
        cmd.ExecuteNonQuery();
    }

    public bool WasHandedToRelays(Guid messageId)
    {
        using var cmd = Command("SELECT 1 FROM relayed_messages WHERE id = $id");
        cmd.Parameters.AddWithValue("$id", messageId.ToString());
        return cmd.ExecuteScalar() != null;
    }

    /// <summary>Участники группы, которым своё сообщение ещё не доставлено.</summary>
    public List<Guid> PendingRecipients(Guid messageId)
    {
        using var cmd = Command("SELECT peer_id FROM group_receipts WHERE message_id = $msg AND state = 0");
        cmd.Parameters.AddWithValue("$msg", messageId.ToString());
        using var reader = cmd.ExecuteReader();
        var result = new List<Guid>();
        while (reader.Read()) result.Add(Guid.Parse(reader.GetString(0)));
        return result;
    }

    /// <summary>
    /// Забыть старое: пересылку — через <paramref name="relayLifetime"/>, отметки о повторах и удалённых
    /// напоминаниях — вдвое позже (дольше, чем может прийти запоздавшая копия).
    /// </summary>
    public void PruneRelays(TimeSpan relayLifetime)
    {
        using var cmd = Command("""
            DELETE FROM relay WHERE received < $relay;
            DELETE FROM seen_packets WHERE at < $marks;
            DELETE FROM reminder_tombstones WHERE at < $marks;
            """);
        cmd.Parameters.AddWithValue("$relay", (DateTime.UtcNow - relayLifetime).Ticks);
        cmd.Parameters.AddWithValue("$marks", (DateTime.UtcNow - relayLifetime * 2).Ticks);
        cmd.ExecuteNonQuery();
    }

    // ---- Сообщения ----

    /// <summary>Последние <paramref name="limit"/> сообщений раньше <paramref name="before"/>, по возрастанию времени.</summary>
    public List<ChatMessage> LoadRecent(Guid peerId, int limit, DateTime? before = null)
    {
        using var cmd = Command($"""
            SELECT {MessageColumns} FROM messages
            WHERE peer_id = $peer AND timestamp < $before
            ORDER BY timestamp DESC LIMIT $limit
            """);
        cmd.Parameters.AddWithValue("$peer", peerId.ToString());
        cmd.Parameters.AddWithValue("$before", (before ?? DateTime.MaxValue).Ticks);
        cmd.Parameters.AddWithValue("$limit", limit);
        var result = ReadMessages(cmd);
        result.Reverse();
        return result;
    }

    /// <summary>
    /// Сообщения, с которыми ещё есть работа, даже если они старые:
    /// неотправленные, непрочитанные и прочитанные без отправленной отметки.
    /// </summary>
    public List<ChatMessage> LoadPending(Guid peerId)
    {
        using var cmd = Command($"""
            SELECT {MessageColumns} FROM messages
            WHERE peer_id = $peer AND (
                (outgoing = 1 AND status IN ({(int)MessageStatus.Queued}, {(int)MessageStatus.Sending}))
                OR (outgoing = 0 AND (is_read = 0 OR read_receipt_sent = 0)))
            ORDER BY timestamp
            """);
        cmd.Parameters.AddWithValue("$peer", peerId.ToString());
        return ReadMessages(cmd);
    }

    public bool HasMessage(Guid id)
    {
        using var cmd = Command("SELECT 1 FROM messages WHERE id = $id");
        cmd.Parameters.AddWithValue("$id", id.ToString());
        return cmd.ExecuteScalar() != null;
    }

    // При открытии чата не переписываем текст и вложения для каждой отметки о прочтении.
    public void MarkIncomingRead(Guid peerId, List<ChatMessage> unread, bool group)
    {
        if (unread.Count == 0) return;
        using var tx = _db.BeginTransaction();
        using var cmd = Command("""
            UPDATE messages SET is_read=1,
                read_receipt_sent=CASE WHEN $group THEN 1 ELSE read_receipt_sent END
            WHERE id=$id AND peer_id=$peer AND outgoing=0
            """);
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$peer", peerId.ToString());
        cmd.Parameters.AddWithValue("$group", group);
        var id = cmd.Parameters.Add("$id", SqliteType.Text);
        foreach (var message in unread)
        {
            id.Value = message.Id.ToString();
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void SaveMessage(Guid peerId, ChatMessage message)
    {
        using var cmd = Command("""
            INSERT INTO messages (id, peer_id, outgoing, text, timestamp, broadcast, status, is_read, read_receipt_sent, kind,
                                  file_name, file_path, file_size, reply_to, reply_author, reply_text, edited,
                                  sender_id, sender_name, quiet, sticker, server_file)
            VALUES ($id, $peer, $outgoing, $text, $timestamp, $broadcast, $status, $isRead, $receipt, $kind, $fileName,
                    $filePath, $fileSize, $replyTo, $replyAuthor, $replyText, $edited, $senderId, $senderName, $quiet, $sticker,
                    $serverFile)
            ON CONFLICT (id) DO UPDATE SET status = $status, is_read = $isRead, read_receipt_sent = $receipt,
                                           text = $text, edited = $edited, server_file = $serverFile, file_path = $filePath
            """);
        cmd.Parameters.AddWithValue("$id", message.Id.ToString());
        cmd.Parameters.AddWithValue("$peer", peerId.ToString());
        cmd.Parameters.AddWithValue("$outgoing", message.IsOutgoing);
        cmd.Parameters.AddWithValue("$text", message.Text);
        cmd.Parameters.AddWithValue("$timestamp", message.Timestamp.Ticks);
        cmd.Parameters.AddWithValue("$broadcast", message.IsBroadcast);
        cmd.Parameters.AddWithValue("$status", (int)message.Status);
        cmd.Parameters.AddWithValue("$isRead", message.IsRead);
        cmd.Parameters.AddWithValue("$receipt", message.ReadReceiptSent);
        cmd.Parameters.AddWithValue("$kind", (int)message.Kind);
        cmd.Parameters.AddWithValue("$fileName", message.FileName);
        cmd.Parameters.AddWithValue("$filePath", message.FilePath);
        cmd.Parameters.AddWithValue("$fileSize", message.FileSize);
        cmd.Parameters.AddWithValue("$replyTo", message.ReplyToId?.ToString() ?? "");
        cmd.Parameters.AddWithValue("$replyAuthor", message.ReplyAuthor);
        cmd.Parameters.AddWithValue("$replyText", message.ReplyText);
        cmd.Parameters.AddWithValue("$edited", message.IsEdited);
        cmd.Parameters.AddWithValue("$senderId", message.SenderId?.ToString() ?? "");
        cmd.Parameters.AddWithValue("$senderName", message.SenderName);
        cmd.Parameters.AddWithValue("$quiet", message.IsQuiet);
        cmd.Parameters.AddWithValue("$sticker", message.IsSticker);
        cmd.Parameters.AddWithValue("$serverFile", message.ServerFileId?.ToString() ?? "");
        cmd.ExecuteNonQuery();
    }

    /// <summary>Сообщение по Id вместе с перепиской, в которой оно лежит (null — нет такого).</summary>
    public (Guid PeerId, ChatMessage Message)? LoadMessage(Guid id)
    {
        using var cmd = Command($"SELECT {MessageColumns}, peer_id FROM messages WHERE id = $id");
        cmd.Parameters.AddWithValue("$id", id.ToString());
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return (Guid.Parse(reader.GetString(MessageColumnCount)), ReadMessage(reader));
    }

    // ---- Сервер ----

    public ServerOutboxItem AddServerOutbox(string op, string data)
    {
        using var cmd = Command("INSERT INTO server_outbox (op, data) VALUES ($op, $data) RETURNING seq");
        cmd.Parameters.AddWithValue("$op", op);
        cmd.Parameters.AddWithValue("$data", data);
        return new ServerOutboxItem((long)cmd.ExecuteScalar()!, op, data);
    }

    public List<ServerOutboxItem> LoadServerOutbox()
    {
        using var cmd = Command("SELECT seq, op, data FROM server_outbox ORDER BY seq");
        using var reader = cmd.ExecuteReader();
        var result = new List<ServerOutboxItem>();
        while (reader.Read()) result.Add(new ServerOutboxItem(reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
        return result;
    }

    public void DeleteServerOutbox(long seq)
    {
        using var cmd = Command("DELETE FROM server_outbox WHERE seq = $seq");
        cmd.Parameters.AddWithValue("$seq", seq);
        cmd.ExecuteNonQuery();
    }

    public string? GetState(string key)
    {
        using var cmd = Command("SELECT value FROM state WHERE key = $key");
        cmd.Parameters.AddWithValue("$key", key);
        return cmd.ExecuteScalar() as string;
    }

    public void SetState(string key, string value)
    {
        using var cmd = Command("INSERT INTO state (key, value) VALUES ($key, $value) ON CONFLICT (key) DO UPDATE SET value = $value");
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$value", value);
        cmd.ExecuteNonQuery();
    }

    // ---- Очередь служебных пакетов ----

    public List<OutboxItem> LoadOutbox()
    {
        using var cmd = Command("SELECT seq, peer_id, packet FROM outbox ORDER BY seq");
        using var reader = cmd.ExecuteReader();
        var result = new List<OutboxItem>();
        while (reader.Read())
            result.Add(new OutboxItem(reader.GetInt64(0), Guid.Parse(reader.GetString(1)), reader.GetString(2)));
        return result;
    }

    public OutboxItem AddOutbox(Guid peerId, string packetJson)
    {
        using var cmd = Command("INSERT INTO outbox (peer_id, packet) VALUES ($peer, $packet) RETURNING seq");
        cmd.Parameters.AddWithValue("$peer", peerId.ToString());
        cmd.Parameters.AddWithValue("$packet", packetJson);
        return new OutboxItem((long)cmd.ExecuteScalar()!, peerId, packetJson);
    }

    public void DeleteOutbox(long seq)
    {
        using var cmd = Command("DELETE FROM outbox WHERE seq = $seq");
        cmd.Parameters.AddWithValue("$seq", seq);
        cmd.ExecuteNonQuery();
    }

    public void DeleteOutboxForPeer(Guid peerId)
    {
        using var cmd = Command("DELETE FROM outbox WHERE peer_id = $peer");
        cmd.Parameters.AddWithValue("$peer", peerId.ToString());
        cmd.ExecuteNonQuery();
    }

    /// <summary>Отметка «прочитано» для исходящих, в том числе тех, что сейчас не загружены в окно.</summary>
    public void MarkOutgoingRead(Guid peerId, IEnumerable<Guid> ids)
    {
        using var tx = _db.BeginTransaction();
        using var cmd = Command($"UPDATE messages SET status = {(int)MessageStatus.Read} " +
                                "WHERE id = $id AND peer_id = $peer AND outgoing = 1");
        cmd.Transaction = tx;
        var idParam = cmd.Parameters.Add("$id", SqliteType.Text);
        cmd.Parameters.AddWithValue("$peer", peerId.ToString());
        foreach (var id in ids)
        {
            idParam.Value = id.ToString();
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void DeleteMessage(Guid id)
    {
        using var cmd = Command("DELETE FROM messages WHERE id = $id; DELETE FROM group_receipts WHERE message_id = $id");
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.ExecuteNonQuery();
    }

    /// <summary>Файлы изображений переписки — чтобы удалить их вместе с ней.</summary>
    public List<string> ImagePaths(Guid peerId)
    {
        using var cmd = Command($"SELECT id, file_name FROM messages WHERE peer_id = $peer AND kind = {(int)MessageKind.Image}");
        cmd.Parameters.AddWithValue("$peer", peerId.ToString());
        using var reader = cmd.ExecuteReader();
        var result = new List<string>();
        while (reader.Read())
            result.Add(ImageStore.PathFor(Guid.Parse(reader.GetString(0)), reader.GetString(1)));
        return result;
    }

    /// <summary>Удаляет переписку вместе с файлами её изображений и вложений.</summary>
    public void DeleteConversation(Guid peerId)
    {
        var images = ImagePaths(peerId);
        var files = new List<string>();
        using (var list = Command($"SELECT DISTINCT file_path FROM messages WHERE peer_id = $peer AND kind = {(int)MessageKind.File}"))
        {
            list.Parameters.AddWithValue("$peer", peerId.ToString());
            using var reader = list.ExecuteReader();
            while (reader.Read()) files.Add(reader.GetString(0));
        }

        using var cmd = Command("""
            DELETE FROM group_receipts WHERE message_id IN (SELECT id FROM messages WHERE peer_id = $peer);
            DELETE FROM messages WHERE peer_id = $peer;
            """);
        cmd.Parameters.AddWithValue("$peer", peerId.ToString());
        cmd.ExecuteNonQuery();
        foreach (var path in images)
            ImageStore.Delete(path);
        // Файл рассылки «Всем» хранится один на всех — удаляем, только если он больше нигде не нужен.
        foreach (var path in files.Where(p => !IsFileReferenced(p)))
            FileStore.Delete(path);
    }

    /// <summary>Ссылается ли на этот файл хоть одно сообщение.</summary>
    public bool IsFileReferenced(string path)
    {
        using var cmd = Command("SELECT 1 FROM messages WHERE file_path = $path LIMIT 1");
        cmd.Parameters.AddWithValue("$path", path);
        return cmd.ExecuteScalar() != null;
    }

    // ---- Перенос старой переписки ----

    /// <summary>Таблицы истории, которые переносятся из старой базы (без аккаунта) в базу аккаунта.</summary>
    private static readonly string[] HistoryTables =
        { "contacts", "messages", "groups", "group_receipts", "left_groups", "reminders", "reminder_tombstones" };

    /// <summary>
    /// Добавить к этой базе историю из другой (старой, без аккаунта). Уже имеющееся не трогается.
    /// Старую базу нужно перед этим открыть как HistoryStore — чтобы у неё были все колонки.
    /// </summary>
    public void CopyHistoryFrom(string otherPath)
    {
        using (var attach = Command("ATTACH DATABASE $path AS old"))
        {
            attach.Parameters.AddWithValue("$path", otherPath);
            attach.ExecuteNonQuery();
        }
        try
        {
            // Колонки — общие для обеих баз (порядок мог разойтись при обновлениях).
            var columns = HistoryTables.ToDictionary(t => t, t => Columns("main", t).Intersect(Columns("old", t)).ToList());
            using var transaction = _db.BeginTransaction();
            void Run(string sql)
            {
                using var cmd = Command(sql);
                cmd.Transaction = transaction;
                cmd.ExecuteNonQuery();
            }
            // Что пришло из старой базы — то и выгрузим на сервер (написанное уже с аккаунтом там и так есть).
            Run("INSERT OR IGNORE INTO import_queue (id) SELECT id FROM old.messages WHERE id NOT IN (SELECT id FROM main.messages)");
            foreach (var (table, list) in columns.Where(c => c.Value.Count > 0).Select(c => (c.Key, string.Join(", ", c.Value))))
                Run($"INSERT OR IGNORE INTO main.{table} ({list}) SELECT {list} FROM old.{table}");
            transaction.Commit();
        }
        finally
        {
            Execute("DETACH DATABASE old");
        }
    }

    private List<string> Columns(string schema, string table)
    {
        using var cmd = Command($"SELECT name FROM pragma_table_info('{table}', '{schema}')");
        using var reader = cmd.ExecuteReader();
        var result = new List<string>();
        while (reader.Read()) result.Add(reader.GetString(0));
        return result;
    }

    /// <summary>
    /// Всё, что было связано с одним Id (собеседника или своим старым), — теперь на другом: человек перешёл
    /// на аккаунт. true — что-то нашлось и поменялось.
    /// </summary>
    public bool RemapPeer(Guid from, Guid to)
    {
        var f = from.ToString();
        var t = to.ToString();
        var changed = 0;
        using var transaction = _db.BeginTransaction();
        void Run(string sql)
        {
            using var cmd = Command(sql);
            cmd.Transaction = transaction;
            cmd.Parameters.AddWithValue("$f", f);
            cmd.Parameters.AddWithValue("$t", t);
            changed += cmd.ExecuteNonQuery();
        }
        Run("UPDATE messages SET peer_id = $t WHERE peer_id = $f");
        Run("UPDATE messages SET sender_id = $t WHERE sender_id = $f");
        Run("UPDATE OR IGNORE group_receipts SET peer_id = $t WHERE peer_id = $f");
        Run("DELETE FROM group_receipts WHERE peer_id = $f");
        Run("UPDATE groups SET members = replace(members, $f, $t) WHERE instr(members, $f) > 0");
        Run("UPDATE reminders SET data = replace(data, $f, $t) WHERE instr(data, $f) > 0");
        Run("DELETE FROM outbox WHERE peer_id = $f");
        // Собеседник: если под новым Id уже есть — старая запись не нужна.
        Run("UPDATE OR IGNORE contacts SET id = $t WHERE id = $f");
        Run("DELETE FROM contacts WHERE id = $f");
        transaction.Commit();
        return changed > 0;
    }

    /// <summary>Вложение загружено на сервер (при переносе) — повторно не загружать.</summary>
    public void SetServerFile(Guid messageId, Guid fileId)
    {
        using var cmd = Command("UPDATE messages SET server_file = $file WHERE id = $id");
        cmd.Parameters.AddWithValue("$file", fileId.ToString());
        cmd.Parameters.AddWithValue("$id", messageId.ToString());
        cmd.ExecuteNonQuery();
    }

    public int CountMessages()
    {
        using var cmd = Command($"SELECT COUNT(*) FROM messages WHERE kind IN ({(int)MessageKind.Text}, {(int)MessageKind.Image}, {(int)MessageKind.File})");
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>Перенесённые сообщения по порядку (время, Id) после заданного — для выгрузки на сервер пачками.</summary>
    public List<StoredMessage> MessagesAfter(DateTime after, Guid afterId, int limit)
    {
        using var cmd = Command($"""
            SELECT {MessageColumns}, peer_id FROM messages
            WHERE kind IN ({(int)MessageKind.Text}, {(int)MessageKind.Image}, {(int)MessageKind.File})
              AND id IN (SELECT id FROM import_queue)
              AND (timestamp > $t OR (timestamp = $t AND id > $id))
            ORDER BY timestamp, id LIMIT $limit
            """);
        cmd.Parameters.AddWithValue("$t", after.Ticks);
        cmd.Parameters.AddWithValue("$id", afterId.ToString());
        cmd.Parameters.AddWithValue("$limit", limit);
        using var reader = cmd.ExecuteReader();
        var result = new List<StoredMessage>();
        while (reader.Read())
            result.Add(new StoredMessage(Guid.Parse(reader.GetString(MessageColumnCount)), ReadMessage(reader)));
        return result;
    }

    // ---- Служебное ----

    private const string MessageColumns =
        "id, outgoing, text, timestamp, broadcast, status, is_read, read_receipt_sent, kind, file_name, file_path, file_size, " +
        "reply_to, reply_author, reply_text, edited, sender_id, sender_name, quiet, sticker, server_file";

    private const int MessageColumnCount = 21;

    private static List<ChatMessage> ReadMessages(SqliteCommand cmd)
    {
        using var reader = cmd.ExecuteReader();
        var result = new List<ChatMessage>();
        while (reader.Read())
            result.Add(ReadMessage(reader));
        return result;
    }

    private static ChatMessage ReadMessage(SqliteDataReader reader)
    {
        var status = (MessageStatus)reader.GetInt32(5);
        var id = Guid.Parse(reader.GetString(0));
        var kind = (MessageKind)reader.GetInt32(8);
        var fileName = reader.GetString(9);
        var replyTo = reader.GetString(12);
        var senderId = reader.GetString(16);
        return new ChatMessage
        {
            Id = id,
            IsOutgoing = reader.GetBoolean(1),
            Text = reader.GetString(2),
            Timestamp = new DateTime(reader.GetInt64(3)),
            IsBroadcast = reader.GetBoolean(4),
            // Если программу закрыли посреди отправки — отправим заново.
            Status = status == MessageStatus.Sending ? MessageStatus.Queued : status,
            IsRead = reader.GetBoolean(6),
            ReadReceiptSent = reader.GetBoolean(7),
            Kind = kind,
            FileName = fileName,
            ImagePath = kind == MessageKind.Image ? ImageStore.PathFor(id, fileName) : "",
            FilePath = reader.GetString(10),
            FileSize = reader.GetInt64(11),
            ReplyToId = replyTo.Length > 0 ? Guid.Parse(replyTo) : null,
            ReplyAuthor = reader.GetString(13),
            ReplyText = reader.GetString(14),
            IsEdited = reader.GetBoolean(15),
            SenderId = senderId.Length > 0 ? Guid.Parse(senderId) : null,
            SenderName = reader.GetString(17),
            IsQuiet = reader.GetBoolean(18),
            IsSticker = reader.GetBoolean(19),
            ServerFileId = reader.GetString(20) is { Length: > 0 } serverFile ? Guid.Parse(serverFile) : null,
        };
    }

    private SqliteCommand Command(string sql)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        return cmd;
    }

    private void AddColumnIfMissing(string column, string definition) =>
        AddColumnIfMissing("messages", column, definition);

    private void AddColumnIfMissing(string table, string column, string definition)
    {
        using var info = Command($"SELECT 1 FROM pragma_table_info('{table}') WHERE name = '{column}'");
        if (info.ExecuteScalar() == null)
            Execute($"ALTER TABLE {table} ADD COLUMN {column} {definition}");
    }

    private void Execute(string sql)
    {
        using var cmd = Command(sql);
        cmd.ExecuteNonQuery();
    }

    public void Dispose() => _db.Dispose();
}
