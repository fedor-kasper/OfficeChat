using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using OfficeChat.Models;

namespace OfficeChat.Services;

public sealed record CashSiteOffer(long Version, int Parts, bool LocalSession);
public sealed record CashSitePart(Guid Link, long Version, int Index = 0, byte[]? Data = null);

public sealed partial class CashService
{
    // One complete report per link. The ledger, credentials, cookies and raw pages never enter a report.
    // Send all orders so that every till can match its own journal, including cancellations and manual payments.
    private sealed record SiteCopy(Guid Link, Guid Device, string Machine, long Version,
        List<ExternalOrder> Orders, List<ExternalOrder> Active, List<ExternalPayment> Payments,
        long? Balance, string BalanceSource);

    private const int SiteChunk = 720; // also fits the JSON/base64 envelope in a normal LAN datagram
    private const int MaxParts = 768;
    private const int SiteWindow = 16;
    private const int MaxReportBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan SiteLifetime = TimeSpan.FromMinutes(15);
    private sealed record Publication(CashSiteOffer Offer, byte[] Bytes)
    {
        public DateTime LastRequest { get; set; }
    }

    private sealed class Download(Guid device, CashSiteOffer offer)
    {
        public Guid Device { get; } = device;
        public CashSiteOffer Offer { get; } = offer;
        public byte[]?[] Parts { get; } = new byte[offer.Parts][];
        public int FirstMissing { get; set; }
        public int RequestedUntil { get; set; }
    }

    private readonly Dictionary<Guid, Publication> _outgoingSites = new();
    private readonly Dictionary<Guid, Download> _incomingSites = new();
    private readonly Dictionary<Guid, SiteCopy> _copies = new();

    private void ForgetSite(Guid link)
    {
        _copies.Remove(link);
        _incomingSites.Remove(link);
        _outgoingSites.Remove(link);
    }

    private static bool Current(long version) =>
        version >= (DateTime.UtcNow - SiteLifetime).Ticks && version <= DateTime.UtcNow.AddMinutes(5).Ticks;

    private Dictionary<Guid, CashSiteOffer>? SiteOffers() => _outgoingSites.Count == 0 ? null :
        _outgoingSites.Where(p => Current(p.Value.Offer.Version)).ToDictionary(p => p.Key, p => p.Value.Offer);

    private void PublishSite(Supplier supplier, bool localSession, SiteDebug? debug)
    {
        var link = supplier.Link!;
        if (string.IsNullOrWhiteSpace(_settings.CashCode)) return;
        _outgoingSites.Remove(link.Id, out var previous);
        var version = Math.Max(DateTime.UtcNow.Ticks, (previous?.Offer.Version ?? 0) + 1);
        var copy = new SiteCopy(link.Id, _settings.CashDeviceId, Environment.MachineName, version,
            _siteOrders[supplier.Id], supplier.ActiveForumOrders, supplier.SitePayments,
            supplier.SiteBalance, supplier.SiteBalanceSource);
        var plain = JsonSerializer.SerializeToUtf8Bytes(copy);
        if (plain.Length > MaxReportBytes) { debug?.Line("Слишком большой отчёт для передачи кассам"); return; }
        using var buffer = new MemoryStream();
        using (var stream = new BrotliStream(buffer, CompressionLevel.Fastest, true)) stream.Write(plain);
        var bytes = buffer.ToArray();
        int count = (bytes.Length + SiteChunk - 1) / SiteChunk;
        if (count > MaxParts) { debug?.Line("Слишком много частей отчёта"); return; }

        _copies[link.Id] = copy;
        _incomingSites.Remove(link.Id);
        _outgoingSites[link.Id] = new Publication(new(copy.Version, count, localSession), bytes)
            { LastRequest = previous?.LastRequest ?? DateTime.MinValue };
        SaveCopy(supplier, bytes);
        debug?.Line($"Для касс: {copy.Orders.Count} заказов, {count} частей");
        if (_transport != null && Seal(Hello()) is { } data) _transport.Broadcast(data);
    }

