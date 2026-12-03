using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using JobFlow.Domain;
using Microsoft.EntityFrameworkCore;

namespace JobFlow.Infrastructure;

public sealed partial class BrowserWorkflowDriver
{
    public sealed record InboxRow(string[] Links, string Status, string Message)
    {
        public string Context { get; init; } = "";
    }

    public async Task<object> ReadInboxAsync(Guid id, CancellationToken ct)
    {
        var source = await db.Set<Integration>().AsNoTracking().SingleAsync(x => x.Id == id && x.Enabled && x.Kind == "browser-inbox", ct);
        var board = await db.Platforms.AsNoTracking().SingleAsync(x => x.Id == source.JobPlatformId, ct);
        var endpoint = new Uri(source.Endpoint);
        if (endpoint.IdnHost is ("www.deffic.by" or "deffic.by") && endpoint.AbsolutePath.TrimEnd('/') == "/conversations")
        {
            // Deffic has a general chat list, not an applications ledger. With no tracked
            // sent applications there is nothing to reconcile, even if a welcome chat exists.
            var tracked = await (from application in db.Applications
                join vacancy in db.Vacancies on application.VacancyId equals vacancy.Id
                where application.CandidateProfileId == source.CandidateProfileId && !application.IsTest &&
                    vacancy.JobPlatformId == board.Id &&
                    (application.State == ApplicationState.Submitted || application.State == ApplicationState.EmployerResponded)
                select application.Id).AnyAsync(ct);
            if (!tracked) return new { observed = 0, added = 0, skipped = "no-tracked-applications" };
        }
        var profiles = await db.Set<PlatformAccount>().Where(x => x.CandidateProfileId == source.CandidateProfileId &&
            x.JobPlatformId == board.Id && x.BrowserProfileId != null).Select(x => x.BrowserProfileId!.Value).Distinct().ToListAsync(ct);
        if (profiles.Count != 1) throw new InvalidOperationException("Для чтения ответов привяжите к аккаунту площадки один авторизованный браузерный профиль.");
        await using var lease = await sessions.AcquireAsync(profiles[0], ct, board.BrowserMode);
        var page = lease.Page;
        await using var guard = await PageGuard.CreateAsync(page, board.Url);
        if (!guard.Allows(source.Endpoint)) throw new ArgumentException("Страница откликов должна находиться на выбранной площадке.");
        const string extract = """
            () => {
              const standard = Array.from(document.querySelectorAll('li,tr,article,[role=row],[data-qa="response-item"],[data-qa="negotiation-item"],[data-qa="negotiations-item"]'))
              .filter(el=>el.getClientRects().length && el.innerText.trim().length<4000).map(el=>({
                Links: Array.from(el.querySelectorAll('a[href]'),a=>a.href),
                Context: el.innerText.trim(),
                Status: el.querySelector('[data-qa*="status"],[role=status],[class*="status" i]')?.innerText?.trim() || '',
                Message: el.querySelector('[data-qa*="message-text"],[data-qa*="last-message"]')?.innerText?.trim() || ''
              })).filter(x=>x.Status || x.Message);
              if (!/(^|\.)(hh\.ru|rabota\.by)$/.test(location.hostname)) return JSON.stringify(standard);
              const badge = /^(?:Отказ|Приглашение|Собеседование|Выход на работу|Ожидание|Отклик (?:просмотрен|доставлен)|Резюме просмотрено)(?:\s*[:·—]\s*[^\n]{1,100})?$/i;
              const labels = Array.from(document.querySelectorAll('span,div,p'))
                .filter(el=>el.childElementCount<=1 && el.getClientRects().length && badge.test(el.innerText.trim()));
              const cards = new Set();
              for (const label of labels) {
                for (let el=label.parentElement; el && el!==document.body; el=el.parentElement) {
                  const text=el.innerText.trim();
                  if (text.length>3000 || text.includes('Отклики и приглашения')) break;
                  const links=Array.from(el.querySelectorAll('a[href]'),a=>a.href);
                  if (!links.some(url=>/\/vacancy\/\d+/.test(url)) && !text.includes('Перейти в чат')) continue;
                  if (!cards.has(el)) standard.push({Links:links,Status:label.innerText.trim(),Message:'',Context:text});
                  cards.add(el);
                  break;
                }
              }
              return JSON.stringify(standard);
            }
            """;
        var rows = new List<InboxRow>();
        var visited = new HashSet<string>();
        string? next = source.Endpoint;
        var inboxPath = new Uri(source.Endpoint).AbsolutePath.TrimEnd('/');
        while (next != null)
        {
            if (!guard.Allows(next) || new Uri(next).AbsolutePath.TrimEnd('/') != inboxPath || !visited.Add(next) || visited.Count > 20)
                throw new InvalidOperationException("Не удалось подтвердить следующую страницу списка откликов.");
            try
            {
                // Inbox pages can keep analytics and long polls open. Wait for the document
                // and its contents, not for every external script to finish loading.
                var response = await page.GotoAsync(next, new() { WaitUntil = Microsoft.Playwright.WaitUntilState.Commit, Timeout = 30000 }).WaitAsync(ct);
                if (response is { Status: >= 400 })
                    throw new InvalidOperationException($"Кабинет {new Uri(source.Endpoint).Host} вернул HTTP {response.Status}. Ответы не прочитаны.");
                await page.WaitForFunctionAsync("() => document.body?.innerText.trim().length > 20", null, new() { Timeout = 15000 }).WaitAsync(ct);
            }
            catch (Exception ex) when (ex is TimeoutException or Microsoft.Playwright.PlaywrightException)
            {
                throw new InvalidOperationException("Не загрузился кабинет " + new Uri(source.Endpoint).Host +
                    ". Проверьте доступ к площадке в выбранном браузерном профиле.", ex);
            }
            await guard.WaitForReadyAsync(ct);
            if (!guard.Allows(page.Url) || new Uri(page.Url).AbsolutePath.TrimEnd('/') != inboxPath ||
                await page.Locator("input[type=password]:visible, iframe[src*='captcha']:visible").CountAsync() > 0)
                throw new InvalidOperationException("Не открылась страница откликов. Проверьте авторизацию и адрес в интеграции.");
            async Task<InboxRow[]> ReadRows() => JsonSerializer.Deserialize<InboxRow[]>(await page.EvaluateAsync<string>(extract)) ?? [];
            var current = await ReadRows();
            for (var retry = 0; current.Length == 0 && retry < 5; retry++)
            {
                await Task.Delay(1000, ct);
                current = await ReadRows();
            }
            if (current.Length == 0 && !Regex.IsMatch(await page.Locator("body").InnerTextAsync(),
                @"нет откликов|пока не откликались|нет сообщений|no applications yet|no messages yet", RegexOptions.IgnoreCase))
                throw new InvalidOperationException("Страница открылась, но список ответов не распознан. Статусы не изменены.");
            rows.AddRange(current);
            next = await page.EvaluateAsync<string?>("() => document.querySelector('a[rel=next],a[data-qa=pager-next]')?.href ?? null");
        }
        var added = await RecordInboxRowsAsync(db, source, rows.ToArray(), ct);
        return new { observed = rows.Count, added };
    }

