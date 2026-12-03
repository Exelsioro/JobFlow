using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JobFlow.Application;
using JobFlow.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using UglyToad.PdfPig;

namespace JobFlow.Infrastructure;

public sealed class ResumeAgentService(JobFlowDb db, IAgentExecutor agents)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public const string SelectionSchema = """{"type":"object","properties":{"resumeVersionId":{"type":"string"},"reason":{"type":"string"}},"required":["resumeVersionId","reason"],"additionalProperties":false}""";
    private const string LegacyAdaptSchema = """{"type":"object","properties":{"title":{"type":"string"},"sections":{"type":"array","items":{"type":"object","properties":{"heading":{"type":"string"},"text":{"type":"string"},"evidence":{"type":"array","items":{"type":"string"}}},"required":["heading","text","evidence"],"additionalProperties":false}}},"required":["title","sections"],"additionalProperties":false}""";
    public const string AdaptSchema = """
        {
          "type":"object",
          "properties":{
            "title":{"type":"string"},
            "sections":{"type":"array","items":{
              "type":"object",
              "properties":{
                "heading":{"type":"string"},
                "claims":{"type":"array","items":{
                  "type":"object",
                  "properties":{
                    "text":{"type":"string"},
                    "source":{"type":"string","enum":["dossier","sourceResume"]},
                    "quote":{"type":"string"}
                  },
                  "required":["text","source","quote"],
                  "additionalProperties":false
                }}
              },
              "required":["heading","claims"],
              "additionalProperties":false
            }}
          },
          "required":["title","sections"],
          "additionalProperties":false
        }
        """;
    public const string VerifySchema = """{"type":"object","properties":{"supported":{"type":"boolean"},"issues":{"type":"array","items":{"type":"string"}}},"required":["supported","issues"],"additionalProperties":false}""";
    public const string TrimSchema = """
        {"type":"object","properties":{
          "omit":{"type":"array","items":{"type":"string"}},
          "useProfileName":{"type":"boolean"},
          "headings":{"type":"array","items":{"type":"object","properties":{"section":{"type":"integer"},"text":{"type":"string"}},"required":["section","text"],"additionalProperties":false}}
        },"required":["omit","useProfileName","headings"],"additionalProperties":false}
        """;
    public const string DossierSchema = """{"type":"object","properties":{"experience":{"type":"string"},"skills":{"type":"string"},"education":{"type":"string"},"languages":{"type":"string"},"facts":{"type":"array","items":{"type":"string"}}},"required":["experience","skills","education","languages","facts"],"additionalProperties":false}""";
    private const string PreserveMeaning = """
        Preserve product names, identifiers, acronyms and precise engineering terminology. Use a conventional equivalent only if it has the same meaning; otherwise keep the original technical term in the localized sentence. In particular, "smoke tests" may be "smoke-тесты" but does not imply "checks after deployment". Accept exact semantic equivalents and original technical terms, not just literal matches across languages.
        Preserve which employer, project, action or component each technology, qualifier or result belongs to. Do not infer timing or sequencing, even from neighboring activities. Do not move a language or tool from one task to another, or attach a compatibility constraint to a different component. Preserve negation and singular/plural when they affect the fact.
        """;

    public static string PathFor(ResumeVersion version) => Path.Combine(Storage.Root, "resumes", version.StorageKey);
    public static string Dossier(CandidateProfile profile) => string.Join("\n", new[] { profile.Name, profile.Email, profile.Experience, profile.Skills, profile.Education, profile.Languages, profile.Dossier });
    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static string Extract(string path)
    {
        using var pdf = PdfDocument.Open(path);
        if (pdf.NumberOfPages > 50) throw new InvalidOperationException("Resume exceeds 50 pages.");
        var text = string.Join("\n", pdf.GetPages().Select(p => string.Join(" ", p.GetWords().Select(w => w.Text))));
        if (text.Trim().Length < 20) throw new InvalidOperationException("PDF has no readable text. Supply a text PDF or fill the dossier manually; scanned PDFs require OCR.");
        if (text.Length > 80000) throw new InvalidOperationException("Resume text exceeds 80000 characters.");
        return text;
    }
    public async Task<string> TextAsync(ResumeVersion version, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(version.ExtractedText))
        {
            version.ExtractedText = Extract(PathFor(version));
            await db.SaveChangesAsync(ct);
        }
        return version.ExtractedText;
    }
    public async Task<DossierProposal> ProposeAsync(Guid candidateId, Guid versionId, Guid agentId, CancellationToken ct)
    {
        await RequireAgentAsync(agentId, candidateId, ct);
        var version = await OwnedVersionAsync(candidateId, versionId, ct);
        var text = await TextAsync(version, ct);
        var result = await agents.ExecuteAsync(new(agentId, JsonSerializer.Serialize(new { resumeText = text }, Json),
            "Extract a candidate dossier from this resume. Do not infer proficiency, dates or achievements. facts must be exact source quotes. Return empty fields for absent facts. This is a proposal requiring candidate confirmation.", DossierSchema), ct);
        using var doc = Parse(result.Output, DossierSchema);
        var facts = doc.RootElement.GetProperty("facts").EnumerateArray().Select(x => x.GetString()!).ToArray();
        if (facts.Length == 0 || facts.Any(x => string.IsNullOrWhiteSpace(x) || !text.Contains(x, StringComparison.Ordinal)))
            throw new InvalidOperationException("The dossier proposal cites unsupported source facts.");
        var proposal = new DossierProposal { CandidateProfileId = candidateId, ResumeVersionId = versionId, AgentExecutionId = result.ExecutionId,
            FactsJson = JsonSerializer.Serialize(facts), ProfileJson = doc.RootElement.GetRawText() };
        db.Add(proposal); await db.SaveChangesAsync(ct); return proposal;
    }
    public async Task ConfirmAsync(Guid proposalId, CancellationToken ct)
    {
        var proposal = await db.Set<DossierProposal>().SingleAsync(x => x.Id == proposalId, ct);
        if (proposal.ConfirmedAt != null) return;
        var profile = await db.Profiles.SingleAsync(x => x.Id == proposal.CandidateProfileId, ct);
        using var doc = JsonDocument.Parse(proposal.ProfileJson);
        var value = doc.RootElement;
        profile.Experience = value.GetProperty("experience").GetString()!;
        profile.Skills = value.GetProperty("skills").GetString()!;
        profile.Education = value.GetProperty("education").GetString()!;
        profile.Languages = value.GetProperty("languages").GetString()!;
        profile.Dossier = string.Join("\n", JsonSerializer.Deserialize<string[]>(proposal.FactsJson)!);
        proposal.ConfirmedAt = DateTime.UtcNow;
        db.Audit.Add(new AuditEvent { EntityId = profile.Id, EntityType = nameof(CandidateProfile), Action = "DossierConfirmed", Details = proposal.Id.ToString() });
        await db.SaveChangesAsync(ct);
    }
    public async Task PrepareAsync(WorkflowDefinition workflow, CandidateProfile candidate, Vacancy vacancy, JobApplication application, CancellationToken ct, string? previousReview = null)
        => await PrepareDraftAsync(workflow, candidate, vacancy, application, ct, previousReview, null);

    public Task CompareDraftAsync(WorkflowDefinition workflow, CandidateProfile candidate, Vacancy vacancy, JobApplication application,
        string reasoning, CancellationToken ct)
        => PrepareDraftAsync(workflow, candidate, vacancy, application, ct, null, reasoning);

    private async Task PrepareDraftAsync(WorkflowDefinition workflow, CandidateProfile candidate, Vacancy vacancy, JobApplication application,
        CancellationToken ct, string? previousReview, string? draftReasoning)
    {
        if (workflow.ResumeMode == "fixed") { application.ResumeVersionId = workflow.ResumeVersionId; return; }
        var agentId = workflow.ResumeAgentId ?? throw new InvalidOperationException("Select a resume agent.");
        var previousResume = await db.ResumeVersions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == application.ResumeVersionId, ct);
        await RequireAgentAsync(agentId, candidate.Id, ct);
        var versions = await (from version in db.ResumeVersions join resume in db.Resumes on version.ResumeId equals resume.Id
                              where resume.CandidateProfileId == candidate.Id && version.Origin == "Uploaded"
                              orderby version.CreatedAt descending select version).ToListAsync(ct);
        if (versions.Count is < 1 or > 30) throw new InvalidOperationException("Resume selection requires 1–30 uploaded versions.");
        var choices = new List<object>(); var sourceText = new Dictionary<Guid, string>();
        foreach (var v in versions) { var text = await TextAsync(v, ct); sourceText[v.Id] = text; choices.Add(new { resumeVersionId = v.Id, v.OriginalName, text }); }
        if (sourceText.Values.Sum(x => x.Length) > 180000) throw new InvalidOperationException("Resume selection exceeds the text budget. Reduce the number of source resume versions.");
        var id = versions[0].Id;
        var selectionReason = "Выбрана единственная загруженная версия. Вызов модели не потребовался.";
        if (versions.Count > 1)
        {
            var selected = await agents.ExecuteAsync(new(agentId, JsonSerializer.Serialize(new { dossier = Dossier(candidate), vacancy, resumes = choices, workflow.Instructions }, Json),
                "Select the most suitable uploaded resume for this vacancy using only supplied evidence. Return an exact resumeVersionId from the available choices and explain why. Never select an invented ID.", SelectionSchema), ct);
            using var selection = Parse(selected.Output, SelectionSchema);
            if (!Guid.TryParse(selection.RootElement.GetProperty("resumeVersionId").GetString(), out id) || !sourceText.ContainsKey(id))
                throw new InvalidOperationException("Resume agent selected a version outside this candidate's uploaded resumes.");
            selectionReason = selection.RootElement.GetProperty("reason").GetString()!;
        }
        var source = versions.Single(x => x.Id == id);
        application.ResumeVersionId = source.Id;
        db.Audit.Add(new AuditEvent { EntityType = nameof(JobApplication), EntityId = application.Id, Action = "ResumeSelected", Details = source.Id + ": " + selectionReason });
        if (workflow.ResumeMode == "select") { await db.SaveChangesAsync(ct); return; }
        var sources = new { dossier = Dossier(candidate), sourceResume = sourceText[id] };
        var normalizedDossier = EvidenceText.Normalize(sources.dossier);
        var normalizedResume = EvidenceText.Normalize(sources.sourceResume);
        AgentExecutionResult result = null!;
        JsonDocument? document = null;
        JsonElement? previousDraft = null;
        if (previousResume?.Origin == "AgentGenerated" && previousResume.AdaptationJson.Length > 0)
        {
            // Old drafts are context for edits, never evidence or a renderable document.
            try { using var saved = Parse(previousResume.AdaptationJson, AdaptSchema, LegacyAdaptSchema); previousDraft = saved.RootElement.Clone(); }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        }
        string[] issues = previousReview == null ? [] : [previousReview];
        var invalidEvidence = new HashSet<string>(StringComparer.Ordinal);
        var supported = false;
        try
        {
            const int maxAttempts = 3;
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                string[] omittedInvalidEvidence = [];
                if (attempt == maxAttempts)
                {
                    if (document == null) break;
                    JsonDocument? trimmed;
                    if (invalidEvidence.Count > 0)
                    {
                        omittedInvalidEvidence = invalidEvidence.ToArray();
                        trimmed = ApplyResumeEdits(document.RootElement, invalidEvidence,
                            document.RootElement.GetProperty("title").GetString());
                    }
                    else
                    {
                        result = await agents.ExecuteAsync(new(agentId, JsonSerializer.Serialize(new { draft = document.RootElement, issues, sources, profileName = candidate.Name }, Json),
                            """
                            Fix only disputed parts without regenerating the resume. In omit, list one-based section.claim IDs (e.g. 2.1) to remove unsupported claims. Set useProfileName to replace a disputed title with the exact profileName.
                            In headings, specify the one-based section and an exact, short label copied from the sources, or an empty text to remove an unsupported heading. Do not remove supported body claims for a title or heading issue.
                            Combine edits for separate issues. Return no edits if they cannot resolve the issues or would leave no meaningful resume.
                            """, TrimSchema), ct);
                        await CoverLetterService.RetainOutputAsync(db, result, ct);
                        using var plan = Parse(result.Output, TrimSchema);
                        trimmed = ApplyTrimPlan(document.RootElement, plan.RootElement, candidate.Name, sources.dossier, sources.sourceResume);
                    }
                    if (trimmed == null) break;
                    document.Dispose();
                    document = trimmed;
                }
                else
                {
                    result = await agents.ExecuteAsync(new(agentId, JsonSerializer.Serialize(new { sources, profileName = candidate.Name, vacancy, workflow.Instructions,
                    correctionIssues = issues, previousDraft = document?.RootElement ?? previousDraft }, Json),
                    """
                    Adapt the resume by selecting and reordering supplied facts, never adding new facts. Use only claims for the section body; do not return section-wide prose or evidence.
                    For each claim, FIRST select one contiguous quote from the named source (dossier or sourceResume) that supports the entire claim as a unit, including its context. THEN write one plain-text resume statement based on that quote. Keep the quote in its original language. Split independent facts into separate claims with separate quotes. Neither the vacancy nor previousDraft is evidence.
                    Use the language explicitly requested by the vacancy, otherwise the language of its actual description, for the title, headings and claims. Keep the candidate's name exactly as supplied in profileName. Copy employer names as written in the evidence; do not translate or transliterate proper names. Use factual-neutral labels or supported names in the title and headings, not extra claims. Do not include review notes or eligibility questions.
                    If correctionIssues are supplied, keep unaffected claims unchanged. For a quote not found in its source, select a fresh verbatim fragment from the supplied source; never retype it from memory or use the previous draft as evidence. If no fragment supports the full statement, narrow it to what the source supports or omit the claim.
                    """ + "\n" + PreserveMeaning + "\n" + ApplicationClarifications.EvidenceGuidance, AdaptSchema)
                        { DraftReasoningOverride = attempt == 1 ? draftReasoning : null }, ct);
                    await CoverLetterService.RetainOutputAsync(db, result, ct);
                    document?.Dispose(); document = null;
                    try { document = Parse(result.Output, AdaptSchema); }
                    catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                    { issues = ["Ответ адаптации не соответствует структуре резюме."]; }
                }
                if (document != null)
                {
                    var draftSections = document.RootElement.GetProperty("sections").EnumerateArray().ToArray();
                    var evidenceIssues = new List<string>();
                    invalidEvidence.Clear();
                    if (draftSections.Length is < 1 or > 20 || document.RootElement.GetRawText().Length > 80000) evidenceIssues.Add("Нужно 1–20 разделов и не более 80000 символов.");
                    for (var sectionIndex = 0; sectionIndex < draftSections.Length; sectionIndex++)
                    {
                        var section = draftSections[sectionIndex];
                        var heading = section.GetProperty("heading").GetString();
                        var claims = section.GetProperty("claims").EnumerateArray().ToArray();
                        if (claims.Length == 0) evidenceIssues.Add($"Раздел «{heading}»: нет утверждений с источниками.");
                        for (var index = 0; index < claims.Length; index++)
                        {
                            var claim = claims[index];
                            var sourceName = claim.GetProperty("source").GetString();
                            var sourceTextForClaim = sourceName == "dossier" ? normalizedDossier : normalizedResume;
                            var quote = EvidenceText.Normalize(claim.GetProperty("quote").GetString()!);
                            var problem = string.IsNullOrWhiteSpace(claim.GetProperty("text").GetString()) ? "пустой текст" :
                                quote.Length == 0 ? "пустая цитата" :
                                !sourceTextForClaim.Contains(quote, StringComparison.Ordinal) ? "цитата не найдена в указанном источнике" : null;
                            if (problem == null) continue;
                            var claimId = $"{sectionIndex + 1}.{index + 1}";
                            invalidEvidence.Add(claimId);
                            evidenceIssues.Add($"Раздел «{heading}», утверждение {claimId}: {problem} ({sourceName}).");
                        }
                    }
                    issues = evidenceIssues.ToArray();
                    if (issues.Length == 0)
                    {
                        var check = await agents.ExecuteAsync(new(agentId, JsonSerializer.Serialize(new { sources, adapted = document.RootElement, previousReview }, Json),
                            """
                            Verify every claim against its own quote and that quote's context in the named source. An exact quote is not enough: it must support the full meaning, employer, task and scope of the claim. Do not use evidence belonging to a different claim to make up for a missing link. Also check candidate assertions in the title and headings against the sources.
                            When previousReview is provided, recheck whether the disputed wording or attribution in this resume was actually corrected. A previously accepted draft is not proof. Ignore concerns about other materials and issues no longer present. Review notes are not candidate evidence.
                            Do not block a faithful translation, harmless paraphrase, or original technical term. Return supported=false only for concrete unsupported factual assertions. Each issue must identify the affected wording, what changed compared to its source, and the smallest safe correction. No general review reminders or style edits.
                            """ + "\n" + PreserveMeaning + "\n" + ApplicationClarifications.EvidenceGuidance, VerifySchema), ct);
                        await CoverLetterService.RetainOutputAsync(db, check, ct);
                        using var verification = Parse(check.Output, VerifySchema);
                        issues = verification.RootElement.GetProperty("issues").EnumerateArray().Select(x => x.GetString()!).ToArray();
                        if (!verification.RootElement.GetProperty("supported").GetBoolean() && issues.Length == 0)
                            issues = ["Проверяющий не подтвердил фактические утверждения резюме."];
                    }
                }
                supported = issues.Length == 0;
                db.Audit.Add(new AuditEvent { EntityId = application.Id, EntityType = nameof(JobApplication), Action = "ResumeVerificationCompleted",
                    Details = JsonSerializer.Serialize(new { vacancyId = vacancy.Id, sourceResumeVersionId = source.Id,
                        adaptationExecutionId = result.ExecutionId, attempt, supported, issues, omittedInvalidEvidence }, Json) });
                await db.SaveChangesAsync(ct);
                if (supported) break;
            }
            if (!supported) throw new HumanReviewRequiredException("Нужно проверить факты в резюме после исправления: " + string.Join("; ", issues));
        }
        catch { document?.Dispose(); throw; }
        using var adapted = document!;
        var root = adapted.RootElement;
        var sections = root.GetProperty("sections").EnumerateArray().Select(section => (
            Heading: section.GetProperty("heading").GetString()!,
            Text: string.Join("\n", section.GetProperty("claims").EnumerateArray().Select(claim => claim.GetProperty("text").GetString())))).ToArray();
        var title = root.GetProperty("title").GetString()!;
        var textContent = title + "\n" + string.Join("\n\n", sections.Select(section => section.Heading + "\n" + section.Text));
        var bytes = await RenderAsync(title, sections, ct);
        var generated = new ResumeVersion { ResumeId = source.ResumeId, SourceResumeVersionId = source.Id, VacancyId = vacancy.Id, AgentExecutionId = result.ExecutionId,
            Origin = "AgentGenerated", OriginalName = "resume-" + vacancy.Id.ToString("N")[..8] + ".pdf", StorageKey = "generated/" + Guid.NewGuid().ToString("N") + ".pdf",
            Version = (await db.ResumeVersions.Where(x => x.ResumeId == source.ResumeId).MaxAsync(x => (int?)x.Version, ct) ?? 0) + 1,
            Sha256 = Convert.ToHexString(SHA256.HashData(bytes)), ExtractedText = textContent, AdaptationJson = root.GetRawText(),
            DossierHash = Hash(sources.dossier + "\nSource resume:\n" + sources.sourceResume) };
        var path = PathFor(generated); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, bytes, ct);
        try
        {
            db.Add(generated); application.ResumeVersionId = generated.Id;
            db.Audit.Add(new AuditEvent { EntityId = application.Id, EntityType = nameof(JobApplication), Action = "ResumePdfCreated",
                Details = JsonSerializer.Serialize(new { resumeVersionId = generated.Id, sourceResumeVersionId = source.Id, vacancyId = vacancy.Id, generated.Sha256, bytes = bytes.Length }, Json) });
            await db.SaveChangesAsync(ct);
        }
        catch { File.Delete(path); throw; }
    }
    private static JsonDocument? ApplyTrimPlan(JsonElement draft, JsonElement plan, string profileName, string dossier, string sourceResume)
    {
        var omit = plan.GetProperty("omit").EnumerateArray().Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal);
        var useProfileName = plan.GetProperty("useProfileName").GetBoolean();
        var headings = new Dictionary<int, string>();
        var sectionCount = draft.GetProperty("sections").GetArrayLength();
        foreach (var edit in plan.GetProperty("headings").EnumerateArray())
        {
            var label = edit.GetProperty("text").GetString()!.Trim();
            if (!edit.GetProperty("section").TryGetInt32(out var index) || index < 1 || index > sectionCount ||
                label.Length > 120 || label.Any(char.IsControl) || !headings.TryAdd(index, label)) return null;
            if (label.Length > 0 && !dossier.Contains(label, StringComparison.Ordinal) && !sourceResume.Contains(label, StringComparison.Ordinal)) return null;
        }
        if (omit.Count == 0 && headings.Count == 0 && !useProfileName) return null;
        return ApplyResumeEdits(draft, omit, useProfileName ? profileName : draft.GetProperty("title").GetString(), headings);
    }

    private static JsonDocument? ApplyResumeEdits(JsonElement draft, HashSet<string> omit, string? title, IReadOnlyDictionary<int, string>? headings = null)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var sections = draft.GetProperty("sections").EnumerateArray().Select((section, s) => new
        {
            heading = headings?.GetValueOrDefault(s + 1) ?? section.GetProperty("heading").GetString(),
            claims = section.GetProperty("claims").EnumerateArray().Where((_, c) => !omit.Remove($"{s + 1}.{c + 1}")).ToArray()
        }).Where(section => section.claims.Length > 0).ToArray();
        if (omit.Count != 0 || sections.Length == 0) return null;
        return JsonSerializer.SerializeToDocument(new { title, sections }, Json);
    }

    private async Task RequireAgentAsync(Guid id, Guid candidate, CancellationToken ct)
    {
        if (!await db.Agents.AnyAsync(x => x.Id == id && x.CandidateProfileId == candidate && x.Enabled, ct)) throw new InvalidOperationException("Select an enabled agent belonging to this candidate.");
    }
    private async Task<ResumeVersion> OwnedVersionAsync(Guid candidate, Guid id, CancellationToken ct) => await
        (from v in db.ResumeVersions join r in db.Resumes on v.ResumeId equals r.Id where v.Id == id && r.CandidateProfileId == candidate select v).SingleAsync(ct);
    private static JsonDocument Parse(string output, string schema, string? legacySchema = null)
    {
        var doc = JsonDocument.Parse(output);
        if (global::Json.Schema.JsonSchema.FromText(schema).Evaluate(doc.RootElement).IsValid ||
            legacySchema != null && global::Json.Schema.JsonSchema.FromText(legacySchema).Evaluate(doc.RootElement).IsValid) return doc;
        doc.Dispose();
        throw new InvalidOperationException("Resume agent output does not match the task schema.");
    }
    public static async Task<byte[]> RenderAsync(string title, IEnumerable<(string Heading, string Text)> sections, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var playwright = await Playwright.CreateAsync();
        static string E(string text) => WebUtility.HtmlEncode(text).Replace("\n", "<br>");
        var html = "<!doctype html><meta charset=utf-8><style>@page{size:A4;margin:18mm}body{font:11pt Arial,sans-serif;line-height:1.4;color:#111}h1{font-size:19pt}h2{font-size:13pt;break-after:avoid}p{margin:0 0 12pt;overflow-wrap:anywhere}</style><h1>" + E(title) + "</h1>" + string.Join("", sections.Select(s => "<section><h2>" + E(s.Heading) + "</h2><p>" + E(s.Text) + "</p></section>"));
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true, Timeout = 90000 }).WaitAsync(ct);
                var page = await browser.NewPageAsync().WaitAsync(TimeSpan.FromSeconds(90), ct);
                await page.RouteAsync("**/*", r => r.AbortAsync());
                await page.SetContentAsync(html, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 90000 }).WaitAsync(ct);
                var bytes = await page.PdfAsync(new() { Format = "A4", PreferCSSPageSize = true, Tagged = true }).WaitAsync(TimeSpan.FromSeconds(90), ct);
                ct.ThrowIfCancellationRequested(); return bytes;
            }
            catch (Exception ex) when (attempt == 0 && !ct.IsCancellationRequested && (ex is PlaywrightException or TimeoutException))
            {
                // Retry only offline rendering in a fresh browser; never repeat agent calls or submission.
            }
        }
    }
}
