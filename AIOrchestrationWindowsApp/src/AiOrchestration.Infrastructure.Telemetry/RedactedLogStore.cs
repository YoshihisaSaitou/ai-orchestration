using System.Text.Json;
using System.Text.RegularExpressions;
using AiOrchestration.Contracts.Operations;
using AiOrchestration.Contracts.Security;

namespace AiOrchestration.Infrastructure.Telemetry;

public sealed record RedactedLogWrite(
    DateTimeOffset Timestamp,
    string Level,
    string Component,
    string EventId,
    string Message,
    string? CorrelationId = null,
    string? RunId = null,
    string? TaskId = null,
    string? ToolCallId = null,
    string? RoutingDecisionId = null,
    string? PolicyVersion = null,
    string? ErrorCode = null,
    long? DurationMs = null);

public interface IRedactedLogStore
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task<ApplicationLogRecordV1> AppendAsync(
        RedactedLogWrite entry,
        CancellationToken cancellationToken = default);

    ApplicationLogPageV1 Query(ApplicationLogQueryV1 query);
}

public sealed partial class RedactedLogStore : IRedactedLogStore, IDisposable
{
    public const int DefaultCapacity = 10_000;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly IReadOnlyDictionary<string, int> LevelRanks =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["trace"] = 0,
            ["debug"] = 1,
            ["information"] = 2,
            ["warning"] = 3,
            ["error"] = 4,
            ["critical"] = 5,
        };

    private readonly object _gate = new();
    private readonly SemaphoreSlim _appendGate = new(1, 1);
    private readonly List<ApplicationLogRecordV1> _records = [];
    private readonly string? _logDirectoryPath;
    private readonly int _capacity;
    private long _nextSequence;
    private bool _initialized;

    public RedactedLogStore(string? logDirectoryPath = null, int capacity = DefaultCapacity)
    {
        if (capacity is < 1 or > 100_000)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }

        _logDirectoryPath = string.IsNullOrWhiteSpace(logDirectoryPath)
            ? null
            : Path.GetFullPath(logDirectoryPath);
        _capacity = capacity;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
        {
            return;
        }

        await _appendGate.WaitAsync(cancellationToken);
        try
        {
            if (_initialized)
            {
                return;
            }

            if (_logDirectoryPath is not null)
            {
                CurrentUserFileAccess.EnsureProtectedDirectory(_logDirectoryPath);
                var restored = new SortedDictionary<long, ApplicationLogRecordV1>();
                foreach (var path in Directory.EnumerateFiles(_logDirectoryPath, "host-*.jsonl")
                             .OrderBy(path => path, StringComparer.Ordinal))
                {
                    CurrentUserFileAccess.DemandProtectedFileForCurrentUser(path);
                    await using var stream = new FileStream(
                        path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite,
                        4096,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                    using var reader = new StreamReader(stream);
                    while (await reader.ReadLineAsync(cancellationToken) is { } line)
                    {
                        try
                        {
                            var record = JsonSerializer.Deserialize<ApplicationLogRecordV1>(line, JsonOptions);
                            if (record is not null
                                && record.Sequence > 0
                                && LevelRanks.ContainsKey(record.Level))
                            {
                                restored[record.Sequence] = CreateRecord(
                                    new RedactedLogWrite(
                                        record.Timestamp,
                                        record.Level,
                                        record.Component,
                                        record.EventId,
                                        record.Message,
                                        record.CorrelationId,
                                        record.RunId,
                                        record.TaskId,
                                        record.ToolCallId,
                                        record.RoutingDecisionId,
                                        record.PolicyVersion,
                                        record.ErrorCode,
                                        record.DurationMs),
                                    record.Sequence);
                                if (restored.Count > _capacity)
                                {
                                    restored.Remove(restored.First().Key);
                                }
                            }
                        }
                        catch (JsonException)
                        {
                            // A malformed historical line is excluded instead of being exposed as an unredacted record.
                        }
                    }
                }

                foreach (var record in restored.Values)
                {
                    _records.Add(record);
                    _nextSequence = Math.Max(_nextSequence, record.Sequence);
                }
            }

            _initialized = true;
        }
        finally
        {
            _appendGate.Release();
        }
    }

    public async Task<ApplicationLogRecordV1> AppendAsync(
        RedactedLogWrite entry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await InitializeAsync(cancellationToken);
        await _appendGate.WaitAsync(cancellationToken);
        try
        {
            var record = CreateRecord(entry, checked(_nextSequence + 1));
            if (_logDirectoryPath is not null)
            {
                var path = Path.Combine(
                    _logDirectoryPath,
                    $"host-{record.Timestamp.UtcDateTime:yyyyMMdd}.jsonl");
                await File.AppendAllTextAsync(
                    path,
                    JsonSerializer.Serialize(record, JsonOptions) + Environment.NewLine,
                    cancellationToken);
                CurrentUserFileAccess.ProtectFile(path);
            }

            lock (_gate)
            {
                _nextSequence = record.Sequence;
                _records.Add(record);
                if (_records.Count > _capacity)
                {
                    _records.RemoveRange(0, _records.Count - _capacity);
                }
            }

            return record;
        }
        finally
        {
            _appendGate.Release();
        }
    }

    public ApplicationLogPageV1 Query(ApplicationLogQueryV1 query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!LevelRanks.TryGetValue(query.Level, out var minimumRank))
        {
            throw new ArgumentException("The log level is invalid.", nameof(query));
        }

        if (query.AfterSequence < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(query));
        }

        if (query.Limit is < 1 or > 200)
        {
            throw new ArgumentOutOfRangeException(nameof(query));
        }

        ApplicationLogRecordV1[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _records];
        }

        var matches = snapshot
            .Where(record => record.Sequence > query.AfterSequence)
            .Where(record => LevelRanks[record.Level] >= minimumRank)
            .Where(record => query.Since is null || record.Timestamp >= query.Since.Value)
            .Where(record => query.CorrelationId is null
                || string.Equals(record.CorrelationId, query.CorrelationId, StringComparison.Ordinal))
            .Where(record => query.Component is null
                || string.Equals(record.Component, query.Component, StringComparison.OrdinalIgnoreCase))
            .OrderBy(record => record.Sequence)
            .Take(query.Limit + 1)
            .ToArray();
        var hasMore = matches.Length > query.Limit;
        var items = matches.Take(query.Limit).ToArray();
        return new ApplicationLogPageV1(
            items,
            items.Length == 0 ? query.AfterSequence : items[^1].Sequence,
            hasMore);
    }

    public void Dispose() => _appendGate.Dispose();

    private static ApplicationLogRecordV1 CreateRecord(RedactedLogWrite entry, long sequence)
    {
        var level = entry.Level.Trim().ToLowerInvariant();
        if (!LevelRanks.ContainsKey(level))
        {
            throw new ArgumentException("The log level is invalid.", nameof(entry));
        }

        return new ApplicationLogRecordV1(
            sequence,
            entry.Timestamp.ToUniversalTime(),
            level,
            RedactAndBound(entry.Component, 100, required: true)!,
            RedactAndBound(entry.EventId, 150, required: true)!,
            RedactAndBound(entry.CorrelationId, 100),
            RedactAndBound(entry.RunId, 100),
            RedactAndBound(entry.TaskId, 100),
            RedactAndBound(entry.ToolCallId, 100),
            RedactAndBound(entry.RoutingDecisionId, 100),
            RedactAndBound(entry.PolicyVersion, 100),
            RedactAndBound(entry.Message, 1024, required: true)!,
            RedactAndBound(entry.ErrorCode, 150),
            entry.DurationMs is >= 0 ? entry.DurationMs : null);
    }

    private static string? RedactAndBound(string? value, int maximumLength, bool required = false)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return required ? "unknown" : null;
        }

        var redacted = BearerPattern().Replace(value, "$1 [redacted]");
        redacted = SensitiveAssignmentPattern().Replace(redacted, "$1=[redacted]");
        redacted = CredentialUrlPattern().Replace(redacted, "$1[redacted]@");
        redacted = SensitiveQueryPattern().Replace(redacted, "$1[redacted]");
        redacted = HuggingFaceTokenPattern().Replace(redacted, "[redacted]");
        redacted = ControlCharacterPattern().Replace(redacted, " ").Trim();
        return redacted.Length <= maximumLength ? redacted : redacted[..maximumLength];
    }

    [GeneratedRegex(@"(?i)\b(bearer)\s+[^\s,;]+", RegexOptions.CultureInvariant)]
    private static partial Regex BearerPattern();

    [GeneratedRegex(
        """(?i)\b(password|token|api[_-]?key|secret|credential|system[_ -]?prompt|reasoning|image[_ -]?bytes|exif)\b\s*[:=]\s*(?:"[^"]*"|'[^']*'|[^\s,;]+)""",
        RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveAssignmentPattern();

    [GeneratedRegex(@"(?i)\b(https?://)[^/\s:@]+:[^@\s/]+@", RegexOptions.CultureInvariant)]
    private static partial Regex CredentialUrlPattern();

    [GeneratedRegex(
        @"(?i)([?&](?:access[_-]?token|token|api[_-]?key|secret|password|signature|x-amz-signature)=)[^&#\s]+",
        RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveQueryPattern();

    [GeneratedRegex(@"(?i)\bhf_[a-z0-9]{10,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex HuggingFaceTokenPattern();

    [GeneratedRegex(@"[\u0000-\u001f\u007f]", RegexOptions.CultureInvariant)]
    private static partial Regex ControlCharacterPattern();
}
