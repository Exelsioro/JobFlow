using System.Text.Json;
using JobFlow.Application;
using JobFlow.Domain;
using JobFlow.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

internal static class ResumeDraftComparison
{
    public static async Task RunAsync(string[] args)
    {
        if (args.Length is < 2 or > 6 || !args.Skip(1).All(x => Guid.TryParse(x, out _)))
            throw new ArgumentException("Usage: --compare-resume-drafts <JobFlow data directory> <application UUID> [up to four more UUIDs]");
        var ids = args.Skip(1).Select(Guid.Parse).Distinct().ToArray();
        var sourceRoot = Path.GetFullPath(args[0]);
        var sourceDb = Path.Combine(sourceRoot, "jobflow.db");
        if (!File.Exists(sourceDb)) throw new FileNotFoundException("Source JobFlow database was not found.");
        var scratch = Directory.CreateTempSubdirectory("jobflow-resume-comparison-").FullName;
        var previousRoot = Environment.GetEnvironmentVariable("JOBFLOW_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("JOBFLOW_DATA_DIR", scratch);
            var targetDb = Path.Combine(scratch, "jobflow.db");
            await using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourceDb, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            await using (var target = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = targetDb, Pooling = false }.ToString()))
            {
                await source.OpenAsync();
                await target.OpenAsync();
                source.BackupDatabase(target);
            }
            var options = new DbContextOptionsBuilder<JobFlowDb>().UseSqlite(
                new SqliteConnectionStringBuilder { DataSource = targetDb, Pooling = false }.ToString()).Options;
            var catalog = new CodexModelCatalog(new CodexAppServerModelSource());
            if (!(await catalog.GetAsync(false, default)).Models.Any(m => m.Id == "gpt-6.2-sol" &&
                    m.SupportedReasoningEfforts.Contains("low") && m.SupportedReasoningEfforts.Contains("medium")))
                throw new InvalidOperationException("CLI does not offer both Sol reasoning levels.");
            for (var index = 0; index < ids.Length; index++)
            {
                string[] arms = index % 2 == 0 ? ["medium", "low"] : ["low", "medium"];
                foreach (var arm in arms)
                    await RunArmAsync(options, sourceRoot, catalog, ids[index], arm);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("JOBFLOW_DATA_DIR", previousRoot);
            try { Directory.Delete(scratch, true); } catch (IOException) { }
        }
    }

    private static async Task RunArmAsync(DbContextOptions<JobFlowDb> options, string sourceRoot, ICliModelCatalog catalog, Guid id, string reasoning)
    {
        await using var db = new JobFlowDb(options);
        var application = await db.Applications.SingleAsync(a => a.Id == id);
        var workflow = await db.Set<WorkflowDefinition>().AsNoTracking().SingleAsync(w => w.Id == application.WorkflowDefinitionId);
        var candidate = await db.Profiles.AsNoTracking().SingleAsync(p => p.Id == application.CandidateProfileId);
        var vacancy = await db.Vacancies.AsNoTracking().SingleAsync(v => v.Id == application.VacancyId);
        var uploads = await (from version in db.ResumeVersions.AsNoTracking()
            join resume in db.Resumes on version.ResumeId equals resume.Id
            where version.Origin == "Uploaded" && resume.CandidateProfileId == candidate.Id
            select version).ToListAsync();
        foreach (var upload in uploads)
        {
            var path = ResumeAgentService.PathFor(upload);
            var original = Path.GetFullPath(Path.Combine(sourceRoot, "resumes", upload.StorageKey));
            if (!original.StartsWith(Path.Combine(sourceRoot, "resumes") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Resume path is outside the input directory.");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!File.Exists(path)) File.Copy(original, path);
        }
        application.ResumeVersionId = workflow.ResumeVersionId;
        workflow.ResumeMode = "tailor";
        var sample = new WorkflowRun { WorkflowDefinitionId = workflow.Id, CandidateProfileId = candidate.Id, PreparationOnly = true };
        db.Add(sample);
        await db.SaveChangesAsync();
        using var usage = WorkflowUsage.Begin(sample.Id);
        var accepted = false;
        int? claimCount = null;
        string? reviewReason = null;
        try
        {
            await new ResumeAgentService(db, new AgentExecutor(db, new CodexCliProvider(), catalog))
                .CompareDraftAsync(workflow, candidate, vacancy, application, reasoning, default);
            accepted = true;
            var adaptation = await db.ResumeVersions.AsNoTracking().Where(v => v.Id == application.ResumeVersionId)
                .Select(v => v.AdaptationJson).SingleAsync();
            using var draft = JsonDocument.Parse(adaptation);
            claimCount = draft.RootElement.GetProperty("sections").EnumerateArray().Sum(s => s.GetProperty("claims").GetArrayLength());
        }
        catch (HumanReviewRequiredException ex) { reviewReason = ex.Message; }
        Console.WriteLine(JsonSerializer.Serialize(new { applicationId = id, reasoning, accepted, claimCount, reviewReason,
            usage = await WorkflowUsage.ReportAsync(db, sample.Id) }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }
}
