using AiOrchestration.Infrastructure.Models;

namespace AiOrchestration.Runtime.Compatibility;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;
        var application = new CompatibilityApplication(
            options =>
            {
                var runtime = options.ApiKeyFilePath is null
                    ? new OpenAiCompatibleLocalModelRuntime(options.Endpoint)
                    : new OpenAiCompatibleLocalModelRuntime(
                        options.Endpoint,
                        new RuntimeApiKeyFileAuthorization(options.ApiKeyFilePath));
                return new RuntimeSession(runtime, runtime, runtime);
            },
            Console.Out,
            Console.Error);
        try
        {
            return await application.RunAsync(args, cancellation.Token);
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }
}
