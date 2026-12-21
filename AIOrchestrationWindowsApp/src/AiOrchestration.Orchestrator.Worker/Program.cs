using System.Runtime.CompilerServices;

using AiOrchestration.Application.Ports;
using AiOrchestration.Application.Runs;
using AiOrchestration.Infrastructure.Models;
using AiOrchestration.Orchestrator.Worker;

var builder = Host.CreateApplicationBuilder(args);
var configuration = builder.Configuration;
var generationEnabled = ReadBool(configuration, "OrchestrationWorker:Generation:Enabled", false);
var fastQueuePolling = ReadBool(configuration, "OrchestrationWorker:Generation:FastQueuePolling", true);
var generationOptions = new WorkerGenerationOptions(
    generationEnabled,
    configuration["OrchestrationWorker:Generation:ModelId"]?.Trim(),
    ReadInt(configuration, "OrchestrationWorker:Generation:MaxOutputTokens", 2048),
    TimeSpan.FromSeconds(ReadInt(configuration, "OrchestrationWorker:Generation:TimeoutSeconds",
        WorkerGenerationOptions.DefaultTimeoutSeconds)))
{
    EnableQuoteWarmup = ReadBool(configuration, "OrchestrationWorker:Generation:EnableQuoteWarmup", true)
};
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

        var models = WorkerModelAssignments.Resolve(configuration,
            ("Planner", plannerEnabled, plannerOptions.ModelId),
            ("Generation", generationEnabled, generationOptions.ModelId),
            ("Critic", criticEnabled, criticOptions.ModelId),
            ("Judge", judgeEnabled, judgeModel));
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
                models.InitialPath,
                models.InitialId,
                credentialDirectory,
                ReadInt(configuration, "OrchestrationWorker:Runtime:Port", 18080),
                ReadInt(configuration, "OrchestrationWorker:Runtime:ContextSize", 2048),
                ReadInt(configuration, "OrchestrationWorker:Runtime:Threads", 4),
                ReadInt(configuration, "OrchestrationWorker:Runtime:BatchThreads",
                    SwitchableRuntime.DefaultBatchThreads(Environment.ProcessorCount)),
                1,
                TimeSpan.FromSeconds(ReadInt(configuration, "OrchestrationWorker:Runtime:ShutdownGraceSeconds", 2)),
                DisableBatchPolling: ReadBool(configuration, "OrchestrationWorker:Runtime:DisableBatchPolling", true),
                EnableFullSwaCache: ReadBool(configuration, "OrchestrationWorker:Runtime:EnableFullSwaCache", true),
                EnableMultiPromptCache: ReadBool(configuration, "OrchestrationWorker:Runtime:EnableMultiPromptCache", true)),
            new InstalledModelLibrary(InstalledModelLibrary.DefaultRoot),
            TimeSpan.FromSeconds(startupSeconds),
            models);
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
    JudgeEnabled: judgeEnabled)
{
    FastQueuePolling = fastQueuePolling
});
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
