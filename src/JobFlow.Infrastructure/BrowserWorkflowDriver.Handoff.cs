using System.Text.Json;
using JobFlow.Application;
using JobFlow.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;

namespace JobFlow.Infrastructure;

// The DB contains a checkpoint, not a copy of cookies, CAPTCHA responses or form data.
public sealed record HumanActionCheckpoint(Guid Token, Guid WorkflowId, Guid BrowserId, int Revision, bool Attempted,
    string Materials, string Reason, bool PdfAttached, int FilledFields)
{
    internal const string Action = "BrowserHumanActionRequired";
    public static async Task<HumanActionCheckpoint?> CurrentAsync(JobFlowDb db, JobApplication application, CancellationToken ct)
    {
        if (application.State is not (ApplicationState.AwaitingHumanAction or ApplicationState.SubmissionUnknown)) return null;
        var json = await db.Audit.AsNoTracking().Where(x => x.EntityId == application.Id && x.Action == Action)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Select(x => x.Details).FirstOrDefaultAsync(ct);
        var item = json == null ? null : JsonSerializer.Deserialize<HumanActionCheckpoint>(json);
        return item?.Revision == application.Revision && item.Attempted == (application.State == ApplicationState.SubmissionUnknown) ? item : null;
    }
}

// All information needed to identify the original document stays with its live tab.
internal sealed class HumanActionTab(IPage page, Guid token, string posting, Guid platformId, bool verifiedForm, bool external,
    string baseline, string documentUrl, string formIdentity) : IAsyncDisposable
{
    public IPage Page => page;
    public Guid Token => token;
    public string Posting => posting;
    public Guid PlatformId => platformId;
    public bool VerifiedForm => verifiedForm;
    public bool External => external;
    public string Baseline => baseline;
    public string DocumentUrl => documentUrl;
    public string FormIdentity => formIdentity;
    private volatile bool continuing;
    public IDisposable AllowGuardedAutomation()
    {
        continuing = true;
        return new RestoreProtection(this);
    }
    private sealed class RestoreProtection(HumanActionTab tab) : IDisposable { public void Dispose() => tab.continuing = false; }
    private readonly SemaphoreSlim controls = new(1);
    private sealed class Release(SemaphoreSlim gate) : IDisposable { public void Dispose() => gate.Release(); }
    public async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        if (!await controls.WaitAsync(TimeSpan.FromSeconds(3), ct))
            throw new InvalidOperationException("Вкладка занята. Обновите состояние отклика.");
        return new Release(controls);
    }
    private Task Handle(IRoute route)
    {
        var request = route.Request;
        if (!continuing && (request.Frame == page.MainFrame && request.IsNavigationRequest ||
            request.Method is not ("GET" or "HEAD" or "OPTIONS") &&
            (request.Frame == page.MainFrame || !IsChallengeProvider(request.Url))))
            return route.AbortAsync();
        return route.FallbackAsync();
    }
    internal static bool IsChallengeProvider(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == "https" && (uri.Host is "www.google.com" or "www.recaptcha.net" && uri.AbsolutePath.StartsWith("/recaptcha/") ||
            uri.Host == "challenges.cloudflare.com" || uri.Host == "hcaptcha.com" || uri.Host.EndsWith(".hcaptcha.com", StringComparison.OrdinalIgnoreCase));
    public Task ProtectAsync() => page.RouteAsync("**/*", Handle);
    public async ValueTask DisposeAsync() { if (!page.IsClosed) await page.UnrouteAsync("**/*", Handle); }
}

