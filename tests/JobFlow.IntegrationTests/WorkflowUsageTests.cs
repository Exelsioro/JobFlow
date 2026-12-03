using JobFlow.Infrastructure;

namespace JobFlow.IntegrationTests;

public class WorkflowUsageTests
{
    [Fact]
    public void ReadsOnlyMeteredCliTurnEventsAndDoesNotCountCachedInputTwice()
    {
        var usage = WorkflowUsage.ReadCliEvents("""
            {"type":"thread.started"}
            {"type":"item.completed","usage":{"input_tokens":9999,"output_tokens":9999}}
            {"type":"turn.completed","usage":{"input_tokens":1000,"cached_input_tokens":700,"output_tokens":90}}
            {"type":"turn.failed","usage":{"input_tokens":60,"output_tokens":5}}
            {"type":"turn.failed"}
            {"type":
            """);
        Assert.NotNull(usage);
        Assert.Equal(1060, usage.InputTokens);
        Assert.Equal(700, usage.CachedInputTokens);
        Assert.Equal(95, usage.OutputTokens);
        Assert.Null(WorkflowUsage.ReadCliEvents("""{"type":"turn.failed"}"""));
    }
}
