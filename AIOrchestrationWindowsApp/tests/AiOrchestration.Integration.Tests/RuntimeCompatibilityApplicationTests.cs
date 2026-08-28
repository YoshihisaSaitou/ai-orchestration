using System.Net;
using AiOrchestration.Application.Ports;
using AiOrchestration.Infrastructure.Models;
using AiOrchestration.Runtime.Compatibility;

namespace AiOrchestration.Integration.Tests;

public sealed class RuntimeCompatibilityApplicationTests
{
    [Fact]
    public async Task HealthyRuntimeEmitsOneRedactedPassReport()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var runtime = new FakeRuntime
        {
            Events =
            [
                new LocalModelGenerationEvent("output_delta", "PRIVATE_MODEL_RESPONSE", null, null),
                new LocalModelGenerationEvent("completed", null, new LocalModelUsage(4, 2, 6), "stop"),
            ],
        };
        var application = CreateApplication(runtime, output, error);

        var exitCode = await application.RunAsync(
            ["--endpoint", "http://127.0.0.1:8080/v1/", "--model", "private-model-id"],
            default);

        Assert.Equal(0, exitCode);
        Assert.Empty(error.ToString());
        Assert.Contains("\"status\":\"pass\"", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("\"public_character_count\":22", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("\"total_tokens\":6", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE_MODEL_RESPONSE", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("private-model-id", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("acknowledgement", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnavailableProbeReturnsThreeWithoutGeneration()
    {
        var output = new StringWriter();
        var runtime = new FakeRuntime
        {
            ProbeResult = new LocalModelRuntimeProbe(
                "unavailable",
                "model",
                "openai-chat-completions-v1",
                null,
                Capabilities(),
                "MODEL_NOT_AVAILABLE"),
        };

        var exitCode = await CreateApplication(runtime, output, new StringWriter()).RunAsync(
            ["--endpoint", "http://127.0.0.1:8080/v1/", "--model", "model"],
            default);

        Assert.Equal(3, exitCode);
        Assert.Equal(0, runtime.GenerateCalls);
        Assert.Contains("MODEL_NOT_AVAILABLE", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RuntimeFailureUsesSafeCodeWithoutExceptionDetail()
    {
        var output = new StringWriter();
        var runtime = new FakeRuntime
        {
            GenerationException = new LocalModelRuntimeException(
                "MODEL_INVALID_OUTPUT",
                "secret raw provider body",
                false,
                HttpStatusCode.OK),
        };

        var exitCode = await CreateApplication(runtime, output, new StringWriter()).RunAsync(
            ["--endpoint", "http://127.0.0.1:8080/v1/", "--model", "model"],
            default);

        Assert.Equal(4, exitCode);
        Assert.Contains("MODEL_INVALID_OUTPUT", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret raw provider body", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CredentialFileFailureReturnsConfigurationExitWithoutSecretDetail()
    {
        var output = new StringWriter();
        var runtime = new FakeRuntime
        {
            GenerationException = new LocalModelRuntimeException(
                "MODEL_RUNTIME_AUTHENTICATION_FAILED",
                "secret credential detail",
                false,
                innerException: new RuntimeCredentialFileException(
                    new UnauthorizedAccessException("secret file value"))),
        };

        var exitCode = await CreateApplication(runtime, output, new StringWriter()).RunAsync(
            ["--endpoint", "http://127.0.0.1:8080/v1/", "--model", "model"],
            default);

        Assert.Equal(2, exitCode);
        Assert.Contains("MODEL_RUNTIME_CREDENTIAL_INVALID", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret", output.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InvalidEndpointFailsWithoutReflectingUserInfo()
    {
        var output = new StringWriter();
        var application = new CompatibilityApplication(
            options =>
            {
                var adapter = new OpenAiCompatibleLocalModelRuntime(options.Endpoint);
                return new RuntimeSession(adapter, adapter, adapter);
            },
            output,
            new StringWriter());

        var exitCode = await application.RunAsync(
            ["--endpoint", "http://secret@127.0.0.1:8080/v1/", "--model", "model"],
            default);

        Assert.Equal(2, exitCode);
        Assert.Contains("MODEL_ENDPOINT_INVALID", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("\"endpoint\":null", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidArgumentsReturnTwoBeforeSessionCreation()
    {
        var sessionCalls = 0;
        var error = new StringWriter();
        var application = new CompatibilityApplication(
            _ =>
            {
                sessionCalls++;
                throw new InvalidOperationException();
            },
            new StringWriter(),
            error);

        var exitCode = await application.RunAsync(["--model", "model"], default);

        Assert.Equal(2, exitCode);
        Assert.Equal(0, sessionCalls);
        Assert.Contains("--endpoint is required", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OversizedModelIdReturnsTwoBeforeSessionCreation()
    {
        var sessionCalls = 0;
        var error = new StringWriter();
        var application = new CompatibilityApplication(
            _ =>
            {
                sessionCalls++;
                throw new InvalidOperationException();
            },
            new StringWriter(),
            error);

        var exitCode = await application.RunAsync(
            ["--endpoint", "http://127.0.0.1:8080/v1/", "--model", new string('m', 201)],
            default);

        Assert.Equal(2, exitCode);
        Assert.Equal(0, sessionCalls);
        Assert.Contains("--model must be no longer", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ApiKeyFileArgumentRequiresAnAbsolutePathAndIsNotReflectedInUsage()
    {
        var relative = CompatibilityCommandLine.Parse(
            ["--endpoint", "http://127.0.0.1:8080/v1/", "--model", "model", "--api-key-file", "secret.key"]);
        var absolutePath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "runtime.key"));
        var valid = CompatibilityCommandLine.Parse(
            ["--endpoint", "http://127.0.0.1:8080/v1/", "--model", "model", "--api-key-file", absolutePath]);

        Assert.False(relative.IsSuccess);
        Assert.Contains("absolute protected file path", relative.Error, StringComparison.Ordinal);
        Assert.True(valid.IsSuccess);
        Assert.Equal(absolutePath, valid.Options!.ApiKeyFilePath);
        Assert.DoesNotContain(absolutePath, CompatibilityCommandLine.Usage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CallerCancellationReturnsOneHundredThirty()
    {
        var output = new StringWriter();
        var runtime = new FakeRuntime();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var exitCode = await CreateApplication(runtime, output, new StringWriter()).RunAsync(
            ["--endpoint", "http://127.0.0.1:8080/v1/", "--model", "model"],
            cancellation.Token);

        Assert.Equal(130, exitCode);
        Assert.Contains("CANCELLED", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, runtime.GenerateCalls);
    }

    private static CompatibilityApplication CreateApplication(
        FakeRuntime runtime,
        TextWriter output,
        TextWriter error) => new(
            _ => new RuntimeSession(runtime, runtime, runtime),
            output,
            error,
            new FixedTimeProvider());

    private static LocalModelRuntimeCapabilities Capabilities() => new(
        true,
        false,
        false,
        [LocalModelReasoningMode.ModelDefault],
        32768);

    private sealed class FakeRuntime : ILocalModelRuntimeProbe, ILocalModelRuntime, IDisposable
    {
        public LocalModelRuntimeProbe ProbeResult { get; set; } = new(
            "healthy",
            "model",
            "openai-chat-completions-v1",
            "test-runtime/1",
            Capabilities(),
            null);

        public IReadOnlyList<LocalModelGenerationEvent> Events { get; set; } =
        [
            new LocalModelGenerationEvent("output_delta", "ok", null, null),
            new LocalModelGenerationEvent("completed", null, null, "stop"),
        ];

        public LocalModelRuntimeException? GenerationException { get; set; }

        public int GenerateCalls { get; private set; }

        public Task<LocalModelRuntimeProbe> ProbeAsync(
            LocalModelProbeRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(ProbeResult);
        }

        public async IAsyncEnumerable<LocalModelGenerationEvent> GenerateAsync(
            LocalModelGenerationRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            GenerateCalls++;
            if (GenerationException is not null)
            {
                throw GenerationException;
            }

            foreach (var item in Events)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return item;
                await Task.Yield();
            }
        }

        public void Dispose()
        {
        }
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 8, 28, 0, 0, 0, TimeSpan.Zero);
    }
}
