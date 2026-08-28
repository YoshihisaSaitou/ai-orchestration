using System.Runtime.CompilerServices;

using AiOrchestration.Application.Ports;
using AiOrchestration.Infrastructure.Models;
using AiOrchestration.Orchestrator.Worker;

var builder = Host.CreateApplicationBuilder(args);
var configuration = builder.Configuration;
var generationEnabled = ReadBool(configuration, "OrchestrationWorker:Generation:Enabled", false);
var generationOptions = new WorkerGenerationOptions(
    generationEnabled,
    configuration["OrchestrationWorker:Generation:ModelId"]?.Trim(),
    ReadInt(configuration, "OrchestrationWorker:Generation:MaxOutputTokens", 2048),
    TimeSpan.FromSeconds(ReadInt(configuration, "OrchestrationWorker:Generation:TimeoutSeconds", 120)));

LlamaCppRuntimeSession? runtimeSession = null;
ILocalModelRuntime runtime = new UnconfiguredLocalModelRuntime();
if (generationEnabled)
{
    try
    {
        generationOptions.ValidateEnabled();
        var modelId = generationOptions.ModelId
            ?? throw new InvalidOperationException("The Worker Runtime model identifier is missing.");
        var credentialDirectory = configuration["OrchestrationWorker:Runtime:CredentialDirectoryPath"];
        if (string.IsNullOrWhiteSpace(credentialDirectory))
        {
            credentialDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AiOrchestration",
                "runtime");
        }

        runtimeSession = await LlamaCppRuntimeSession.StartAsync(
            new LlamaCppRuntimeLaunchOptions(
                configuration["OrchestrationWorker:Runtime:ExecutablePath"] ?? string.Empty,
                configuration["OrchestrationWorker:Runtime:ModelPath"] ?? string.Empty,
                modelId,
                credentialDirectory,
                ReadInt(configuration, "OrchestrationWorker:Runtime:Port", 18080),
                ReadInt(configuration, "OrchestrationWorker:Runtime:ContextSize", 2048),
                ReadInt(configuration, "OrchestrationWorker:Runtime:Threads", 4),
                ReadInt(configuration, "OrchestrationWorker:Runtime:BatchThreads", 4),
                1,
                TimeSpan.FromSeconds(ReadInt(configuration, "OrchestrationWorker:Runtime:ShutdownGraceSeconds", 2))),
            CancellationToken.None);
        await WaitForHealthyRuntimeAsync(
            runtimeSession,
            modelId,
            TimeSpan.FromSeconds(ReadInt(configuration, "OrchestrationWorker:Runtime:StartupTimeoutSeconds", 30)));
        runtime = runtimeSession;
    }
    catch (Exception exception)
    {
        if (runtimeSession is not null)
        {
            await runtimeSession.DisposeAsync();
        }
        Console.Error.WriteLine($"Worker Runtime startup failed with {exception.GetType().Name}; no Task was acquired.");
        Environment.ExitCode = 1;
        return;
    }
}

builder.Services.AddSingleton(new HttpClient());
builder.Services.AddSingleton(new OrchestrationWorkerOptions(
    configuration["OrchestrationWorker:EndpointFilePath"],
    LeaseDurationSeconds: 30,
    IdlePollInterval: TimeSpan.FromSeconds(1),
    generationOptions));
builder.Services.AddSingleton(generationOptions);
builder.Services.AddSingleton(runtime);
builder.Services.AddSingleton<TaskGenerationExecutor>();
builder.Services.AddHostedService<OrchestrationWorker>();

var host = builder.Build();
try
{
    await host.RunAsync();
}
finally
{
    if (runtimeSession is not null)
    {
        await runtimeSession.DisposeAsync();
    }
}

static bool ReadBool(IConfiguration configuration, string key, bool defaultValue)
{
    var configured = configuration[key];
    if (configured is null)
    {
        return defaultValue;
    }
    return bool.TryParse(configured, out var value)
        ? value
        : throw new InvalidOperationException($"The {key} configuration value is invalid.");
}

static int ReadInt(IConfiguration configuration, string key, int defaultValue)
{
    var configured = configuration[key];
    if (configured is null)
    {
        return defaultValue;
    }
    return int.TryParse(configured, out var value)
        ? value
        : throw new InvalidOperationException($"The {key} configuration value is invalid.");
}

static async Task WaitForHealthyRuntimeAsync(
    LlamaCppRuntimeSession runtime,
    string modelId,
    TimeSpan timeout)
{
    if (timeout < TimeSpan.FromSeconds(1) || timeout > TimeSpan.FromSeconds(300))
    {
        throw new InvalidOperationException("The Worker Runtime startup timeout is invalid.");
    }

    using var startup = new CancellationTokenSource(timeout);
    while (true)
    {
        var probe = await runtime.ProbeAsync(
            new LocalModelProbeRequest(modelId, TimeSpan.FromSeconds(1)),
            startup.Token);
        if (string.Equals(probe.Health, "healthy", StringComparison.Ordinal))
        {
            return;
        }
        await Task.Delay(TimeSpan.FromMilliseconds(250), startup.Token);
    }
}

file sealed class UnconfiguredLocalModelRuntime : ILocalModelRuntime
{
    public async IAsyncEnumerable<LocalModelGenerationEvent> GenerateAsync(
        LocalModelGenerationRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        throw new LocalModelRuntimeException(
            "MODEL_RUNTIME_NOT_CONFIGURED",
            "The local Model Runtime is not configured.",
            retryable: false);
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }
}