    public static async Task<int> RecordInboxRowsAsync(JobFlowDb db, Integration source, InboxRow[] rows, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var sources = await VacancySources.LoadAsync(db, ct);
        var applications = await db.Applications.Where(x => !x.IsTest && x.CandidateProfileId == source.CandidateProfileId &&
            (x.State == ApplicationState.Submitted || x.State == ApplicationState.EmployerResponded)).ToListAsync(ct);
        var byUrl = applications.SelectMany(app => sources.Links(app.VacancyId)
            .Select(url => new { Key = VacancyIdentity.CanonicalUrl(url), App = app })).ToLookup(x => x.Key, x => x.App);
        var eligible = applications.Select(app => app.VacancyId).ToArray();
        var vacancies = await db.Vacancies.AsNoTracking().Where(x => eligible.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
        var seen = new HashSet<string>();
        var count = 0;
        foreach (var row in rows)
        {
            var linked = row.Links.Where(url => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https")
                .SelectMany(url => byUrl[VacancyIdentity.CanonicalUrl(url)]).DistinctBy(app => app.Id).Take(2).ToArray();
            if (linked.Length == 0 && row.Context.Length > 0)
                linked = applications.Where(app => vacancies[app.VacancyId] is var v && v.Employer.Length >= 3 && v.Title.Length >= 4 &&
                    row.Context.Contains(v.Employer, StringComparison.OrdinalIgnoreCase) && row.Context.Contains(v.Title, StringComparison.OrdinalIgnoreCase))
                    .Take(2).ToArray();
            if (linked.Length != 1) continue;
            var application = linked[0];
            var category = row.Status.Split(new[] { ':','·','—' }, 2)[0].Trim().ToLowerInvariant() switch
            {
                "отказ" or "rejected" or "not selected" => "Rejection",
                "приглашение" or "собеседование" or "invited" or "interview" => "Invitation",
                "выход на работу" => "Hired",
                "оффер" or "offer" => "Offer",
                "просмотрен" or "просмотрено" or "резюме просмотрено" or "отклик просмотрен" or "viewed" => "Viewed",
                _ => "Other"
            };
            if (category == "Other" && string.IsNullOrWhiteSpace(row.Message)) continue;
            var evidence = (row.Status + "\n" + row.Message).Trim();
            var key = "inbox:" + source.Id + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(evidence)));
            if (!seen.Add(application.Id + key) || await db.Set<EmployerInteraction>().AnyAsync(x => x.JobApplicationId == application.Id && x.SourceEventId == key, ct)) continue;
            db.Add(new EmployerInteraction { JobApplicationId = application.Id, SourceEventId = key, Category = category, Message = evidence });
            if (application.State == ApplicationState.Submitted && (category is "Invitation" or "Rejection" or "Offer" || row.Message.Length > 0))
                JobFlow.Application.Workflow.Transition(application, ApplicationState.EmployerResponded);
            // An undated "viewed" badge cannot supersede an actual reply already received by mail.
            if (category != "Viewed" || application.ResponseStatus is "" or "Pending")
                FeedbackProcessing.UpdateStatus(application, category, DateTime.UtcNow);
            db.Add(new Notification { CandidateProfileId = application.CandidateProfileId, Kind = "Information",
                Title = "Обновление на площадке: " + source.Name, Message = evidence, RelatedId = application.Id,
                Url = "/#applications?record=" + application.Id });
            count++;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return count;
    }
}
