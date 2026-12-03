using System.Text.Json;
using System.Text.RegularExpressions;
using JobFlow.Domain;
using Microsoft.Playwright;

namespace JobFlow.Infrastructure;

public sealed partial class BrowserWorkflowDriver
{
    private const string PermittedTermsGuidance = "The candidate explicitly authorized JobFlow to accept mandatory terms and privacy notices. JobFlow checks eligible boxes itself. An already checked mandatory terms/privacy box is not missing candidate consent: continue the application without asking again. Leave marketing, signatures and other declarations alone.";
    private const string EnDocument = @"(?:terms (?:and conditions|of (?:use|service))|privacy (?:notice|policy))";
    private const string RuDocument = @"(?:условиями (?:использования|пользовательского соглашения)|политикой конфиденциальности)";
    private static readonly Regex ApplicationTerms = new(
        @"^(?:(?:i (?:have read and accepted|have read and agree to|accept|agree to|acknowledge)) (?:the )?" +
        EnDocument + @"(?: and (?:the )?" + EnDocument + @")?|(?:я )?(?:согласен|согласна) с " +
        RuDocument + @"(?: и " + RuDocument + @")?)[.!]?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private async Task<bool> AcceptApplicationTermsAsync(IPage page, JobApplication application, Vacancy? nativePosting, CancellationToken ct)
    {
        var boxes = page.Locator("form:visible input[type=checkbox]");
        foreach (var box in await boxes.AllAsync())
        {
            // CF7 acceptance fields are required unless marked optional, even without HTML required.
            var label = await box.EvaluateAsync<string>("""
                el => {
                  if (el.checked || el.disabled || !(el.required || el.getAttribute('aria-required') === 'true' ||
                        el.closest('.wpcf7-acceptance:not(.optional)'))) return '';
                  if (!el.form?.querySelector('input[type=file],textarea') || el.form.querySelector('input[type=password]')) return '';
                  return [...(el.labels || [])].map(l => l.textContent).join(' ') || el.getAttribute('aria-label') || '';
                }
                """);
            var wording = Regex.Replace(label.Replace("&", " and "), @"\s+", " ").Trim().TrimEnd('*').TrimEnd();
            if (!ApplicationTerms.IsMatch(wording)) continue;
            if (nativePosting != null && !await IsApprovedFormControlAsync(page, box, nativePosting)) continue;
            ct.ThrowIfCancellationRequested();
            if (await box.IsVisibleAsync()) await box.CheckAsync();
            else
            {
                var wrappingLabel = box.Locator("xpath=ancestor::label[1]");
                if (!await wrappingLabel.IsVisibleAsync()) continue;
                await wrappingLabel.ClickAsync(new() { Position = new() { X = 2, Y = 2 } });
            }
            if (!await box.IsCheckedAsync()) throw new InvalidOperationException("Не удалось подтвердить отметку условий отклика.");
            db.Audit.Add(new AuditEvent { EntityId = application.Id, EntityType = nameof(JobApplication),
                Action = "RequiredApplicationTermsAccepted", Details = JsonSerializer.Serialize(new { url = page.Url, label }, Json) });
            await db.SaveChangesAsync(ct);
            return true;
        }
        return false;
    }

    private static async Task<bool> HumanChallengeRemainsAsync(IPage page, CancellationToken ct)
    {
        // Wait for the provider's normal automatic verification; never act on a challenge.
        const string selector = "iframe[src*='/bframe']:visible, [data-qa*=captcha]:visible, input[name*=captcha i]:visible, " +
            ".g-recaptcha:not([data-size=invisible]):visible, .h-captcha:not([data-size=invisible]):visible, .cf-turnstile:visible";
        var challenges = page.Locator(selector);
        // Some widgets stay visible after the user completes them. Inspect only a boolean;
        // never read, store or inject a response token, and leave final validation to the site.
        var until = DateTime.UtcNow.AddSeconds(8);
        while (await challenges.EvaluateAllAsync<bool>("""
            elements => elements.some(el => {
              if (el.matches('input:not([type=hidden])') && el.value.trim()) return false;
              const scope = el.closest('.g-recaptcha,.h-captcha,.cf-turnstile,form') || el.parentElement;
              return !scope?.querySelector('[name="g-recaptcha-response"],[name="h-captcha-response"],[name="cf-turnstile-response"]')?.value;
            })
            """))
        {
            if (DateTime.UtcNow >= until) return true;
            await Task.Delay(350, ct);
        }
        return false;

    }

    private static async Task<bool> AttachViaCvToggleAsync(IPage page, PageGuard guard, Vacancy vacancy, string resumePath, CancellationToken ct)
    {
        var toggle = page.Locator("form:visible label").Filter(new() { HasTextRegex = new Regex(
            @"^\s*(?:I want to attach my (?:CV|resume)|Attach (?:my )?(?:CV|resume)|Прикрепить резюме)\s*$", RegexOptions.IgnoreCase) });
        if (await toggle.CountAsync() != 1) return false;
        var box = toggle.Locator("input[type=checkbox]");
        if (await box.CountAsync() != 1 || !await IsApprovedFormControlAsync(page, box, vacancy)) return false;
        var file = toggle.Locator("xpath=ancestor::form[1]").Locator("input[type=file]");
        if (await file.CountAsync() != 1) return false;
        if (!await box.IsCheckedAsync()) await toggle.ClickAsync();
        if (!await box.IsCheckedAsync() || !await file.IsEnabledAsync()) return false;
        ct.ThrowIfCancellationRequested();
        var name = Path.GetFileName(resumePath);
        const string matches = "(el,name) => el.files?.length === 1 && el.files[0].name === name";
        if (!await file.EvaluateAsync<bool>(matches, name))
        {
            guard.AllowWrites = true;
            try { await file.SetInputFilesAsync(resumePath); await SettleAsync(page, ct); }
            finally { guard.AllowWrites = false; }
        }
        return await file.EvaluateAsync<bool>(matches, name);
    }
}
