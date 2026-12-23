using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Wpf;
using OfficeChat.Services;

namespace OfficeChat.Views;

internal sealed partial class SupplierLogin
{
    // Let the site's own form handle CSRF, client-side validation and any challenges.
    // No password is read back from WebView2. Only a fixed state name is returned.
    private const string FormScript = """
        (site, action, input) => {
          if (window !== window.top || !document.body || document.readyState === 'loading') return 'wait';
          const visible = el => !!el?.getClientRects().length && getComputedStyle(el).visibility !== 'hidden';
          let form, user, pass, submit, consent;
          switch (site) {
            case 'trinity-parts':
              if (location.origin !== 'https://trinity-parts.ru') return 'wait';
              if (document.querySelector('table.table-balance-history')) return 'report';
              form = document.querySelector('form#loginForm');
              if (!form || form.method !== 'post' || new URL(form.action).origin !== location.origin ||
                  new URL(form.action).pathname !== '/login') return 'wait';
              user = form.querySelector('#loginform-login[name="LoginForm[login]"]');
              pass = form.querySelector('#loginform-password[name="LoginForm[password]"]');
              submit = form.querySelector('button.header-login-btn[type=submit]');
              break;
            case 'abstd':
              if (location.origin !== 'https://abstd.ru') return 'wait';
              if (document.querySelector('#tbl-calc')) return 'report';
              const forms = Array.from(document.querySelectorAll('form[name=auth]'));
              form = forms.find(f => visible(f.querySelector('#password'))) || forms[0];
              if (!form || form.method !== 'post' || new URL(form.action).origin !== location.origin) return 'wait';
              user = form.querySelector('#login[name=login]');
              pass = form.querySelector('#password[name=password]');
              submit = form.querySelector('button#auth_submit');
              if (!visible(pass)) {
                const trigger = document.querySelector('.header-profile_user_guest .header-auth-button');
                if (!visible(trigger)) return 'wait';
                if (action === 'open') trigger.click();
                return 'closed';
              }
              break;
            case 'euroauto':
              if (location.origin !== 'https://opt.euroauto.ru') return 'wait';
              if (document.querySelector('a[href="#tab-new"]')) return 'report';
              if (!/^\/(user\/)?login\/?$/.test(location.pathname)) return 'wait';
              form = Array.from(document.forms).find(f => visible(f.querySelector('input[type=password][name=password]')));
              if (!form || new URL(form.action).origin !== location.origin) return 'wait';
              user = form.querySelector('input[name=login]');
              pass = form.querySelector('input[name=password]');
              submit = form.querySelector('button[type=submit]');
              if (submit?.innerText.trim() !== 'Войти') return 'wait';
              consent = form.querySelector('input[name=personalDataConsent]');
              break;
            default: return 'wait';
          }
          if (!visible(user) || !visible(pass) || pass.type !== 'password' || !visible(submit) ||
              [user, pass, submit].some(el => el.form !== form) || submit.hasAttribute('formaction')) return 'wait';
          if (Array.from(document.querySelectorAll('input[autocomplete=one-time-code],input[name*=captcha i],iframe[src*=bframe]'))
              .some(visible)) return 'challenge';
          if (action === 'fill') {
            if (consent && !consent.checked) {
              const label = consent.closest('label');
              const text = label?.innerText.replace(/\s+/g,' ').trim();
              if (!input.repeatConsent || text !== 'Я даю согласие на обработку моих персональных данных и ознакомлен(а) с Политикой конфиденциальности' ||
                  Array.from(label.querySelectorAll('a')).some(a => ![
                    'https://euroauto.ru/legal/personal_data_processing_consent/',
                    'https://euroauto.ru/legal/personal_data_processing/'
                  ].includes(a.href))) return 'consent';
              (label.querySelector('button[role=checkbox]') || consent).click();
            }
            const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set;
            for (const [el, value] of [[user, input.login], [pass, input.password]]) {
              set.call(el, value);
              el.dispatchEvent(new Event('input',{bubbles:true}));
              el.dispatchEvent(new Event('change',{bubbles:true}));
            }
            return 'filled';
          }
          if (action === 'send') {
            if (consent && !consent.checked) return 'consent';
            if (!user.value || !pass.value || submit.disabled) return 'invalid';
            // EuroAuto uses a JS handler. Never let a native GET put credentials in the URL.
            if (form.method !== 'post') form.addEventListener('submit',e=>e.preventDefault(),{once:true});
            submit.click();
            return 'sent';
          }
          return 'login';
        }
        """;

