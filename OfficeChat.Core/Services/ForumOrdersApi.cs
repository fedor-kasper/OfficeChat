using System.Globalization;
using System.Text.Json;
using OfficeChat.Models;

namespace OfficeChat.Services;

// https://api.forum-auto.ru/docs/listorders.php
public sealed class ForumOrdersApi(HttpMessageHandler? handler = null)
{
    public async Task<List<ExternalOrder>> ReadAsync(string login, string password, DateTime since,
        List<ExternalOrder> previous, List<ExternalOrder> archive, CancellationToken cancel, SiteDebug? debug)
    {
        using var http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            { Timeout = TimeSpan.FromSeconds(15) };
        async Task<List<ExternalOrder>> Read(string did)
        {
            // API принимает пароль в URL. Не включаем URL, тело ошибки или исключение транспорта в отчёт.
            debug?.Line($"Форум API listOrders, did={did}");
            try
            {
                var url = $"https://api.forum-auto.ru/v2/listOrders?did={did}&login={Uri.EscapeDataString(login)}&pass={Uri.EscapeDataString(password)}";
                using var response = await http.GetAsync(url, cancel);
                debug?.Line($"Форум API HTTP {(int)response.StatusCode}");
                if (!response.IsSuccessStatusCode) throw new SiteException($"Форум API — HTTP {(int)response.StatusCode}");
                var rows = Parse(await response.Content.ReadAsStringAsync(cancel), did);
                foreach (var row in rows) debug?.Line($"Форум API {row.Summary}");
                return rows;
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw; }
            catch (SiteException) { throw; }
            catch (Exception) { throw new SiteException("Форум API не ответил или вернул некорректные данные"); }
        }

        var active = await Read("0");
        var result = active.Where(o => o.Date >= since).ToDictionary(o => o.Number);
        var archived = archive.Select(o => o.Number).ToHashSet();
        foreach (var old in previous.Where(o => !archived.Contains(o.Number) && !result.ContainsKey(o.Number)))
        {
            if (old.ForumStatus == 100) result.Add(old.Number, old);
            else
            {
                await Task.Delay(500, cancel);
                var current = (await Read(old.Number)).Single();
                if (current.ForumStatus != 0) result.Add(old.Number, current);
            }
        }
        return result.Values.ToList();
    }

    public static List<ExternalOrder> Parse(string json, string did)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                var fault = root.TryGetProperty("errors", out var errors) ? errors :
                    root.TryGetProperty("error", out var error) ? error : root;
                var code = (fault.TryGetProperty("FaultCode", out var id) ? id : fault.GetProperty("code")).ToString();
                if (did == "0" && code == "26") return [];
                throw new SiteException(code switch
                {
                    "5" or "6" => "Форум API — исчерпан лимит запросов",
                    "10" => "Форум API — проверьте логин и пароль API",
                    "11" or "12" => "Форум API — нет доступа к заказам, обратитесь к менеджеру",
                    "21" => "Форум API — ранее загруженный заказ не найден",
                    _ => "Форум API отклонил запрос заказов",
                });
            }
            var result = new List<ExternalOrder>();
            var seen = new HashSet<string>();
            foreach (var order in root.EnumerateArray())
            {
                var number = order.GetProperty("did").ToString();
                if (!long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n <= 0 ||
                    !seen.Add(number) || did != "0" && number != did) throw new FormatException();
                var date = DateTime.ParseExact(order.GetProperty("dtc").GetString()!, "dd.MM.yyyy HH:mm:ss", CultureInfo.InvariantCulture);
                var status = int.Parse(order.GetProperty("statusId").ToString(), CultureInfo.InvariantCulture);
                var title = status switch
                {
                    0 => "Аннулирован", 10 => "Отправлен на бронирование", 20 => "Забронирован менеджером",
                    30 => "Подтверждён", 50 => "На комплектации", 90 => "Можно забрать", 100 => "Выдан",
                    _ => throw new FormatException(),
                };
                long total = 0;
                var items = order.GetProperty("arTovs");
                if (items.GetArrayLength() == 0 && status != 0) throw new FormatException();
                foreach (var item in items.EnumerateArray())
                {
                    if (status == 0) break;
                    if (item.TryGetProperty("sum", out var sum) && Money.Parse(sum.ToString()) is long amount)
                        total = checked(total + amount);
                    else if (Money.Parse(item.GetProperty("price").ToString()) != 0) throw new FormatException();
                }
                if (total > Money.MaxAmount) throw new FormatException();
                result.Add(new(number, date, title, total) { ForumStatus = status });
            }
            if (did != "0" && result.Count != 1) throw new FormatException();
            return result;
        }
        catch (SiteException) { throw; }
        catch (Exception) { throw new SiteException("Форум API — не удалось разобрать заказ, статус или сумму"); }
    }
}
