using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using OfficeChat.Services;

namespace OfficeChat.Views;

// An empty "enabled" file is the original, manual connection. Only an explicit
// "remember" stores the protected form here, scoped to this Windows user and link.
internal sealed partial class SupplierLogin(string path, Guid linkId, string site)
{
    // Keep the original STparts format so the upgrade does not force another login.
    private readonly byte[] _scope = site == SupplierInvoices.StParts
        ? linkId.ToByteArray() : Encoding.UTF8.GetBytes($"OfficeChat/{site}/{linkId:N}");
    private string Title => SupplierSites.Title(site);
    public bool Saved => File.Exists(path) && new FileInfo(path).Length > 0;

    public void Save(byte[] encrypted)
    {
        var temp = path + ".tmp";
        try
        {
            File.WriteAllBytes(temp, encrypted);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    public async Task<byte[]> PrepareAsync(string login, string password, bool repeatConsent)
    {
        if (string.IsNullOrWhiteSpace(login) || password.Length == 0)
            throw new SiteException($"Введите логин и пароль {Title} в поля над сайтом.");
        byte[] data;
        if (site == SupplierInvoices.StParts)
        {
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["login"] = login.Trim(), ["pass"] = password, ["go"] = "Войти"
            });
            data = await form.ReadAsByteArrayAsync();
        }
        else data = JsonSerializer.SerializeToUtf8Bytes(new { login = login.Trim(), password, repeatConsent });
        try { return ProtectedData.Protect(data, _scope, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    private byte[] Unprotect(byte[] encrypted)
    {
        try { return ProtectedData.Unprotect(encrypted, _scope, DataProtectionScope.CurrentUser); }
        catch (CryptographicException)
        { throw new SiteException($"Не удалось открыть сохранённый вход {Title}. Введите логин и пароль заново на этом ПК."); }
    }

    private SiteException Rejected(byte[]? attempted)
    {
        if (attempted != null && Saved && File.ReadAllBytes(path).AsSpan().SequenceEqual(attempted)) Save([]);
        return new SiteException($"{Title} не принял вход. Проверьте пароль или пройдите проверку на сайте.");
    }

    public async Task<SiteData> ReadStAsync(WebView2 view, DateTime since, SiteDebug? debug, CancellationToken token)
    {
        byte[]? attempted = null;
        async Task SignIn()
        {
            token.ThrowIfCancellationRequested();
            if (!Saved)
                throw new SiteException("STparts просит вход. Нажмите «Войти», затем «Войти и запомнить» на этом ПК.");
            if (attempted == null)
            {
                attempted = File.ReadAllBytes(path);
                debug?.Line("STparts · восстановление входа на этом ПК");
                if (await SubmitStAsync(view, attempted, token)) return;
            }
            // A second login screen or explicit refusal must stop the timer retrying this password.
            token.ThrowIfCancellationRequested();
            throw Rejected(attempted);
        }
        return await new InvoiceReader(view, debug, token).ReadStAsync(since, SignIn);
    }

    public async Task<bool> SubmitStAsync(WebView2 view, byte[] encrypted, CancellationToken token)
    {
        // Never put credentials into JavaScript, the URL, the cash ledger or debug reports.
        // Verify the ordinary sign-in form and send its POST to the fixed HTTPS endpoint only.
        var target = InvoiceReader.Target(SupplierInvoices.StParts);
        var core = view.CoreWebView2;
        var ready = await core.ExecuteScriptAsync("""
            (() => {
              const f = document.querySelector('form#lgnform[method="post" i]');
              return location.origin === 'https://stparts.ru' && location.pathname === '/personal_cabinet'
                && !!f && f.offsetWidth > 0 && !f.getAttribute('action')
                && !!f.querySelector('input#login[name=login]') && !!f.querySelector('input#pass[type=password][name=pass]')
                && !!f.querySelector('input#go[type=submit][name=go]')
                && !document.querySelector('[name*=captcha i], iframe[src*=captcha i], input[autocomplete=one-time-code]');
            })()
            """).WaitAsync(token);
        if (ready != "true")
            throw new SiteException("Для автовхода откройте обычную форму входа STparts. Если вы уже в кабинете, сначала выйдите на сайте.");
        var data = Unprotect(encrypted);
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            var request = core.Environment.CreateWebResourceRequest(target.AbsoluteUri, "POST", stream,
                "Content-Type: application/x-www-form-urlencoded\r\n");
            var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Complete(object? sender, CoreWebView2NavigationCompletedEventArgs e) =>
                done.TrySetResult(e.HttpStatusCode == 200 && !e.IsSuccess ? 0 : e.HttpStatusCode);
            core.NavigationCompleted += Complete;
            try
            {
                token.ThrowIfCancellationRequested();
                core.NavigateWithWebResourceRequest(request);
                var status = await done.Task.WaitAsync(token);
                if (status is 401 or 403 or 429) return false;
                if (status != 200) throw new SiteException("STparts не подтвердил вход. Проверьте доступность сайта.");
                return true;
            }
            finally { core.NavigationCompleted -= Complete; }
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }
}
