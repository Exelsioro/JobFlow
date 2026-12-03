using System.Net;
using System.Net.Http.Json;
using JobFlow.Domain;
using JobFlow.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace JobFlow.IntegrationTests;

public class PlatformVacancyManagementTests
{
    [Fact]
    public async Task BrowserInboxMatchesOriginalLinkWithoutCreatingAnotherApplicationOrRepeatingAReply()
    {
        await using var f = await Fixture.CreateAsync();
        f.Vacancy.Url = "https://aggregator.invalid/posting/abc";
        var app = new JobApplication { CandidateProfileId = f.Profile.Id, VacancyId = f.Vacancy.Id,
            State = ApplicationState.Submitted, ResumeVersionId = f.Version.Id };
        var source = new Integration { CandidateProfileId = f.Profile.Id, JobPlatformId = f.Platform.Id, Kind = "browser-inbox" };
        const string original = "https://hh.ru/vacancy/123";
        f.Db.AddRange(source, app, new AuditEvent { EntityId = app.Id, Action = VacancySources.OriginalLink, Details = original });
        await f.Db.SaveChangesAsync();
        BrowserWorkflowDriver.InboxRow[] rows = [new([original + "?from=inbox"], "Приглашение", "Ждём на интервью."),
            new(["https://hh.ru/vacancy/999"], "Отказ", "")];
        Assert.Equal(1, await BrowserWorkflowDriver.RecordInboxRowsAsync(f.Db, source, rows, default));
        Assert.Equal(0, await BrowserWorkflowDriver.RecordInboxRowsAsync(f.Db, source, rows, default));
        Assert.Equal(ApplicationState.EmployerResponded, app.State);
        Assert.Equal("Invitation", app.ResponseStatus);
        Assert.Single(await f.Db.Set<EmployerInteraction>().ToListAsync());
    }

