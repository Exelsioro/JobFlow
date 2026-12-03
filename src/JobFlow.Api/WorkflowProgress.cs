using System.Text.Json;
using JobFlow.Domain;
using JobFlow.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace JobFlow.Api;

internal static class WorkflowProgress
{
    public static async Task<object> ReadAsync(JobFlowDb db, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var workflows = await db.Set<WorkflowDefinition>().AsNoTracking()
            .Select(w => new { w.Id, w.Name, w.CandidateProfileId, w.FreshnessDays }).ToListAsync(ct);
        var searches = await db.Set<WorkflowRun>().AsNoTracking().Where(r => !r.PreparationOnly)
            .GroupBy(r => r.WorkflowDefinitionId).Select(g => g.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).First())
            .ToDictionaryAsync(r => r.WorkflowDefinitionId, ct);
        var searchIds = searches.Values.Select(r => r.Id).ToArray();
        var discovery = await db.Audit.AsNoTracking().Where(e => searchIds.Contains(e.EntityId) && e.Action == "WorkflowVacancyDiscovered")
            .Select(e => new { e.EntityId, e.Details }).ToListAsync(ct);
        var cohorts = discovery.ToLookup(e => e.EntityId, e =>
        {
            using var payload = JsonDocument.Parse(e.Details);
            return payload.RootElement.GetProperty("details").GetProperty("vacancyId").GetGuid();
        });
        var vacancyIds = cohorts.SelectMany(g => g).Distinct().ToArray();
        var vacancies = await db.Vacancies.AsNoTracking().Where(v => vacancyIds.Contains(v.Id))
            .Select(v => new { v.Id, v.PublishedAt, v.IsArchived, v.Availability }).ToDictionaryAsync(v => v.Id, ct);
        var outcomes = await db.Applications.AsNoTracking().Where(a => vacancyIds.Contains(a.VacancyId))
            .Select(a => new { a.VacancyId, a.CandidateProfileId, a.State }).ToListAsync(ct);
        var states = outcomes.ToDictionary(a => (a.CandidateProfileId, a.VacancyId), a => (ApplicationState?)a.State);
        var history = (await db.Set<HistoricalApplication>().AsNoTracking().Where(a => vacancyIds.Contains(a.VacancyId))
            .Select(a => new { a.CandidateProfileId, a.VacancyId }).ToListAsync(ct)).Select(a => (a.CandidateProfileId, a.VacancyId)).ToHashSet();
        var active = await db.Tasks.AsNoTracking().Where(t => t.WorkflowDefinitionId != null && t.RemovedAt == null &&
            !t.CancelRequested && (t.RunRequested || t.LeaseUntil >= now))
            .Select(t => new { t.WorkflowDefinitionId, t.Name, t.VacancyId, t.RunRequested, t.LeaseUntil }).ToListAsync(ct);
        var trackedIds = vacancyIds.Concat(active.Select(t => t.VacancyId).OfType<Guid>()).Distinct().ToArray();
        var attempts = await db.Set<WorkflowRun>().AsNoTracking()
            .Where(r => r.PreparationOnly && r.TargetVacancyId != null && trackedIds.Contains(r.TargetVacancyId.Value))
            .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id)
            .Select(r => new { r.WorkflowDefinitionId, r.TargetVacancyId, r.CreatedAt, r.Status, r.Stage }).ToListAsync(ct);
        var preparation = attempts.ToLookup(r => (r.WorkflowDefinitionId, r.TargetVacancyId));
        return workflows.Where(w => searches.ContainsKey(w.Id) || active.Any(t => t.WorkflowDefinitionId == w.Id)).Select(w =>
        {
            var search = searches.GetValueOrDefault(w.Id);
            var tasks = active.Where(t => t.WorkflowDefinitionId == w.Id).ToArray();
            var running = tasks.FirstOrDefault(t => t.VacancyId != null && t.LeaseUntil >= now);
            var runningStage = running == null ? null : preparation[(w.Id, running.VacancyId)].FirstOrDefault(r => r.Status == "Running")?.Stage;
            var ids = search == null ? [] : cohorts[search.Id].Distinct().ToArray();
            var groups = ids.ToLookup(id =>
            {
                var key = (w.CandidateProfileId, id);
                var state = states.GetValueOrDefault(key);
                var target = vacancies.GetValueOrDefault(id);
                if (state is ApplicationState.Submitted or ApplicationState.EmployerResponded) return "sent";
                if (state is ApplicationState.ReadyForReview or ApplicationState.ReadyToSubmit) return "prepared";
                if (state == ApplicationState.Rejected) return "rejected";
                if (history.Contains(key) || target == null || target.IsArchived || target.Availability == "Closed" ||
                    state is ApplicationState.Closed or ApplicationState.Skipped ||
                    w.FreshnessDays is int days && target.PublishedAt < now.AddDays(-days)) return "skipped";
                if (tasks.Any(t => t.VacancyId == id)) return "remaining";
                var latest = preparation[(w.Id, id)].FirstOrDefault();
                if (state is ApplicationState.Blocked or ApplicationState.AwaitingHumanAction or ApplicationState.SubmissionUnknown ||
                    (latest != null && search != null && latest.CreatedAt >= search.CreatedAt && latest.Status is ("Failed" or "Interrupted" or "NeedsAttention")))
                    return "attention";
                return "remaining";
            });
            return new
            {
                w.Id, w.Name, w.CandidateProfileId, searchRunId = search?.Id, searchStatus = search?.Status, searchStage = search?.Stage,
                searchStartedAt = search?.CreatedAt, searchFinishedAt = search?.FinishedAt,
                runningVacancy = running?.Name, runningStage, queueActive = running != null || tasks.Any(t => t.VacancyId != null && t.RunRequested),
                searchQueued = tasks.Any(t => t.VacancyId == null && t.RunRequested),
                found = ids.Length, prepared = groups["prepared"].Count(), sent = groups["sent"].Count(),
                rejected = groups["rejected"].Count(), skipped = groups["skipped"].Count(), attention = groups["attention"].Count(),
                remaining = groups["remaining"].Count()
            };
        }).ToArray();
    }
}