    private void SaveCopy(Supplier supplier, byte[] bytes)
    {
        try { _store.SaveSiteCache(supplier.Id, supplier.Link!.Id, bytes); }
        catch (Microsoft.Data.Sqlite.SqliteException ex) { Log.Warn("Касса: не удалось сохранить отчёт", ex); }
    }

    private static SiteCopy? DecodeSite(byte[] bytes, Guid link)
    {
        if (bytes.Length > MaxParts * SiteChunk) return null;
        try
        {
            using var stream = new BrotliStream(new MemoryStream(bytes), CompressionMode.Decompress);
            using var output = new MemoryStream();
            var chunk = new byte[8192];
            int n;
            while ((n = stream.Read(chunk)) > 0)
            {
                if (output.Length + n > MaxReportBytes) return null;
                output.Write(chunk, 0, n);
            }
            var copy = JsonSerializer.Deserialize<SiteCopy>(output.GetBuffer().AsSpan(0, (int)output.Length));
            if (copy == null || copy.Link != link || copy.Device == Guid.Empty ||
                copy.Version <= 0 || copy.Version > DateTime.MaxValue.Ticks ||
                copy.Machine is not { Length: > 0 and <= 100 } || copy.BalanceSource is not { Length: <= 500 } ||
                copy.Orders == null || copy.Active == null || copy.Payments == null ||
                copy.Balance is > Money.MaxAmount or < -Money.MaxAmount ||
                copy.Orders.Concat(copy.Active).Any(o => o == null || o.Number is not { Length: > 0 and <= 100 } ||
                    o.Status is not { Length: <= 200 } || o.External.Length is 0 or > 100 || o.Sum is < 0 or > Money.MaxAmount ||
                    o.Remaining is < 0 || o.Remaining > o.Sum) ||
                copy.Payments.Any(p => p == null || p.Number is not { Length: <= 200 } || p.Sum is < 0 or > Money.MaxAmount))
                return null;
            return copy;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or JsonException)
        {
            Log.Warn("Касса: повреждённый отчёт сайта", ex);
            return null;
        }
    }

    private void RestoreSite(Supplier supplier)
    {
        var link = supplier.Link!;
        if (_store.SiteCache(supplier.Id, link.Id) is { } bytes && DecodeSite(bytes, link.Id) is { } copy)
            ApplyCopy(supplier, copy, true);
    }

    private void ApplyCopy(Supplier supplier, SiteCopy copy, bool cached)
    {
        _copies[copy.Link] = copy;
        _siteOrders[supplier.Id] = copy.Orders;
        supplier.ActiveForumOrders = copy.Active;
        supplier.SitePayments = copy.Payments;
        supplier.SiteBalance = copy.Balance;
        supplier.SiteBalanceSource = copy.BalanceSource;
        supplier.SiteBalanceUpdatedAt = new DateTime(copy.Version, DateTimeKind.Utc).ToLocalTime();
        supplier.SiteBalanceStale = cached;
        supplier.SiteStatus = CopyStatus(copy, cached);
        // Rebuild() already updates pending orders when loading a cached report.
        if (cached) return;
        UpdatePending(supplier);
        ObserveShipments(supplier, DateTimeOffset.UtcNow);
        Changed?.Invoke();
    }

    private static string CopyStatus(SiteCopy copy, bool stale) =>
        $"{(stale ? "Последние данные" : "Получено")} от {copy.Machine} · " +
        new DateTime(copy.Version, DateTimeKind.Utc).ToLocalTime().ToString("dd.MM HH:mm") +
        (stale ? " · ждём обновления по сети" : "");

