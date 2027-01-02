using System.Text.Json;
using System.Text.Json.Serialization;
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

    Task<ApplicationLogPageV1> QueryAsync(ApplicationLogQueryV1 query, CancellationToken cancellationToken = default);
}

public sealed partial class RedactedLogStore : IRedactedLogStore, IDisposable
{
    public const int DefaultCapacity = 10_000;

    // Even fully escaped Host records fit within one block. Bound memory for corrupt lines.
    private const int BlockSize = 64 * 1024;

    [JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
    [JsonSerializable(typeof(ApplicationLogRecordV1))]
    private sealed partial class LogJsonContext : JsonSerializerContext;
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
    private volatile bool _initialized;
    private volatile bool _historyLoaded;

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

    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        LoadAsync(sequenceOnly: true, cancellationToken);

    private async Task LoadAsync(bool sequenceOnly, CancellationToken cancellationToken)
    {
        if (sequenceOnly ? _initialized : _historyLoaded)
        {
            return;
        }

        await _appendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (sequenceOnly ? _initialized : _historyLoaded)
            {
                return;
            }

            if (_logDirectoryPath is not null)
            {
                CurrentUserFileAccess.EnsureProtectedDirectory(_logDirectoryPath);
                var restored = new SortedDictionary<long, ApplicationLogRecordV1>();
                // Preserve writes made since startup, even if a daily file has since rotated.
                if (!sequenceOnly)
                {
                    foreach (var record in _records)
                    {
                        restored.Add(record.Sequence, record);
                    }
                }

                var buffer = new byte[BlockSize * 2];
                foreach (var path in Directory.EnumerateFiles(_logDirectoryPath, "host-*.jsonl")
                             .OrderByDescending(path => path, StringComparer.Ordinal))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    CurrentUserFileAccess.DemandProtectedFileForCurrentUser(path);
                    using var stream = new FileStream(
                        path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                        bufferSize: 1, FileOptions.Asynchronous | FileOptions.RandomAccess);
                    await RestoreTailAsync(stream, buffer, restored, sequenceOnly, cancellationToken).ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    _records.Clear();
                    _records.AddRange(restored.Values);
                    _nextSequence = _records.Count == 0 ? 0 : _records[^1].Sequence;
                }
            }

            _historyLoaded = !sequenceOnly || _logDirectoryPath is null || _records.Count == 0 || _capacity == 1;
            _initialized = true;
        }
        finally
        {
            _appendGate.Release();
        }
    }

    private async Task RestoreTailAsync(
        FileStream stream,
        byte[] buffer,
        SortedDictionary<long, ApplicationLogRecordV1> restored,
        bool sequenceOnly,
        CancellationToken cancellationToken)
    {
        // A clock rollback can put newer sequences in an older day. Probe each day's tail.
        var position = stream.Length;
        var carry = 0;
        var skipOversized = false;
        var readSize = sequenceOnly || restored.Count == _capacity ? 4096 : BlockSize;
        while (position > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = (int)Math.Min(position, readSize);
            position -= count;
            var start = BlockSize - count;
            stream.Position = position;
            await stream.ReadExactlyAsync(buffer.AsMemory(start, count), cancellationToken).ConfigureAwait(false);
            readSize = BlockSize;

            // Split on LF before decoding so UTF-8 code points may straddle blocks.
            var end = BlockSize + carry;
            for (var i = BlockSize - 1; i >= start; i--)
            {
                if (buffer[i] != (byte)'\n')
                {
                    continue;
                }

                if (!skipOversized && !RestoreLine(buffer.AsSpan(i + 1, end - i - 1), restored, sequenceOnly))
                {
                    return;
                }

                skipOversized = false;
                end = i;
            }

            carry = end - start;
            if (skipOversized || carry > BlockSize)
            {
                skipOversized = true;
                carry = 0;
            }
            else if (position == 0)
            {
                var offset = buffer.AsSpan(start, carry).StartsWith(System.Text.Encoding.UTF8.Preamble) ? 3 : 0;
                RestoreLine(buffer.AsSpan(start + offset, carry - offset), restored, sequenceOnly);
            }
            else
            {
                // Keep the partial line immediately after the next block.
                Buffer.BlockCopy(buffer, start, buffer, BlockSize, carry);
            }
        }
    }

    private bool RestoreLine(
        ReadOnlySpan<byte> line,
        SortedDictionary<long, ApplicationLogRecordV1> restored,
        bool sequenceOnly)
    {
        if (line.IsEmpty || line.Length > BlockSize)
        {
            return true;
        }

        ApplicationLogRecordV1? record;
        try
        {
            record = JsonSerializer.Deserialize(line, LogJsonContext.Default.ApplicationLogRecordV1);
        }
        catch (JsonException)
        {
            // Never expose malformed historical lines.
            return true;
        }

        if (record is null || record.Sequence <= 0 || record.Level is null || !LevelRanks.ContainsKey(record.Level))
        {
            return true;
        }

        // The sole writer appends increasing sequences within each file.
        var limit = sequenceOnly ? 1 : _capacity;
        if (restored.Count == limit && record.Sequence <= restored.First().Key)
        {
            return false;
        }

        if (!restored.ContainsKey(record.Sequence))
        {
            restored.Add(record.Sequence, CreateRecord(
                new RedactedLogWrite(
                    record.Timestamp, record.Level, record.Component, record.EventId, record.Message,
                    record.CorrelationId, record.RunId, record.TaskId, record.ToolCallId,
                    record.RoutingDecisionId, record.PolicyVersion, record.ErrorCode, record.DurationMs),
                record.Sequence));
            if (restored.Count > limit)
            {
                restored.Remove(restored.First().Key);
            }
        }

        // On startup the first valid line in each day is enough to allocate the next sequence.
        return !sequenceOnly;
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
                    JsonSerializer.Serialize(record, LogJsonContext.Default.ApplicationLogRecordV1) + Environment.NewLine,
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

    public ApplicationLogPageV1 Query(ApplicationLogQueryV1 query) =>
        QueryAsync(query).GetAwaiter().GetResult();

    public async Task<ApplicationLogPageV1> QueryAsync(
        ApplicationLogQueryV1 query, CancellationToken cancellationToken = default)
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

        if (_initialized && !_historyLoaded)
        {
            await LoadAsync(sequenceOnly: false, cancellationToken).ConfigureAwait(false);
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
