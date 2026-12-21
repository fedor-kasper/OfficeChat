using OfficeChat.Models;
using OfficeChat.Services;
using Xunit;
using static OfficeChat.Services.SupplierInvoices;

namespace OfficeChat.Server.Tests;

public class SupplierInvoiceTests
{
    private static readonly DateTime Start = new(2026, 4, 10);

    [Fact]
    public void TrinityReadsOnlyExpensesFromSalesAndPreservesLeadingZeros()
    {
        string[] sale = ["10.04.2026", "1 234,50", "", "Реализация товаров и услуг 00001234 от 10.04.2026 08:04:03"];
        var result = ParseTrinity([sale, sale,
            ["10.04.2026", "", "5 000", "Приходный кассовый ордер 55 от 10.04.2026 10:11:12"],
            ["10.04.2026", "", "30", "Возврат от покупателя 88"],
            ["09.04.2026", "15,00", "", "Реализация товаров и услуг 00001233 от 09.04.2026 11:10:09"]],
            "-250,40", Start);
        var order = Assert.Single(result.Orders);
        Assert.Equal("trinity-parts:invoice:00001234", order.External);
        Assert.Equal(123450, order.Sum);
        Assert.Equal(-25040L, result.Balance);
        Assert.True(CashService.IsShipment(order));
        Assert.Empty(result.Returns);
        Assert.Throws<SiteException>(() => ParseTrinity([sale, [sale[0], "2000", "", sale[3]]], "0", Start));
    }

    [Fact]
    public void StPartsUsesFullAmountForLedgerAndRemainderForCardPayment()
    {
        var card = new StCard("Реализация товаров и услуг ST001 от 10.04.2026", "2 300,75", "480,05", "ЧАСТИЧНО ОПЛАЧЕНО");
        var data = ParseSt([card, new("Реализация товаров и услуг ST002 от 10.04.2026", "123", "", "ОПЛАЧЕНО")], "-480,05", Start);
        var order = Assert.Single(data.Orders);
        Assert.Equal("stparts:invoice:ST001", order.External);
        Assert.Equal(230075, order.Sum);
        Assert.Equal(48005, order.ToPay);
        Assert.True(CashService.IsShipment(order));
        Assert.Equal(-48005L, data.Balance);
        Assert.Throws<SiteException>(() => ParseSt([card with { Remaining = "" }], "0", Start));
        Assert.Throws<SiteException>(() => ParseSt([card with { Remaining = "3000" }], "0", Start));
        Assert.Throws<SiteException>(() => ParseSt([card with { Status = "?" }], "0", Start));
    }

    [Theory]
    [InlineData("К ОПЛАТЕ")]
    [InlineData("ПРОСРОЧЕНО")]
    public void StPartsIncludesOpenInvoicesAndHonorsCutoff(string status)
    {
        StCard card = new("Реализация товаров и услуг ST99 от 10.04.2026", "300", "", status);
        Assert.Equal(30000, Assert.Single(ParseSt([card], "0", Start).Orders).ToPay);
        Assert.Empty(ParseSt([card], "0", Start.AddDays(1)).Orders);
    }

    [Fact]
    public void EuroUsesPrintedInvoiceDateAndChecksNewAndUsedTotals()
    {
        EuroRow row = new("документ (123)", "Готово к отгрузке", "1 230 a");
        EuroDocument doc = new("123", "Расходная накладная № документ от 10.04.2026", "1230.00");
        var result = ParseEuro([row, row, new("124", "Оплачена", "10 a")], [doc], "Новые  5 a\nБ/у  -1 230 a", Start);
        var order = Assert.Single(result.Orders);
        Assert.Equal(123000, order.Sum);
        Assert.Equal("euroauto:invoice:123", order.External);
        Assert.Equal(-122500L, result.Balance);
        Assert.True(CashService.IsShipment(order));
        Assert.Empty(ParseEuro([row], [doc], "", Start.AddDays(1)).Orders);
        Assert.Throws<SiteException>(() => ParseEuro([row], [], "", Start));
        Assert.Throws<SiteException>(() => ParseEuro([row], [doc with { Total = "1250" }], "", Start));
        Assert.Throws<SiteException>(() => EuroNumber("123?arg"));
    }
}