    // Prefer a signed-in browser, then the computer which configured a password-based site.
    private PeerState? RemoteSource(CashOperation link)
    {
        if (_transport == null || _site != null) return null;
        // An expired sign-in on this PC must not hide a working session on another till.
        if (_outgoingSites.TryGetValue(link.Id, out var own) && own.Offer.LocalSession &&
            Current(own.Offer.Version) && LocalSite?.Invoke(link) != null) return null;
        return _peers.Values.Where(p => p.Sites.TryGetValue(link.Id, out var o) && Current(o.Version) &&
                (o.LocalSession || link.DeviceId == p.DeviceId) &&
                DateTime.UtcNow - p.LastSeen <= PeerTimeout)
            .OrderByDescending(p => p.Sites[link.Id].LocalSession)
            .ThenByDescending(p => p.DeviceId == link.DeviceId)
            .ThenByDescending(p => p.Sites[link.Id].Version).FirstOrDefault();
    }

    private void ShowRemoteStatus(Supplier supplier, SiteDebug? debug)
    {
        var link = supplier.Link!;
        var source = RemoteSource(link);
        if (_copies.TryGetValue(link.Id, out var copy))
        {
            var live = source?.DeviceId == copy.Device && source.Sites[link.Id].Version == copy.Version;
            supplier.SiteBalanceStale = !live;
            supplier.SiteStatus = CopyStatus(copy, !live);
        }
        else supplier.SiteStatus = source != null ? $"Загружаем накладные с {source.Machine}…" :
            _transport != null || !string.IsNullOrWhiteSpace(_settings.CashCode)
                ? SupplierInvoices.BrowserOnly(link.Name)
                    ? "Ждём данные от кассы с открытым кабинетом. Войти достаточно на одном ПК."
                    : $"Ждём обновления от кассы {link.Machine}."
                : "Войдите на этом ПК или подключите кассы с одинаковым кодом.";
        debug?.Line(supplier.SiteStatus);
    }

    private void CheckSiteSources()
    {
        foreach (var supplier in Suppliers)
        {
            if (supplier.Link is not { } link || !_copies.TryGetValue(link.Id, out var copy) ||
                supplier.SiteBalanceStale || copy.Device == _settings.CashDeviceId) continue;
            if (RemoteSource(link) is { } source && source.DeviceId == copy.Device &&
                source.Sites[link.Id].Version == copy.Version) continue;
            supplier.SiteBalanceStale = true;
            supplier.SiteStatus = CopyStatus(copy, true);
            Changed?.Invoke();
        }
    }

    private void OnSiteOffers(PeerState peer, Dictionary<Guid, CashSiteOffer>? offers)
    {
        peer.Sites = offers?.Where(p => p.Value is { Parts: > 0 and <= MaxParts } && Current(p.Value.Version))
            .Take(100).ToDictionary() ?? new();
        // Wait for this till's payments and skips before showing any new shipment notifications.
        if (peer.Sites.Count == 0 || !peer.WasInSync) return;
        foreach (var supplier in Suppliers)
        {
            if (supplier.Link is not { } link || !peer.Sites.TryGetValue(link.Id, out var offer) ||
                RemoteSource(link) != peer) continue;
            if (_copies.TryGetValue(link.Id, out var last) && last.Device == peer.DeviceId && last.Version >= offer.Version)
            {
                if (supplier.SiteBalanceStale && last.Version == offer.Version) ApplyCopy(supplier, last, false);
                continue;
            }
            if (!_incomingSites.TryGetValue(link.Id, out var download) ||
                download.Device != peer.DeviceId || download.Offer != offer)
                _incomingSites[link.Id] = download = new Download(peer.DeviceId, offer);
            RequestParts(peer, link.Id, download);
        }
    }

    private void RequestParts(PeerState peer, Guid link, Download download)
    {
        download.RequestedUntil = Math.Min(download.FirstMissing + SiteWindow, download.Parts.Length);
        SendSite(peer, CashPacket.SiteRequestType, new(link, download.Offer.Version, download.FirstMissing));
    }