    [Fact]
    public async Task ConfirmedAnswersStayWithTheirProfileAndNeverSaveADeclaration()
    {
        await using var f = await Fixture.CreateAsync();
        var other = new CandidateProfile { UserId = f.Profile.UserId };
        f.Db.Add(other);
        await f.Db.SaveChangesAsync();
        var api = "/api/profile-answers";
        var fact = new ProfileAnswer { CandidateProfileId = f.Profile.Id, Question = "Сколько лет опыта на C#?", Answer = "Семь лет разработки на C#; учёба отдельно." };
        var created = await f.Client.PostAsJsonAsync(api, fact);
        created.EnsureSuccessStatusCode();
        var saved = (await created.Content.ReadFromJsonAsync<ProfileAnswer>())!;
        fact.Question = "  СКОЛЬКО   ЛЕТ опыта на C#  ";
        Assert.Equal(HttpStatusCode.Conflict, (await f.Client.PostAsJsonAsync(api, fact)).StatusCode);
        Assert.Contains(saved.Answer, (await ProfileAnswers.ForWorkflowAsync(f.Db, f.Profile.Id)).Dossier);
        Assert.DoesNotContain(saved.Answer, (await ProfileAnswers.ForWorkflowAsync(f.Db, other.Id)).Dossier);
        Assert.DoesNotContain(saved.Answer, (await f.Db.Profiles.AsNoTracking().SingleAsync(x => x.Id == f.Profile.Id)).Dossier);
        fact.Question = "Подтверждаете достоверность сведений?";
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.PostAsJsonAsync(api, fact)).StatusCode);
        Assert.NotEqual(ProfileAnswers.Key("Опыт C#?"), ProfileAnswers.Key("Опыт C++?"));
        saved.Answer = "Исправленный ответ";
        (await f.Client.PutAsJsonAsync(api + "/" + saved.Id, saved)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await f.Client.PutAsJsonAsync(api + "/" + saved.Id, saved)).StatusCode);
        (await f.Client.DeleteAsync($"{api}/{saved.Id}?profileId={f.Profile.Id}&revision=1")).EnsureSuccessStatusCode();
        Assert.DoesNotContain(saved.Answer, (await ProfileAnswers.ForWorkflowAsync(f.Db, f.Profile.Id)).Dossier);
    }

    [Fact]
    public void LinkedInSelectedJobIsIdentityNotTracking()
    {
        var direct = "https://www.linkedin.com/jobs/view/backend-dev-123/?currentJobId=456";
        var selected = "https://by.linkedin.com/jobs/search/?keywords=C%23&currentJobId=123";
        Assert.Equal(VacancyIdentity.CanonicalUrl(direct), VacancyIdentity.CanonicalUrl(selected));
        Assert.NotEqual(VacancyIdentity.CanonicalUrl(direct), VacancyIdentity.CanonicalUrl(selected.Replace("123","124")));
        Assert.NotEqual(VacancyIdentity.CanonicalUrl(selected), VacancyIdentity.CanonicalUrl(selected.Replace("linkedin.com","linkedin.com.invalid")));
        Assert.Null(VacancySources.PostingUrl("https://example.invalid/apply?token=123"));
        Assert.Null(VacancySources.PostingUrl("https://www.linkedin.com/jobs/search/?keywords=123"));
    }

    [Fact]
    public async Task RoutedApplicationKeepsItsIdAndBothSourceLinksWhenContinuedOnOriginal()
    {
        await using var f = await Fixture.CreateAsync();
        f.Vacancy.Url = "https://aggregator.invalid/roles/abc";
        var original = new Vacancy { JobPlatformId = f.Platform.Id, ExternalId = "123", Url = "https://hh.ru/vacancy/123" };
        var workflow = new WorkflowDefinition { CandidateProfileId = f.Profile.Id, JobPlatformId = f.Platform.Id, ResumeVersionId = f.Version.Id };
        var app = new JobApplication { CandidateProfileId = f.Profile.Id, VacancyId = f.Vacancy.Id, ResumeVersionId = f.Version.Id, State = ApplicationState.ReadyForReview };
        var draft = new ExternalApplicationDraft(app.Id, Guid.NewGuid(), f.Vacancy.Url, original.Url, false, "", [], "", 0, "", DateTime.UtcNow)
            { Outcome = "Routed", RoutedPlatform = "hh.ru" };
        f.Db.AddRange(original, app, workflow, new AuditEvent { EntityId = app.Id, Action = ExternalApplicationDraft.AuditAction, Details = System.Text.Json.JsonSerializer.Serialize(draft) });
        await f.Db.SaveChangesAsync();
        Assert.True(await VacancySources.ContinueReferralAsync(f.Db, app, original, workflow, default));
        await f.Db.SaveChangesAsync();
        var continued = await f.Db.Applications.AsNoTracking().SingleAsync();
        Assert.Equal(app.Id, continued.Id);
        Assert.Equal(original.Id, continued.VacancyId);
        Assert.Equal(ApplicationState.Discovered, continued.State);
        Assert.Null(await ExternalApplicationDraft.ReadAsync(f.Db, app.Id));
        var sources = await VacancySources.LoadAsync(f.Db, default);
        Assert.Contains(f.Vacancy.Id, sources.Members(original.Id));
    }

    [Fact]
    public async Task OriginalAndAggregatorShareLinksAndAnAttemptBlocksBothRoutes()
    {
        await using var f = await Fixture.CreateAsync();
        f.Vacancy.Url = "https://aggregator.invalid/posting/a";
        var original = new Vacancy { JobPlatformId = f.Platform.Id, ExternalId = "original", Url = "https://job-boards.greenhouse.io/acme/jobs/123" };
        var app = new JobApplication { CandidateProfileId = f.Profile.Id, VacancyId = f.Vacancy.Id, ResumeVersionId = f.Version.Id, State = ApplicationState.Blocked };
        f.Db.AddRange(original, app, new AuditEvent { EntityId = app.Id, Action = VacancySources.OriginalLink, Details = "https://boards.greenhouse.io/acme/jobs/123?gh_src=aggregator" });
        await f.Db.SaveChangesAsync();
        var cards = (await f.Client.GetFromJsonAsync<Vacancy[]>("/api/vacancies"))!;
        Assert.Single(cards.Select(x => x.GroupId).Distinct());
        Assert.All(cards, card => Assert.Equal(2, card.SourceUrls.Length));
        var second = new JobApplication { CandidateProfileId = f.Profile.Id, VacancyId = original.Id, ResumeVersionId = f.Version.Id, State = ApplicationState.ReadyToSubmit };
        Assert.Equal(HttpStatusCode.Conflict, (await f.Client.PostAsJsonAsync("/api/applications", second)).StatusCode);

        // Simulate two legacy rows and a competing submission while the second form is open.
        f.Db.Add(second);
        f.Version.StorageKey = "test.pdf";
        await f.Db.SaveChangesAsync();
        System.IO.Directory.CreateDirectory(Path.Combine(f.Directory, "resumes"));
        await File.WriteAllTextAsync(Path.Combine(f.Directory, "resumes", f.Version.StorageKey), "synthetic resume");
        bool clicked = false;
        var workflow = new WorkflowDefinition { ExecutionMode = "browser", AutoSubmit = true };
        await Assert.ThrowsAsync<InvalidOperationException>(() => new BrowserSubmissionService(f.Db, null!).SubmitAsync(workflow, second, f.Platform, f.Profile, original, default,
            async claim =>
            {
                f.Db.Add(new ApplicationAttempt { JobApplicationId = app.Id, IdempotencyKey = "previous-legacy-key" });
                await f.Db.SaveChangesAsync();
                await claim();
                clicked = true;
                return new(true, "unexpected");
            }));
        Assert.False(clicked);
        Assert.Single(await f.Db.Set<ApplicationAttempt>().ToListAsync());
    }

    [Theory]
    [InlineData("Workflow", 7200, true)]
    [InlineData("Workflow", 21600, true)]
    [InlineData("Workflow", 21601, false)]
    [InlineData("Workflow", 4, false)]
    [InlineData("Integration", 900, true)]
    [InlineData("Integration", 901, false)]
    [InlineData("Integration", 7200, false)]
    [InlineData("BrowserDryRun", 900, true)]
    public async Task SchedulerAcceptsLongWorkflowsWithoutExtendingOtherTasks(string kind, int seconds, bool accepted)
    {
        await using var f = await Fixture.CreateAsync();
        var task = new ScheduledTask { CandidateProfileId = f.Profile.Id, Kind = kind, Name = "Bounded task", TimeoutSeconds = 300 };
        f.Db.Add(task); await f.Db.SaveChangesAsync();
        task.TimeoutSeconds = seconds;
        var response = await f.Client.PutAsJsonAsync($"/api/tasks/{task.Id}", task);
        Assert.Equal(accepted ? HttpStatusCode.OK : HttpStatusCode.BadRequest, response.StatusCode);
        f.Db.ChangeTracker.Clear();
        var stored = await f.Db.Tasks.SingleAsync();
        Assert.Equal(accepted ? seconds : 300, stored.TimeoutSeconds);
        Assert.False(stored.Enabled);
        Assert.False(stored.RunRequested);
    }

    [Fact]
    public async Task PlatformCanBeEditedWithoutBreakingBindingsAndRejectsInvalidChanges()
    {
        await using var f = await Fixture.CreateAsync();
        var account = new PlatformAccount { CandidateProfileId = f.Profile.Id, JobPlatformId = f.Platform.Id };
        f.Db.Add(account); await f.Db.SaveChangesAsync();
        var created = f.Platform.CreatedAt;
        var response = await f.Client.PutAsJsonAsync($"/api/platforms/{f.Platform.Id}",
            new { name = "Updated platform", url = "https://example.invalid/search", adapter = "browser", browserMode = "new-headless", searchFilters = "C# jobs", createdAt = DateTime.UtcNow.AddYears(1) });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var edited = (await response.Content.ReadFromJsonAsync<JobPlatform>())!;
        Assert.Equal(f.Platform.Id, edited.Id);
        Assert.Equal(created, edited.CreatedAt);
        Assert.Equal("C# jobs", edited.SearchFilters);
        Assert.Equal("new-headless", edited.BrowserMode);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.PutAsJsonAsync($"/api/platforms/{f.Platform.Id}",
            new { name = "Bad browser mode", url = "https://example.invalid", adapter = "browser", browserMode = "unsupported" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.PutAsJsonAsync($"/api/platforms/{f.Platform.Id}",
            new { name = "Bad URL", url = "javascript:alert(1)", adapter = "browser" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.PutAsJsonAsync($"/api/platforms/{f.Platform.Id}",
            new { name = "Bad adapter", url = "https://example.invalid", adapter = "unknown" })).StatusCode);
        f.Db.ChangeTracker.Clear();
        Assert.Equal("Updated platform", (await f.Db.Platforms.SingleAsync()).Name);
        Assert.Equal(f.Platform.Id, (await f.Db.Set<PlatformAccount>().SingleAsync()).JobPlatformId);
        Assert.Equal(f.Platform.Id, (await f.Db.Vacancies.SingleAsync()).JobPlatformId);
    }

    [Fact]
    public async Task EvaluationIsIdempotentPerProfileAndReevaluationIsExplicit()
    {
        await using var f = await Fixture.CreateAsync();
        var path = $"/api/vacancies/{f.Vacancy.Id}/evaluate";
        (await f.Client.PostAsJsonAsync(path, new { profileId = f.Profile.Id })).EnsureSuccessStatusCode();
        var first = await f.Db.Set<VacancyEvaluation>().SingleAsync();
        (await f.Client.PostAsJsonAsync(path, new { profileId = f.Profile.Id })).EnsureSuccessStatusCode();
        Assert.Equal(first.Id, (await f.Db.Set<VacancyEvaluation>().SingleAsync()).Id);
        (await f.Client.PostAsJsonAsync(path, new { profileId = f.Profile.Id, reevaluate = true })).EnsureSuccessStatusCode();
        Assert.Equal(2, await f.Db.Set<VacancyEvaluation>().CountAsync());
        Assert.Equal(first.ResultJson, (await f.Db.Set<VacancyEvaluation>().SingleAsync(x => x.Id == first.Id)).ResultJson);
        var other = new CandidateProfile { UserId = f.Profile.UserId, Name = "Another candidate" };
        f.Db.Add(other); await f.Db.SaveChangesAsync();
        (await f.Client.PostAsJsonAsync(path, new { profileId = other.Id })).EnsureSuccessStatusCode();
        Assert.Equal(1, await f.Db.Set<VacancyEvaluation>().CountAsync(x => x.CandidateProfileId == other.Id));
        Assert.Equal(2, await f.Db.Set<VacancyEvaluation>().CountAsync(x => x.CandidateProfileId == f.Profile.Id));
    }

    [Fact]
    public async Task DeletingVacancyArchivesItAndPreservesEvaluationsApplicationsAndPdf()
    {
        await using var f = await Fixture.CreateAsync();
        (await f.Client.PostAsJsonAsync($"/api/vacancies/{f.Vacancy.Id}/evaluate", new { profileId = f.Profile.Id })).EnsureSuccessStatusCode();
        var application = new JobApplication { CandidateProfileId = f.Profile.Id, VacancyId = f.Vacancy.Id, ResumeVersionId = f.Version.Id, State = ApplicationState.ReadyForReview };
        var generated = new ResumeVersion { ResumeId = f.Version.ResumeId, Version = 2, VacancyId = f.Vacancy.Id,
            SourceResumeVersionId = f.Version.Id, Origin = "AgentGenerated", StorageKey = "generated.pdf" };
        f.Db.AddRange(application, generated); await f.Db.SaveChangesAsync();
        var pdfDirectory = Path.Combine(f.Directory, "resumes"); System.IO.Directory.CreateDirectory(pdfDirectory);
        var pdfPath = Path.Combine(pdfDirectory, generated.StorageKey);
        await File.WriteAllTextAsync(pdfPath, "%PDF-1.4\n% synthetic fixture\n%%EOF");
        (await f.Client.DeleteAsync($"/api/vacancies/{f.Vacancy.Id}")).EnsureSuccessStatusCode();
        (await f.Client.DeleteAsync($"/api/vacancies/{f.Vacancy.Id}")).EnsureSuccessStatusCode();
        Assert.Empty((await f.Client.GetFromJsonAsync<Vacancy[]>("/api/vacancies"))!);
        Assert.True(Assert.Single((await f.Client.GetFromJsonAsync<Vacancy[]>("/api/vacancies?includeArchived=true"))!).IsArchived);
        Assert.DoesNotContain(f.Vacancy.Title, await f.Client.GetStringAsync("/api/export/vacancies.csv"));
        Assert.Equal(HttpStatusCode.Conflict, (await f.Client.PostAsJsonAsync($"/api/vacancies/{f.Vacancy.Id}/evaluate", new { profileId = f.Profile.Id, reevaluate = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await f.Client.PostAsJsonAsync("/api/applications", new { candidateProfileId = f.Profile.Id, vacancyId = f.Vacancy.Id, resumeVersionId = f.Version.Id })).StatusCode);
        f.Db.ChangeTracker.Clear();
        Assert.Equal(application.Id, (await f.Db.Applications.SingleAsync()).Id);
        Assert.Single(await f.Db.Set<VacancyEvaluation>().ToListAsync());
        Assert.Equal(2, await f.Db.ResumeVersions.CountAsync());
        Assert.True(File.Exists(pdfPath));
        Assert.Single(await f.Db.Audit.Where(x => x.EntityId == f.Vacancy.Id && x.Action == "Archived").ToListAsync());
        (await f.Client.PostAsJsonAsync($"/api/vacancies/{f.Vacancy.Id}/restore", new { })).EnsureSuccessStatusCode();
        Assert.False(Assert.Single((await f.Client.GetFromJsonAsync<Vacancy[]>("/api/vacancies"))!).IsArchived);
    }

    [Fact]
    public async Task RunningWorkflowProtectsItsPlatformAndVacanciesFromChanges()
    {
        await using var f = await Fixture.CreateAsync();
        f.Db.Add(new WorkflowDefinition { CandidateProfileId = f.Profile.Id, JobPlatformId = f.Platform.Id,
            ResumeVersionId = f.Version.Id, LeaseUntil = DateTime.UtcNow.AddMinutes(10) });
        await f.Db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await f.Client.DeleteAsync($"/api/vacancies/{f.Vacancy.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await f.Client.PutAsJsonAsync($"/api/platforms/{f.Platform.Id}",
            new { name = "Changed while running", url = "https://example.invalid", adapter = "browser" })).StatusCode);
        f.Db.ChangeTracker.Clear();
        Assert.False((await f.Db.Vacancies.SingleAsync()).IsArchived);
        Assert.Equal("Synthetic platform", (await f.Db.Platforms.SingleAsync()).Name);
    }

    [Fact]
    public async Task PrepareEndpointQueuesOneVacancyWithoutChangingAutomaticSubmissionSettings()
    {
        await using var f=await Fixture.CreateAsync();
        var provider=new ModelProvider{Enabled=true};var browser=new BrowserProfile();
        var agent=new AgentProfile{CandidateProfileId=f.Profile.Id,ModelProviderId=provider.Id,Enabled=true,TaskType="BrowserAutomation"};
        var evaluator=new AgentProfile{CandidateProfileId=f.Profile.Id,ModelProviderId=provider.Id,Enabled=true,TaskType="Evaluation"};
        var workflow=new WorkflowDefinition{Name="Single vacancy workflow",CandidateProfileId=f.Profile.Id,JobPlatformId=f.Platform.Id,ResumeVersionId=f.Version.Id,Enabled=true,
            ExecutionMode="browser",BrowserProfileId=browser.Id,BrowserAgentId=agent.Id,EvaluationAgentId=evaluator.Id,AutoSubmit=true,CheckMail=false};
        var ordinaryTask=new ScheduledTask{CandidateProfileId=f.Profile.Id,WorkflowDefinitionId=workflow.Id,Kind="Workflow"};
        f.Db.AddRange(provider,browser,agent,evaluator,workflow,ordinaryTask);await f.Db.SaveChangesAsync();
        var response=await f.Client.PostAsJsonAsync($"/api/vacancies/{f.Vacancy.Id}/prepare",new{workflowDefinitionId=workflow.Id});
        Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest,(await f.Client.PostAsJsonAsync($"/api/vacancies/{f.Vacancy.Id}/prepare",new{workflowDefinitionId=workflow.Id})).StatusCode);
        f.Db.ChangeTracker.Clear();var queued=await f.Db.Tasks.SingleAsync(x=>x.Kind=="PrepareApplication");
        Assert.True(queued.RunRequested);Assert.False(queued.Enabled);Assert.Equal(f.Vacancy.Id,queued.VacancyId);Assert.Equal(0,queued.MaxRetries);
        Assert.Equal(2,await f.Db.Tasks.CountAsync());Assert.True((await f.Db.Set<WorkflowDefinition>().SingleAsync()).AutoSubmit);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "jobflow-management-" + Guid.NewGuid().ToString("N"));
        private readonly string? previous = Environment.GetEnvironmentVariable("JOBFLOW_DATA_DIR");
        private WebApplicationFactory<Program> factory = null!;
        private IServiceScope scope = null!;
        public HttpClient Client { get; private set; } = null!;
        public JobFlowDb Db { get; private set; } = null!;
        public CandidateProfile Profile { get; private set; } = null!;
        public JobPlatform Platform { get; } = new() { Name = "Synthetic platform", Url = "https://example.invalid", Adapter = "browser" };
        public Vacancy Vacancy { get; private set; } = null!;
        public ResumeVersion Version { get; private set; } = null!;

        public static async Task<Fixture> CreateAsync()
        {
            var f = new Fixture();
            Environment.SetEnvironmentVariable("JOBFLOW_DATA_DIR", f.Directory);
            f.factory = new WebApplicationFactory<Program>();
            f.Client = f.factory.CreateClient();
            f.Client.DefaultRequestHeaders.Add("X-JobFlow-Client", "local-ui");
            f.scope = f.factory.Services.CreateScope(); f.Db = f.scope.ServiceProvider.GetRequiredService<JobFlowDb>();
            var user = new User(); f.Profile = new CandidateProfile { UserId = user.Id, Name = "Synthetic candidate", Skills = "C#" };
            var resume = new Resume { CandidateProfileId = f.Profile.Id };
            f.Version = new ResumeVersion { ResumeId = resume.Id, Version = 1 };
            f.Vacancy = new Vacancy { JobPlatformId = f.Platform.Id, ExternalId = "one", Title = "Synthetic C# developer", Description = "C#" };
            f.Db.AddRange(user, f.Profile, resume, f.Version, f.Platform, f.Vacancy); await f.Db.SaveChangesAsync();
            return f;
        }

        public async ValueTask DisposeAsync()
        {
            scope.Dispose(); Client.Dispose(); await factory.DisposeAsync();
            Environment.SetEnvironmentVariable("JOBFLOW_DATA_DIR", previous);
            SqliteConnection.ClearAllPools();
            if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, true);
        }
    }
}
