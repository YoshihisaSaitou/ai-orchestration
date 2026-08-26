using AiOrchestration.Orchestrator.Worker;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSingleton(new HttpClient());
builder.Services.AddSingleton(new OrchestrationWorkerOptions(
    builder.Configuration["OrchestrationWorker:EndpointFilePath"],
    LeaseDurationSeconds: 30,
    IdlePollInterval: TimeSpan.FromSeconds(1)));
builder.Services.AddHostedService<OrchestrationWorker>();

var host = builder.Build();
host.Run();
