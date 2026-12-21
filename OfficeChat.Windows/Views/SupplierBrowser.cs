using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Wpf;
using OfficeChat.Models;
using OfficeChat.Services;

namespace OfficeChat.Views;

// Each link gets its own local browser profile. No browser cookies enter the shared cash ledger.
internal sealed class SupplierBrowser(CashOperation link) : ISupplierSite
{
    private readonly string _profile = Path.Combine(SettingsService.DataFolder, "SupplierBrowser", link.Id.ToString("N"));
    private string EnabledFile => Path.Combine(_profile, "enabled");
    private Uri Target { get; } = link.Name switch
    {
        AbsReport.Id => new("https://abstd.ru/profile2-calculation"),
        AutorusSite.Id => new("https://www.autorus.ru/account/orders"),
        _ => InvoiceReader.Target(link.Name)
    };

    public static ISupplierSite? Resolve(CashOperation link)
    {
        if (!SupplierInvoices.BrowserOnly(link.Name) && link.Name != AutorusSite.Id) return null;
        var site = new SupplierBrowser(link);
        return File.Exists(site.EnabledFile) ? site : null;
    }

    private WebView2 CreateView() => new()
    {
        CreationProperties = new CoreWebView2CreationProperties { UserDataFolder = _profile }
    };

    private bool Trusted(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) &&
        u.Scheme == "https" && u.IsDefaultPort && u.Host == Target.Host;

    private async Task Initialize(WebView2 view, CancellationToken token)
    {
        await view.EnsureCoreWebView2Async().WaitAsync(token);
        var core = view.CoreWebView2;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.NavigationStarting += (_, e) => e.Cancel = !Trusted(e.Uri);
        core.DownloadStarting += (_, e) => e.Cancel = true;
        view.Source = Target;
    }

    public bool Connect(Window? owner)
    {
        using var view = CreateView();
        using var stop = new CancellationTokenSource();
        var panel = new DockPanel();
        var window = new Window { Title = "Вход · " + Target.Host, Owner = owner, Width = 1080, Height = 750,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel };
        var bar = new WrapPanel { Margin = new Thickness(10) };
        DockPanel.SetDock(bar, Dock.Top);
        panel.Children.Add(bar);
        panel.Children.Add(view);
        bar.Children.Add(new TextBlock { Text = link.Name switch
        {
            AbsReport.Id => $"Войдите и выберите договор {link.Login}.",
            AutorusSite.Id => $"Войдите в аккаунт {link.Login} и откройте заказы.",
            _ => $"Войдите в кабинет «{SupplierSites.Title(link.Name)}» и проверьте аккаунт."
        }, VerticalAlignment = VerticalAlignment.Center });
        var enable = new Button { Content = "Загружать для всех касс", IsEnabled = false, Margin = new Thickness(10,0,10,0),
            ToolTip = "Кассы с тем же кодом получат накладные и баланс по сети. Сеанс браузера останется здесь." };
        bar.Children.Add(enable);
        enable.Click += (_, _) =>
        {
            try
            {
                File.WriteAllText(EnabledFile, "");
                window.DialogResult = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MessageBox.Show(window, ex.Message); }
        };
        var disable = new Button { Content = SupplierInvoices.BrowserOnly(link.Name) ? "Остановить загрузку" : "Вернуть обычную загрузку" };
        bar.Children.Add(disable);
        disable.Click += (_, _) =>
        {
            try { File.Delete(EnabledFile); window.DialogResult = true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MessageBox.Show(window, ex.Message); }
        };
        window.Loaded += async (_, _) =>
        {
            try { await Initialize(view, stop.Token); enable.IsEnabled = true; }
            catch (Exception ex) when (!stop.IsCancellationRequested)
            {
                MessageBox.Show(window, "Не удалось открыть WebView2. " + ex.Message);
            }
            catch (Exception) when (stop.IsCancellationRequested) { }
        };
        window.Closed += (_, _) => stop.Cancel();
        return window.ShowDialog() == true;
    }

