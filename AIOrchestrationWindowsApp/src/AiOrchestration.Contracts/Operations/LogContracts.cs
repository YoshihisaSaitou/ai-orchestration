namespace AiOrchestration.Contracts.Operations;

public sealed record ApplicationLogQueryV1(
    string Level = "information",
    DateTimeOffset? Since = null,
    string? CorrelationId = null,
    string? Component = null,
    long AfterSequence = 0,
    int Limit = 100);

public sealed record ApplicationLogRecordV1(
    long Sequence,
    DateTimeOffset Timestamp,
    string Level,
    string Component,
    string EventId,
    string? CorrelationId,
    string? RunId,
    string? TaskId,
    string? ToolCallId,
    string? RoutingDecisionId,
    string? PolicyVersion,
    string Message,
    string? ErrorCode,
    long? DurationMs);

public sealed record ApplicationLogPageV1(
    IReadOnlyList<ApplicationLogRecordV1> Items,
    long NextSequence,
    bool HasMore);
