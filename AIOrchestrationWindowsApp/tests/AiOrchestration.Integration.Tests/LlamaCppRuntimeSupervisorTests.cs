using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using AiOrchestration.Application.Ports;
using AiOrchestration.Contracts.Security;
using AiOrchestration.Infrastructure.Models;

namespace AiOrchestration.Integration.Tests;

public sealed class LlamaCppRuntimeSupervisorTests
{
    [Fact]
    public async Task ApiKeyLeaseUsesProtectedUniqueFilesAndAuthorizationHeaderThenDeletesThem()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            await using var first = await RuntimeApiKeyFileLease.CreateAsync(root, default);
            await using var second = await RuntimeApiKeyFileLease.CreateAsync(root, default);
            Assert.NotEqual(first.FilePath, second.FilePath);
            Assert.True(CurrentUserFileAccess.IsProtectedDirectoryForCurrentUser(root));
            Assert.True(CurrentUserFileAccess.IsProtectedFileForCurrentUser(first.FilePath));
            Assert.True(CurrentUserFileAccess.IsProtectedFileForCurrentUser(second.FilePath));
            Assert.NotEqual(
                await File.ReadAllTextAsync(first.FilePath),
                await File.ReadAllTextAsync(second.FilePath));

            using var request = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:8080/v1/models");
            await new RuntimeApiKeyFileAuthorization(first.FilePath).ApplyAsync(request, default);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(43, request.Headers.Authorization?.Parameter?.Length);

