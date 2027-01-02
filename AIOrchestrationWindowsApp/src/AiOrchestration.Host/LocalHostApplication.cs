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
using AiOrchestration.Infrastructure.Tools;
using AiOrchestration.Application.Rag;

namespace AiOrchestration.Host;

public static class LocalHostApplication
{
    // The standalone launcher starts a hidden, local HTTP-only server. Keep the
    // normal framework defaults for direct launches and custom hosting profiles.
    internal static WebApplicationBuilder CreateBundledBuilder()
    {
        if (Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") is not null ||
            Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") is not null)
            return WebApplication.CreateSlimBuilder();

        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            ContentRootPath = Directory.GetCurrentDirectory(),
        });
        builder.Configuration
            .AddEnvironmentVariables("ASPNETCORE_")
            .AddEnvironmentVariables("DOTNET_")
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile("appsettings.Production.json", optional: true)
            .AddEnvironmentVariables();

        // Delegate customized host restrictions and bindings to the standard pipeline.
        if (builder.Configuration["AllowedHosts"] is not (null or "*") ||
            builder.Configuration.GetSection("Kestrel").Exists())
            return WebApplication.CreateSlimBuilder();

        builder.WebHost.UseKestrelCore();
        builder.Services.AddRoutingCore();
        return builder;
    }

    public static Task<WebApplication> BuildAsync(
        LocalHostOptions options,
        string[]? args = null,
        CancellationToken cancellationToken = default,
        IWebSearch? webSearch = null) =>
        BuildCoreAsync(options, args, null, cancellationToken, webSearch);

    internal static async Task<WebApplication> BuildCoreAsync(
        LocalHostOptions options,
        string[]? args,
        Task<WebApplicationBuilder>? prepared,
        CancellationToken cancellationToken = default,
        IWebSearch? webSearch = null,
        HostStartupTiming? timing = null)
    {
        options.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        var logStore = new RedactedLogStore(options.LogDirectoryPath);
        async Task<WebApplicationBuilder> RegisterServicesAsync()
        {
            var builder = prepared is null ? WebApplication.CreateSlimBuilder(args ?? []) : await prepared;
            timing?.Mark("servicesStart");
            ConfigureServices(options, builder, webSearch);
            builder.Services.AddSingleton<IRedactedLogStore>(logStore);
            timing?.Mark("servicesEnd");
            return builder;
        }

        var services = Task.Run(RegisterServicesAsync, cancellationToken);

        async Task InitializeStorageAsync()
        {
            // The database must stay untouched if service configuration or protected log recovery fails.
            timing?.Mark("logsStart");
            await logStore.InitializeAsync(cancellationToken);
            timing?.Mark("logsEnd");
            await services;
            cancellationToken.ThrowIfCancellationRequested();
            timing?.Mark("databaseStart");
            await SqliteSchema.InitializeAsync(options.ConnectionString, cancellationToken);
            timing?.Mark("databaseEnd");
        }

        // Only register the store here. No hosted service or request can use it until
        // both tasks finish and the caller starts Kestrel.
        WebApplication? app = null;
        async Task<WebApplication> BuildServerAsync()
        {
            var builder = await services;
            cancellationToken.ThrowIfCancellationRequested();
            timing?.Mark("buildStart");
            app = builder.Build();
            timing?.Mark("buildEnd");
            MapEndpoints(app, options);
            timing?.Mark("mapped");
            foreach (var source in ((IEndpointRouteBuilder)app).DataSources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _ = source.Endpoints;
            }

            timing?.Mark("routes");
            return app;
        }

        try
        {
            // Always observe service registration, even on cancellation during log recovery.
            var server = Task.Run(BuildServerAsync);
            await Task.WhenAll(server, InitializeStorageAsync());
            cancellationToken.ThrowIfCancellationRequested();
            timing?.Mark("appendStart");
            await logStore.AppendAsync(
                new RedactedLogWrite(
                    DateTimeOffset.UtcNow,
                    "information",
                    "host",
                    "host.initialized",
                    "Local Host initialized its protected application services."),
                cancellationToken);
            timing?.Mark("initialized");
            return await server;
        }
        catch
        {
            if (app is not null)
            {
                await app.DisposeAsync();
            }

            logStore.Dispose();
            throw;
        }
    }

    private static void MapEndpoints(WebApplication app, LocalHostOptions options)
    {
        app.UseMiddleware<ApiExceptionMiddleware>();
        app.UseMiddleware<LocalApiSecurityMiddleware>();
        // Keep the first liveness probe independent of runtime JSON metadata discovery.
        app.MapGet("/health/live", () => Results.Text("""{"status":"healthy"}""", "application/json"));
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
    }

    private static void ConfigureServices(
        LocalHostOptions options, WebApplicationBuilder builder, IWebSearch? webSearch)
    {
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
        builder.Services.AddSingleton<IWebSearch>(s => webSearch ?? new DuckDuckGoSearch(
            DuckDuckGoSearch.CreateClient(), s.GetRequiredService<IClock>()));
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
    }
}
