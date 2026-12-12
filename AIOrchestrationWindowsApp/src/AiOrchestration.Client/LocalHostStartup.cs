namespace AiOrchestration.Client;

public static class LocalHostStartup
{
    public static async Task<LocalApiClient> ConnectAsync(HttpClient httpClient, Action startHost,
        string? endpointFilePath = null, CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var endpointPath = endpointFilePath ?? LocalHostDiscovery.GetDefaultEndpointFilePath();
        var launchRequested = false;
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                try
                {
                    return await LocalHostDiscovery.ConnectAsync(httpClient, endpointPath, deadline.Token)
                        .ConfigureAwait(false);
                }
                catch (LocalHostDiscoveryException error) when (CanStartHost(error))
                {
                    if (!launchRequested)
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                        startHost();
                        launchRequested = true;
                    }
                }
                // The Host creates and protects the directory before atomically publishing the endpoint.
                do
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(200), deadline.Token).ConfigureAwait(false);
                } while (!File.Exists(endpointPath));
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LocalHostDiscoveryException("LOCAL_HOST_START_TIMEOUT",
                "Local Host の起動を確認できませんでした。「接続」で再試行してください。");
        }
    }

    private static bool CanStartHost(LocalHostDiscoveryException error) => error.Code switch
    {
        "LOCAL_ENDPOINT_UNAVAILABLE" => error.InnerException is FileNotFoundException or DirectoryNotFoundException,
        "LOCAL_ENDPOINT_STALE" => error.InnerException is null or ArgumentException,
        _ => false,
    };
}