public sealed partial class BrowserWorkflowDriver
{
    // Compare the file contents, not merely its display name, after a manual edit.
    private static async Task VerifyResumedMaterialsAsync(ILocator submit, string path, string letter, CancellationToken ct)
    {
        await using var source = File.OpenRead(path);
        var hash = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(source, ct));
        var matches = await submit.EvaluateAsync<bool>("""
            async (button, expected) => {
              const fields = [...(button.form?.elements ?? [])];
              const uploads = fields.filter(e => e.type === 'file');
              if (uploads.length) {
                const files = uploads.flatMap(e => [...e.files]);
                if (files.length !== 1 || files[0].name !== expected.name) return false;
                const digest = await crypto.subtle.digest('SHA-256', await files[0].arrayBuffer());
                if ([...new Uint8Array(digest)].map(x=>x.toString(16).padStart(2,'0')).join('') !== expected.hash) return false;
              }
              return fields.filter(e => /cover.?letter|сопроводительн|^letter$/i.test(e.name) ||
                /cover.?letter|сопроводительн/i.test([...(e.labels ?? [])].map(l => l.innerText).join(' ')))
                .every(e => typeof e.value === 'string' && e.value.replaceAll('\r\n','\n') === expected.letter);
            }
            """, new { name = Path.GetFileName(path), hash = hash.ToLowerInvariant(), letter = letter.Replace("\r\n","\n") });
        if (!matches) throw new HumanReviewRequiredException("PDF или письмо в форме не совпадает с одобренными материалами. Отправки не было.");
    }

    private static Task<string> FormIdentityAsync(IPage page) => page.EvaluateAsync<string>("""
        () => JSON.stringify({heading:document.querySelector('h1')?.textContent,forms:[...document.forms].map(f =>
            [f.id, f.method, f.action, [...f.elements].filter(e => e.type === 'file' || e.type === 'submit').map(e => [e.name,e.type])])})
        """);

    private async Task PauseForHumanAsync(IPage page, WorkflowDefinition workflow, JobPlatform platform, Vacancy vacancy,
        JobApplication application, string resumePath, bool attempted, string baseline, bool verifiedForm, bool external,
        string reason, CancellationToken ct)
    {
        var fields = await page.EvaluateAsync<int[]>("""
            name => {
              const fields = [...document.querySelectorAll('form input,form select,form textarea')];
              return [fields.filter(e => !['password','hidden','submit','button','reset','file'].includes(e.type) &&
                (['radio','checkbox'].includes(e.type) ? e.checked : !!e.value.trim()) && e.getClientRects().length).length,
                Number(fields.some(e => e.type === 'file' && [...e.files].some(f => f.name === name)))];
            }
            """, Path.GetFileName(resumePath));
        var revision = application.State == ApplicationState.SubmissionUnknown ? application.Revision : application.Revision + 1;
        var checkpoint = new HumanActionCheckpoint(Guid.NewGuid(), workflow.Id, workflow.BrowserProfileId!.Value, revision, attempted,
            ExternalApplicationDraft.Materials(application), reason[..Math.Min(500, reason.Length)], fields[1] != 0, fields[0]);
        var tab = new HumanActionTab(page, checkpoint.Token, vacancy.Url, platform.Id, verifiedForm, external,
            string.Join('\n', Confirmation.Matches(baseline).Select(m => m.Value).Distinct()), page.Url, await FormIdentityAsync(page));
        await tab.ProtectAsync();
        try
        {
            await sessions.RetainDraftAsync(application.Id, page, tab);
            if (!attempted)
            {
                if (application.State == ApplicationState.AwaitingHumanAction) application.Revision++;
                else Workflow.Transition(application, ApplicationState.AwaitingHumanAction);
            }
            db.Audit.Add(new AuditEvent { EntityId = application.Id, EntityType = nameof(JobApplication), Action = HumanActionCheckpoint.Action,
                Details = JsonSerializer.Serialize(checkpoint) });
            db.Add(new Notification { CandidateProfileId = application.CandidateProfileId, RelatedId = application.Id, Kind = "HumanAction",
                Title = attempted ? "Проверьте результат отклика" : "Требуется ваше действие в форме",
                Message = vacancy.Title + " — " + vacancy.Employer + (attempted ? ". Попытка уже была. Проверьте результат без повторной отправки." :
                    ". Откройте сохранённую вкладку из карточки отклика."), Url = "/#applications?record=" + application.Id });
            await db.SaveChangesAsync(ct);
        }
        catch { await sessions.FinishHumanTabAsync(application.Id, tab); throw; }
    }

    private async Task<(JobApplication Application, HumanActionCheckpoint Checkpoint)> LoadHumanActionAsync(Guid id, Guid token, CancellationToken ct)
    {
        var row = await db.Applications.SingleAsync(x => x.Id == id, ct);
        var checkpoint = await HumanActionCheckpoint.CurrentAsync(db, row, ct);
        if (checkpoint == null || checkpoint.Token != token || checkpoint.Materials != ExternalApplicationDraft.Materials(row))
            throw new InvalidOperationException("Отклик изменился. Обновите карточку.");
        return (row, checkpoint);
    }

    private HumanActionTab RequireTab(Guid id, Guid token) => sessions.FindHumanTab(id, token) ??
        throw new InvalidOperationException("Вкладка закрыта или браузер перезапущен. Восстановить заполненную форму нельзя.");

    public async Task<T> OnHumanTabAsync<T>(Guid id, Guid token, Func<IPage,Task<T>> operation, CancellationToken ct)
    {
        var tab = RequireTab(id, token);
        using var control = await tab.EnterAsync(ct);
        await LoadHumanActionAsync(id, token, ct);
        if (RequireTab(id, token) != tab) throw new InvalidOperationException("Вкладка изменилась.");
        return await operation(tab.Page);
    }

    public async Task<string> ContinueHumanActionAsync(Guid id, Guid token, CancellationToken ct)
    {
        var (row, checkpoint) = await LoadHumanActionAsync(id, token, ct);
        var tab = RequireTab(id, token);
        using var control = await tab.EnterAsync(ct);
        if (sessions.IsAutomating(checkpoint.BrowserId))
            return "Этот браузер пока занят другой задачей. Вкладка сохранена; нажмите «Продолжить», когда задача завершится.";
        await using var lease = await sessions.BeginWorkflowAsync(checkpoint.BrowserId, ct);
        await db.Entry(row).ReloadAsync(ct);
        if ((await HumanActionCheckpoint.CurrentAsync(db, row, ct))?.Token != token || RequireTab(id, token) != tab ||
            tab.Page.Url != tab.DocumentUrl || ExternalApplicationDraft.Materials(row) != checkpoint.Materials)
            throw new InvalidOperationException("Форма или отклик изменились. Продолжение остановлено.");
        var page = tab.Page;
        if (checkpoint.Attempted)
        {
            var receipt = FindConfirmation(await page.Locator("body").InnerTextAsync(), tab.Baseline);
            if (receipt == null) return "Подтверждение площадки не найдено. Отклик не отправлялся повторно; вкладка остаётся открытой.";
            var attempt = await db.Set<ApplicationAttempt>().SingleAsync(x => x.JobApplicationId == id && x.Outcome == "SubmissionUnknown", ct);
            attempt.Outcome = "Confirmed";
            attempt.Evidence = receipt;
            Workflow.Transition(row, ApplicationState.Submitted);
            db.Audit.Add(new AuditEvent { EntityId = id, EntityType = nameof(JobApplication), Action = "BrowserSubmission/Confirmed", Details = receipt });
            await db.SaveChangesAsync(ct);
            await sessions.FinishHumanTabAsync(id, tab);
            return "Площадка подтвердила отправку. Повторного клика не было.";
        }
        var workflow = await db.Set<WorkflowDefinition>().AsNoTracking().SingleAsync(x => x.Id == checkpoint.WorkflowId, ct);
        var vacancy = await db.Vacancies.AsNoTracking().SingleAsync(x => x.Id == row.VacancyId, ct);
        if (!workflow.Enabled || !workflow.AutoSubmit || workflow.ExecutionMode != "browser" || row.IsTest ||
            workflow.CandidateProfileId != row.CandidateProfileId || workflow.BrowserProfileId != checkpoint.BrowserId ||
            !workflow.SelectedPlatforms().Contains(vacancy.JobPlatformId) || tab.External && !workflow.SubmitExternalApplications ||
            vacancy.IsArchived || vacancy.Availability == "Closed" ||
            workflow.FreshnessDays is int days && vacancy.PublishedAt < DateTime.UtcNow.AddDays(-days))
            throw new InvalidOperationException("Настройки отправки или доступность вакансии изменились. Отправки не было.");
        if (await HumanChallengeRemainsAsync(page, ct)) return "Проверка ещё видна. Завершите её в сохранённой вкладке.";
        if ((await ApprovedApplicationDuplicates.CheckAsync(db, row.CandidateProfileId, ct)).TryGetValue(id, out var duplicate))
            throw new InvalidOperationException(duplicate);
        if (await FormIdentityAsync(page) != tab.FormIdentity || IsClosed(await page.Locator("body").InnerTextAsync()))
            throw new InvalidOperationException("Форма изменилась или вакансия закрыта. Отправки не было.");
        var platform = await db.Platforms.AsNoTracking().SingleAsync(x => x.Id == tab.PlatformId, ct);
        var candidate = await ProfileAnswers.ForWorkflowAsync(db, row.CandidateProfileId, ct);
        var notes = await ApplicationClarifications.ReadAsync(db, id, ct);
        if (notes.Length > 0) (candidate, workflow) = ApplicationClarifications.Context(candidate, workflow, notes, row, null);
        var version = await db.ResumeVersions.AsNoTracking().SingleAsync(x => x.Id == row.ResumeVersionId, ct);
        vacancy.Url = tab.Posting;
        if (tab.External)
        {
            var origin = new Uri(page.Url).GetLeftPart(UriPartial.Authority);
            Func<string,CancellationToken,Task<System.Net.IPAddress[]>>? resolve = externalResolver == null ? null : externalResolver.ResolveAsync;
            if (!await ExternalApplicationDestination.IsAllowedAsync(page.Url, ct, resolve))
                throw new InvalidOperationException("Адрес внешней формы больше не подтверждён.");
            await using var boundary = new ExternalDraftBoundary(page, new Uri(platform.Url), ct, resolve, externalDocuments ?? new ExternalApplicationDocumentLoader())
                { ReadExternal = true, VerifiedOrigin = origin };
            await boundary.StartAsync();
            using var automation = tab.AllowGuardedAutomation();
            var reason = await FillExternalAsync(workflow, platform, candidate, vacancy, row, page, boundary, workflow.MaxBrowserSteps, true, ct);
            if (row.State == ApplicationState.AwaitingHumanAction) return reason;
        }
        else
        {
            if (!new PageGuard(page, new Uri(platform.Url)).Allows(page.Url)) throw new InvalidOperationException("Сайт формы изменился.");
            await new BrowserSubmissionService(db, this).SubmitAsync(workflow, row, platform, candidate, vacancy, ct,
                before => ApplyOnPageAsync(page, workflow, platform, candidate, vacancy, row, ResumeAgentService.PathFor(version),
                    before, ct, tab.VerifiedForm, tab), continuingHandoff: true);
        }
        if (row.State == ApplicationState.Submitted) await sessions.FinishHumanTabAsync(id, tab);
        return row.State == ApplicationState.Submitted ? "Отправка подтверждена площадкой." :
            "Отправка не подтверждена. Проверьте статус в карточке.";
    }
}
