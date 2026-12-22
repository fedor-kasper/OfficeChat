using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Wpf;
using OfficeChat.Models;
using OfficeChat.Services;

namespace OfficeChat.Views;

// Each link gets its own local browser profile. No browser cookies enter the shared cash ledger.
internal sealed class SupplierBrowser(CashOperation link) : ISupplierSite, IDisposable
{
    // Keep the authenticated tab until this till stops. Some suppliers only issue session cookies.
    private Window? _sessionWindow;
    private WebView2? _sessionView;
    private SiteData? _verified;
    private SiteDebug? _navigationLog;
    private readonly CancellationTokenSource? _lifetime = SupplierInvoices.BrowserOnly(link.Name) ? new() : null;
    public bool Connected => _sessionView != null;

    private readonly string _profile = Path.Combine(SettingsService.DataFolder, "SupplierBrowser", link.Id.ToString("N"));
    private string Title => SupplierSites.Title(link.Name);
    private string EnabledFile => Path.Combine(_profile, "enabled");
    public bool Enabled => File.Exists(EnabledFile);
    private SupplierLogin SignIn => new(EnabledFile, link.Id, link.Name);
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
        return site.Enabled ? site : null;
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
        if (SupplierInvoices.BrowserOnly(link.Name))
        {
            core.NavigationStarting += (_, e) =>
            {
                var target = Uri.TryCreate(e.Uri, UriKind.Absolute, out var u) && Trusted(e.Uri)
                    ? u.AbsolutePath == Target.AbsolutePath ? u.Query == "?api" ? "финансы" : "кабинет" : "другой раздел"
                    : "другой домен";
                _navigationLog?.Line($"{Title} · переход {e.NavigationId}: {target}, перенаправление={e.IsRedirected}, отменён={e.Cancel}");
            };
            core.NavigationCompleted += (_, e) => _navigationLog?.Line($"{Title} · загрузка {e.NavigationId}: HTTP {e.HttpStatusCode}, {e.WebErrorStatus}");
        }
        view.Source = Target;
    }

    public bool Connect(Window? owner)
    {
        var view = CreateView();
        var stop = new CancellationTokenSource();
        var cancel = stop.Token;
        var canRemember = SupplierInvoices.BrowserOnly(link.Name);
        var panel = new DockPanel();
        var window = new Window { Title = "Вход · " + Target.Host, Owner = owner, Width = 1080, Height = 750,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel };
        var bar = new WrapPanel { Margin = new Thickness(10) };
        DockPanel.SetDock(bar, Dock.Top);
        panel.Children.Add(bar);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 0, 12, 10),
            Visibility = canRemember ? Visibility.Visible : Visibility.Collapsed };
        DockPanel.SetDock(status, Dock.Top);
        panel.Children.Add(status);
        panel.Children.Add(view);
        bar.Children.Add(new TextBlock { Text = link.Name switch
        {
            AbsReport.Id => $"Отчёт по договору {link.Login}. При ручном входе выберите этот договор.",
            SupplierInvoices.StParts => "Или войдите на сайте ниже и дождитесь появления баланса.",
            AutorusSite.Id => $"Войдите в аккаунт {link.Login} и откройте заказы.",
            _ => $"Или войдите на сайте ниже и откройте отчёт «{Title}»."
        }, VerticalAlignment = VerticalAlignment.Center });
        var enable = new Button { Content = "Загружать для всех касс", IsEnabled = false, Margin = new Thickness(10,0,10,0),
            ToolTip = "Кассы с тем же кодом получат накладные и баланс по сети. Сеанс браузера останется здесь." };
        bar.Children.Add(enable);
        var disable = new Button { Content = SupplierInvoices.BrowserOnly(link.Name) ? "Остановить загрузку" : "Вернуть обычную загрузку" };
        TextBox? user = null;
        PasswordBox? password = null;
        CheckBox? consent = null;
        Button? remember = null, forget = null;
        void SetBusy(bool busy)
        {
            enable.IsEnabled = disable.IsEnabled = !busy;
            if (remember != null) remember.IsEnabled = !busy;
            if (forget != null) forget.IsEnabled = !busy && SignIn.Saved;
        }
        async Task ConfirmAsync(bool saveLogin)
        {
            var debug = canRemember ? new SiteDebug(link.Name) : null;
            try
            {
                byte[]? protectedLogin = null;
                if (canRemember)
                {
                    _navigationLog = debug;
                    SetBusy(true);
                    status.Text = $"Проверяем вход, баланс и накладные · {Title}…";
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                    timeout.CancelAfter(TimeSpan.FromSeconds(45));
                    if (saveLogin)
                    {
                        protectedLogin = await SignIn.PrepareAsync(user!.Text, password!.Password, consent?.IsChecked == true);
                        password.Clear();
                    }
                    _verified = await ReadConnectedAsync(view, link.Since?.LocalDateTime ?? DateTime.Today,
                        debug, timeout.Token, interactive: true, setup: protectedLogin);
                    cancel.ThrowIfCancellationRequested();
                    // Manual sign-in must not reuse a password from another account.
                    SignIn.Save(protectedLogin ?? []);
                    _sessionView = view;
                    _sessionWindow = window;
                    window.Hide();
                    return;
                }
                File.WriteAllText(EnabledFile, "");
                window.DialogResult = true;
            }
            catch (Exception ex)
            {
                if (cancel.IsCancellationRequested) return;
                if (!canRemember) { MessageBox.Show(window, ex.Message); return; }
                status.Text = ex switch
                {
                    SiteException => ex.Message,
                    OperationCanceledException => $"{Title} не ответил вовремя. Повторите проверку.",
                    IOException or UnauthorizedAccessException => "Не удалось сохранить подключение на этом ПК.",
                    _ => $"Не удалось проверить вход в {Title}. Откройте отчёт на сайте и повторите проверку."
                };
                debug?.Line($"{Title} · {ex.GetType().Name} · {status.Text}");
                SetBusy(false);
            }
            finally
            {
                _navigationLog = null;
                if (debug != null)
                    try { debug.Save(automatic: true); }
                    catch (Exception ex) { Log.Warn($"Касса: не удалось сохранить проверку входа {Title}", ex); }
            }
        }
        enable.Click += async (_, _) => await ConfirmAsync(false);
        bar.Children.Add(disable);
        if (canRemember)
        {
            var row = new WrapPanel { Margin = new Thickness(12, 10, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            static TextBlock Label(string text) => new() { Text = text, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(Label($"Логин · {Title}"));
            row.Children.Add(user = new TextBox { Width = 165, Padding = new Thickness(5), Margin = new Thickness(6,0,12,0) });
            row.Children.Add(Label("Пароль"));
            row.Children.Add(password = new PasswordBox { Width = 150, Padding = new Thickness(5), Margin = new Thickness(6,0,12,0) });
            row.Children.Add(remember = new Button { Content = "Войти и запомнить", IsEnabled = false, Margin = new Thickness(0,0,8,0) });
            row.Children.Add(forget = new Button { Content = "Забыть вход", IsEnabled = SignIn.Saved });
            remember.Click += async (_, _) => await ConfirmAsync(true);
            password.KeyDown += async (_, e) =>
            {
                if (e.Key != System.Windows.Input.Key.Enter || !remember.IsEnabled) return;
                e.Handled = true;
                await ConfirmAsync(true);
            };
            forget.Click += (_, _) =>
            {
                try
                {
                    SignIn.Save([]);
                    forget.IsEnabled = false;
                    password.Clear();
                    status.Text = "Сохранённый вход удалён. Текущий сеанс на сайте может оставаться активным.";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { status.Text = "Не удалось удалить сохранённый вход. Проверьте доступ к папке OfficeChat."; }
            };
            enable.Content = "Загрузить без запоминания";
            enable.ToolTip = "Проверить открытый кабинет и включить загрузку для всех касс без сохранения пароля. Прежний автовход будет удалён.";
            status.Text = (SignIn.Saved ? "Автовход сохранён. " : "") +
                "Для автовхода заполните поля выше. Пароль хранится зашифрованным только на этом ПК. Все кассы получат накладные и баланс.";
            DockPanel.SetDock(row, Dock.Top);
            panel.Children.Insert(0, row);
            if (link.Name == SupplierInvoices.EuroAuto)
            {
                consent = new CheckBox
                {
                    Content = "Подтверждаю согласие на обработку данных в форме ЕвроАвто и разрешаю повторять эту отметку при автовходе",
                    Margin = new Thickness(12, 8, 12, 0)
                };
                DockPanel.SetDock(consent, Dock.Top);
                panel.Children.Insert(1, consent);
            }
        }
        disable.Click += (_, _) =>
        {
            try { File.Delete(EnabledFile); window.DialogResult = true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MessageBox.Show(window, ex.Message); }
        };
        window.Loaded += async (_, _) =>
        {
            try { await Initialize(view, cancel); SetBusy(false); }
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
            _sessionWindow = null;
            _sessionView = null;
            _verified = null;
        };
        return window.ShowDialog() == true || Connected;
    }

    public void Dispose()
    {
        _lifetime?.Cancel();
        _sessionWindow?.Close();
    }

    public void Unlink()
    {
        Dispose();
        try { File.Delete(EnabledFile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Log.Warn($"{Title}: не удалось удалить сохранённый вход при отключении", ex); }
    }

    private async Task<SiteData> ReadConnectedAsync(WebView2 view, DateTime since, SiteDebug? debug,
        CancellationToken token, bool interactive = false, byte[]? setup = null)
    {
        var reader = new InvoiceReader(view, debug, token);
        if (link.Name != SupplierInvoices.StParts)
            return await SignIn.ReadReportAsync(view, Target, reader, link.Login, since, interactive, setup, debug, token);
        if (!interactive) return await SignIn.ReadStAsync(view, since, debug, token);
        if (setup != null && !await SignIn.SubmitStAsync(view, setup, token))
            throw new SiteException("STparts отклонил вход. Проверьте пароль или пройдите проверку на сайте.");
        return await reader.ReadStAsync(since);
    }

    private async Task<SiteData> RefreshSessionAsync(WebView2 view, DateTime since, SiteDebug? debug, CancellationToken token)
    {
        if (_verified is { } report)
        {
            _verified = null;
            debug?.Line($"{Title} · проверено при входе, накладных {report.Orders.Count}");
            return report;
        }
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Complete(object? sender, Microsoft.Web.WebView2.Core.CoreWebView2NavigationCompletedEventArgs e)
        {
            debug?.Line($"{Title} · обновление: HTTP {e.HttpStatusCode}, {e.WebErrorStatus}");
            // Trinity serves its regular sign-in form with HTTP 403 when a session expires.
            finished.TrySetResult(e.IsSuccess && e.HttpStatusCode == 200 ||
                                  link.Name == SupplierInvoices.Trinity && e.HttpStatusCode == 403);
        }
        view.NavigationCompleted += Complete;
        try
        {
            // Always start with GET. Reload could repeat the last password POST.
            view.CoreWebView2.Navigate(Target.AbsoluteUri);
            if (!await finished.Task.WaitAsync(token)) throw new SiteException($"{Title} не обновил страницу отчёта.");
        }
        finally { view.NavigationCompleted -= Complete; }
        return await ReadConnectedAsync(view, since, debug, token);
    }

    public async Task<SiteData> FetchAsync(string login, string password, DateTime since, CancellationToken cancel, SiteDebug? debug = null)
    {
        if (!File.Exists(EnabledFile)) throw new SiteException("Нажмите «Войти» на этом компьютере и откройте кабинет.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel, _lifetime?.Token ?? default);
        timeout.CancelAfter(TimeSpan.FromSeconds(75));
        var token = timeout.Token;
        _navigationLog = debug;
        if (_sessionView is { } session)
        {
            try
            {
                var report = await RefreshSessionAsync(session, since, debug, token);
                if (_sessionView != session || !File.Exists(EnabledFile)) throw new SiteException("Загрузка остановлена.");
                return report;
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            { throw new SiteException($"{Title} не ответил вовремя."); }
            finally { _navigationLog = null; }
        }
        var view = CreateView();
        var host = new Window { Content = view, Width = 1200, Height = 720, ShowActivated = false,
            ShowInTaskbar = false, Opacity = 0, WindowStyle = WindowStyle.None, Left = -30000 };
        try
        {
            host.Show();
            debug?.Line($"Браузер: {Target.Host}");
            await Initialize(view, token);
            if (SupplierInvoices.BrowserOnly(link.Name))
            {
                var report = await ReadConnectedAsync(view, since, debug, token);
                token.ThrowIfCancellationRequested();
                if (!Enabled) throw new SiteException("Загрузка остановлена.");
                host.Hide();
                _sessionView = view;
                _sessionWindow = host;
                host.Closed += (_, _) => { _sessionWindow = null; _sessionView = null; view.Dispose(); };
                return report;
            }
            for (int attempt = 0; attempt < 60; attempt++)
            {
                await Task.Delay(400, token);
                if (!Trusted(view.CoreWebView2.Source) || view.Source.AbsolutePath.TrimEnd('/') != Target.AbsolutePath.TrimEnd('/')) continue;
                if (await view.ExecuteScriptAsync("document.readyState !== 'loading'").WaitAsync(token) != "true") continue;
                if (link.Name == AutorusSite.Id) return await ReadAutorus(view, since, token, debug);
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
        finally
        {
            _navigationLog = null;
            if (_sessionWindow != host) { host.Close(); view.Dispose(); }
        }
    }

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
