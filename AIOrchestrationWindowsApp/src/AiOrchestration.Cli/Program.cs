using AiOrchestration.Client;

namespace AiOrchestration.Cli;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var httpClient = new HttpClient();
        using var console = new SystemCliConsole();
        var application = new CliApplication(
            async token => await LocalHostDiscovery.ConnectAsync(httpClient, cancellationToken: token),
            console);
        return await application.RunAsync(args, CancellationToken.None);
    }
}
