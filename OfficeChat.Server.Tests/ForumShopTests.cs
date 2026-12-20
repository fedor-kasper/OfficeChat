using System.Net;
using OfficeChat.Models;
using OfficeChat.Services;
using Xunit;

namespace OfficeChat.Server.Tests;

public class ForumShopTests
{
    private sealed class Cabinet(bool failBalance = false) : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var path = request.RequestUri!.PathAndQuery.Replace("/api/v1/", "");
            Calls.Add(path);
            Assert.Equal("shop.forum-auto.ru", request.RequestUri.Host);
            var token = request.Headers.Authorization?.Parameter;
            if (path == "auth-anonymous") Assert.Null(token);
            else Assert.Equal(path == "sign-in/" ? "guest" : "member", token);
            var json = path switch
            {
                "auth-anonymous" => """{"data":{"access":{"token":"guest"}}}""",
                "sign-in/" when request.Method == HttpMethod.Post => """{"data":{"access":{"token":"member"}}}""",
                "order/filter?page=1&limit=50" => """
                    {"data":{"totalPages":2,"content":[
                      {"id":41,"number1C":"51","createdAt":"2026-03-16T14:00:00+00:00","orderStatus":{"id":21,"header":"Готов к погрузке"},"totalCost":120.30},
                      {"id":42,"number1C":"52","createdAt":"2026-03-16T13:00:00+00:00","orderStatus":{"id":140,"header":"Аннулирован"},"totalCost":99}
                    ]}}
                    """,
                "order/filter?page=2&limit=50" => """
                    {"data":{"totalPages":2,"content":[
                      {"id":43,"number1C":53,"createdAt":"2026-03-15T12:00:00+00:00","orderStatus":{"id":244,"header":"Продан"},"totalCost":100},
                      {"createdAt":"2025-03-15T12:00:00+00:00"}
                    ]}}
                    """,
                "balance/entries?page=0&limit=50" when !failBalance => """
                    {"status":{"failed":false,"refreshing":false,"loadedAt":"2026-03-16T15:00:00"},"page":0,"limit":1,"total":2,
                     "entries":[{"date":"2026-03-16T11:00:00","docType":"Накладная","balance":-123.45,"remainder":0,"amount":-600}]}
                    """,
                "balance/entries?page=1&limit=50" => """
                    {"status":{"failed":false},"page":1,"limit":1,"total":2,
                     "entries":[{"date":"2026-03-15T11:00:00","docType":"Возврат","docNumber":"64","amount":3.10,"balance":476.55}]}
                    """,
                _ => null
            };
            return Task.FromResult(new HttpResponseMessage(json == null ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
                { Content = new StringContent(json ?? "") });
        }
    }

    [Fact]
    public async Task CabinetWinsAndReadyIsPayableEvenWhenApiMissesIt()
    {
        var handler = new Cabinet();
        var data = await new ForumShopSite(handler).FetchAsync("test", "secret", new DateTime(2026, 3, 1), default);
        Assert.Equal(6, handler.Calls.Count);
        Assert.Equal(-12345, data.Balance);
        var credit = Assert.Single(data.Returns);
        Assert.Equal("forum:return:64", credit.External);
        Assert.Equal(310, credit.Sum);
        var api = new ExternalOrder("52", DateTime.Today, "Можно забрать", 999) { ForumStatus = 90 };
        var active = data.MergeForumOrders([api, api with { Number = "43" }, api with { Number = "54" }]);
        Assert.Equal(2, active.Count);
        var ready = Assert.Single(data.Orders.Where(o => o.Number == "51"));
        Assert.Equal(90, ready.ForumStatus);
        Assert.Equal(12030, ready.Sum);
        Assert.Equal("forum:order:51", ready.External);
        Assert.Equal(new[] { "51", "53", "54" }, data.Orders.Select(o => o.Number));
    }

    [Fact]
    public async Task MissingStatementDoesNotHideReadyOrdersOrInventBalance()
    {
        var data = await new ForumShopSite(new Cabinet(true)).FetchAsync("test", "secret", new DateTime(2026, 3, 1), default);
        Assert.Null(data.Balance);
        Assert.Contains("503", data.Warning);
        Assert.Empty(data.Returns);
        Assert.Equal("51", Assert.Single(data.MergeForumOrders([])).Number);
    }
}
