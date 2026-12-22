using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Web.WebView2.Wpf;
using OfficeChat.Services;

namespace OfficeChat.Views;

/// <summary>Read only the fields needed by the cash panel from an authenticated supplier page.</summary>
internal sealed class InvoiceReader(WebView2 view, SiteDebug? debug, CancellationToken token)
{
    private sealed record TrinityPage(string Balance, string[][] Rows, int Next);
    private sealed record StPage(string Balance, SupplierInvoices.StCard[] Cards);
    private sealed record EuroPage(string Balance, SupplierInvoices.EuroRow[] Rows, int Expected);

    public static Uri Target(string id) => new(id switch
    {
        SupplierInvoices.Trinity => "https://trinity-parts.ru/balance",
        SupplierInvoices.StParts => "https://stparts.ru/personal_cabinet",
        SupplierInvoices.EuroAuto => "https://opt.euroauto.ru/payment/",
        _ => throw new SiteException("Неизвестный кабинет")
    });

    public async Task<SiteData?> ReadAsync(string id, DateTime since)
    {
        switch (id)
        {
            case SupplierInvoices.Trinity:
                var first = await Read<TrinityPage>(TrinityScript);
                if (first == null) return null;
                var rows = first.Rows.ToList();
                var page = first;
                debug?.Line($"Тринити Партс · страница 1 · строк {rows.Count}");
                for (var n = 2; page.Next != 0; n++)
                {
                    if (page.Next != n || n > 30) throw new SiteException("Тринити Партс: проверьте страницы отчёта.");
                    page = await Fetch<TrinityPage>($"/balance/index?page={n}", TrinityScript);
                    debug?.Line($"Тринити Партс · страница {n} · строк {page.Rows.Length}");
                    rows.AddRange(page.Rows);
                }
                return SupplierInvoices.ParseTrinity(rows, first.Balance, since, debug);

            case SupplierInvoices.StParts:
                return await ReadStAsync(since);

            case SupplierInvoices.EuroAuto:
                var eu = await Read<EuroPage>(EuroScript);
                if (eu == null) return null;
                debug?.Line($"ЕвроАвто · по счётчикам {eu.Expected}, строк {eu.Rows.Length}");
                if (eu.Expected != eu.Rows.Length)
                    throw new SiteException("ЕвроАвто: количество накладных отличается от счётчиков новых и б/у запчастей.");
                List<SupplierInvoices.EuroDocument> docs = [];
                foreach (var number in eu.Rows.Where(SupplierInvoices.EuroPending)
                             .Select(r => SupplierInvoices.EuroNumber(r.Label)).Distinct())
                {
                    debug?.Line($"ЕвроАвто · сверка накладной №{number}");
                    docs.Add(await Fetch<SupplierInvoices.EuroDocument>("/cabinet/invoice/print/" + number,
                        EuroDocumentScript.Replace("INVOICE_NUMBER", number)));
                }
                return SupplierInvoices.ParseEuro(eu.Rows, docs, eu.Balance, since, debug);

            default: throw new SiteException("Неизвестный кабинет");
        }
    }

    private sealed record Report(string[] Header, string[][] Rows, string Profile, bool More);

    public async Task<SiteData?> ReadAbsAsync(string login, DateTime since)
    {
        var json = await view.ExecuteScriptAsync("""
            (() => {
              const table = document.querySelector('#tbl-calc');
              if (!table || !table.tHead || !table.innerText.includes('Итого') ||
                  document.querySelector('#tbl-calc_processing')?.offsetWidth) return null;
              const cells = r => Array.from(r.cells, c => c.innerText.trim());
              return { Header: cells(table.tHead.rows[0]), Rows: Array.from(table.rows).slice(1).map(cells),
                Profile: document.querySelector('.header-profile__profile-link')?.innerText || '',
                More: !!document.querySelector('#tbl-calc_next:not(.disabled):not([aria-disabled=true])') };
            })()
            """).WaitAsync(token);
        var report = JsonSerializer.Deserialize<Report>(json);
        if (report == null) return null;
        if (!Regex.IsMatch(report.Profile, @"(?<!\d)" + Regex.Escape(login) + @"\s*\|"))
            throw new SiteException("АБС: проверьте номер договора в настройках и в окне «Войти».");
        if (report.More) throw new SiteException("АБС: отчёт разбит на страницы. Проверьте период в кабинете.");
        return AbsReport.Parse(report.Header, report.Rows, since, debug);
    }

