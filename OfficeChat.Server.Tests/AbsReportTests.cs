using OfficeChat.Services;
using Xunit;

namespace OfficeChat.Server.Tests;

public class AbsReportTests
{
    private static readonly string[] Header = ["Номер", "Дата документа", "Документ", "Дата платежа",
        "Начальный остаток", "Расход", "Приход", "Конечный остаток"];
    private static readonly string[] Total = ["Итого", "", "200 ₽", "10 ₽", "-190,25 ₽"];
    private static string[] Invoice(string id, string amount) => [id, "11.05.2026 06:00:00",
        "Реализация товаров услуг", "12.05.2026 23:59:59", "500 ₽", amount, "0 ₽", "-600 ₽"];

    [Fact]
    public void UsesExpenseOncePerDocumentAndKeepsSamePriceInvoices()
    {
        var row = Invoice("СТК-101", "1 234,50 ₽");
        var data = AbsReport.Parse(Header, [row, row, Invoice("СТК-102", row[5]),
            ["", "", "Приходный кассовый ордер", "", "", "0 ₽", "1250 ₽", ""],
            ["", "", "Возврат от клиента", "", "", "", "500 ₽", ""], Total], DateTime.MinValue);
        Assert.Equal(-19025L, data.Balance);
        Assert.Equal(2, data.Orders.Count);
        Assert.Equal(2, data.Orders.Select(o => o.External).Distinct().Count());
        Assert.All(data.Orders, o => { Assert.True(CashService.IsShipment(o)); Assert.Equal(123450, o.Sum); });
        Assert.Empty(data.Returns);
        Assert.Empty(AbsReport.Parse(Header, [row, Total], new DateTime(2026, 5, 12)).Orders);
    }

    [Fact]
    public void RejectsConflictsMissingTotalsAndBadAmounts()
    {
        var row = Invoice("1", "200 ₽");
        Assert.Throws<SiteException>(() => AbsReport.Parse(Header, [row, Invoice("1", "300 ₽"), Total], DateTime.MinValue));
        Assert.Throws<SiteException>(() => AbsReport.Parse(Header, [row], DateTime.MinValue));
        Assert.Throws<SiteException>(() => AbsReport.Parse(Header, [Invoice("1", "?"), Total], DateTime.MinValue));
    }
}
