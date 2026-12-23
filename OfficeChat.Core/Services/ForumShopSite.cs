using System.Net.Http.Json;
using System.Text.Json;
using OfficeChat.Models;

namespace OfficeChat.Services;

/// <summary>Данные страниц /profile/orders и /profile/balance нового кабинета.</summary>
public sealed class ForumShopSite(HttpMessageHandler? handler = null) : ISupplierSite
{
    private const int Limit = 50;
    private const int MaxPages = 200;

    public async Task<SiteData> FetchAsync(string login, string password, DateTime since, CancellationToken cancel,
        SiteDebug? debug = null)
    {
        using var http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri("https://shop.forum-auto.ru/api/v1/"),
            Timeout = TimeSpan.FromSeconds(30)
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("OfficeChat/1.1");

        async Task<JsonElement> Request(string path, bool signIn = false)
        {
            debug?.Line($"Форум, кабинет · {path}");
            using var response = signIn
                ? await http.PostAsJsonAsync(path, new { login, password, remember = false }, cancel)
                : await http.GetAsync(path, cancel);
            debug?.Line($"HTTP {(int)response.StatusCode}");
            if (!response.IsSuccessStatusCode)
                throw new SiteException($"Форум · {path.Split('?')[0]} · HTTP {(int)response.StatusCode}" +
                    (signIn && (int)response.StatusCode is 400 or 401 or 403 ? ". Проверьте логин и пароль сайта" : ""));
            var root = await response.Content.ReadFromJsonAsync<JsonElement>(cancel);
            return root.TryGetProperty("data", out var data) ? data : root;
        }

        async Task Authorize(string path, bool signIn)
        {
            var data = await Request(path, signIn);
            var token = data.GetProperty("access").GetProperty("token").GetString();
            if (string.IsNullOrWhiteSpace(token)) throw new SiteException("Форум не подтвердил вход");
            http.DefaultRequestHeaders.Authorization = new("Bearer", token);
        }

        var orders = new Dictionary<string, ExternalOrder>();
        var aliases = new HashSet<string>();
        var stage = "вход";
        try
        {
            // Без гостевого токена sign-in возвращает HTTP 500 даже с правильным паролем.
            await Authorize("auth-anonymous", false);
            await Authorize("sign-in/", true);
            stage = "заказы";
            for (int page = 1; ; page++)
            {
                var data = await Request($"order/filter?page={page}&limit={Limit}");
                var rows = data.GetProperty("content");
                var total = data.GetProperty("totalPages").GetInt32();
                var before = orders.Count;
                bool older = false;
                foreach (var row in rows.EnumerateArray())
                {
                    var date = row.GetProperty("createdAt").GetDateTimeOffset().LocalDateTime;
                    if (date < since) { older = true; continue; }
                    var id = Number(row, "id");
                    var number = row.GetProperty("number1C").ToString();
                    var status = row.GetProperty("orderStatus");
                    var title = status.GetProperty("header").GetString() ?? throw new FormatException();
                    var code = status.GetProperty("id").GetInt32() switch
                    {
                        26 or 30 or 140 or 237 => 0,
                        156 or 170 or 244 => 100,
                        21 => 90,
                        _ when title is "Можно забрать" or "Готов к выдаче" or "Готов к погрузке" => 90,
                        _ when title is "Выдан" or "Продан" => 100,
                        _ when CashService.IsCancelledStatus(title) => 0,
                        _ => 50
                    };
                    if (string.IsNullOrWhiteSpace(number))
                    {
                        debug?.Line($"Служебный №{id} · {title} · ещё нет номера 1С");
                        if (code is 90 or 100) throw new SiteException("У готового заказа отсутствует номер 1С");
                        continue;
                    }
                    var order = new ExternalOrder(Number(row, "number1C"), date, title, Kopecks(row, "totalCost")) { ForumStatus = code };
                    orders.TryAdd(number, order);
                    aliases.Add(id);
                    debug?.Line($"{order.Summary} · статус {code}");
                }
                if (older || page >= total) break;
                if (page >= MaxPages || orders.Count == before)
                    throw new SiteException("Форум вернул неполный или повторяющийся список заказов");
            }
        }
        catch (Exception ex) when (ex is not SiteException && !cancel.IsCancellationRequested)
        {
            throw new SiteException($"Форум · {stage} · не удалось получить данные ({ex.GetType().Name})");
        }

        var result = new SiteData([], []) { ForumOrders = orders.Values.ToList(), ForumAliases = aliases };
        try
        {
            long? balance = null;
            var returns = new Dictionary<string, ExternalReturn>();
            string source = "Форум · баланс клиента";
            for (int page = 0; ; page++)
            {
                var path = $"balance/entries?page={page}&limit={Limit}";
                var data = await Request(path);
                for (int attempt = 0; page == 0 && data.GetProperty("status").GetProperty("refreshing").GetBoolean(); attempt++)
                {
                    if (attempt == 2) throw new SiteException("Сайт ещё формирует выписку");
                    await Task.Delay(TimeSpan.FromSeconds(5), cancel);
                    data = await Request(path);
                }
                var rows = data.GetProperty("entries");
                if (data.GetProperty("page").GetInt32() != page) throw new FormatException();
                var status = data.GetProperty("status");
                if (status.GetProperty("failed").ValueKind == JsonValueKind.True)
                    throw new SiteException("Сайт сообщил об ошибке обновления баланса");
                if (page == 0 && status.GetProperty("loadedAt").ValueKind == JsonValueKind.String)
                    source += $" от {status.GetProperty("loadedAt").GetDateTime():dd.MM HH:mm}";
                bool older = false;
                foreach (var row in rows.EnumerateArray())
                {
                    // В выписке новые документы сверху. remainder — остаток отдельного документа.
                    balance ??= Kopecks(row, "balance");
                    var date = row.GetProperty("date").GetDateTime();
                    if (date < since) { older = true; continue; }
                    if (row.GetProperty("docType").GetString() != "Возврат") continue;
                    var sum = Kopecks(row, "amount");
                    if (sum <= 0) { debug?.Line($"Возврат без зачисления · {sum} коп."); continue; }
                    var number = Number(row, "docNumber");
                    returns.TryAdd(number, new(number, date, "Поставлен на баланс", "выписка Форума", "", sum));
                }
                var limit = data.GetProperty("limit").GetInt32();
                if (older || (page + 1) * limit >= data.GetProperty("total").GetInt32()) break;
                if (page + 1 >= MaxPages || limit <= 0 || rows.GetArrayLength() == 0) throw new FormatException();
            }
            if (balance == null) throw new SiteException("В выписке Форума нет документов");
            result.Returns.AddRange(returns.Values);
            debug?.Line($"{source} · {Money.Format(balance.Value)}, возвратов {returns.Count}");
            return result with { Balance = balance, BalanceSource = source };
        }
        catch (Exception ex) when (!cancel.IsCancellationRequested)
        {
            var reason = ex is SiteException ? ex.Message : ex.GetType().Name;
            debug?.Line($"Выписка · {reason}");
            return result with { Warning = $"Баланс и возвраты не обновлены ({reason})" };
        }
    }

    private static long Kopecks(JsonElement row, string field) =>
        checked((long)decimal.Round(row.GetProperty(field).GetDecimal() * 100, 0, MidpointRounding.AwayFromZero));

    private static string Number(JsonElement row, string field)
    {
        var value = row.GetProperty(field).ToString();
        return long.TryParse(value, out var n) && n > 0 ? value : throw new FormatException();
    }
}
