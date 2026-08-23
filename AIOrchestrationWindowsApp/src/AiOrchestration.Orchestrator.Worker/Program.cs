using AiOrchestration.Orchestrator.Worker;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddHostedService<OrchestrationWorker>();

var host = builder.Build();
host.Run();