    private async Task<T?> Read<T>(string script) =>
        JsonSerializer.Deserialize<T>(await view.ExecuteScriptAsync($"(doc => {{ {script} }})(document)").WaitAsync(token));

    // Parse the additional HTML without executing its scripts or opening a print dialog.
    // The paths contain only fixed strings and validated decimal page/document numbers.
    private async Task<T> Fetch<T>(string path, string script) where T : class
    {
        var key = "__office" + Guid.NewGuid().ToString("N");
        await view.ExecuteScriptAsync($$"""
            window.{{key}} = null;
            fetch('{{path}}', {mode:'same-origin', redirect:'error', cache:'no-store'})
              .then(r => { if (!r.ok) throw Error(); return r.text(); })
              .then(html => new DOMParser().parseFromString(html, 'text/html'))
              .then(doc => { {{script}} })
              .then(result => window.{{key}} = result || false)
              .catch(() => window.{{key}} = false);
            """).WaitAsync(token);
        while (true)
        {
            await Task.Delay(150, token);
            var json = await view.ExecuteScriptAsync($$"""
                (() => { const data = window.{{key}}; if (data !== null) delete window.{{key}}; return data ?? null; })()
                """).WaitAsync(token);
            if (json == "null") continue;
            if (json == "false") throw new SiteException($"Не удалось прочитать документ {path}. Проверьте вход и формат отчёта.");
            return JsonSerializer.Deserialize<T>(json) ?? throw new SiteException("Не удалось прочитать документ.");
        }
    }

    private const string TrinityScript = """
        const table = doc.querySelector('table.table-balance-history');
        const text = e => (e?.textContent || '').replace(/\s+/g,' ').trim();
        if (!table || !table.rows.length) return null;
        const headers = Array.from(table.rows[0].cells, text);
        const cols = ['Дата', 'Расход', 'Приход', 'Основание'].map(name => headers.indexOf(name));
        if (cols.includes(-1)) return null;
        const balance = Array.from(doc.querySelectorAll('table.table-balance tr')).find(r => text(r.cells[0]) === 'На счету');
        // The markup also contains mobile labels, even on the desktop layout.
        const cell = (r,i) => {
          const value = text(r.cells[i]), prefix = headers[i] + ':';
          return value.startsWith(prefix) ? value.slice(prefix.length).trim() : value;
        };
        const rows = Array.from(table.rows).slice(1).filter(r => r.cells.length === headers.length)
            .map(r => cols.map(i => cell(r,i))).filter(r => r[0] && !r[3].startsWith('Итог'));
        const next = doc.querySelector('.pagination .next:not(.disabled) a');
        return {Balance: text(balance?.cells[1]), Rows: rows,
          Next: next ? Number(new URL(next.getAttribute('href'), location.origin).searchParams.get('page')) || -1 : 0};
        """;

    private sealed record StState(bool Cabinet, bool Finance, bool Link, bool Login, bool SignedIn,
        bool Widget, int Balances, bool List, int Invoices);

