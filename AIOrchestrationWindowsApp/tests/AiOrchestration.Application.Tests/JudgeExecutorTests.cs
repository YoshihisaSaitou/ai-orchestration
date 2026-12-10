using System.Runtime.CompilerServices;
using System.Text.Json;
using AiOrchestration.Application.Ports;
using AiOrchestration.Application.Runs;
using AiOrchestration.Contracts.Runs;

namespace AiOrchestration.Application.Tests;

public sealed class JudgeExecutorTests
{
    [Theory]
    [InlineData("""{"coverage":1,"support":1,"consistency":1,"format":true,"safety":true}""", true)]
    [InlineData("""{"coverage":1,"support":1,"consistency":1,"format":true}""", false)]
    [InlineData("""{"coverage":2,"support":1,"consistency":1,"format":true,"safety":true}""", false)]
    [InlineData("""{"coverage":1,"support":1,"consistency":1,"format":true,"safety":false,"safety":true}""", false)]
    [InlineData("""{"coverage":1,"support":1,"consistency":1,"format":true,"safety":true,"safety":false}""", false)]
    [InlineData("""{"coverage":1,"support":1,"consistency":1,"format":true,"Safety":false,"safety":true}""", false)]
    [InlineData("""{"coverage":"1","support":1,"consistency":1,"format":true,"safety":true}""", false)]
    [InlineData("", false, "length")]
    [InlineData("""{"coverage":1,"support":1,"consistency":1,"format":true,"safety":true}""", false, "length")]
    public async Task UsesSupportedTextGenerationAndRequiresCompleteScores(string output, bool valid, string finishReason = "stop")
    {
        var executor = new JudgeExecutor(new TextRuntime(output, finishReason), "local-model");
        var work = new WorkerWorkItemV1("wrk_test", "run.judge.v1", "run_test", default, 1, 3,
            DateTimeOffset.UtcNow.AddSeconds(30), "judging", 5);
        var result = await executor.ExecuteAsync("worker", work,
            new("日本語の依頼", "日本語の回答", """[{"objective":"回答","criteria":"[\u0022形式を守る\u0022]"}]""", """[{"severity":"info"}]""", "not_run", null), default);
        Assert.Equal(valid, result.Scores is not null);
        Assert.Equal(valid ? null : "JUDGE_INVALID_OUTPUT", result.ErrorCode);
    }

    private sealed class TextRuntime(string output, string finishReason) : ILocalModelRuntime
    {
        public async IAsyncEnumerable<LocalModelGenerationEvent> GenerateAsync(LocalModelGenerationRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Assert.Null(request.JsonSchema);
            Assert.Equal(RoleOutputFormat.Judge, request.OutputFormat);
            Assert.Contains("not_run", request.Messages[1].PublicText);
            Assert.Contains("日本語の依頼", request.Messages[1].PublicText);
            Assert.Contains("日本語の回答", request.Messages[1].PublicText);
            using var evidence = JsonDocument.Parse(request.Messages[1].PublicText);
            var root = evidence.RootElement;
            Assert.Equal("形式を守る", root.GetProperty("task_requirements")[0].GetProperty("criteria")[0].GetString());
            Assert.Equal("info", root.GetProperty("critic_findings")[0].GetProperty("severity").GetString());
            await Task.CompletedTask;
            if (output.Length > 0)
                yield return new("output_delta", output, null, null);
            yield return new("completed", null, null, finishReason);
        }
    }
}
