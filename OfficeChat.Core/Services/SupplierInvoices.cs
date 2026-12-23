using System.Globalization;
using System.Text.RegularExpressions;
using OfficeChat.Models;

namespace OfficeChat.Services;

/// <summary>Financial documents from the Windows browser. Only shipments become pending cards.</summary>
public static class SupplierInvoices
{
    public const string Trinity = "trinity-parts";
    public const string StParts = "stparts";
    public const string EuroAuto = "euroauto";

    public static bool IsInvoiceSite(string id) => id is Trinity or StParts or EuroAuto;
    public static bool BrowserOnly(string id) => id == AbsReport.Id || IsInvoiceSite(id);

    public sealed record StCard(string Heading, string Total, string Remaining, string Status);
    public sealed record EuroRow(string Label, string Status, string Amount);
    public sealed record EuroDocument(string Number, string Heading, string Total);

    private static long Amount(string value, string field, bool signed = false)
    {
        var normalized = Regex.Replace(value.Trim(), @"(?<=\d)\s*a$", ""); // ЕвроАвто рисует ₽ шрифтом
        var amount = signed ? Money.ParseSigned(normalized) : Money.Parse(normalized);
        if (amount == null || (!signed && amount <= 0))
            throw new SiteException($"Проверьте сумму в поле «{field}».");
        return amount.Value;
    }

    private static DateTime Date(string text) =>
        DateTime.TryParseExact(text, ["dd.MM.yyyy", "dd.MM.yyyy HH:mm:ss"], CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date) ? date : throw new SiteException("Не распознана дата накладной.");

    private static (string Number, DateTime Date) Sale(string heading)
    {
        var m = Regex.Match(heading.Trim(),
            @"^Реализация товаров и услуг\s+№?\s*([\p{L}\d./_-]{1,70})\s+от\s+(\d{2}\.\d{2}\.\d{4}(?: \d{2}:\d{2}:\d{2})?)$",
            RegexOptions.IgnoreCase);
        if (!m.Success) throw new SiteException("Не удалось определить номер и дату реализации.");
        return (m.Groups[1].Value, Date(m.Groups[2].Value));
    }

    private sealed class Batch(string site, DateTime since, SiteDebug? debug)
    {
        private readonly Dictionary<string, ExternalOrder> _orders = new();

        public void Add(string number, DateTime date, long sum, long? remaining = null)
        {
            var key = $"{site}:invoice:{number}";
            var order = new ExternalOrder(number, date, "Отгружен", sum) { ExternalKey = key, Remaining = remaining };
            debug?.Line($"{order.Summary}" + (date < since ? " — до начала учёта" : ""));
            if (date < since) return;
            if (!_orders.TryAdd(key, order) && _orders[key] != order)
                throw new SiteException($"Разные суммы или даты у накладной №{number}. Повторите обновление.");
        }

        public SiteData Result(long? balance, string source) =>
            new(_orders.Values.ToList(), []) { Balance = balance, BalanceSource = source };
    }

    public static SiteData ParseTrinity(IEnumerable<string[]> rows, string balance, DateTime since, SiteDebug? debug = null)
    {
        var batch = new Batch(Trinity, since, debug);
        foreach (var row in rows)
        {
            // Дата, расход, приход, основание. Приход может быть кассовым ордером или возвратом.
            if (row.Length != 4) throw new SiteException("Тринити Партс: изменились колонки отчёта.");
            if (!row[3].StartsWith("Реализация", StringComparison.OrdinalIgnoreCase))
            {
                debug?.Line($"Тринити Партс: {row[0]} — пропущено движение без реализации");
                continue;
            }
            var (number, date) = Sale(row[3]);
            if (Date(row[0]) != date.Date) throw new SiteException($"Тринити Партс: проверьте дату реализации №{number}.");
            batch.Add(number, date, Amount(row[1], "Расход"));
        }
        return batch.Result(Amount(balance, "На счету", true), "Тринити Партс · на счету без резерва");
    }

    public static SiteData ParseSt(IEnumerable<StCard> cards, string balance, DateTime since, SiteDebug? debug = null)
    {
        var batch = new Batch(StParts, since, debug);
        foreach (var card in cards)
        {
            var (number, date) = Sale(card.Heading);
            var status = card.Status.Trim().ToUpperInvariant();
            if (status == "ОПЛАЧЕНО")
            {
                debug?.Line($"STparts: №{number} уже оплачен");
                continue;
            }
            if (status is not ("К ОПЛАТЕ" or "ЧАСТИЧНО ОПЛАЧЕНО" or "ПРОСРОЧЕНО"))
                throw new SiteException($"STparts: проверьте статус оплаты №{number}.");
            var total = Amount(card.Total, "К оплате");
            long? remaining = card.Remaining.Length > 0 ? Amount(card.Remaining, "Осталось оплатить") : null;
            if (remaining > total || (status == "ЧАСТИЧНО ОПЛАЧЕНО" && (remaining == null || remaining == total)))
                throw new SiteException($"STparts: остаток не согласуется с суммой №{number}.");
            batch.Add(number, date, total, remaining);
        }
        return batch.Result(Amount(balance, "Баланс клиента", true), "STparts · баланс клиента");
    }

    public static string EuroNumber(string label)
    {
        var match = Regex.Match(label.Trim(), @"(?:\((\d{1,18})\)|^№?\s*(\d{1,18}))$");
        if (!match.Success) throw new SiteException("ЕвроАвто: нет номера накладной.");
        return match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
    }

    public static bool EuroPending(EuroRow row) => row.Status.Trim().ToLowerInvariant() switch
    {
        "готово к отгрузке" or "готова к отгрузке" or "отгружена" or "в пути" or "к оплате" or "выдана" => true,
        "оплачена" or "отменена" or "отменено" or "в сборке" or "в заявке" => false,
        _ => throw new SiteException("ЕвроАвто: неизвестный статус накладной. Проверьте раздел оплаты.")
    };

    public static SiteData ParseEuro(IEnumerable<EuroRow> rows, IEnumerable<EuroDocument> documents,
        string balance, DateTime since, SiteDebug? debug = null)
    {
        var batch = new Batch(EuroAuto, since, debug);
        var byNumber = documents.ToDictionary(d => d.Number);
        foreach (var row in rows.Where(EuroPending))
        {
            var number = EuroNumber(row.Label);
            if (!byNumber.TryGetValue(number, out var doc))
                throw new SiteException($"ЕвроАвто: не получена накладная №{number}.");
            var heading = Regex.Match(doc.Heading, @"^Расходная накладная\s+№.*?\s+от\s+(\d{2}\.\d{2}\.\d{4})\b");
            if (!heading.Success) throw new SiteException($"ЕвроАвто: нет даты накладной №{number}.");
            var total = Amount(doc.Total, "Итого");
            if (total != Amount(row.Amount, "Сумма"))
                throw new SiteException($"ЕвроАвто: сумма к оплате отличается от итога накладной №{number}. Проверьте документ.");
            batch.Add(number, Date(heading.Groups[1].Value), total);
        }
        var values = Regex.Match(balance, @"Новые\s+([−\-\d\s.,]+?)\s*[a₽]\s*Б/у\s+([−\-\d\s.,]+?)\s*[a₽]", RegexOptions.IgnoreCase);
        if (!values.Success) return batch.Result(null, "");
        var fresh = Amount(values.Groups[1].Value, "Новые", true);
        var used = Amount(values.Groups[2].Value, "Б/у", true);
        return batch.Result(fresh + used, $"ЕвроАвто · новые {Money.FormatSigned(fresh)}, б/у {Money.FormatSigned(used)}");
    }
}
