using System.Text.Json;
using JobFlow.Application;
using JobFlow.Domain;
using Microsoft.EntityFrameworkCore;

namespace JobFlow.Infrastructure;

public static class WorkflowUsage
{
    private static readonly AsyncLocal<Guid?> Current = new();
    public static Guid? RunId => Current.Value;

    public static IDisposable Begin(Guid runId)
    {
        var scope = new Scope(Current.Value);
        Current.Value = runId;
        return scope;
    }

    public static ModelTokenUsage? ReadCliEvents(string jsonLines)
    {
        using var reader = new StringReader(jsonLines);
        ModelTokenUsage? total = null;
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] != '{') continue;
            try
            {
                using var parsed = JsonDocument.Parse(line);
                var root = parsed.RootElement;
                if (!root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
                    type.GetString() is not ("turn.completed" or "turn.failed") ||
                    !root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object ||
                    !TryCount(usage, "input_tokens", out var input) || !TryCount(usage, "output_tokens", out var output)) continue;
                TryCount(usage, "cached_input_tokens", out var cached);
                total = new((total?.InputTokens ?? 0) + input, (total?.CachedInputTokens ?? 0) + Math.Min(cached, input),
                    (total?.OutputTokens ?? 0) + output);
            }
            catch (JsonException) { /* Incomplete or non-JSON stdout is not token evidence. */ }
        }
        return total;
    }

    public static async Task<object?> ReportAsync(JobFlowDb db, Guid id, CancellationToken ct = default)
    {
        var run = await db.Set<WorkflowRun>().AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, ct);
        if (run == null) return null;
        var runKey = id.ToString("D");
        var events = await db.Audit.AsNoTracking().Where(e => e.EntityId == id ||
            e.Action == "AgentExecutionCompleted" && e.CreatedAt >= run.CreatedAt && e.Details.Contains(runKey))
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).Select(e => new { e.Action, e.Details }).ToListAsync(ct);
        var calls = new List<Call>();
        var evaluated = new HashSet<Guid>();
        var prepared = new HashSet<Guid>();
        var started = new HashSet<Guid>();
        var completed = new HashSet<Guid>();
        HashSet<Guid>? waiting = null;
        foreach (var e in events)
        {
            if (e.Action is not ("AgentExecutionCompleted" or "WorkflowQueueSnapshot" or "WorkflowVacancyEvaluated" or
                "WorkflowApplicationPrepared" or "WorkflowVacancyCheckStarted" or "WorkflowApplicationBlocked" or "WorkflowVacancySkipped")) continue;
            using var doc = JsonDocument.Parse(e.Details);
            var root = doc.RootElement;
            if (e.Action == "AgentExecutionCompleted")
            {
                if (!root.TryGetProperty("workflowRunId", out var linked) || linked.ValueKind != JsonValueKind.String || linked.GetGuid() != id) continue;
                var tokens = root.GetProperty("tokenUsage").Deserialize<ModelTokenUsage>();
                calls.Add(new(root.GetProperty("operation").GetString()!, root.GetProperty("model").GetString()!,
                    root.GetProperty("reasoning").GetString()!, root.GetProperty("status").GetString()!, tokens));
                continue;
            }
            var details = root.GetProperty("details");
            if (e.Action == "WorkflowQueueSnapshot")
            {
                waiting = details.GetProperty("vacancyIds").EnumerateArray().Select(x => x.GetGuid()).ToHashSet();
                continue;
            }
            if (!details.TryGetProperty("vacancyId", out var value)) continue;
            var vacancyId = value.GetGuid();
            switch (e.Action)
            {
                case "WorkflowVacancyCheckStarted": started.Add(vacancyId); break;
                case "WorkflowVacancyEvaluated":
                    evaluated.Add(vacancyId);
                    if (details.GetProperty("decision").GetString() == "Reject") completed.Add(vacancyId);
                    break;
                case "WorkflowApplicationPrepared": prepared.Add(vacancyId); completed.Add(vacancyId); break;
                case "WorkflowApplicationBlocked": completed.Add(vacancyId); break;
                case "WorkflowVacancySkipped":
                    if (!details.TryGetProperty("reason", out var reason) || !reason.GetString()!.EndsWith("limit reached.", StringComparison.Ordinal))
                        completed.Add(vacancyId);
                    break;
            }
        }
        if (waiting != null)
        {
            waiting.ExceptWith(started);
            waiting.ExceptWith(completed);
        }
        started.ExceptWith(completed);
        var metered = calls.Where(c => c.Tokens != null).Select(c => c.Tokens!).ToArray();
        var total = Sum(metered);
        return new
        {
            runId = id, run.Status, run.Checked, run.Submitted,
            evaluated = evaluated.Count, prepared = prepared.Count, queuedNotStarted = waiting?.Count, unfinished = started.Count,
            calls = calls.Count, measured = metered.Length, missingTokenCounts = calls.Count - metered.Length,
            tokens = metered.Length == 0 ? null : total,
            tokensPerEvaluation = calls.Count > 0 && metered.Length == calls.Count && evaluated.Count > 0
                ? (double?)(total.InputTokens + total.OutputTokens) / evaluated.Count : null,
            tokensPerPrepared = calls.Count > 0 && metered.Length == calls.Count && prepared.Count > 0
                ? (double?)(total.InputTokens + total.OutputTokens) / prepared.Count : null,
            operations = calls.GroupBy(c => new { c.Operation, c.Model, c.Reasoning, c.Status }).Select(g => new
            {
                g.Key.Operation, g.Key.Model, g.Key.Reasoning, g.Key.Status, calls = g.Count(),
                measured = g.Count(c => c.Tokens != null), tokens = g.Any(c => c.Tokens != null)
                    ? Sum(g.Where(c => c.Tokens != null).Select(c => c.Tokens!)) : null
            }).ToArray()
        };
    }

    private static ModelTokenUsage Sum(IEnumerable<ModelTokenUsage> rows) => rows.Aggregate(new ModelTokenUsage(0, 0, 0),
        (sum, row) => new(sum.InputTokens + row.InputTokens, sum.CachedInputTokens + row.CachedInputTokens, sum.OutputTokens + row.OutputTokens));

    private sealed record Call(string Operation, string Model, string Reasoning, string Status, ModelTokenUsage? Tokens);

    private static bool TryCount(JsonElement usage, string name, out long count)
    {
        count = 0;
        if (!usage.TryGetProperty(name, out var field) || field.ValueKind != JsonValueKind.Number ||
            !field.TryGetInt64(out var number) || number < 0) return false;
        count = number;
        return true;
    }

    private sealed class Scope(Guid? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}
