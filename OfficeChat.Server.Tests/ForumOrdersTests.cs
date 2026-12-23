using System.Net;
using OfficeChat.Services;

namespace OfficeChat.Server.Tests;

public class ForumOrdersTests
{
    private const string Ready = """
        [{"did":123,"dtc":"14.07.2026 12:42:52","statusId":90,
          "arTovs":[{"sum":345.87},{"sum":"10.03"},{"price":0}]}]
        """;

    [Fact]
    public void Ready_order_uses_archive_identity_and_line_totals()
    {
        var order = Assert.Single(ForumOrdersApi.Parse(Ready, "0"));
        Assert.Equal("forum:order:123", order.External);
        Assert.Equal(35590, order.Sum);
        Assert.Equal("Можно забрать", order.Status);
    }

    [Fact]
    public void Only_no_active_orders_is_an_empty_success()
    {
        const string empty = """{"errors":{"FaultCode":26}}""";
        Assert.Empty(ForumOrdersApi.Parse(empty, "0"));
        Assert.Throws<SiteException>(() => ForumOrdersApi.Parse(empty, "123"));
        Assert.Throws<SiteException>(() => ForumOrdersApi.Parse(Ready, "456"));
        Assert.Throws<SiteException>(() => ForumOrdersApi.Parse(Ready.Replace("345.87", "null"), "0"));
        Assert.Throws<SiteException>(() => ForumOrdersApi.Parse(Ready.Replace(":90", ":999"), "0"));
    }

    private sealed class Handler : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            Assert.Equal("api.forum-auto.ru", request.RequestUri!.Host);
            Assert.Equal("/v2/listOrders", request.RequestUri.AbsolutePath);
            Assert.Contains(Calls == 1 ? "did=0&" : "did=123&", request.RequestUri.Query);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(Calls == 1 ? "[]" : Ready.Replace(":90", ":100")) });
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Missing_order_checked_by_id_unless_already_in_archive(bool archived)
    {
        var previous = ForumOrdersApi.Parse(Ready, "0");
        var handler = new Handler();
        var result = await new ForumOrdersApi(handler).ReadAsync("test", "test", DateTime.MinValue,
            previous, archived ? previous : [], CancellationToken.None, null);
        Assert.Equal(archived ? 1 : 2, handler.Calls);
        if (archived) Assert.Empty(result);
        else Assert.Equal(100, Assert.Single(result).ForumStatus);
    }
}
