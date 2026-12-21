using System.Globalization;
using OfficeChat.Models;

namespace OfficeChat.Services;

public static class AbsReport
{
    public const string Id = "abstd";

    public static SiteData Parse(string[] headings, string[][] rows, DateTime since, SiteDebug? debug = null)
    {
        int Column(string name)
        {
            var index = Array.FindIndex(headings, h => h.Trim() == name);
            if (index < 0) throw new SiteException($"АБС: нет колонки «{name}»");
            return index;
        }
        int number = Column("Номер"), date = Column("Дата документа"), type = Column("Документ"),
            expense = Column("Расход");
        if (Column("Конечный остаток") != headings.Length - 1) throw new SiteException("АБС: проверьте колонки отчёта");
        Dictionary<string, ExternalOrder> invoices = new();
        long? balance = null;
        debug?.Line($"АБС: строк в отчёте {rows.Length}");
        foreach (var row in rows)
        {
            if (row.Length == 0) continue;
            if (row[0].Trim() == "Итого")
            {
                balance = Money.ParseSigned(row[^1]);
                continue;
            }
            if (row.Length != headings.Length) throw new SiteException("АБС: изменилась структура отчёта");
            var document = row[type].Trim();
            if (document is not ("Реализация товаров услуг" or "Реализация товаров и услуг"))
            {
                debug?.Line($"Пропуск: {document}");
                continue;
            }
            var id = row[number].Trim();
            if (id.Length is 0 or > 70 || !DateTime.TryParseExact(row[date].Trim(), "dd.MM.yyyy HH:mm:ss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var created) ||
                Money.Parse(row[expense]) is not long sum || sum <= 0)
                throw new SiteException("АБС: проверьте номер, дату и расход в строке реализации");
            debug?.Line($"АБС: №{id}, {created:O}, расход {sum} коп." + (created < since ? " — до начала учёта" : ""));
            if (created < since) continue;
            var order = new ExternalOrder(id, created, "Отгружен", sum) { ExternalKey = $"abstd:invoice:{created.Year}:{id}" };
            if (!invoices.TryAdd(order.External, order) && invoices[order.External] != order)
                throw new SiteException($"АБС: разные данные накладной №{id}");
        }
        if (balance == null) throw new SiteException("АБС: нет итоговой строки отчёта. Проверьте период и договор.");
        return new SiteData(invoices.Values.ToList(), []) { Balance = balance, BalanceSource = "АБС · конечный остаток отчёта" };
    }
}