            var firstPath = first.FilePath;
            await first.DisposeAsync();
            Assert.False(File.Exists(firstPath));
            Assert.True(File.Exists(second.FilePath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task InvalidProtectedCredentialFileIsRejectedBeforeAnyRequestCanUseIt()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            CurrentUserFileAccess.EnsureProtectedDirectory(root);
            var path = Path.Combine(root, "invalid.key");
            await File.WriteAllTextAsync(path, "not-a-256-bit-key\n");
            CurrentUserFileAccess.ProtectFile(path);
            using var request = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:8080/v1/models");

            var error = await Assert.ThrowsAsync<RuntimeCredentialFileException>(() =>
                new RuntimeApiKeyFileAuthorization(path).ApplyAsync(request, default).AsTask());

            Assert.Null(request.Headers.Authorization);
            Assert.DoesNotContain("not-a-256-bit-key", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(true, null, null, true)]
    [InlineData(false, null, null, false)]
    [InlineData(true, "mean", null, false)]
    [InlineData(true, null, "projector.gguf", false)]
    public void BatchPollingControlLeavesDecodingAndOtherRuntimesAlone(
        bool disable, string? pooling, string? projector, bool expected)
    {
        var options = new LlamaCppRuntimeLaunchOptions(Path.GetFullPath("llama-server.exe"), "model.gguf",
            "test", "runtime", 18080, Threads: 3, BatchThreads: 5, EmbeddingPooling: pooling,
            VisionProjectorPath: projector, DisableBatchPolling: disable);
        var args = LlamaCppRuntimeSession.BuildStartInfo(options, "key-file").ArgumentList.ToArray();
        Assert.Equal("3", ValueAfter(args, "--threads"));
        Assert.Equal("5", ValueAfter(args, "--threads-batch"));
        Assert.DoesNotContain("--poll", args);
        if (expected) Assert.Equal("0", ValueAfter(args, "--poll-batch"));
        else Assert.DoesNotContain("--poll-batch", args);
    }

    [Fact]
    public void FullSwaRechecksHeadroomForEachLaunchAndOnlyAppliesToSmallTextSessions()
    {
        var model = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(model, new byte[103]);
            const long minimum = (2L << 30) + 103 + 25;
            var options = new LlamaCppRuntimeLaunchOptions(Path.GetFullPath("llama-server.exe"), model,
                "test", "runtime", 18080, ContextSize: 4096, EnableFullSwaCache: true);
            static bool UsesFullSwa(LlamaCppRuntimeLaunchOptions launch, long available) =>
                LlamaCppRuntimeSession.BuildStartInfo(launch, "key-file", available).ArgumentList.Contains("--swa-full");

            Assert.True(UsesFullSwa(options, minimum));
            Assert.False(UsesFullSwa(options, minimum - 1));
            Assert.False(UsesFullSwa(options, 0));
            Assert.False(UsesFullSwa(options with { EnableFullSwaCache = false }, minimum));
            Assert.False(UsesFullSwa(options with { ContextSize = 4097 }, minimum));
            Assert.False(UsesFullSwa(options with { ParallelSlots = 2 }, minimum));
            Assert.False(UsesFullSwa(options with { EmbeddingPooling = "mean" }, minimum));
            Assert.False(UsesFullSwa(options with { VisionProjectorPath = "vision.gguf" }, minimum));
            File.WriteAllBytes(model, new byte[104]);
            Assert.False(UsesFullSwa(options, minimum));
            Assert.True(UsesFullSwa(options with { DisableBatchPolling = true }, minimum + 2));
        }
        finally
        {
            File.Delete(model);
        }
    }

    [Fact]
    public void MultiPromptCacheRequiresFullSwaAndItsOwnMemoryBudgetOnEveryLaunch()
    {
        var model = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(model, new byte[103]);
            const long swaMinimum = (2L << 30) + 103 + 25;
            const long minimum = swaMinimum + (256L << 20);
            var options = new LlamaCppRuntimeLaunchOptions(Path.GetFullPath("llama-server.exe"), model,
                "test", "runtime", 18080, ContextSize: 4096, EnableFullSwaCache: true, EnableMultiPromptCache: true);

            static void Check(LlamaCppRuntimeLaunchOptions launch, long available, bool swa, bool multi)
            {
                var args = LlamaCppRuntimeSession.BuildStartInfo(launch, "key-file", available).ArgumentList.ToArray();
                Assert.Equal(swa, args.Contains("--swa-full"));
                Assert.Equal(multi, args.Contains("--slot-prompt-similarity"));
                Assert.Equal(multi, args.Contains("--cache-ram"));
                if (multi)
                {
                    Assert.Equal("1", ValueAfter(args, "--slot-prompt-similarity"));
                    Assert.Equal("256", ValueAfter(args, "--cache-ram"));
                    Assert.Equal("1", ValueAfter(args, "--parallel"));
                }
            }

            Check(options, minimum, swa: true, multi: true);
            Check(options, minimum - 1, swa: true, multi: false);
            Check(options, swaMinimum - 1, swa: false, multi: false);
            Check(options, 0, swa: false, multi: false);
            Check(options with { EnableMultiPromptCache = false }, minimum, swa: true, multi: false);
            Check(options with { EnableFullSwaCache = false }, minimum, swa: false, multi: false);
            Check(options with { ContextSize = 4097 }, minimum, swa: false, multi: false);
            Check(options with { ParallelSlots = 2 }, minimum, swa: false, multi: false);
            Check(options with { EmbeddingPooling = "last" }, minimum, swa: false, multi: false);
            Check(options with { VisionProjectorPath = "vision.gguf" }, minimum, swa: false, multi: false);
            File.WriteAllBytes(model, new byte[104]);
            Check(options, minimum, swa: true, multi: false);
            Check(options, minimum + 2, swa: true, multi: true);
        }
        finally
        {
            File.Delete(model);
        }
    }

    [Fact]
    public async Task SupervisorUsesSafeArgumentsAndStopsOnlyItsOwnedProcessBeforeCredentialCleanup()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var executable = CreatePlaceholder(root, "llama-server.exe");
            var model = CreatePlaceholder(root, "model.gguf");
            var credentialDirectory = Path.Combine(root, "runtime");
            var process = new FakeRuntimeChildProcess();
            var factory = new FakeRuntimeChildProcessFactory(process);
            var options = new LlamaCppRuntimeLaunchOptions(
                executable,
                model,
                "model-alias",
                credentialDirectory,
                18080,
                ShutdownGracePeriod: TimeSpan.Zero);

            var session = await LlamaCppRuntimeSession.StartAsync(options, factory, default);
            var arguments = factory.StartInfo!.ArgumentList.ToArray();
            var credentialIndex = Array.IndexOf(arguments, "--api-key-file");
            Assert.True(credentialIndex >= 0);
            var credentialPath = arguments[credentialIndex + 1];
            var credentialValue = (await File.ReadAllTextAsync(credentialPath)).Trim();

