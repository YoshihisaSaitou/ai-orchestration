using System.Security.Cryptography;
using System.Text;
using AiOrchestration.Infrastructure.Persistence;

namespace AiOrchestration.Host;

public sealed class LocalHostOptions
{
    public const string CurrentApiVersion = "v1";

    public LocalHostOptions(
        string connectionString,
        string sessionToken,
        int port = 0,
        string? endpointFilePath = null,
        TimeSpan? sseHeartbeatInterval = null,
        TimeSpan? ssePollInterval = null,
        string? logDirectoryPath = null,
        TimeSpan? outboxPollInterval = null,
        string? modelDirectory = null)
    {
        ModelDirectory = modelDirectory ?? Infrastructure.Models.InstalledModelLibrary.DefaultRoot;
        ConnectionString = connectionString;
        SessionToken = sessionToken;
        Port = port;
        EndpointFilePath = endpointFilePath ?? CreateDefaultEndpointFilePath();
        SseHeartbeatInterval = sseHeartbeatInterval ?? TimeSpan.FromSeconds(15);
        SsePollInterval = ssePollInterval ?? TimeSpan.FromMilliseconds(250);
        OutboxPollInterval = outboxPollInterval ?? TimeSpan.FromMilliseconds(250);
        LogDirectoryPath = string.IsNullOrWhiteSpace(logDirectoryPath)
            ? null
            : Path.GetFullPath(logDirectoryPath);
    }

    public string ModelDirectory { get; }

    public string ConnectionString { get; }

    public string SessionToken { get; }

    public int Port { get; }

    public string EndpointFilePath { get; }

    public TimeSpan SseHeartbeatInterval { get; }

    public TimeSpan SsePollInterval { get; }

    public TimeSpan OutboxPollInterval { get; }

    public string? LogDirectoryPath { get; }

    public static LocalHostOptions CreateProduction() => new(
        SqliteSchema.CreateDefaultConnectionString(),
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        logDirectoryPath: CreateDefaultLogDirectoryPath());

    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ConnectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(SessionToken);
        if (Encoding.UTF8.GetByteCount(SessionToken) < 32)
        {
            throw new ArgumentException("The Local Host session token must contain at least 256 bits.", nameof(SessionToken));
        }

        if (Port is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(Port));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(EndpointFilePath);
        if (!Path.IsPathFullyQualified(EndpointFilePath))
        {
            throw new ArgumentException("The endpoint file path must be fully qualified.", nameof(EndpointFilePath));
        }

        if (SseHeartbeatInterval < TimeSpan.FromMilliseconds(10)
            || SseHeartbeatInterval > TimeSpan.FromSeconds(30))
        {
            throw new ArgumentOutOfRangeException(nameof(SseHeartbeatInterval));
        }

        if (SsePollInterval < TimeSpan.FromMilliseconds(10)
            || SsePollInterval > TimeSpan.FromSeconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(SsePollInterval));
        }

        if (OutboxPollInterval < TimeSpan.FromMilliseconds(10)
            || OutboxPollInterval > TimeSpan.FromSeconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(OutboxPollInterval));
        }
    }

    public override string ToString() =>
        $"LocalHostOptions {{ ConnectionString = [redacted], SessionToken = [redacted], Port = {Port}, EndpointFilePath = {EndpointFilePath} }}";

    private static string CreateDefaultEndpointFilePath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AiOrchestration",
        "config",
        "endpoint.json");

    private static string CreateDefaultLogDirectoryPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AiOrchestration",
        "logs");
}
