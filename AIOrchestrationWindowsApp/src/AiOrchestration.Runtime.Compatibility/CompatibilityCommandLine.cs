using System.Globalization;

namespace AiOrchestration.Runtime.Compatibility;

internal sealed record CompatibilityOptions(
    Uri Endpoint,
    string ModelId,
    TimeSpan Timeout,
    string? ApiKeyFilePath);

internal sealed record CompatibilityParseResult(
    CompatibilityOptions? Options,
    string? Error,
    bool ShowHelp = false)
{
    public bool IsSuccess => Options is not null;
}

internal static class CompatibilityCommandLine
{
    public const string Usage = """
        Usage:
          runtime-compatibility --endpoint <loopback-v1-uri> --model <model-id> [--api-key-file <protected-file>] [--timeout-seconds <1..300>]

        This command only probes and generates through an already-running local Runtime.
        It never installs, downloads, starts, or configures a Runtime or model.
        """;

    public static CompatibilityParseResult Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length == 1 && args[0] is "--help" or "-h")
        {
            return new CompatibilityParseResult(null, null, ShowHelp: true);
        }

        string? endpointValue = null;
        string? modelId = null;
        string? apiKeyFilePath = null;
        var timeoutSeconds = 60;
        for (var index = 0; index < args.Length; index++)
        {
            string? value;
            switch (args[index])
            {
                case "--endpoint":
                    if (!TryReadValue(args, ref index, out endpointValue))
                    {
                        return Error("--endpoint requires a value.");
                    }

                    break;
                case "--model":
                    if (!TryReadValue(args, ref index, out modelId))
                    {
                        return Error("--model requires a value.");
                    }

                    break;
                case "--timeout-seconds":
                    if (!TryReadValue(args, ref index, out value)
                        || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out timeoutSeconds)
                        || timeoutSeconds is < 1 or > 300)
                    {
                        return Error("--timeout-seconds must be an integer from 1 through 300.");
                    }

                    break;
                case "--api-key-file":
                    if (!TryReadValue(args, ref index, out apiKeyFilePath))
                    {
                        return Error("--api-key-file requires a value.");
                    }

                    break;
                default:
                    return Error($"Unknown argument: {args[index]}");
            }
        }

        if (string.IsNullOrWhiteSpace(endpointValue))
        {
            return Error("--endpoint is required.");
        }

        var trimmedEndpoint = endpointValue.Trim();
        if (trimmedEndpoint.Length > 2048
            || !Uri.TryCreate(trimmedEndpoint, UriKind.Absolute, out var endpoint))
        {
            return Error("--endpoint must be an absolute URI no longer than 2048 characters.");
        }

        if (string.IsNullOrWhiteSpace(modelId))
        {
            return Error("--model is required.");
        }

        var trimmedModelId = modelId.Trim();
        if (trimmedModelId.Length > 200 || trimmedModelId.Any(char.IsControl))
        {
            return Error("--model must be no longer than 200 characters and contain no control characters.");
        }

        string? normalizedApiKeyFilePath = null;
        if (apiKeyFilePath is not null)
        {
            var trimmedPath = apiKeyFilePath.Trim();
            if (trimmedPath.Length > 32767
                || trimmedPath.Any(char.IsControl)
                || !Path.IsPathFullyQualified(trimmedPath))
            {
                return Error("--api-key-file must be an absolute protected file path.");
            }

            normalizedApiKeyFilePath = Path.GetFullPath(trimmedPath);
        }

        return new CompatibilityParseResult(
            new CompatibilityOptions(
                endpoint,
                trimmedModelId,
                TimeSpan.FromSeconds(timeoutSeconds),
                normalizedApiKeyFilePath),
            null);
    }

    private static CompatibilityParseResult Error(string message) => new(null, message);

    private static bool TryReadValue(string[] args, ref int index, out string? value)
    {
        value = null;
        if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            return false;
        }

        value = args[++index];
        return !string.IsNullOrWhiteSpace(value);
    }
}
