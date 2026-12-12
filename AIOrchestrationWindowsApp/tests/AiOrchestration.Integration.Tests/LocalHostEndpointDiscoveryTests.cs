using System.Diagnostics;
using System.Text.Json;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Api;
using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Contracts.Security;
using AiOrchestration.Host;
using AiOrchestration.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;

namespace AiOrchestration.Integration.Tests;

public sealed class LocalHostEndpointDiscoveryTests
{
    private const string FirstToken = "first-test-session-token-with-at-least-256-bits";
    private const string SecondToken = "second-test-session-token-with-at-least-256-bits";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public void OnlyOneHostCanOwnTheWriterUntilItExits()
    {
        using var files = new TemporaryHostFiles();
        Directory.CreateDirectory(files.DirectoryPath);
        using (var first = LocalHostInstance.TryAcquire(files.DirectoryPath))
        {
            Assert.NotNull(first);
            using var duplicate = LocalHostInstance.TryAcquire(files.DirectoryPath);
            Assert.Null(duplicate);
        }
        using var restarted = LocalHostInstance.TryAcquire(files.DirectoryPath);
        Assert.NotNull(restarted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartupWaitsForPublicationThenReusesTheAuthenticatedHost(bool staleEndpoint)
    {
        using var files = new TemporaryHostFiles();
        using var http = new HttpClient();
        if (staleEndpoint)
        {
            CurrentUserFileAccess.EnsureProtectedDirectory(files.DirectoryPath);
            var stale = new LocalHostEndpointV1("http://127.0.0.1:1/api/v1/", int.MaxValue,
                DateTimeOffset.UtcNow, $"session-{Guid.NewGuid():N}.token", "v1");
            await File.WriteAllTextAsync(files.EndpointPath, JsonSerializer.Serialize(stale, JsonOptions));
            CurrentUserFileAccess.ProtectFile(files.EndpointPath);
        }

        var launchCount = 0;
        var launch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connecting = LocalHostStartup.ConnectAsync(http, () =>
        {
            Interlocked.Increment(ref launchCount);
            launch.TrySetResult();
        }, files.EndpointPath);
        await Task.WhenAny(launch.Task, connecting).WaitAsync(TimeSpan.FromSeconds(10));
        if (connecting.IsCompleted)
            await connecting;
        var options = files.CreateOptions("startup.db", FirstToken);
        await using var host = await StartHostAsync(options);
        await using var registration = await LocalHostEndpointPublisher.PublishAsync(host, options);
        var client = await connecting;
        await client.CreateProjectAsync(new CreateProjectRequestV1("Startup"), "startup-create");
        await LocalHostStartup.ConnectAsync(http, () => Interlocked.Increment(ref launchCount), files.EndpointPath);
        Assert.Equal(1, launchCount);
    }

    [Fact]
    public async Task StartupWaitCanBeCancelledAndInvalidMetadataDoesNotLaunch()
    {
        using var files = new TemporaryHostFiles();
        using var http = new HttpClient();
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LocalHostStartup.ConnectAsync(http, stop.Cancel, files.EndpointPath, stop.Token));

        CurrentUserFileAccess.EnsureProtectedDirectory(files.DirectoryPath);
        await File.WriteAllTextAsync(files.EndpointPath, "invalid");
        CurrentUserFileAccess.ProtectFile(files.EndpointPath);
        var exception = await Assert.ThrowsAsync<LocalHostDiscoveryException>(() =>
            LocalHostStartup.ConnectAsync(http, () => Assert.Fail("Unexpected Host launch"), files.EndpointPath));
        Assert.Equal("LOCAL_ENDPOINT_INVALID", exception.Code);

        var stale = new LocalHostEndpointV1("http://127.0.0.1:1/api/v1/", int.MaxValue,
            DateTimeOffset.UtcNow, "invalid-token-ref", "v1");
        await File.WriteAllTextAsync(files.EndpointPath, JsonSerializer.Serialize(stale, JsonOptions));
        exception = await Assert.ThrowsAsync<LocalHostDiscoveryException>(() =>
            LocalHostStartup.ConnectAsync(http, () => Assert.Fail("Unexpected Host launch"), files.EndpointPath));
        Assert.Equal("LOCAL_TOKEN_REFERENCE_INVALID", exception.Code);
    }

    [Fact]
    public async Task PublisherProtectsFilesAndDiscoveryCreatesAnAuthenticatedTypedClient()
    {
        using var files = new TemporaryHostFiles();
        var options = files.CreateOptions("first.db", FirstToken);
        await using var host = await StartHostAsync(options);
        await using var registration = await LocalHostEndpointPublisher.PublishAsync(host, options);

        var endpointJson = await File.ReadAllTextAsync(files.EndpointPath);
        var endpoint = JsonSerializer.Deserialize<LocalHostEndpointV1>(endpointJson, JsonOptions);
        Assert.NotNull(endpoint);
        Assert.DoesNotContain(FirstToken, endpointJson, StringComparison.Ordinal);
        Assert.Equal(Process.GetCurrentProcess().Id, endpoint.ProcessId);
        Assert.Equal("v1", endpoint.ApiVersion);
        Assert.StartsWith("http://127.0.0.1:", endpoint.BaseUrl, StringComparison.Ordinal);
        Assert.Equal("/api/v1/", new Uri(endpoint.BaseUrl).AbsolutePath);

        var tokenPath = Path.Combine(files.DirectoryPath, endpoint.TokenRef);
        Assert.True(CurrentUserFileAccess.IsProtectedDirectoryForCurrentUser(files.DirectoryPath));
        Assert.True(CurrentUserFileAccess.IsProtectedFileForCurrentUser(files.EndpointPath));
        Assert.True(CurrentUserFileAccess.IsProtectedFileForCurrentUser(tokenPath));

        using var httpClient = new HttpClient();
        var client = await LocalHostDiscovery.ConnectAsync(httpClient, files.EndpointPath);
        var project = await client.CreateProjectAsync(
            new CreateProjectRequestV1("Discovered project"),
            "discovery-project-create");
        Assert.StartsWith("prj_", project.Value.Id, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DiscoveryRejectsStaleProcessBeforeReadingTheTokenReference()
    {
        using var files = new TemporaryHostFiles();
        var options = files.CreateOptions("stale.db", FirstToken);
        await using var host = await StartHostAsync(options);
        await using var registration = await LocalHostEndpointPublisher.PublishAsync(host, options);

        var endpoint = await ReadEndpointAsync(files.EndpointPath);
        File.Delete(Path.Combine(files.DirectoryPath, endpoint.TokenRef));
        await File.WriteAllTextAsync(
            files.EndpointPath,
            JsonSerializer.Serialize(endpoint with { ProcessId = int.MaxValue }, JsonOptions));

        using var httpClient = new HttpClient();
        var exception = await Assert.ThrowsAsync<LocalHostDiscoveryException>(() =>
            LocalHostDiscovery.ConnectAsync(httpClient, files.EndpointPath));
        Assert.Equal("LOCAL_ENDPOINT_STALE", exception.Code);
    }

    [Fact]
    public async Task DiscoveryRejectsAnUnprotectedEndpointFile()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "ai-orchestration-unprotected-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var endpointPath = Path.Combine(directory, "endpoint.json");
        await File.WriteAllTextAsync(endpointPath, "{}");

        try
        {
            Assert.False(CurrentUserFileAccess.IsProtectedFileForCurrentUser(endpointPath));
            using var httpClient = new HttpClient();
            var exception = await Assert.ThrowsAsync<LocalHostDiscoveryException>(() =>
                LocalHostDiscovery.ConnectAsync(httpClient, endpointPath));
            Assert.Equal("LOCAL_ENDPOINT_NOT_PROTECTED", exception.Code);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task DiscoveryRejectsAStoppedHostAsUnhealthy()
    {
        using var files = new TemporaryHostFiles();
        var options = files.CreateOptions("stopped.db", FirstToken);
        await using var host = await StartHostAsync(options);
        await using var registration = await LocalHostEndpointPublisher.PublishAsync(host, options);
        await host.StopAsync();

        using var httpClient = new HttpClient();
        var exception = await Assert.ThrowsAsync<LocalHostDiscoveryException>(() =>
            LocalHostDiscovery.ConnectAsync(httpClient, files.EndpointPath));
        Assert.Equal("LOCAL_HOST_UNHEALTHY", exception.Code);
    }

    [Fact]
    public async Task DiscoveryRejectsAPathTraversingTokenReference()
    {
        using var files = new TemporaryHostFiles();
        var options = files.CreateOptions("unsafe-token-reference.db", FirstToken);
        await using var host = await StartHostAsync(options);
        await using var registration = await LocalHostEndpointPublisher.PublishAsync(host, options);

        var endpoint = await ReadEndpointAsync(files.EndpointPath);
        await File.WriteAllTextAsync(
            files.EndpointPath,
            JsonSerializer.Serialize(endpoint with { TokenRef = "../session-stolen.token" }, JsonOptions));

        using var httpClient = new HttpClient();
        var exception = await Assert.ThrowsAsync<LocalHostDiscoveryException>(() =>
            LocalHostDiscovery.ConnectAsync(httpClient, files.EndpointPath));
        Assert.Equal("LOCAL_TOKEN_REFERENCE_INVALID", exception.Code);
    }

    [Fact]
    public async Task OlderRegistrationCannotDeleteANewerEndpointPublication()
    {
        using var files = new TemporaryHostFiles();
        var firstOptions = files.CreateOptions("rotation-first.db", FirstToken);
        await using var firstHost = await StartHostAsync(firstOptions);
        await using var firstRegistration = await LocalHostEndpointPublisher.PublishAsync(firstHost, firstOptions);
        var firstEndpoint = await ReadEndpointAsync(files.EndpointPath);
        // Keep an old discovery snapshot open during atomic replacement.
        using var snapshot = new FileStream(files.EndpointPath, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete);

        var secondOptions = files.CreateOptions("rotation-second.db", SecondToken);
        await using var secondHost = await StartHostAsync(secondOptions);
        var publishing = LocalHostEndpointPublisher.PublishAsync(secondHost, secondOptions);
        // Release the old handle after the new publisher has had a chance to attempt replacement.
        await Task.WhenAny(publishing, Task.Delay(TimeSpan.FromMilliseconds(150)));
        Assert.Equal(firstEndpoint, await JsonSerializer.DeserializeAsync<LocalHostEndpointV1>(snapshot, JsonOptions));
        snapshot.Dispose();
        await using var secondRegistration = await publishing;
        var secondEndpoint = await ReadEndpointAsync(files.EndpointPath);
        Assert.NotEqual(firstEndpoint.TokenRef, secondEndpoint.TokenRef);
        Assert.False(File.Exists(Path.Combine(files.DirectoryPath, firstEndpoint.TokenRef)));

        await firstRegistration.DisposeAsync();
        Assert.True(File.Exists(files.EndpointPath));
        Assert.True(File.Exists(Path.Combine(files.DirectoryPath, secondEndpoint.TokenRef)));

        using var httpClient = new HttpClient();
        var client = await LocalHostDiscovery.ConnectAsync(httpClient, files.EndpointPath);
        var project = await client.CreateProjectAsync(
            new CreateProjectRequestV1("Rotated host"),
            "rotated-project-create");
        Assert.StartsWith("prj_", project.Value.Id, StringComparison.Ordinal);

        await secondRegistration.DisposeAsync();
        Assert.False(File.Exists(files.EndpointPath));
        Assert.False(File.Exists(Path.Combine(files.DirectoryPath, secondEndpoint.TokenRef)));
    }

    [Fact]
    public void LocalHostOptionsDoesNotExposeSecretsWhenFormatted()
    {
        using var files = new TemporaryHostFiles();
        var options = files.CreateOptions("redacted.db", FirstToken);

        var formatted = options.ToString();

        Assert.DoesNotContain(FirstToken, formatted, StringComparison.Ordinal);
        Assert.DoesNotContain(options.ConnectionString, formatted, StringComparison.Ordinal);
    }

    private static async Task<WebApplication> StartHostAsync(LocalHostOptions options)
    {
        var app = await LocalHostApplication.BuildAsync(options);
        await app.StartAsync();
        return app;
    }

    private static async Task<LocalHostEndpointV1> ReadEndpointAsync(string path) =>
        JsonSerializer.Deserialize<LocalHostEndpointV1>(await File.ReadAllTextAsync(path), JsonOptions)
        ?? throw new InvalidOperationException("Endpoint metadata was not written.");

    private sealed class TemporaryHostFiles : IDisposable
    {
        public TemporaryHostFiles()
        {
            DirectoryPath = Path.Combine(
                Path.GetTempPath(),
                "ai-orchestration-endpoint-tests",
                Guid.NewGuid().ToString("N"));
            EndpointPath = Path.Combine(DirectoryPath, "endpoint.json");
        }

        public string DirectoryPath { get; }

        public string EndpointPath { get; }

        public LocalHostOptions CreateOptions(string databaseFileName, string token) => new(
            SqliteSchema.CreateConnectionString(Path.Combine(DirectoryPath, databaseFileName)),
            token,
            endpointFilePath: EndpointPath);

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(DirectoryPath))
            {
                Directory.Delete(DirectoryPath, recursive: true);
            }
        }
    }
}
