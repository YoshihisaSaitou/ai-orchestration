namespace AiOrchestration.Client;

public static class LocalHostStartup
{
    // Start discovery once, before the first window is ready to consume the connection.
    public static Func<CancellationToken, Task<ILocalApiClient>> PrepareConnection(
        HttpClient httpClient, Action startHost, CancellationToken lifetime, string? endpointFilePath = null)
    {
        Task<LocalApiClient>? initial = StartAsync(lifetime);
        // Closing the app before Loaded must not leave an unobserved discovery failure.
        _ = initial.ContinueWith(static failed => { _ = failed.Exception; },
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        return async token =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
            linked.Token.ThrowIfCancellationRequested();
            // A manual retry must revalidate the endpoint rather than replay a failed task.
            var connection = Interlocked.Exchange(ref initial, null) ?? StartAsync(linked.Token);
            return await connection.WaitAsync(linked.Token).ConfigureAwait(false);
        };

        Task<LocalApiClient> StartAsync(CancellationToken token) =>
            Task.Run(() => ConnectAsync(httpClient, startHost, endpointFilePath, token), token);
    }

    public static async Task<LocalApiClient> ConnectAsync(HttpClient httpClient, Action startHost,
        string? endpointFilePath = null, CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var endpointPath = endpointFilePath ?? LocalHostDiscovery.GetDefaultEndpointFilePath();
        var launchRequested = false;
        var retriedLiveness = false;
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
                catch (LocalHostDiscoveryException error) when (
                    launchRequested && !retriedLiveness && !deadline.IsCancellationRequested &&
                    error is { Code: "LOCAL_HOST_UNHEALTHY", InnerException: OperationCanceledException })
                {
                    // Only a newly launched Host can need a second probe. Re-read the
                    // protected endpoint and validate its process again within the same deadline.
                    retriedLiveness = true;
                }
                catch (LocalHostDiscoveryException error) when (CanStartHost(error))
                {
                    var lastWrite = LastWriteTime(endpointPath);
                    if (!launchRequested)
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                        startHost();
                        launchRequested = true;
                    }

                    // Only a hint: always revalidate the endpoint, even on a coarse file system
                    // where an atomic replacement can retain the previous timestamp.
                    for (var poll = 1; ; poll++)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(25), deadline.Token).ConfigureAwait(false);
                        // The Host can still be securing the directory until the file is published.
                        if (File.Exists(endpointPath) && (poll >= 8 || LastWriteTime(endpointPath) != lastWrite))
                            break;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LocalHostDiscoveryException("LOCAL_HOST_START_TIMEOUT",
                "Local Host の起動を確認できませんでした。「接続」で再試行してください。");
        }
    }

    private static DateTime? LastWriteTime(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static bool CanStartHost(LocalHostDiscoveryException error) => error.Code switch
    {
        "LOCAL_ENDPOINT_UNAVAILABLE" => error.InnerException is FileNotFoundException or DirectoryNotFoundException,
        "LOCAL_ENDPOINT_STALE" => error.InnerException is null or ArgumentException,
        _ => false,
    };
}