    private void SendSite(PeerState peer, string type, CashSitePart site)
    {
        if (Seal(new CashPacket { Type = type, DeviceId = _settings.CashDeviceId, Site = site }) is { } data)
            _transport?.Send(data, peer.EndPoint);
    }

    private void HandleSitePacket(CashPacket packet, IPEndPoint from)
    {
        if (packet.Site is not { } part || !_peers.TryGetValue(packet.DeviceId, out var peer) ||
            !from.Equals(peer.EndPoint) || part.Index < 0 || !Current(part.Version)) return;
        var supplier = Suppliers.FirstOrDefault(s => s.Link?.Id == part.Link);
        if (supplier == null) return;
        if (packet.Type == CashPacket.SitePartType)
        {
            if (!_incomingSites.TryGetValue(part.Link, out var d) || d.Device != peer.DeviceId ||
                d.Offer.Version != part.Version || part.Index >= d.RequestedUntil ||
                part.Data is not { Length: > 0 and <= SiteChunk } || d.Parts[part.Index] != null) return;
            d.Parts[part.Index] = part.Data;
            while (d.FirstMissing < d.Parts.Length && d.Parts[d.FirstMissing] != null) d.FirstMissing++;
            if (d.FirstMissing < d.RequestedUntil) return;
            if (d.FirstMissing < d.Parts.Length) { RequestParts(peer, part.Link, d); return; }

            _incomingSites.Remove(part.Link);
            if (!peer.WasInSync || RemoteSource(supplier.Link!) != peer ||
                peer.Sites[part.Link].Version != part.Version) return;
            var bytes = d.Parts.SelectMany(b => b!).ToArray();
            if (DecodeSite(bytes, part.Link) is not { } copy || copy.Device != peer.DeviceId || copy.Version != part.Version) return;
            _outgoingSites.Remove(part.Link);
            SaveCopy(supplier, bytes);
            ApplyCopy(supplier, copy, false);
            return;
        }

        if (!_outgoingSites.TryGetValue(part.Link, out var pub) || pub.Offer.Version != part.Version) return;
        if (packet.Type == CashPacket.SiteRefreshType)
        {
            if (DateTime.UtcNow - pub.LastRequest < TimeSpan.FromMinutes(1) || _refreshingSites) return;
            pub.LastRequest = DateTime.UtcNow;
            _ = RefreshConnectedSiteAsync(supplier);
            return;
        }
        for (int i = part.Index; i < Math.Min(pub.Offer.Parts, part.Index + SiteWindow); i++)
        {
            var start = i * SiteChunk;
            SendSite(peer, CashPacket.SitePartType, new(part.Link, part.Version, i,
                pub.Bytes[start..Math.Min(start + SiteChunk, pub.Bytes.Length)]));
        }
    }

    public async Task RefreshConnectedSiteAsync(Supplier supplier)
    {
        if (_disposed || !_settings.CashMode || supplier.Link == null) return;
        var debug = new SiteDebug(supplier.Link.Name);
        try { await RefreshSupplierAsync(supplier, debug); }
        catch (Exception ex) { Log.Warn("Касса: ошибка обновления поставщика", ex); }
        try { debug.Save(automatic: true); }
        catch (Exception ex) { Log.Warn("Касса: не удалось сохранить отчёт", ex); }
    }

    public Task RefreshFromPanelAsync(Supplier supplier)
    {
        if (supplier.Link is not { } link || RemoteSource(link) is not { } peer)
            return supplier.Link?.Name == SupplierInvoices.StParts ? RefreshConnectedSiteAsync(supplier) : RefreshSitesAsync();
        SendSite(peer, CashPacket.SiteRefreshType, new(link.Id, peer.Sites[link.Id].Version));
        supplier.SiteStatus = $"Запрос отправлен на {peer.Machine} в {DateTime.Now:HH:mm}" +
            (supplier.SiteBalanceUpdatedAt is { } last ? $" · данные на {last:dd.MM HH:mm}" : "");
        Changed?.Invoke();
        return Task.CompletedTask;
    }
}
