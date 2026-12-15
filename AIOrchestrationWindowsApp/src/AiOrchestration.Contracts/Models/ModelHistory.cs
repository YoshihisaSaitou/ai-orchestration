using System.Text.Json.Serialization;
using AiOrchestration.Contracts.Runs;

namespace AiOrchestration.Contracts.Models;

public sealed record ModelUsageReportV1(string WorkerId, string RunId, string Role, LoadedModelV1 Model);
public sealed record UsedModelV1(string Role, string FileName, string? Repository, string? Revision, string? AgentName = null);
public sealed record RunModelHistoryV1(string RunId, DateTimeOffset CreatedAt, string State, bool Verified,
    IReadOnlyList<UsedModelV1> Models, string[]? SkippedRoles = null,
    [property: JsonPropertyName("failure"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RunFailureV1? Failure = null);
