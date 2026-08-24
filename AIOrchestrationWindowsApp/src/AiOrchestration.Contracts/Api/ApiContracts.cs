using System.Text.Json.Serialization;

namespace AiOrchestration.Contracts.Api;

public sealed record LocalHostEndpointV1(
    [property: JsonPropertyName("base_url")] string BaseUrl,
    [property: JsonPropertyName("process_id")] int ProcessId,
    [property: JsonPropertyName("started_at")] DateTimeOffset StartedAt,
    [property: JsonPropertyName("token_ref")] string TokenRef,
    [property: JsonPropertyName("api_version")] string ApiVersion);

public sealed record ApiErrorResponseV1(ApiErrorV1 Error);

public sealed record ApiErrorV1(
    string Code,
    string Message,
    bool Retryable,
    string CorrelationId,
    IReadOnlyDictionary<string, object?> Details);