            Assert.Equal("starting", session.State);
            Assert.Equal(4242, session.ProcessId);
            Assert.Equal("127.0.0.1", ValueAfter(arguments, "--host"));
            Assert.Equal("https://ai-orchestration.invalid", ValueAfter(arguments, "--cors-origins"));
            Assert.Equal("GET,POST", ValueAfter(arguments, "--cors-methods"));
            Assert.Equal("Authorization,Content-Type,Accept", ValueAfter(arguments, "--cors-headers"));
            Assert.Contains("--no-cors-credentials", arguments);
            Assert.Contains("--no-webui", arguments);
            Assert.Contains("--no-ui-mcp-proxy", arguments);
            Assert.DoesNotContain("--api-key", arguments);
            Assert.DoesNotContain(credentialValue, arguments);
            Assert.True(factory.StartInfo.UseShellExecute is false);
            Assert.True(factory.StartInfo.CreateNoWindow);
            Assert.True(factory.StartInfo.RedirectStandardOutput);
            Assert.True(factory.StartInfo.RedirectStandardError);
            Assert.True(CurrentUserFileAccess.IsProtectedFileForCurrentUser(credentialPath));

            var notReady = await Assert.ThrowsAsync<LocalModelRuntimeException>(() => ReadAllAsync(
                session.GenerateAsync(CreateRequest(), default)));
            Assert.Equal("MODEL_RUNTIME_NOT_READY", notReady.Code);

            await session.DisposeAsync();
            await session.DisposeAsync();

