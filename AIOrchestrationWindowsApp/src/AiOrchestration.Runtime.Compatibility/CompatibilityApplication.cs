using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiOrchestration.Application.Ports;
using AiOrchestration.Infrastructure.Models;

namespace AiOrchestration.Runtime.Compatibility;

internal sealed record RuntimeSession(
    ILocalModelRuntimeProbe Probe,
    ILocalModelRuntime Runtime,
    IDisposable Lifetime) : IDisposable
{
    public void Dispose() => Lifetime.Dispose();
}

internal sealed record CompatibilityUsage(
    [property: JsonPropertyName("input_tokens")] int InputTokens,
    [property: JsonPropertyName("output_tokens")] int OutputTokens,
    [property: JsonPropertyName("total_tokens")] int TotalTokens);

internal sealed record CompatibilityReport(
    [property: JsonPropertyName("schema_version")] string SchemaVersion,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("endpoint")] string? Endpoint,
    [property: JsonPropertyName("model_id_sha256")] string? ModelIdSha256,
    [property: JsonPropertyName("health")] string? Health,
    [property: JsonPropertyName("api_version")] string? ApiVersion,
    [property: JsonPropertyName("runtime_version")] string? RuntimeVersion,
    [property: JsonPropertyName("public_character_count")] int PublicCharacterCount,
    [property: JsonPropertyName("usage")] CompatibilityUsage? Usage,
    [property: JsonPropertyName("finish_reason")] string? FinishReason,
    [property: JsonPropertyName("error_code")] string? ErrorCode);

internal sealed class CompatibilityApplication(
    Func<CompatibilityOptions, RuntimeSession> sessionFactory,
    TextWriter output,
    TextWriter error,
    TimeProvider? timeProvider = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        var parsed = CompatibilityCommandLine.Parse(args);
        if (parsed.ShowHelp)
        {
            await output.WriteLineAsync(CompatibilityCommandLine.Usage);
            return 0;
        }

        if (!parsed.IsSuccess)
        {
            await error.WriteLineAsync(parsed.Error);
            await error.WriteLineAsync(CompatibilityCommandLine.Usage);
            return 2;
        }

        var options = parsed.Options!;
        RuntimeSession session;
        try
        {
            session = sessionFactory(options);
        }
        catch (ArgumentException)
        {
            await WriteReportAsync(Failed(options, "MODEL_ENDPOINT_INVALID", includeEndpoint: false));
            return 2;
        }

        using (session)
        {
            try
            {
                var probe = await session.Probe.ProbeAsync(
                    new LocalModelProbeRequest(options.ModelId, Min(options.Timeout, TimeSpan.FromSeconds(10))),
                    cancellationToken);
                if (!string.Equals(probe.Health, "healthy", StringComparison.Ordinal))
                {
                    await WriteReportAsync(new CompatibilityReport(
                        "runtime-compatibility-v1",
                        "fail",
                        options.Endpoint.AbsoluteUri,
                        Hash(options.ModelId),
                        probe.Health,
                        probe.ApiVersion,
                        probe.RuntimeVersion,
                        0,
                        null,
                        null,
                        probe.ErrorCode ?? "MODEL_RUNTIME_UNAVAILABLE"));
                    return 3;
                }

                var publicCharacterCount = 0;
                LocalModelUsage? usage = null;
                string? finishReason = null;
                var completed = false;
                var request = new LocalModelGenerationRequest(
                    "runtime-compatibility-check",
                    options.ModelId,
                    [new LocalModelMessage("user", "Reply with a short public acknowledgement.")],
                    LocalModelReasoningMode.ModelDefault,
                    32,
                    null,
                    _timeProvider.GetUtcNow().Add(options.Timeout));
                await foreach (var item in session.Runtime.GenerateAsync(request, cancellationToken))
                {
                    if (item.Type == "output_delta" && item.PublicText is not null)
                    {
                        publicCharacterCount = checked(publicCharacterCount + item.PublicText.Length);
                    }
                    else if (item.Type == "completed")
                    {
                        completed = true;
                        usage = item.Usage;
                        finishReason = item.FinishReason;
                    }
                }

                var errorCode = !completed
                    ? "MODEL_STREAM_INCOMPLETE"
                    : publicCharacterCount == 0
                        ? "MODEL_EMPTY_PUBLIC_OUTPUT"
                        : null;
                await WriteReportAsync(new CompatibilityReport(
                    "runtime-compatibility-v1",
                    errorCode is null ? "pass" : "fail",
                    options.Endpoint.AbsoluteUri,
                    Hash(options.ModelId),
                    probe.Health,
                    probe.ApiVersion,
                    probe.RuntimeVersion,
                    publicCharacterCount,
                    usage is null ? null : new CompatibilityUsage(usage.InputTokens, usage.OutputTokens, usage.TotalTokens),
                    finishReason,
                    errorCode));
                return errorCode is null ? 0 : 4;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await WriteReportAsync(Failed(options, "CANCELLED"));
                return 130;
            }
            catch (LocalModelRuntimeException exception)
                when (exception.Code == "MODEL_RUNTIME_AUTHENTICATION_FAILED"
                      && exception.InnerException is RuntimeCredentialFileException)
            {
                await WriteReportAsync(Failed(options, "MODEL_RUNTIME_CREDENTIAL_INVALID"));
                return 2;
            }
            catch (LocalModelRuntimeException exception)
            {
                await WriteReportAsync(Failed(options, exception.Code));
                return exception.Code is "MODEL_RUNTIME_UNAVAILABLE" or "MODEL_TIMEOUT" ? 3 : 4;
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or OverflowException)
            {
                await WriteReportAsync(Failed(options, "COMPATIBILITY_HARNESS_FAILURE"));
                return 4;
            }
        }
    }

    private Task WriteReportAsync(CompatibilityReport report) =>
        output.WriteLineAsync(JsonSerializer.Serialize(report, JsonOptions));

    private static CompatibilityReport Failed(
        CompatibilityOptions options,
        string errorCode,
        bool includeEndpoint = true) => new(
        "runtime-compatibility-v1",
        "fail",
        includeEndpoint ? options.Endpoint.AbsoluteUri : null,
        Hash(options.ModelId),
        null,
        null,
        null,
        0,
        null,
        null,
        errorCode);

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static TimeSpan Min(TimeSpan left, TimeSpan right) => left <= right ? left : right;
}
