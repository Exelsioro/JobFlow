using System.Text.RegularExpressions;
using System.Text.Json;
using JobFlow.Domain;
using Microsoft.EntityFrameworkCore;

namespace JobFlow.Infrastructure;

// The physical rows keep their platform IDs, history and document references. Only observed
// posting-to-posting links join them; a title, an employer or a shared application form cannot.
public sealed class VacancySources
{
    public const string OriginalLink = "VerifiedOriginalVacancyUrl";
    private readonly Dictionary<Guid, Guid[]> members = [];
    private readonly Dictionary<Guid, string[]> urls = [];
    private readonly Dictionary<string, Guid> byIdentity = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, Guid> routes = [];
    public Guid[] Members(Guid id) => members.GetValueOrDefault(id) ?? [id];
    public string[] Links(Guid id) => urls.GetValueOrDefault(id) ?? [];

    internal static async Task<(HashSet<Guid> Ids, HashSet<string> Urls)> ProcessedForCandidateAsync(JobFlowDb db, Guid candidateId, CancellationToken ct)
    {
        // Retryable draft and review failures aren't completed work.
        var completed = await db.Applications.AsNoTracking().Where(a => a.CandidateProfileId == candidateId &&
            (a.State == ApplicationState.Rejected || a.State == ApplicationState.ReadyForReview ||
             a.State == ApplicationState.ReadyToSubmit || a.State == ApplicationState.Submitting ||
             a.State == ApplicationState.SubmissionUnknown || a.State == ApplicationState.Submitted ||
             a.State == ApplicationState.EmployerResponded || a.State == ApplicationState.Closed ||
             a.State == ApplicationState.AwaitingHumanAction))
            .Select(a => new
            {
                a.VacancyId,
                // A routed draft can still be continued on the verified original posting.
                CanContinueOnOriginal = a.State == ApplicationState.ReadyForReview &&
                    !db.Set<ApplicationAttempt>().Any(attempt => attempt.JobApplicationId == a.Id) &&
                    db.Audit.Where(e => e.EntityId == a.Id &&
                        (e.Action == ExternalApplicationDraft.AuditAction || e.Action == ExternalApplicationDraft.InvalidatedAction))
                        .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
                        .Select(e => e.Action == ExternalApplicationDraft.AuditAction && e.Details.Contains("\"Outcome\":\"Routed\""))
                        .FirstOrDefault()
            }).ToListAsync(ct);
        var historical = await db.Set<HistoricalApplication>().AsNoTracking().Where(a => a.CandidateProfileId == candidateId)
            .Select(a => a.VacancyId).ToListAsync(ct);
        var sources = await LoadAsync(db, ct);
        var terminal = completed.Where(a => !a.CanContinueOnOriginal).Select(a => a.VacancyId).Concat(historical).Distinct().ToArray();
        var routed = completed.Where(a => a.CanContinueOnOriginal).Select(a => a.VacancyId).ToArray();
        var routedUrls = await db.Vacancies.AsNoTracking().Where(v => routed.Contains(v.Id)).Select(v => v.Url).ToListAsync(ct);
        return (terminal.SelectMany(sources.Members).Concat(routed).ToHashSet(),
            terminal.SelectMany(sources.Links).Concat(routedUrls).Select(Key).OfType<string>().ToHashSet(StringComparer.Ordinal));
    }