    private async Task<string> FormAsync(WebView2 view, Uri target, string action, CancellationToken token, byte[]? encrypted = null)
    {
        token.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(view.CoreWebView2.Source, UriKind.Absolute, out var url) ||
            url.GetLeftPart(UriPartial.Authority) != target.GetLeftPart(UriPartial.Authority)) return "wait";
        var data = encrypted == null ? null : Unprotect(encrypted);
        try
        {
            // JSON encoding quotes untrusted input. Never trace this script or its arguments.
            var input = data == null ? "null" : Encoding.UTF8.GetString(data);
            var script = $"({FormScript})({JsonSerializer.Serialize(site)},'{action}',{input})";
            var result = await view.ExecuteScriptAsync(script).WaitAsync(token);
            return JsonSerializer.Deserialize<string>(result) ?? "wait";
        }
        finally { if (data != null) CryptographicOperations.ZeroMemory(data); }
    }

    public async Task<SiteData> ReadReportAsync(WebView2 view, Uri target, InvoiceReader reader, string contract,
        DateTime since, bool interactive, byte[]? setup, SiteDebug? debug, CancellationToken token)
    {
        var opened = false;
        var returned = false;
        var sent = false;
        var away = 0;
        var loginChecks = 0;
        byte[]? attempted = null;
        string? previous = null;
        for (int i = 0; i < 100; i++)
        {
            await Task.Delay(350, token);
            var state = await FormAsync(view, target, "probe", token);
            if (state != previous) debug?.Line($"{Title} · форма: {state}");
            previous = state;
            if (state == "challenge")
                throw new SiteException($"{Title} требует дополнительную проверку. Пройдите её в окне «Войти».");
            if (state is "closed" or "login")
            {
                away = 0;
                if (sent)
                {
                    if (++loginChecks >= 25) throw Rejected(attempted);
                    continue;
                }
                if (interactive ? setup == null : !Saved)
                    throw new SiteException($"{Title} просит вход. Введите данные над сайтом и нажмите «Войти и запомнить».");
                if (state == "closed")
                {
                    if (!opened) await FormAsync(view, target, "open", token);
                    opened = true;
                    continue;
                }
                attempted = interactive ? null : File.ReadAllBytes(path);
                var fill = await FormAsync(view, target, "fill", token, setup ?? attempted);
                if (fill == "consent") throw new SiteException("Проверьте согласие в форме ЕвроАвто и настройку его повторения над сайтом.");
                if (fill != "filled") throw new SiteException($"Проверьте форму входа {Title}.");
                await Task.Delay(300, token);
                var result = await FormAsync(view, target, "send", token);
                if (result == "consent") throw new SiteException("Отметьте согласие в форме ЕвроАвто и повторите вход.");
                if (result is not ("sent" or "wait")) throw new SiteException($"Проверьте форму входа {Title}.");
                sent = true;
                debug?.Line($"{Title} · ожидаем подтверждение входа");
                continue;
            }
            var here = view.Source;
            if (here == null || here.GetLeftPart(UriPartial.Authority) != target.GetLeftPart(UriPartial.Authority)) continue;
            if (here.AbsolutePath.TrimEnd('/') != target.AbsolutePath.TrimEnd('/'))
            {
                if (!returned && ++away >= 6)
                {
                    returned = true;
                    view.CoreWebView2.Navigate(target.AbsoluteUri);
                }
                continue;
            }
            if (state != "report") continue;
            if (setup != null && !sent)
                throw new SiteException("Кабинет уже открыт. Чтобы проверить и сохранить пароль, сначала выйдите на сайте.");
            var report = site == AbsReport.Id
                ? await reader.ReadAbsAsync(contract, since)
                : await reader.ReadAsync(site, since);
            if (report != null) return report;
        }
        throw new SiteException($"{Title} не показал отчёт. Откройте «Войти» и проверьте кабинет.");
    }
}
