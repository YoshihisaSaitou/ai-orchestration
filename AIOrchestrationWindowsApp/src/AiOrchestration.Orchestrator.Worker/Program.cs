using System.Runtime.CompilerServices;

using AiOrchestration.Application.Ports;
using AiOrchestration.Application.Runs;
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
var plannerEnabled = ReadBool(configuration, "OrchestrationWorker:Planner:Enabled", false);
var plannerOptions = new PlannerGenerationOptions(
    plannerEnabled,
    configuration["OrchestrationWorker:Planner:ModelId"]?.Trim(),
    ReadInt(configuration, "OrchestrationWorker:Planner:MaxOutputTokens", 4096),
    TimeSpan.FromSeconds(ReadInt(configuration, "OrchestrationWorker:Planner:TimeoutSeconds", 120)));
var criticEnabled = ReadBool(configuration, "OrchestrationWorker:Critic:Enabled", false);
var criticOptions = new CriticGenerationOptions(
    criticEnabled,
    configuration["OrchestrationWorker:Critic:ModelId"]?.Trim(),
    ReadInt(configuration, "OrchestrationWorker:Critic:MaxOutputTokens", 2048),
    TimeSpan.FromSeconds(ReadInt(configuration, "OrchestrationWorker:Critic:TimeoutSeconds", 120)));
var verifierOptions = new VerifierExecutionOptions(
    ReadBool(configuration, "OrchestrationWorker:Verifier:Enabled", false));
var judgeEnabled = ReadBool(configuration, "OrchestrationWorker:Judge:Enabled", false);
var judgeModel = configuration["OrchestrationWorker:Judge:ModelId"]?.Trim();
if (judgeEnabled && string.IsNullOrWhiteSpace(judgeModel)) throw new InvalidOperationException("Judge model is required.");
var runtimeEnabled = judgeEnabled || generationEnabled || plannerEnabled || criticEnabled;

SwitchableRuntime? runtimeSession = null;
ILocalModelRuntime runtime = new UnconfiguredLocalModelRuntime();
if (runtimeEnabled)
{
    try
    {
        if (generationEnabled)
        {
            generationOptions.ValidateEnabled();
        }
        if (plannerEnabled)
        {
            plannerOptions.ValidateEnabled();
        }
        if (criticEnabled)
        {
            criticOptions.ValidateEnabled();
        }

        var enabledModelIds = new[]
            {
                generationEnabled ? generationOptions.ModelId : null,
                plannerEnabled ? plannerOptions.ModelId : null,
                criticEnabled ? criticOptions.ModelId : null,
                judgeEnabled ? judgeModel : null,
            }
            .Where(value => value is not null)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (enabledModelIds.Length != 1)
        {
            throw new InvalidOperationException("All enabled generation roles in one Worker process must use the same explicit Runtime model identifier.");
        }

        var modelId = enabledModelIds[0]
            ?? throw new InvalidOperationException("The Worker Runtime model identifier is missing.");
        var credentialDirectory = configuration["OrchestrationWorker:Runtime:CredentialDirectoryPath"];
        if (string.IsNullOrWhiteSpace(credentialDirectory))
        {
            credentialDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AiOrchestration",
                "runtime");
        }

        var startupSeconds = ReadInt(configuration, "OrchestrationWorker:Runtime:StartupTimeoutSeconds", 30);
        if (startupSeconds is < 1 or > 300) throw new InvalidOperationException("The Worker Runtime startup timeout is invalid.");
        runtimeSession = new SwitchableRuntime(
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
            new InstalledModelLibrary(InstalledModelLibrary.DefaultRoot),
            TimeSpan.FromSeconds(startupSeconds));
        await runtimeSession.StartAsync(CancellationToken.None);
        builder.Services.AddSingleton(runtimeSession);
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
builder.Services.AddHostedService(s => new RuntimeStatusReporter(s.GetRequiredService<HttpClient>(),
    configuration["OrchestrationWorker:EndpointFilePath"], null, null,
    s.GetRequiredService<ILogger<RuntimeStatusReporter>>(), runtimeSession));
builder.Services.AddSingleton(new OrchestrationWorkerOptions(
    EndpointFilePath: configuration["OrchestrationWorker:EndpointFilePath"],
    LeaseDurationSeconds: 30,
    IdlePollInterval: TimeSpan.FromSeconds(1),
    Generation: generationOptions,
    Planner: plannerOptions,
    Critic: criticOptions,
    Verifier: verifierOptions,
    JudgeEnabled: judgeEnabled));
builder.Services.AddSingleton(generationOptions);
builder.Services.AddSingleton(plannerOptions);
builder.Services.AddSingleton(criticOptions);
builder.Services.AddSingleton(verifierOptions);
builder.Services.AddSingleton(runtime);
if (judgeEnabled) builder.Services.AddSingleton(new JudgeExecutor(runtime, judgeModel!));
builder.Services.AddSingleton<TaskGenerationExecutor>();
builder.Services.AddSingleton<PlannerGenerationExecutor>();
builder.Services.AddSingleton<CriticGenerationExecutor>();
builder.Services.AddSingleton<DeterministicVerifierExecutor>();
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