    public async Task<SiteData> FetchAsync(string login, string password, DateTime since, CancellationToken cancel, SiteDebug? debug = null)
    {
        if (!File.Exists(EnabledFile)) throw new SiteException("Нажмите «Войти» на этом компьютере и откройте кабинет.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(75));
        var token = timeout.Token;
        using var view = CreateView();
        var host = new Window { Content = view, Width = 1200, Height = 720, ShowActivated = false,
            ShowInTaskbar = false, Opacity = 0, WindowStyle = WindowStyle.None, Left = -30000 };
        try
        {
            host.Show();
            debug?.Line($"Браузер: {Target.Host}");
            await Initialize(view, token);
            var reader = new InvoiceReader(view, debug, token);
            for (int attempt = 0; attempt < 60; attempt++)
            {
                await Task.Delay(400, token);
                if (!Trusted(view.CoreWebView2.Source) || view.Source.AbsolutePath.TrimEnd('/') != Target.AbsolutePath.TrimEnd('/')) continue;
                if (await view.ExecuteScriptAsync("document.readyState !== 'loading'").WaitAsync(token) != "true") continue;
                if (link.Name == AutorusSite.Id) return await ReadAutorus(view, since, token, debug);
                if (SupplierInvoices.IsInvoiceSite(link.Name))
                {
                    var invoices = await reader.ReadAsync(link.Name, since);
                    if (invoices == null) continue;
                    if (!File.Exists(EnabledFile)) throw new SiteException("Загрузка остановлена");
                    return invoices;
                }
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
                if (report == null) continue;
                if (!Regex.IsMatch(report.Profile, @"(?<!\d)" + Regex.Escape(login) + @"\s*\|"))
                    throw new SiteException("АБС: проверьте номер договора в настройках и в окне «Войти».");
                if (report.More) throw new SiteException("АБС: отчёт разбит на страницы. Проверьте период в кабинете.");
                var data = AbsReport.Parse(report.Header, report.Rows, since, debug);
                if (!File.Exists(EnabledFile)) throw new SiteException("Загрузка остановлена");
                return data;
            }
            debug?.Line(Trusted(view.CoreWebView2.Source) && view.Source.AbsolutePath == Target.AbsolutePath
                ? "Открыт раздел отчёта, но таблица или обязательные колонки не найдены."
                : "Сайт перенаправил браузер на другую страницу.");
            throw new SiteException("Не найден отчёт. Нажмите «Войти» и проверьте авторизацию.");
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        { throw new SiteException("Кабинет не ответил вовремя. Проверьте вход."); }
        catch (Exception ex) when (!cancel.IsCancellationRequested && ex is not SiteException)
        { throw new SiteException($"Ошибка браузера ({ex.GetType().Name}). Проверьте WebView2 и вход в кабинет."); }
        finally { host.Close(); }
    }

    private sealed record Report(string[] Header, string[][] Rows, string Profile, bool More);

    private static async Task<SiteData> ReadAutorus(WebView2 view, DateTime since, CancellationToken token, SiteDebug? debug)
    {
        var scan = new AutorusScan(since, debug);
        for (int page = 1; page <= 200; page++)
        {
            await view.ExecuteScriptAsync($$"""
                if (location.origin === 'https://www.autorus.ru') {
                  window.officeOrders = null;
                  fetch('/gw/orders/v3/user-order/list?page={{page}}', {method:'POST'})
                    .then(r => r.ok ? r.json() : false).then(data => window.officeOrders = data)
                    .catch(() => window.officeOrders = false);
                }
                """).WaitAsync(token);
            string json;
            do
            {
                await Task.Delay(300, token);
                json = await view.ExecuteScriptAsync("location.origin === 'https://www.autorus.ru' && window.officeOrders").WaitAsync(token);
            } while (json == "null");
            if (json == "false") throw new SiteException("Авторусь: проверьте авторизацию через «Войти».");
            if (scan.AddPage(json, page)) return new SiteData(scan.Orders, []);
        }
        throw new SiteException("Авторусь: превышен предел в 200 страниц.");
    }
}
