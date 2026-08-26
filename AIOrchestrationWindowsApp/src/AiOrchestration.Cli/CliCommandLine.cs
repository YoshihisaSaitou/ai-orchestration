using System.Globalization;

namespace AiOrchestration.Cli;

internal interface ICliCommandOptions
{
    bool Json { get; }

    bool NoColor { get; }
}

internal sealed record InteractiveChatOptions(string ProjectId, string? ChatId, string ReasoningMode, bool Json, bool NoColor)
    : ICliCommandOptions;

internal sealed record LogOptions(
    string Level,
    DateTimeOffset Since,
    string? CorrelationId,
    string? Component,
    int Limit,
    bool Follow,
    bool Json,
    bool NoColor) : ICliCommandOptions;

internal sealed record CliParseResult(ICliCommandOptions? Options, string? Error, bool ShowHelp = false)
{
    public bool IsSuccess => Options is not null;
}

internal static class CliCommandLine
{
    public const string Usage = """
        Usage:
          localai chat interactive --project <project-id> [--chat <chat-id>] [--reasoning model_default|enabled|disabled] [--json] [--no-color]
          localai logs [--level trace|debug|information|warning|error|critical] [--since <UTC-time|positive s|m|h|d>] [--correlation <id>] [--component <component>] [--limit <1..200>] [--follow] [--json] [--no-color]
        """;

    private static readonly HashSet<string> Levels =
        ["trace", "debug", "information", "warning", "error", "critical"];

    public static CliParseResult Parse(string[] args, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length == 1 && args[0] is "--help" or "-h")
        {
            return new CliParseResult(null, null, ShowHelp: true);
        }

        return args.Length > 0 && string.Equals(args[0], "logs", StringComparison.Ordinal)
            ? ParseLogs(args, now)
            : ParseInteractive(args);
    }

    private static CliParseResult ParseInteractive(string[] args)
    {
        if (args.Length < 2
            || !string.Equals(args[0], "chat", StringComparison.Ordinal)
            || !string.Equals(args[1], "interactive", StringComparison.Ordinal))
        {
            return new CliParseResult(null, "The command is not implemented.");
        }

        string? projectId = null;
        string? chatId = null;
        var reasoningMode = "model_default";
        var json = false;
        var noColor = false;
        for (var index = 2; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--project":
                    if (!TryReadValue(args, ref index, out projectId)) return new CliParseResult(null, "--project requires a value.");
                    break;
                case "--chat":
                    if (!TryReadValue(args, ref index, out chatId)) return new CliParseResult(null, "--chat requires a value.");
                    break;
                case "--reasoning":
                    if (!TryReadValue(args, ref index, out reasoningMode)) return new CliParseResult(null, "--reasoning requires a value.");
                    break;
                case "--json": json = true; break;
                case "--no-color": noColor = true; break;
                case "--image" or "--system-prompt-file":
                    return new CliParseResult(null, $"{args[index]} is specified but is not implemented in this bounded CLI slice.");
                default:
                    return new CliParseResult(null, $"Unknown argument: {args[index]}");
            }
        }

        if (string.IsNullOrWhiteSpace(projectId)) return new CliParseResult(null, "--project is required.");
        if (reasoningMode is not ("model_default" or "enabled" or "disabled"))
        {
            return new CliParseResult(null, "--reasoning must be model_default, enabled, or disabled.");
        }

        return new CliParseResult(
            new InteractiveChatOptions(projectId.Trim(), NullIfWhiteSpace(chatId), reasoningMode, json, noColor),
            null);
    }

    private static CliParseResult ParseLogs(string[] args, DateTimeOffset now)
    {
        var level = "information";
        DateTimeOffset? since = null;
        string? correlationId = null;
        string? component = null;
        var limit = 100;
        var follow = false;
        var json = false;
        var noColor = false;
        for (var index = 1; index < args.Length; index++)
        {
            string? value;
            switch (args[index])
            {
                case "--level":
                    if (!TryReadValue(args, ref index, out value)) return new CliParseResult(null, "--level requires a value.");
                    level = value!.Trim().ToLowerInvariant();
                    break;
                case "--since":
                    if (!TryReadValue(args, ref index, out value)) return new CliParseResult(null, "--since requires a value.");
                    if (!TryParseSince(value!, now, out var parsedSince))
                    {
                        return new CliParseResult(null, "--since must be a UTC ISO-8601 timestamp or a positive duration ending in s, m, h, or d.");
                    }

                    since = parsedSince;
                    break;
                case "--correlation":
                    if (!TryReadValue(args, ref index, out correlationId)) return new CliParseResult(null, "--correlation requires a value.");
                    break;
                case "--component":
                    if (!TryReadValue(args, ref index, out component)) return new CliParseResult(null, "--component requires a value.");
                    break;
                case "--limit":
                    if (!TryReadValue(args, ref index, out value)
                        || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out limit)
                        || limit is < 1 or > 200)
                    {
                        return new CliParseResult(null, "--limit must be an integer from 1 through 200.");
                    }

                    break;
                case "--follow": follow = true; break;
                case "--json": json = true; break;
                case "--no-color": noColor = true; break;
                default: return new CliParseResult(null, $"Unknown argument: {args[index]}");
            }
        }

        if (!Levels.Contains(level)) return new CliParseResult(null, "--level is invalid.");
        correlationId = NullIfWhiteSpace(correlationId);
        component = NullIfWhiteSpace(component);
        if (!IsSafeFilter(correlationId, allowPeriod: false))
        {
            return new CliParseResult(null, "--correlation contains unsupported characters.");
        }

        if (!IsSafeFilter(component, allowPeriod: true))
        {
            return new CliParseResult(null, "--component contains unsupported characters.");
        }

        return new CliParseResult(
            new LogOptions(level, (since ?? now.AddHours(-1)).ToUniversalTime(), correlationId, component, limit, follow, json, noColor),
            null);
    }

    private static bool TryParseSince(string value, DateTimeOffset now, out DateTimeOffset since)
    {
        var trimmed = value.Trim();
        if (trimmed.Length >= 2
            && long.TryParse(trimmed[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            && count > 0)
        {
            TimeSpan duration;
            try
            {
                duration = trimmed[^1] switch
                {
                    's' => TimeSpan.FromSeconds(count),
                    'm' => TimeSpan.FromMinutes(count),
                    'h' => TimeSpan.FromHours(count),
                    'd' => TimeSpan.FromDays(count),
                    _ => TimeSpan.Zero,
                };
            }
            catch (OverflowException)
            {
                duration = TimeSpan.Zero;
            }

            if (duration > TimeSpan.Zero)
            {
                try
                {
                    since = now.Subtract(duration).ToUniversalTime();
                    return true;
                }
                catch (ArgumentOutOfRangeException)
                {
                    // The requested relative window precedes the supported timestamp range.
                }
            }
        }

        return DateTimeOffset.TryParse(
            trimmed,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out since);
    }

    private static bool IsSafeFilter(string? value, bool allowPeriod) =>
        value is null
        || (value.Length <= 100
            && value.All(character => char.IsAsciiLetterOrDigit(character)
                || character is '-' or '_'
                || (allowPeriod && character == '.')));

    private static bool TryReadValue(string[] args, ref int index, out string? value)
    {
        value = null;
        if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal)) return false;
        value = args[++index];
        return !string.IsNullOrWhiteSpace(value);
    }

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
