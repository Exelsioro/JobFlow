using JobFlow.Domain;
using JobFlow.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace JobFlow.Api;

public static class ProfileAnswerEndpoints
{
    public static void MapProfileAnswerEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/profile-answers");
        group.MapGet("", async (Guid? profileId, JobFlowDb db, CancellationToken ct) =>
            await db.Set<ProfileAnswer>().AsNoTracking().Where(x => profileId == null || x.CandidateProfileId == profileId)
                .OrderBy(x => x.QuestionKey).ToListAsync(ct));
        group.MapPost("", async (ProfileAnswer input, JobFlowDb db, CancellationToken ct) =>
        {
            if (!await db.Profiles.AnyAsync(x => x.Id == input.CandidateProfileId, ct))
                throw new ArgumentException("Выберите существующий профиль кандидата.");
            var row = new ProfileAnswer { CandidateProfileId = input.CandidateProfileId };
            ProfileAnswers.SetFact(row, input.Question, input.Answer);
            if (await db.Set<ProfileAnswer>().AnyAsync(x => x.CandidateProfileId == row.CandidateProfileId && x.QuestionKey == row.QuestionKey, ct))
                return Results.Conflict(new { error = "Такой вопрос уже есть в этом профиле. Отредактируйте существующий ответ." });
            db.Add(row);
            await db.SaveChangesAsync(ct);
            return Results.Ok(row);
        });
        group.MapPut("/{id:guid}", async (Guid id, ProfileAnswer input, JobFlowDb db, CancellationToken ct) =>
        {
            var row = await db.Set<ProfileAnswer>().SingleOrDefaultAsync(x => x.Id == id && x.CandidateProfileId == input.CandidateProfileId, ct);
            if (row == null) return Results.NotFound();
            if (row.Revision != input.Revision) return Results.Conflict(new { error = "Ответ изменился. Обновите страницу." });
            ProfileAnswers.SetFact(row, input.Question, input.Answer);
            row.Revision++;
            await db.SaveChangesAsync(ct);
            return Results.Ok(row);
        });
        group.MapDelete("/{id:guid}", async (Guid id, Guid profileId, int revision, JobFlowDb db, CancellationToken ct) =>
        {
            var removed = await db.Set<ProfileAnswer>().Where(x => x.Id == id && x.CandidateProfileId == profileId && x.Revision == revision).ExecuteDeleteAsync(ct);
            return removed == 1 ? Results.NoContent() : Results.Conflict(new { error = "Ответ изменился или уже удалён. Обновите страницу." });
        });
    }
}
