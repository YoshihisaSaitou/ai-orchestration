using System.Diagnostics;
using System.Text.Json;
using AiOrchestration.Contracts.Api;
using AiOrchestration.Contracts.Security;

namespace AiOrchestration.Host;

public static class LocalHostEndpointPublisher
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    public static async Task<LocalHostEndpointRegistration> PublishAsync(
        WebApplication app,
        LocalHostOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        var addresses = app.Urls.Select(address => new Uri(address, UriKind.Absolute)).ToArray();
        if (addresses.Length != 1 || !IsIpv4Loopback(addresses[0]))
        {
            throw new InvalidOperationException("The Local Host must have exactly one active IPv4 loopback address before endpoint publication.");
        }

        var endpointPath = Path.GetFullPath(options.EndpointFilePath);
        var endpointDirectory = Path.GetDirectoryName(endpointPath)
            ?? throw new InvalidOperationException("The endpoint file must have a parent directory.");
        CurrentUserFileAccess.EnsureProtectedDirectory(endpointDirectory);

        var tokenReference = $"session-{Guid.CreateVersion7():N}.token";
        var tokenPath = Path.Combine(endpointDirectory, tokenReference);
        await WriteProtectedFileAtomicallyAsync(tokenPath, options.SessionToken, cancellationToken);

        var process = Process.GetCurrentProcess();
        var endpoint = new LocalHostEndpointV1(
            new Uri(addresses[0], "/api/v1/").AbsoluteUri,
            process.Id,
            process.StartTime.ToUniversalTime(),
            tokenReference,
            LocalHostOptions.CurrentApiVersion);

        var previousTokenPath = TryResolveExistingTokenPath(endpointPath, endpointDirectory);
        try
        {
            var json = JsonSerializer.Serialize(endpoint, JsonOptions);
            await WriteProtectedFileAtomicallyAsync(endpointPath, json, cancellationToken);
        }
        catch
        {
            TryDelete(tokenPath);
            throw;
        }

        if (previousTokenPath is not null
            && !string.Equals(previousTokenPath, tokenPath, StringComparison.OrdinalIgnoreCase))
        {
            TryDelete(previousTokenPath);
        }

        return new LocalHostEndpointRegistration(endpointPath, tokenPath, tokenReference);
    }

    private static async Task WriteProtectedFileAtomicallyAsync(
        string destinationPath,
        string content,
        CancellationToken cancellationToken)
    {
        var temporaryPath = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             bufferSize: 4096,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            await using (var writer = new StreamWriter(stream, leaveOpen: true))
            {
                await writer.WriteAsync(content.AsMemory(), cancellationToken);
                await writer.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            CurrentUserFileAccess.ProtectFile(temporaryPath);
            // Windows can deny replacement while another client has the old endpoint open.
            for (var attempt = 0; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    File.Move(temporaryPath, destinationPath, overwrite: true);
                    break;
                }
                catch (Exception error) when (attempt < 20
                    && error is IOException or UnauthorizedAccessException
                    && (error.HResult & 0xffff) is 5 or 32 or 33)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
                }
            }
        }
        finally
        {
            TryDelete(temporaryPath);
        }
    }

    private static string? TryResolveExistingTokenPath(string endpointPath, string endpointDirectory)
    {
        try
        {
            if (!File.Exists(endpointPath))
            {
                return null;
            }

            var endpoint = JsonSerializer.Deserialize<LocalHostEndpointV1>(File.ReadAllText(endpointPath), JsonOptions);
            return endpoint is not null && IsSafeTokenReference(endpoint.TokenRef)
                ? Path.Combine(endpointDirectory, endpoint.TokenRef)
                : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static bool IsSafeTokenReference(string value) =>
        !string.IsNullOrWhiteSpace(value)
        && string.Equals(Path.GetFileName(value), value, StringComparison.Ordinal)
        && value.Length == 46
        && value.StartsWith("session-", StringComparison.Ordinal)
        && value.EndsWith(".token", StringComparison.Ordinal)
        && IsLowerHex(value.AsSpan(8, 32));

    private static bool IsLowerHex(ReadOnlySpan<char> value)
    {
        foreach (var character in value)
        {
            if (!(character is >= '0' and <= '9' or >= 'a' and <= 'f'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsIpv4Loopback(Uri address) =>
        address.Scheme == Uri.UriSchemeHttp
        && System.Net.IPAddress.TryParse(address.Host, out var parsed)
        && parsed.Equals(System.Net.IPAddress.Loopback);

    internal static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

public sealed class LocalHostEndpointRegistration(
    string endpointPath,
    string tokenPath,
    string tokenReference) : IAsyncDisposable
{
    private int _disposed;

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        try
        {
            if (File.Exists(endpointPath))
            {
                var endpoint = JsonSerializer.Deserialize<LocalHostEndpointV1>(File.ReadAllText(endpointPath));
                if (endpoint is not null
                    && string.Equals(endpoint.TokenRef, tokenReference, StringComparison.Ordinal))
                {
                    LocalHostEndpointPublisher.TryDelete(endpointPath);
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        catch (JsonException)
        {
        }

        LocalHostEndpointPublisher.TryDelete(tokenPath);
        return ValueTask.CompletedTask;
    }
}
