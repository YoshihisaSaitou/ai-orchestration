using AiOrchestration.Host;

var timing = HostStartupTiming.Start();
using var launch = DesktopLaunch.Parse(args);
if (launch is null && args.Contains("--parallel-start"))
    return;

using var priority = new StartupPriority(launch is not null);
Task<WebApplicationBuilder>? prepared = null;
if (launch is not null)
{
    // Runtime and HTTP configuration only. Do not touch the data directory,
    // bind a socket or publish credentials until Desktop requests startup.
    prepared = Task.Run(() =>
    {
        timing?.Mark("builderStart");
        var builder = LocalHostApplication.CreateBundledBuilder();
        timing?.Mark("builderEnd");
        return builder;
    });
    if (!launch.WaitForActivation(TimeSpan.FromSeconds(30)))
        return;
}

timing?.Mark("activated");
// Hold the file handle for the lifetime of the writer, including endpoint cleanup.
var dataDirectory = Directory.CreateDirectory(Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AiOrchestration"));
using var writer = LocalHostInstance.TryAcquire(dataDirectory.FullName);
if (writer is null)
    return;
timing?.Mark("writer");
var options = LocalHostOptions.CreateProduction();
timing?.Mark("options");
await using var app = await LocalHostApplication.BuildCoreAsync(options, args, prepared, timing: timing);
await app.StartAsync();
timing?.Mark("listening");
await using var endpointRegistration = await LocalHostEndpointPublisher.PublishAsync(app, options);
timing?.Mark("published");
priority.Restore();
timing?.Report();
await app.WaitForShutdownAsync();

public partial class Program;
