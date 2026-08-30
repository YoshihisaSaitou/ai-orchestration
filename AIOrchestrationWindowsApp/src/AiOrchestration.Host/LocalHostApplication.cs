using System.Net;
using AiOrchestration.Application.Common;
using AiOrchestration.Application.Conversations;
using AiOrchestration.Application.Ports;
using AiOrchestration.Application.Routing;
using AiOrchestration.Application.Runs;
using AiOrchestration.Domain.Routing;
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
        builder.Services.AddSingleton<IClock, SystemClock>();
        builder.Services.AddSingleton<IEntityIdGenerator, VersionSevenEntityIdGenerator>();
        builder.Services.AddSingleton<ConversationService>();
        builder.Services.AddSingleton<IdempotencyExecutor>();
        builder.Services.AddSingleton<RunService>();
        builder.Services.AddSingleton<WorkerQueueService>();
        builder.Services.AddSingleton<IRoutingPolicy, DeterministicRoutingPolicyV1>();
        builder.Services.AddSingleton<RoutingDecisionService>();
        builder.Services.AddSingleton<PlanCommitService>();
        builder.Services.AddSingleton<TaskAttemptService>();
        builder.Services.AddSingleton<RunTaskOutcomeService>();
        builder.Services.AddSingleton<CriticReviewService>();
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
        ConversationEndpoints.Map(app);
        RunEndpoints.Map(app);
        WorkerEndpoints.Map(app);
        OperationsEndpoints.Map(app);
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
