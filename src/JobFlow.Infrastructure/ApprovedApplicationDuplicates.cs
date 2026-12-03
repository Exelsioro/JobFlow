using System.Text.RegularExpressions;
using JobFlow.Domain;
using Microsoft.EntityFrameworkCore;

namespace JobFlow.Infrastructure;

internal static class ApprovedApplicationDuplicates
{
    internal static async Task<Dictionary<Guid, string>> CheckAsync(JobFlowDb db, Guid candidateId, CancellationToken ct)
    {
        var applications = await (from app in db.Applications.AsNoTracking()
            join vacancy in db.Vacancies.AsNoTracking() on app.VacancyId equals vacancy.Id
            where app.CandidateProfileId == candidateId && !app.IsTest &&
                (app.State == ApplicationState.ReadyToSubmit || app.State == ApplicationState.AwaitingHumanAction || app.State == ApplicationState.Submitted ||
                 app.State == ApplicationState.EmployerResponded || app.State == ApplicationState.Submitting ||
                 app.State == ApplicationState.SubmissionUnknown || app.State == ApplicationState.Closed)
            select new { App = app, Vacancy = vacancy }).ToListAsync(ct);
        var ready = applications.Where(x => (x.App.State == ApplicationState.ReadyToSubmit || x.App.State == ApplicationState.AwaitingHumanAction) &&
            !x.Vacancy.IsArchived && x.Vacancy.Availability != "Closed").ToArray();
        if (ready.Length == 0) return [];
        var sources = await VacancySources.LoadAsync(db, ct);

        var history = (await VacancySources.SubmissionHistory(db, candidateId).ToListAsync(ct)).ToHashSet();
        var checkedApplications = applications.Where(x => x.App.State != ApplicationState.ReadyToSubmit ||
            (!x.Vacancy.IsArchived && x.Vacancy.Availability != "Closed")).ToArray();
        var results = new Dictionary<Guid, string>();
        foreach (var item in ready)
        {
            var members = sources.Members(item.Vacancy.Id);
            if (history.Overlaps(members))
            {
                results[item.App.Id] = "Проверка дублей: для этой вакансии уже есть попытка отправки или запись в импортированной истории.";
                continue;
            }
            var exact = checkedApplications.FirstOrDefault(other => other.App.Id != item.App.Id &&
                members.Contains(other.Vacancy.Id));
            if (exact != null)
            {
                results[item.App.Id] = "Проверка дублей: другая запись относится к той же вакансии (" + exact.Vacancy.Title + ").";
                continue;
            }
            var employer = Normalize(item.Vacancy.Employer);
            var title = Normalize(item.Vacancy.Title);
            if (employer.Length < 2 || title.Length < 4) continue;
            var possible = checkedApplications.FirstOrDefault(other => other.App.Id != item.App.Id &&
                other.Vacancy.JobPlatformId != item.Vacancy.JobPlatformId &&
                Normalize(other.Vacancy.Employer) == employer && Normalize(other.Vacancy.Title) == title);
            if (possible != null)
                results[item.App.Id] = "Возможный дубль: у того же работодателя есть отклик с таким же названием на другой площадке. Сверьте ссылки и выберите одну запись.";
        }
        return results;

        static string Normalize(string value) => Regex.Replace(value.Trim().ToLowerInvariant(), @"[^\p{L}\p{N}+#]+", " ").Trim();
    }
}
