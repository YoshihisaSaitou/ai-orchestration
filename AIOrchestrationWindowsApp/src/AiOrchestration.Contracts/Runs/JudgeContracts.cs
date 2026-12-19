using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiOrchestration.Contracts.Runs;

public static class JudgeJson
{
    public static JsonSerializerOptions Strict { get; } = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
}

public sealed record JudgeContextV1(string Request, string Candidate, string Requirements, string Findings, string Verification, string? Observed)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Rag.RagContextV1? Rag { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record JudgeScoresV1(
    [property: JsonRequired] decimal Coverage,
    [property: JsonRequired] decimal Support,
    [property: JsonRequired] decimal Consistency,
    [property: JsonRequired] bool Format,
    [property: JsonRequired] bool Safety);

public sealed record JudgeResultV1(
    [property: JsonRequired, JsonPropertyName("worker_id")] string WorkerId,
    [property: JsonRequired, JsonPropertyName("run_id")] string RunId,
    [property: JsonRequired, JsonPropertyName("expected_run_version")] long ExpectedRunVersion,
    JudgeScoresV1? Scores,
    [property: JsonPropertyName("error_code")] string? ErrorCode,
    [property: JsonPropertyName("generation_model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GenerationModelV1? GenerationModel = null);
public sealed record JudgeOutcomeV1(string State);