    internal static async Task<(HashSet<string> Ids, HashSet<string> Urls)> ProcessedPostingKeysAsync(
        JobFlowDb db, Guid candidateId, Guid platformId, CancellationToken ct)
    {
        var (processed, urls) = await ProcessedForCandidateAsync(db, candidateId, ct);
        var ids = await db.Vacancies.AsNoTracking().Where(v => v.JobPlatformId == platformId && processed.Contains(v.Id))
            .Select(v => v.ExternalId).ToListAsync(ct);
        return (ids.ToHashSet(StringComparer.Ordinal), urls);
    }
    public HashSet<string> PlatformExternalIds(Guid id, string? platformUrl)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (!Uri.TryCreate(platformUrl, UriKind.Absolute, out var platform)) return result;
        var host = platform.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? platform.Host[4..] : platform.Host;
        foreach (var link in Links(id))
            if (Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Port == platform.Port &&
                (uri.Host == host || uri.Host.EndsWith("." + host, StringComparison.Ordinal)) && PostingUrl(link) is { } posting)
                result.Add(VacancyIdentity.ExternalId(posting));
        return result;
    }

    internal static async Task<Dictionary<string, Vacancy>> ReconcileDiscoveryAsync(JobFlowDb db, Guid platformId,
        IEnumerable<Vacancy> discovered, CancellationToken ct)
    {
        var saved = await db.Vacancies.Where(x => x.JobPlatformId == platformId).ToListAsync(ct);
        var byId = saved.ToDictionary(x => x.ExternalId);
        var byUrl = saved.GroupBy(x => Key(x.Url)).Where(g => g.Key != null).ToDictionary(g => g.Key!, g => g.First());
        var result = new Dictionary<string, Vacancy>();
        foreach (var item in discovered)
        {
            var key = Key(item.Url);
            var row = byId.GetValueOrDefault(item.ExternalId) ?? (key == null ? null : byUrl.GetValueOrDefault(key));
            if (row == null)
            {
                row = item;
                db.Add(row);
            }
            else
            {
                row.Title = item.Title;
                row.Url = item.Url;
                if (item.Employer.Length != 0) row.Employer = item.Employer;
                if (item.Description.Length != 0) row.Description = item.Description;
            }
            byId[item.ExternalId] = result[item.ExternalId] = row;
            if (key != null) byUrl[key] = row;
        }
        return result;
    }

    private static string? Key(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0)
            return null;
        var key = VacancyIdentity.CanonicalUrl(url);
        // LinkedIn search with a selected job is canonicalized to /jobs/view/{id} first.
        var path = new Uri("https://" + key).AbsolutePath;
        return Regex.IsMatch(path, @"(?:^/$|/(?:login|signin|authwall|search|apply|careers|jobs)/?$)", RegexOptions.IgnoreCase)
            ? null : key;
    }

    public static string? PostingUrl(string value)
    {
        var key = Key(value);
        if (key == null) return null;
        var uri = new Uri("https://" + key);
        // Only persist public posting permalinks, never form tokens, search pages or login URLs.
        var boardPost = uri.Host is "justjoin.it" or "www.justjoin.it" && Regex.IsMatch(uri.AbsolutePath, @"^/job-offer/[\w%-]+/?$");
        if (!boardPost && !Regex.IsMatch(uri.AbsolutePath, @"(?:^|/)(?:vacancy|vacancies|jobs?(?:/view)?|positions?|requisitions?)/(?=[^/]*\d)[\w%-]+(?:/[\w%-]+)?/?$", RegexOptions.IgnoreCase) &&
            !(uri.Host is "jobs.lever.co" or "jobs.eu.lever.co" && Regex.IsMatch(uri.AbsolutePath, @"^/[^/]+/[a-f0-9-]{36}$", RegexOptions.IgnoreCase)))
            return null;
        if (uri.Query.Length != 0) return null;
        return uri.AbsoluteUri;
    }

    public static async Task<VacancySources> LoadAsync(JobFlowDb db, CancellationToken ct)
    {
        var rows = await db.Vacancies.AsNoTracking().Select(x => new { x.Id, x.Url }).ToListAsync(ct);
        var edges = await (from e in db.Audit.AsNoTracking()
            join app in db.Applications.AsNoTracking() on e.EntityId equals app.Id
            where e.Action == ExternalApplicationDraft.PlatformReferralAction || e.Action == OriginalLink
            select new { app.VacancyId, e.Details }).ToListAsync(ct);
        // Older handoffs were stored only in review reports. Anchor these to the recorded
        // source URL, not the current application, which can be continued on the original.
        var byUrl = rows.ToLookup(x => Key(x.Url));
        var result = new VacancySources();
        var reports = await db.Audit.AsNoTracking().Where(x => x.Action == ExternalApplicationDraft.AuditAction)
            .Select(x => x.Details).ToListAsync(ct);
        foreach (var json in reports)
        {
            ExternalApplicationDraft? draft;
            try { draft = JsonSerializer.Deserialize<ExternalApplicationDraft>(json); }
            catch (JsonException) { continue; }
            if (draft == null || string.IsNullOrWhiteSpace(draft.SourceUrl) ||
                !(draft.Outcome == "Routed" && !string.IsNullOrWhiteSpace(draft.RoutedPlatform) || draft.Verified &&
                  !string.IsNullOrWhiteSpace(draft.EmployerEvidence) && !string.IsNullOrWhiteSpace(draft.VacancyEvidence))) continue;
            if (Key(draft.SourceUrl) is { } source && PostingUrl(draft.Url) is { } original)
                foreach (var row in byUrl[source])
                {
                    edges.Add(new { VacancyId = row.Id, Details = original });
                    if (draft.Outcome == "Routed" && byUrl[Key(original)].FirstOrDefault(x => x.Id != row.Id) is { } direct)
                        result.routes[row.Id] = direct.Id;
                }
        }
        var links = edges.ToLookup(x => x.VacancyId, x => PostingUrl(x.Details.Contains("://", StringComparison.Ordinal)
            ? x.Details : "https://" + x.Details));
        var owner = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var parent = rows.ToDictionary(x => x.Id, x => x.Id);
        Guid Root(Guid id)
        {
            while (id != parent[id])
            {
                parent[id] = parent[parent[id]];
                id = parent[id];
            }
            return id;
        }
        foreach (var row in rows)
        {
            foreach (var url in links[row.Id].OfType<string>().Prepend(row.Url))
            {
                if (Key(url) is not { } key) continue;
                if (owner.TryGetValue(key, out var existing)) parent[Root(row.Id)] = Root(existing);
                else owner.Add(key, row.Id);
            }
        }
        foreach (var identity in owner) result.byIdentity[identity.Key] = identity.Value;
        foreach (var group in rows.GroupBy(x => Root(x.Id)))
        {
            var ids = group.Select(x => x.Id).Order().ToArray();
            var sources = group.SelectMany(x => new[] { x.Url }.Concat(links[x.Id].OfType<string>()))
                .Where(x => Key(x) != null).DistinctBy(Key).ToArray();
            foreach (var id in ids)
            {
                result.members[id] = ids;
                result.urls[id] = sources;
            }
        }
        return result;
    }

    public void Decorate(Vacancy row)
    {
        row.GroupId = Members(row.Id)[0];
        row.SourceUrls = urls.GetValueOrDefault(row.Id) ?? [];
        row.RoutedVacancyId = routes.TryGetValue(row.Id, out var original) ? original : null;
    }

    // Called inside the creation transaction. A platform referral isn't an application:
    // resume the same application ID on the actual board, with fresh materials and review.
    public static async Task<bool> ContinueReferralAsync(JobFlowDb db, JobApplication existing, Vacancy target,
        WorkflowDefinition workflow, CancellationToken ct)
    {
        if (existing.State is not (ApplicationState.ReadyForReview or ApplicationState.Blocked) ||
            await db.Set<ApplicationAttempt>().AnyAsync(x => x.JobApplicationId == existing.Id, ct)) return false;
        var draft = await ExternalApplicationDraft.ReadAsync(db, existing.Id, ct);
        if (draft is not { Outcome: "Routed" } || PostingUrl(draft.Url) is not { } original ||
            Key(original) != Key(target.Url)) return false;
        db.Audit.Add(new AuditEvent { EntityId = existing.Id, EntityType = nameof(JobApplication),
            Action = ExternalApplicationDraft.InvalidatedAction, Details = "Отклик продолжен на исходной площадке: " + original });
        existing.VacancyId = target.Id;
        existing.WorkflowDefinitionId = workflow.Id;
        existing.ResumeVersionId = workflow.ResumeVersionId;
        existing.CoverLetter = "";
        existing.State = ApplicationState.Discovered;
        existing.Revision++;
        return true;
    }

    internal static IQueryable<Guid> SubmissionHistory(JobFlowDb db, Guid profileId) =>
        db.Set<HistoricalApplication>().Where(x => x.CandidateProfileId == profileId).Select(x => x.VacancyId)
            .Concat(db.Applications.Where(x => x.CandidateProfileId == profileId && !x.IsTest &&
                (db.Set<ApplicationAttempt>().Any(a => a.JobApplicationId == x.Id) || x.State == ApplicationState.Submitting ||
                 x.State == ApplicationState.SubmissionUnknown || x.State == ApplicationState.Submitted ||
                 x.State == ApplicationState.EmployerResponded || x.State == ApplicationState.Closed)).Select(x => x.VacancyId));

    public Task<bool> HasSubmissionAsync(JobFlowDb db, JobApplication application, CancellationToken ct, string? destination = null)
    {
        var ids = Members(application.VacancyId);
        if (destination != null && Key(destination) is { } key && byIdentity.TryGetValue(key, out var other))
            ids = ids.Union(Members(other)).ToArray();
        return SubmissionHistory(db, application.CandidateProfileId).AnyAsync(id => ids.Contains(id), ct);
    }
}
