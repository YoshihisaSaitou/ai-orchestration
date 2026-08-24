using AiOrchestration.Host;

var options = LocalHostOptions.CreateProduction();
await using var app = await LocalHostApplication.BuildAsync(options, args);
await app.StartAsync();
await using var endpointRegistration = await LocalHostEndpointPublisher.PublishAsync(app, options);
await app.WaitForShutdownAsync();

public partial class Program;
