using JobFlow.Application;
using JobFlow.Domain;
using Microsoft.EntityFrameworkCore;

namespace JobFlow.Infrastructure;

public sealed class BrowserSubmissionService(JobFlowDb db, IBrowserWorkflowDriver browser)
{
    internal const string SubmissionWorkflow = "BrowserSubmissionWorkflow";
    public async Task<ApplicationAttempt?> SubmitAsync(WorkflowDefinition workflow, JobApplication application,
        JobPlatform platform, CandidateProfile candidate, Vacancy vacancy, CancellationToken ct,
        Func<Func<Task>, Task<BrowserResult>>? externalSubmit = null, string? externalVacancyUrl = null, bool continuingHandoff = false)
    {
        var approvedState = continuingHandoff ? ApplicationState.AwaitingHumanAction : ApplicationState.ReadyToSubmit;
        if (workflow.ExecutionMode != "browser" || !workflow.AutoSubmit || application.IsTest || application.State != approvedState)
            throw new InvalidOperationException("Automatic browser submission requires an enabled browser workflow and a ready application.");
        var effectiveUrl = externalVacancyUrl == null ? vacancy.Url : VacancySources.PostingUrl(externalVacancyUrl) ?? vacancy.Url;
        var key = VacancyIdentity.SubmissionKey(candidate.Id, effectiveUrl);
        var previous = await db.Set<ApplicationAttempt>().AsNoTracking().SingleOrDefaultAsync(x => x.IdempotencyKey == key, ct);
        if (previous != null)
        {
            Block(application, "An application attempt already exists for this candidate and vacancy URL. Do not submit again.");
            await db.SaveChangesAsync(ct); return previous;
        }
        var sources = await VacancySources.LoadAsync(db, ct);
        if (await sources.HasSubmissionAsync(db, application, ct, effectiveUrl))
        {
            Block(application, "Application history for this vacancy URL blocks a duplicate submission.");
            await db.SaveChangesAsync(ct); return null;
        }
        var pendingJournals = JournalApproval.Pending(db);
        if (await pendingJournals.AnyAsync(x => x.CandidateProfileId == candidate.Id, ct))
            throw new InvalidOperationException("Confirm journal imports before automatic submission.");
        var version = await (from v in db.ResumeVersions join r in db.Resumes on v.ResumeId equals r.Id
                             where v.Id == application.ResumeVersionId && r.CandidateProfileId == candidate.Id select v).SingleAsync(ct);
        var resume = Path.Combine(Storage.Root, "resumes", version.StorageKey);
        if (!File.Exists(resume)) throw new InvalidOperationException("The selected resume file is missing.");
        if (version.Origin == "AgentGenerated")
        {
            if (version.VacancyId != vacancy.Id) throw new InvalidOperationException("PDF подготовлен для другой вакансии.");
            var source = await db.ResumeVersions.SingleAsync(x => x.Id == version.SourceResumeVersionId, ct);
            var dossier = ResumeAgentService.Dossier(candidate) + "\nSource resume:\n" + source.ExtractedText;
            if (version.DossierHash != ResumeAgentService.Hash(dossier) &&
                !(workflow.SendsApprovedOnly() && await MatchesPreviouslyReviewedPdfAsync(application, version, source, ct)))
                throw new InvalidOperationException("После подготовки PDF изменились данные кандидата. Нужно проверить документы заново; отправки не было.");
            await using var pdf = File.OpenRead(resume);
            if (version.Sha256 != Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(pdf, ct)))
                throw new InvalidOperationException("Содержимое PDF изменилось после подготовки. Отправки не было.");
        }
        ApplicationAttempt? attempt = null;
        try
        {
            async Task BeforeSubmit()
            {
                ct.ThrowIfCancellationRequested();
                // Persist the unique attempt and application state before any final submission click.
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                if (continuingHandoff && !await db.Set<WorkflowDefinition>().AnyAsync(x => x.Id == workflow.Id &&
                    x.Enabled && x.AutoSubmit && x.Revision == workflow.Revision && x.BrowserProfileId == workflow.BrowserProfileId, ct))
                    throw new InvalidOperationException("Настройки workflow изменились во время продолжения. Отправки не было.");
                // Another workflow can observe a new referral or claim its original while this form is open.
                var currentSources = await VacancySources.LoadAsync(db, ct);
                if (await currentSources.HasSubmissionAsync(db, application, ct, effectiveUrl))
                    throw new InvalidOperationException("Отклик на эту вакансию уже зарегистрирован через один из её источников.");
                var expectedRevision = application.Revision;
                var claimed = await db.Applications.Where(x => x.Id == application.Id && x.Revision == expectedRevision && x.State == approvedState)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, ApplicationState.Submitting).SetProperty(x => x.Revision, x => x.Revision + 1), ct);
                if (claimed != 1) throw new DbUpdateConcurrencyException("Application changed before the browser submission.");
                var pending = new ApplicationAttempt { JobApplicationId = application.Id, IdempotencyKey = key, Outcome = "Pending" };
                db.Add(pending);
                if (application.WorkflowDefinitionId != workflow.Id)
                    db.Audit.Add(new AuditEvent { EntityId = application.Id, EntityType = nameof(JobApplication), Action = SubmissionWorkflow, Details = workflow.Id.ToString() });
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                await db.Entry(application).ReloadAsync(CancellationToken.None);
                attempt = pending;
            }
            var result = externalSubmit == null
                ? await browser.ApplyAsync(workflow, platform, candidate, vacancy, application, resume, BeforeSubmit, ct)
                : await externalSubmit(BeforeSubmit);
            if (attempt == null) throw new InvalidOperationException("Browser returned without recording a submission attempt.");
            attempt.Outcome = result.Confirmed ? "Confirmed" : "SubmissionUnknown";
            attempt.Evidence = result.Evidence[..Math.Min(2000, result.Evidence.Length)];
            Workflow.Transition(application, result.Confirmed ? ApplicationState.Submitted : ApplicationState.SubmissionUnknown);
        }
        catch (ModelProviderException ex)
        {
            if (attempt != null)
            {
                attempt.Outcome = "SubmissionUnknown";
                attempt.Evidence = "Подтверждение отправки потеряно из-за сбоя CLI. Не отправлять повторно. " + ex.Message;
                Workflow.Transition(application, ApplicationState.SubmissionUnknown);
                db.Audit.Add(new AuditEvent { EntityId = application.Id, EntityType = nameof(JobApplication), Action = "BrowserSubmission/SubmissionUnknown", Details = attempt.Evidence });
                await db.SaveChangesAsync(CancellationToken.None);
            }
            throw;
        }
        catch (Exception ex)
        {
            if (attempt == null)
            {
                foreach (var entry in db.ChangeTracker.Entries<ApplicationAttempt>().Where(x => x.State == EntityState.Added).ToArray()) entry.State = EntityState.Detached;
                await db.Entry(application).ReloadAsync(CancellationToken.None);
                if (application.State == ApplicationState.ReadyToSubmit) Block(application, ex is OperationCanceledException ? "Browser preparation was cancelled." : ex.Message);
                await db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
            attempt.Outcome = "SubmissionUnknown";
            var evidence = "Submission click may have occurred, but confirmation was lost. Do not retry automatically. " +
                (ex is OperationCanceledException ? "Cancelled or timed out." : ex.Message);
            attempt.Evidence = evidence[..Math.Min(4000, evidence.Length)];
            Workflow.Transition(application, ApplicationState.SubmissionUnknown);
        }
        db.Audit.Add(new AuditEvent { EntityId = application.Id, EntityType = nameof(JobApplication), Action = "BrowserSubmission/" + attempt.Outcome, Details = attempt.Evidence });
        await db.SaveChangesAsync(CancellationToken.None);
        return attempt;
    }

    private async Task<bool> MatchesPreviouslyReviewedPdfAsync(JobApplication application, ResumeVersion version, ResumeVersion source, CancellationToken ct)
    {
        // Compatibility with PDFs prepared before the candidate had a reusable answer bank.
        // Restoring a blocked application is not a new review of changed facts.
        var review = await db.Audit.Where(x => x.EntityId == application.Id && x.Action == "StateChanged" &&
            x.Details == "ReadyForReview -> ReadyToSubmit").MaxAsync(x => (DateTime?)x.CreatedAt, ct);
        if (review == null || version.CreatedAt > review ||
            await db.Audit.AnyAsync(x => x.EntityId == application.Id && x.Action == ApplicationClarifications.Submitted, ct)) return false;
        var facts = db.Set<ProfileAnswer>().Where(x => x.CandidateProfileId == application.CandidateProfileId);
        if (!await facts.AnyAsync(ct) || await facts.AnyAsync(x => x.Revision != 0 || x.CreatedAt <= version.CreatedAt || x.CreatedAt > review, ct))
            return false;
        var original = await db.Profiles.AsNoTracking().SingleAsync(x => x.Id == application.CandidateProfileId, ct);
        return version.DossierHash == ResumeAgentService.Hash(ResumeAgentService.Dossier(original) + "\nSource resume:\n" + source.ExtractedText);
    }

    private void Block(JobApplication application, string reason)
    {
        if (application.State == ApplicationState.AwaitingHumanAction) return;
        var previous = application.State;
        Workflow.Transition(application, ApplicationState.Blocked);
        db.Audit.Add(new AuditEvent { EntityId = application.Id, EntityType = nameof(JobApplication), Action = "StateChanged", Details = $"{previous} -> Blocked" });
        db.Audit.Add(new AuditEvent { EntityId = application.Id, EntityType = nameof(JobApplication), Action = "BrowserNeedsAttention", Details = reason[..Math.Min(2000, reason.Length)] });
    }
}