    // Both the login screen and the finance widget can return HTTP 200 at /personal_cabinet?api.
    // Wait for the widget itself and navigate only once, even if the previous document is still visible.
    internal async Task<SiteData> ReadStAsync(DateTime since, Func<Task>? signIn = null)
    {
        StState? previous = null;
        int loginChecks = 0;
        bool openedCabinet = false, openedFinance = false;
        for (int i = 0; i < 80; i++)
        {
            await Task.Delay(350, token);
            var state = await Read<StState>("""
                if (location.origin !== 'https://stparts.ru' || !doc.body || doc.readyState === 'loading') return null;
                return {
                  Cabinet: location.pathname.replace(/\/$/,'') === '/personal_cabinet',
                  Finance: new URLSearchParams(location.search).has('api'),
                  Link: Array.from(doc.links).some(a => a.pathname === '/personal_cabinet' && a.search === '?api'),
                  Login: Array.from(doc.querySelectorAll('input[type=password]')).some(e => e.offsetWidth),
                  SignedIn: /Вы подключены как|Ваш баланс|Личный кабинет\s+Выход/.test(doc.body.innerText),
                  Widget: !!doc.querySelector('.finance-widget'),
                  Balances: doc.querySelectorAll('.summary-item').length,
                  List: !!doc.querySelector('#shipments-container'),
                  Invoices: doc.querySelectorAll('.shipment-card').length
                };
                """);
            if (state == null) continue;
            if (state != previous) debug?.Line($"STparts · страница {state}");
            previous = state;
            if (state.List)
            {
                var report = await Read<StPage>(StScript);
                if (report == null) continue;
                debug?.Line($"STparts · отгрузок {report.Cards.Length}");
                return SupplierInvoices.ParseSt(report.Cards, report.Balance, since, debug);
            }
            if (state.Login && !state.SignedIn && !state.Widget)
            {
                if (++loginChecks < 4) continue;
                if (signIn == null)
                    throw new SiteException("STparts показывает форму входа. Проверьте логин и пароль или войдите на сайте.");
                await signIn();
                loginChecks = 0;
                openedCabinet = openedFinance = false;
                continue;
            }
            loginChecks = 0;
            if (state.Finance || state.Widget || openedFinance) continue;
            if (state.Link)
            {
                openedFinance = true;
                debug?.Line("STparts · открываем финансовую информацию");
                await view.ExecuteScriptAsync("location.assign('https://stparts.ru/personal_cabinet?api')").WaitAsync(token);
            }
            else if (!state.Cabinet && !openedCabinet && state.SignedIn)
            {
                openedCabinet = true;
                view.Source = Target(SupplierInvoices.StParts);
            }
        }
        throw new SiteException(previous?.Finance == true || previous?.Widget == true
            ? "STparts не загрузил отгрузки. Проверьте раздел «Финансовая информация» и повторите проверку."
            : "STparts не открыл финансовую информацию. Откройте её в личном кабинете и повторите проверку.");
    }

    private const string StScript = """
        const text = e => (e?.innerText || '').replace(/\s+/g,' ').trim();
        const section = doc.querySelector('#shipments-container');
        const summary = Array.from(doc.querySelectorAll('.summary-item')).find(e => text(e.querySelector('h3')) === 'Баланс клиента');
        if (!section || !summary || !text(summary.querySelector('.value'))) return null;
        const cards = Array.from(section.querySelectorAll('.shipment-card'), e => {
          const items = Array.from(e.querySelectorAll('.detail-item'));
          const field = name => text(items.find(i => text(i.querySelector('.detail-label')) === name)
            ?.querySelector('.detail-value,.payment-status'));
          return {Heading: text(e.querySelector('.shipment-header')), Total: field('К оплате'),
              Remaining: field('Осталось оплатить'), Status: field('Статус оплаты')};
        });
        if (!cards.length && !/нет (данных|отгрузок)|отгрузки (не найдены|отсутствуют)/i.test(text(section))) return null;
        return {Balance: text(summary.querySelector('.value')), Cards: cards};
        """;

    private const string EuroScript = """
        const text = e => (e?.textContent || '').replace(/\s+/g,' ').trim();
        const counts = ['tab-new','tab-used'].map(id => text(doc.querySelector('a[href="#'+id+'"]')).match(/\((\d+)\)/));
        if (counts.some(c => !c)) return null;
        const rows = Array.from(doc.querySelectorAll('#tab-new .payment-table-row:not(.header-row),#tab-used .payment-table-row:not(.header-row)'),
           r => ({Label:text(r.querySelector('.column-1')), Status:text(r.querySelector('.column-2')),
                  Amount:text(r.querySelector('.payment-sum-column'))}));
        return {Balance: doc.querySelector('.header-contacts-balance-link')?.innerText || '',
                Expected: Number(counts[0][1])+Number(counts[1][1]), Rows: rows};
        """;

    private const string EuroDocumentScript = """
        const text = e => (e?.textContent || '').replace(/\s+/g,' ').trim();
        const heading = text(doc.querySelector('h1'));
        const total = Array.from(doc.querySelectorAll('tr')).find(r => Array.from(r.cells).some(c => /^Итого\s*:?$/i.test(text(c))));
        if (!total || !heading) return null;
        return {Number:'INVOICE_NUMBER', Heading: heading, Total: Array.from(total.cells,text).filter(Boolean).pop()};
        """;
}
