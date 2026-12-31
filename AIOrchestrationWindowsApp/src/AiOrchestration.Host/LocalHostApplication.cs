using System.Net;
using AiOrchestration.Application.Common;
using AiOrchestration.Application.Conversations;
using AiOrchestration.Application.Ports;
using AiOrchestration.Application.Routing;
using AiOrchestration.Application.Runs;
using AiOrchestration.Domain.Routing;
using AiOrchestration.Infrastructure.Models;
using AiOrchestration.Infrastructure.Persistence;
using AiOrchestration.Infrastructure.Telemetry;

namespace AiOrchestration.Host;

public static class LocalHostApplication
{
    public static async Task<WebApplication> BuildAsync(
        LocalHostOptions options,
        string[]? args = null,
        CancellationToken cancellationToken = default)
    {
        options.Validate();
        var builder = WebApplication.CreateBuilder(args ?? []);
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, options.Port));
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(new RuntimeModelRegistry(TimeProvider.System));
        builder.Services.AddSingleton(s => new ModelSwitchQueue(TimeProvider.System, s.GetRequiredService<RuntimeModelRegistry>()));
        builder.Services.AddSingleton(new InstalledModelLibrary(options.ModelDirectory));
        builder.Services.AddSingleton<ITrainingEngine>(s => new LocalTrainingEngine(
            Path.Combine(Path.GetDirectoryName(options.ModelDirectory)!, "training"),
            options.ModelDirectory, s.GetRequiredService<InstalledModelLibrary>()));
        builder.Services.AddSingleton<TrainingService>();
        builder.Services.AddHostedService(s => s.GetRequiredService<TrainingService>());
        builder.Services.AddSingleton(_ => new HubTransport(HubTransport.CreateClient()));
        builder.Services.AddSingleton<IModelCatalogPort>(s => new HubCatalog(s.GetRequiredService<HubTransport>(), HubCatalog.AvailablePhysicalMemory));
        builder.Services.AddSingleton<IModelDownloadPort>(s => new HubDownload(s.GetRequiredService<IModelCatalogPort>(),
            s.GetRequiredService<HubTransport>(), options.ModelDirectory));
        builder.Services.AddSingleton(_ => new SqliteConversationRepository(options.ConnectionString));
        builder.Services.AddSingleton<IConversationRepository>(services =>
            services.GetRequiredService<SqliteConversationRepository>());
        builder.Services.AddSingleton<IIdempotencyStore>(services =>
            services.GetRequiredService<SqliteConversationRepository>());
        builder.Services.AddSingleton<IRunRepository>(services =>
            services.GetRequiredService<SqliteConversationRepository>());
        builder.Services.AddSingleton<IOutboxRepository>(services =>
            services.GetRequiredService<SqliteConversationRepository>());
        builder.Services.AddSingleton<IRoutingDecisionRepository>(services =>
            services.GetRequiredService<SqliteConversationRepository>());
        builder.Services.AddSingleton<IPlanRepository>(services =>
            services.GetRequiredService<SqliteConversationRepository>());
        builder.Services.AddSingleton<ITaskAttemptRepository>(services =>
            services.GetRequiredService<SqliteConversationRepository>());
        builder.Services.AddSingleton<IRunTaskOutcomeRepository>(services =>
            services.GetRequiredService<SqliteConversationRepository>());
        builder.Services.AddSingleton<ICriticReviewRepository>(services =>
            services.GetRequiredService<SqliteConversationRepository>());
        builder.Services.AddSingleton<IJudgeRepository>(services => services.GetRequiredService<SqliteConversationRepository>());
        builder.Services.AddSingleton<IVerificationRepository>(services =>
            services.GetRequiredService<SqliteConversationRepository>());
        builder.Services.AddSingleton<IClock, SystemClock>();
        builder.Services.AddSingleton<IEntityIdGenerator, VersionSevenEntityIdGenerator>();
        RagEndpoints.Register(builder);
        builder.Services.AddSingleton<ConversationService>();
        builder.Services.AddSingleton<IdempotencyExecutor>();
        builder.Services.AddSingleton<RunService>();
        builder.Services.AddSingleton<WorkerQueueService>();
        builder.Services.AddSingleton<IRoutingPolicy, DeterministicRoutingPolicyV1>();
        builder.Services.AddSingleton<RoutingDecisionService>();
        builder.Services.AddSingleton<PlanCommitService>();
        builder.Services.AddSingleton<PlannerService>();
        builder.Services.AddSingleton<TaskAttemptService>();
        builder.Services.AddSingleton<RunTaskOutcomeService>();
        builder.Services.AddSingleton<CriticReviewService>();
        builder.Services.AddSingleton<VerifierService>();
        builder.Services.AddSingleton<OutboxWakeupChannel>();
        builder.Services.AddSingleton<IOutboxDeliverySink>(services =>
            services.GetRequiredService<OutboxWakeupChannel>());
        builder.Services.AddSingleton<OutboxDispatcher>();
        builder.Services.AddHostedService<OutboxDispatchBackgroundService>();
        var logStore = new RedactedLogStore(options.LogDirectoryPath);
        await logStore.InitializeAsync(cancellationToken);
        builder.Services.AddSingleton<IRedactedLogStore>(logStore);

        var app = builder.Build();
        await SqliteSchema.InitializeAsync(options.ConnectionString, cancellationToken);

        app.UseMiddleware<ApiExceptionMiddleware>();
        app.UseMiddleware<LocalApiSecurityMiddleware>();
        app.MapGet("/health/live", () => Results.Ok(new { status = "healthy" }));
        app.MapGet("/health/ready", async (CancellationToken token) =>
        {
            var health = await SqliteSchema.InspectAsync(options.ConnectionString, token);
            return Results.Ok(new
            {
                status = health.IntegrityResult == "ok" ? "ready" : "unhealthy",
                database = new
                {
                    journal_mode = health.JournalMode,
                    foreign_keys = health.ForeignKeysEnabled,
                    synchronous = health.SynchronousMode,
                    schema_version = health.UserVersion,
                    integrity = health.IntegrityResult,
                },
            });
        });
        RagEndpoints.Map(app);
        ConversationEndpoints.Map(app);
        RunEndpoints.Map(app);
        WorkerEndpoints.Map(app);
        OperationsEndpoints.Map(app);
        ModelCatalogEndpoints.Map(app);
        TrainingService.Map(app);
        app.MapGet("/api/v1/model-runtime/status", (RuntimeModelRegistry registry) => registry.Read());
        app.MapPut("/api/v1/model-runtime/workers/{id:guid}", (Guid id, AiOrchestration.Contracts.Models.WorkerModelReportV1 report, RuntimeModelRegistry registry) =>
        {
            registry.Record(id, report);
            return Results.Ok(true);
        });
        await logStore.AppendAsync(
            new RedactedLogWrite(
                DateTimeOffset.UtcNow,
                "information",
                "host",
                "host.initialized",
                "Local Host initialized its protected application services."),
            cancellationToken);
        return app;
    }
}