            Assert.True(process.KillCalled);
            Assert.True(process.KillEntireTree);
            Assert.Equal(1, process.KillCalls);
            Assert.Equal(1, process.DisposeCalls);
            Assert.Equal("stopped", session.State);
            Assert.False(File.Exists(credentialPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessStartFailureDeletesOnlyTheNewLifecycleCredential()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var executable = CreatePlaceholder(root, "llama-server.exe");
            var model = CreatePlaceholder(root, "model.gguf");
            var credentialDirectory = Path.Combine(root, "runtime");
            var factory = new ThrowingRuntimeChildProcessFactory();

            await Assert.ThrowsAsync<InvalidOperationException>(() => LlamaCppRuntimeSession.StartAsync(
                new LlamaCppRuntimeLaunchOptions(
                    executable,
                    model,
                    "model-alias",
                    credentialDirectory,
                    18080),
                factory,
                default));

            Assert.NotNull(factory.StartInfo);
            Assert.Empty(Directory.EnumerateFiles(credentialDirectory, "*.key"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact(Skip = "Explicit real-Runtime evidence test; configure the three AIORCH_LLAMA_* environment variables and enable this test only for an approved local run.")]
    public async Task RealManagedRuntimeRequiresAuthenticationRestrictsCorsAndStopsCleanly()
    {
        var executable = Environment.GetEnvironmentVariable("AIORCH_LLAMA_SERVER_PATH");
        var model = Environment.GetEnvironmentVariable("AIORCH_LLAMA_MODEL_PATH");
        var modelId = Environment.GetEnvironmentVariable("AIORCH_LLAMA_MODEL_ID");
        if (string.IsNullOrWhiteSpace(executable)
            || string.IsNullOrWhiteSpace(model)
            || string.IsNullOrWhiteSpace(modelId))
        {
            throw new InvalidOperationException(
                "The explicit real-Runtime test requires the three AIORCH_LLAMA_* environment variables.");
        }

        var root = CreateTemporaryDirectory();
        var port = ReserveEphemeralPort();
        LlamaCppRuntimeSession? session = null;
        string? credentialPath = null;
        try
        {
            session = await LlamaCppRuntimeSession.StartAsync(
                new LlamaCppRuntimeLaunchOptions(
                    executable,
                    model,
                    modelId,
                    Path.Combine(root, "runtime"),
                    port,
                    ShutdownGracePeriod: TimeSpan.Zero),
                default);
            credentialPath = session.CredentialFilePath;

            LocalModelRuntimeProbe? probe = null;
            var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
            while (DateTimeOffset.UtcNow < deadline)
            {
                try
                {
                    probe = await session.ProbeAsync(
                        new LocalModelProbeRequest(modelId, TimeSpan.FromSeconds(2)),
                        default);
                    if (probe.Health == "healthy")
                    {
                        break;
                    }
                }
                catch (LocalModelRuntimeException exception)
                    when (exception.Code is "MODEL_RUNTIME_UNAVAILABLE" or "MODEL_TIMEOUT")
                {
                }

                await Task.Delay(200);
            }

            Assert.NotNull(probe);
            Assert.Equal("healthy", probe.Health);
            Assert.Equal("running", session.State);
            var events = await ReadAllAsync(session.GenerateAsync(
                new LocalModelGenerationRequest(
                    "managed-runtime-test",
                    modelId,
                    [new LocalModelMessage("user", "Reply with a short public acknowledgement.")],
                    LocalModelReasoningMode.ModelDefault,
                    32,
                    null,
                    DateTimeOffset.UtcNow.AddSeconds(60)),
                default));
            Assert.Contains(events, item => item.Type == "output_delta" && !string.IsNullOrEmpty(item.PublicText));
            Assert.Equal("completed", events[^1].Type);

            using var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
            using var client = new HttpClient(handler);
            var modelsEndpoint = new Uri(session.Endpoint, "models");
            using var unauthenticated = await client.GetAsync(modelsEndpoint);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
            using var corsRequest = new HttpRequestMessage(HttpMethod.Options, modelsEndpoint);
            corsRequest.Headers.TryAddWithoutValidation("Origin", "https://attacker.example");
            corsRequest.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "GET");
            using var corsResponse = await client.SendAsync(corsRequest);
            Assert.False(corsResponse.Headers.TryGetValues("Access-Control-Allow-Origin", out var origins)
                         && origins.Contains("https://attacker.example", StringComparer.Ordinal));
        }
        finally
        {
            if (session is not null)
            {
                await session.DisposeAsync();
                Assert.Equal("stopped", session.State);
            }

            if (credentialPath is not null)
            {
                Assert.False(File.Exists(credentialPath));
            }

            Assert.False(await CanConnectAsync(port));
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"aiorch-runtime-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static int ReserveEphemeralPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task<bool> CanConnectAsync(int port)
    {
        using var client = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
            return true;
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    private static string CreatePlaceholder(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        File.WriteAllBytes(path, [0]);
        return path;
    }

    private static string ValueAfter(string[] arguments, string name)
    {
        var index = Array.IndexOf(arguments, name);
        Assert.True(index >= 0 && index + 1 < arguments.Length);
        return arguments[index + 1];
    }

    private static LocalModelGenerationRequest CreateRequest() => new(
        "request-1",
        "model-alias",
        [new LocalModelMessage("user", "Public prompt")],
        LocalModelReasoningMode.ModelDefault,
        32,
        null,
        DateTimeOffset.UtcNow.AddMinutes(1));

    private static async Task<IReadOnlyList<LocalModelGenerationEvent>> ReadAllAsync(
        IAsyncEnumerable<LocalModelGenerationEvent> source)
    {
        var result = new List<LocalModelGenerationEvent>();
        await foreach (var item in source)
        {
            result.Add(item);
        }

        return result;
    }

    private sealed class FakeRuntimeChildProcessFactory(FakeRuntimeChildProcess process)
        : IRuntimeChildProcessFactory
    {
        public ProcessStartInfo? StartInfo { get; private set; }

        public IRuntimeChildProcess Start(ProcessStartInfo startInfo)
        {
            StartInfo = startInfo;
            return process;
        }
    }

    private sealed class ThrowingRuntimeChildProcessFactory : IRuntimeChildProcessFactory
    {
        public ProcessStartInfo? StartInfo { get; private set; }

        public IRuntimeChildProcess Start(ProcessStartInfo startInfo)
        {
            StartInfo = startInfo;
            throw new InvalidOperationException("expected test failure");
        }
    }

    private sealed class FakeRuntimeChildProcess : IRuntimeChildProcess
    {
        public int Id => 4242;

        public bool HasExited { get; private set; }

        public bool KillCalled { get; private set; }

        public bool KillEntireTree { get; private set; }

        public int KillCalls { get; private set; }

        public int DisposeCalls { get; private set; }

        public bool CloseMainWindow() => false;

        public void Kill(bool entireProcessTree)
        {
            KillCalled = true;
            KillEntireTree = entireProcessTree;
            KillCalls++;
            HasExited = true;
        }

        public Task WaitForExitAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return HasExited
                ? Task.CompletedTask
                : Task.FromException(new InvalidOperationException("The fake process is still running."));
        }

        public ValueTask DisposeAsync()
        {
            DisposeCalls++;
            return ValueTask.CompletedTask;
        }
    }
}
