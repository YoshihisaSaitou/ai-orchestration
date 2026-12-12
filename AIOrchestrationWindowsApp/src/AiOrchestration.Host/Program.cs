using AiOrchestration.Host;

var options = LocalHostOptions.CreateProduction();
// Hold the file handle for the lifetime of the writer, including endpoint cleanup.
var dataDirectory = Directory.CreateDirectory(Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AiOrchestration"));
using var writer = LocalHostInstance.TryAcquire(dataDirectory.FullName);
if (writer is null)
    return;
await using var app = await LocalHostApplication.BuildAsync(options, args);
await app.StartAsync();
await using var endpointRegistration = await LocalHostEndpointPublisher.PublishAsync(app, options);
await app.WaitForShutdownAsync();

public partial class Program;
