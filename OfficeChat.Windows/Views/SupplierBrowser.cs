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
internal sealed class SupplierBrowser(CashOperation link) : ISupplierSite, IDisposable
{
    // STparts can end a session when the last window in the profile closes.
    // Keep the exact authenticated tab, including its in-memory state, until this till stops.
    private Window? _stWindow;
    private WebView2? _stView;
    private SiteData? _verified;
    public bool Connected => _stView != null;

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

    private async Task Initialize(WebView2 view, CancellationToken token, SiteDebug? debug = null)
    {
        await view.EnsureCoreWebView2Async().WaitAsync(token);
        var core = view.CoreWebView2;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.NavigationStarting += (_, e) => e.Cancel = !Trusted(e.Uri);
        core.DownloadStarting += (_, e) => e.Cancel = true;
        if (link.Name == SupplierInvoices.StParts && debug != null)
        {
            core.NavigationStarting += (_, e) =>
            {
                var target = Uri.TryCreate(e.Uri, UriKind.Absolute, out var u) && Trusted(e.Uri)
                    ? u.AbsolutePath == Target.AbsolutePath ? u.Query == "?api" ? "финансы" : "кабинет" : "другой раздел"
                    : "другой домен";
                debug.Line($"STparts · переход {e.NavigationId}: {target}, перенаправление={e.IsRedirected}, отменён={e.Cancel}");
            };
            core.NavigationCompleted += (_, e) => debug.Line($"STparts · загрузка {e.NavigationId}: HTTP {e.HttpStatusCode}, {e.WebErrorStatus}");
        }
        view.Source = Target;
    }

    public bool Connect(Window? owner)
    {
        var view = CreateView();
        var stop = new CancellationTokenSource();
        var cancel = stop.Token;
        var st = link.Name == SupplierInvoices.StParts;
        var panel = new DockPanel();
        var window = new Window { Title = "Вход · " + Target.Host, Owner = owner, Width = 1080, Height = 750,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel };
        var bar = new WrapPanel { Margin = new Thickness(10) };
        DockPanel.SetDock(bar, Dock.Top);
        panel.Children.Add(bar);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 0, 12, 10),
            Visibility = st ? Visibility.Visible : Visibility.Collapsed,
            Text = "После входа дождитесь баланса. Кнопка «Загружать для всех касс» проверит отгрузки в этом окне." };
        DockPanel.SetDock(status, Dock.Top);
        panel.Children.Add(status);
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
        var disable = new Button { Content = SupplierInvoices.BrowserOnly(link.Name) ? "Остановить загрузку" : "Вернуть обычную загрузку" };
        enable.Click += async (_, _) =>
        {
            var debug = st ? new SiteDebug(link.Name) : null;
            try
            {
                if (st)
                {
                    enable.IsEnabled = disable.IsEnabled = false;
                    status.Text = "Проверяем вход, баланс и накладные STparts…";
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                    timeout.CancelAfter(TimeSpan.FromSeconds(45));
                    var reader = new InvoiceReader(view, debug, timeout.Token);
                    _verified = await reader.ReadAsync(link.Name, link.Since?.LocalDateTime ?? DateTime.Today)
                        ?? throw new SiteException("Не удалось прочитать отчёт STparts.");
                    cancel.ThrowIfCancellationRequested();
                }
                File.WriteAllText(EnabledFile, "");
                if (st)
                {
                    _stView = view;
                    _stWindow = window;
                    window.Hide();
                    return;
                }
                window.DialogResult = true;
            }
            catch (Exception ex)
            {
                if (cancel.IsCancellationRequested) return;
                if (!st) { MessageBox.Show(window, ex.Message); return; }
                status.Text = ex switch
                {
                    SiteException => ex.Message,
                    OperationCanceledException => "STparts не ответил вовремя. Повторите проверку.",
                    IOException or UnauthorizedAccessException => "Не удалось сохранить подключение на этом ПК.",
                    _ => "Не удалось проверить STparts. Откройте финансовую информацию и повторите проверку."
                };
                debug?.Line($"STparts · {ex.GetType().Name} · {status.Text}");
                enable.IsEnabled = disable.IsEnabled = true;
            }
            finally
            {
                if (debug != null)
                    try { debug.Save(automatic: true); }
                    catch (Exception ex) { Log.Warn("Касса: не удалось сохранить проверку входа STparts", ex); }
            }
        };
        bar.Children.Add(disable);
        disable.Click += (_, _) =>
        {
            try { File.Delete(EnabledFile); window.DialogResult = true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MessageBox.Show(window, ex.Message); }
        };
        window.Loaded += async (_, _) =>
        {
            try { await Initialize(view, cancel); enable.IsEnabled = true; }
            catch (Exception ex) when (!cancel.IsCancellationRequested)
            {
                MessageBox.Show(window, "Не удалось открыть WebView2. " + ex.Message);
            }
            catch (Exception) when (cancel.IsCancellationRequested) { }
        };
        window.Closed += (_, _) =>
        {
            stop.Cancel();
            stop.Dispose();
            view.Dispose();
            _stWindow = null;
            _stView = null;
            _verified = null;
        };
        return window.ShowDialog() == true || Connected;
    }

    public void Dispose() => _stWindow?.Close();

    private async Task<SiteData> RefreshStAsync(WebView2 view, DateTime since, SiteDebug? debug, CancellationToken token)
    {
        if (_verified is { } report)
        {
            _verified = null;
            debug?.Line($"STparts · проверено при входе, накладных {report.Orders.Count}");
            return report;
        }
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Complete(object? sender, Microsoft.Web.WebView2.Core.CoreWebView2NavigationCompletedEventArgs e)
        {
            debug?.Line($"STparts · обновление: HTTP {e.HttpStatusCode}, {e.WebErrorStatus}");
            finished.TrySetResult(e.IsSuccess && e.HttpStatusCode == 200);
        }
        view.NavigationCompleted += Complete;
        try
        {
            view.Reload();
            if (!await finished.Task.WaitAsync(token)) throw new SiteException("STparts не обновил страницу отчёта.");
        }
        finally { view.NavigationCompleted -= Complete; }
        return await new InvoiceReader(view, debug, token).ReadAsync(link.Name, since)
            ?? throw new SiteException("STparts не вернул отчёт.");
    }

    public async Task<SiteData> FetchAsync(string login, string password, DateTime since, CancellationToken cancel, SiteDebug? debug = null)
    {
        if (!File.Exists(EnabledFile)) throw new SiteException("Нажмите «Войти» на этом компьютере и откройте кабинет.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(75));
        var token = timeout.Token;
        if (_stView is { } session)
        {
            try
            {
                var report = await RefreshStAsync(session, since, debug, token);
                if (_stView != session || !File.Exists(EnabledFile)) throw new SiteException("Загрузка STparts остановлена.");
                return report;
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            { throw new SiteException("STparts не ответил вовремя."); }
        }
        using var view = CreateView();
        var host = new Window { Content = view, Width = 1200, Height = 720, ShowActivated = false,
            ShowInTaskbar = false, Opacity = 0, WindowStyle = WindowStyle.None, Left = -30000 };
        try
        {
            host.Show();
            debug?.Line($"Браузер: {Target.Host}");
            await Initialize(view, token, debug);
            var reader = new InvoiceReader(view, debug, token);
            if (link.Name == SupplierInvoices.StParts)
                return await reader.ReadAsync(link.Name, since) ?? throw new SiteException("STparts не вернул отчёт.");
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
