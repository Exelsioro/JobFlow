using System.Text;
using System.Text.RegularExpressions;
using JobFlow.Domain;
using Microsoft.EntityFrameworkCore;

namespace JobFlow.Infrastructure;

public static class ProfileAnswers
{
    // Preserve language and technology names (C, C#, C++, .NET); ignore typography and case.
    public static string Key(string value) => Regex.Replace(value.Normalize(NormalizationForm.FormKC)
        .ToLowerInvariant().Replace('ё', 'е'), @"[^\p{L}\p{N}+#.]+", " ").Trim().TrimEnd('.').TrimEnd();

    private static readonly Regex PersonalDeclaration = new(
        @"\b(consent|agree|accept\s+the\s+terms|certif(y|ication)|attest\w*|declar(e|ation)|acknowledge\w*|sign(ature)?|confirm.{0,100}\b(accurate|accuracy|truthful|correct)|соглас(ие|ия|ен|на|ны|иться)|соглаша\w*|заверя\w*|удостоверя\w*|подпис\w*|достоверност\w*|подтвержда\w*.{0,100}\b(верн\w*|точност\w*|правильност\w*|корректност\w*)|обработк\w*\s+персональн\w*|privacy\s+policy|terms\s+of\s+(use|service))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex LegalOrMarketingChoice = new(
        @"privacy (?:policy|notice)|terms\s*(?:and|&)\s*conditions|marketing|newsletter|политик\w* конфиденциальности|услови\w* использования|рассылк\w*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    public static bool IsPersonalDeclaration(string text) => PersonalDeclaration.IsMatch(text) || LegalOrMarketingChoice.IsMatch(text);

    public static void SetFact(ProfileAnswer row, string question, string answer)
    {
        question = question?.Trim() ?? "";
        answer = answer?.Trim() ?? "";
        if (question.Length is 0 or > 500 || answer.Length is 0 or > 3000 ||
            !question.Any(char.IsLetterOrDigit) || !answer.Any(char.IsLetterOrDigit))
            throw new ArgumentException("Введите вопрос (до 500 символов) и подтверждённый ответ (до 3000).");
        if (PersonalDeclaration.IsMatch(question) || PersonalDeclaration.IsMatch(answer))
            throw new ArgumentException("Согласия, подписи и личные заверения нельзя сохранять как повторно используемые ответы.");
        row.Question = question;
        row.QuestionKey = Key(question);
        row.Answer = answer;
    }

    public static async Task<CandidateProfile> ForWorkflowAsync(JobFlowDb db, Guid profileId, CancellationToken ct = default)
    {
        var profile = await db.Profiles.AsNoTracking().SingleAsync(x => x.Id == profileId, ct);
        await AddConfirmedFactsAsync(db, profile, ct);
        return profile;
    }

    // The caller owns a detached workflow copy; never write the bank back into the saved dossier.
    public static async Task<HashSet<string>> AddConfirmedFactsAsync(JobFlowDb db, CandidateProfile profile, CancellationToken ct)
    {
        var answers = await db.Set<ProfileAnswer>().AsNoTracking().Where(x => x.CandidateProfileId == profile.Id)
            .OrderBy(x => x.QuestionKey).Select(x => new { x.Question, x.QuestionKey, x.Answer }).ToArrayAsync(ct);
        if (answers.Length != 0)
            profile.Dossier += "\n\nConfirmed candidate answers / Подтверждённые ответы кандидата:\n" +
                string.Join("\n", answers.Select(x => $"{x.Question} — {x.Answer}"));
        return answers.Select(x => x.QuestionKey).ToHashSet(StringComparer.Ordinal);
    }
}
