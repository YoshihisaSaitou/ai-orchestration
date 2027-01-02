using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiOrchestration.Contracts.Api;
using AiOrchestration.Contracts.Security;

namespace AiOrchestration.Client;

public sealed class LocalHostDiscoveryException(string code, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public string Code { get; } = code;
}

public static class LocalHostDiscovery
{
    public static string GetDefaultEndpointFilePath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AiOrchestration",
        "config",
        "endpoint.json");

    public static async Task<LocalApiClient> ConnectAsync(
        HttpClient httpClient,
        string? endpointFilePath = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        var endpointPath = Path.GetFullPath(endpointFilePath ?? GetDefaultEndpointFilePath());

        LocalHostEndpointV1 endpoint;
        try
        {
            CurrentUserFileAccess.DemandProtectedDirectoryForCurrentUser(
                Path.GetDirectoryName(endpointPath)
                ?? throw new IOException("The endpoint file does not have a parent directory."));
            CurrentUserFileAccess.DemandProtectedFileForCurrentUser(endpointPath);
            await using var stream = new FileStream(
                endpointPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            endpoint = await JsonSerializer.DeserializeAsync(stream,
                LocalHostEndpointJsonContext.Default.LocalHostEndpointV1, cancellationToken)
                ?? throw new JsonException("The endpoint file is empty.");
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new LocalHostDiscoveryException(
                "LOCAL_ENDPOINT_NOT_PROTECTED",
                "The Local Host endpoint file is not protected for the current user.",
                exception);
        }
        catch (IOException exception)
        {
            throw new LocalHostDiscoveryException(
                "LOCAL_ENDPOINT_UNAVAILABLE",
                "The Local Host endpoint file is unavailable.",
                exception);
        }
        catch (JsonException exception)
        {
            throw new LocalHostDiscoveryException(
                "LOCAL_ENDPOINT_INVALID",
                "The Local Host endpoint file is invalid.",
                exception);
        }

        var baseAddress = ValidateEndpoint(endpoint);
        var tokenPath = ResolveTokenPath(endpointPath, endpoint.TokenRef);
        ValidateProcess(endpoint);
        await ValidateHealthAsync(httpClient, baseAddress, cancellationToken);

        string token;
        try
        {
            CurrentUserFileAccess.DemandProtectedDirectoryForCurrentUser(
                Path.GetDirectoryName(tokenPath)
                ?? throw new IOException("The token reference does not have a parent directory."));
            CurrentUserFileAccess.DemandProtectedFileForCurrentUser(tokenPath);
            token = await File.ReadAllTextAsync(tokenPath, cancellationToken);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new LocalHostDiscoveryException(
                "LOCAL_TOKEN_NOT_PROTECTED",
                "The Local Host token reference is not protected for the current user.",
                exception);
        }
        catch (IOException exception)
        {
            throw new LocalHostDiscoveryException(
                "LOCAL_TOKEN_UNAVAILABLE",
                "The Local Host token reference is unavailable.",
                exception);
        }

        if (Encoding.UTF8.GetByteCount(token) < 32)
        {
            throw new LocalHostDiscoveryException(
                "LOCAL_TOKEN_INVALID",
                "The Local Host token reference is invalid.");
        }

        return new LocalApiClient(httpClient, baseAddress, token);
    }

    private static Uri ValidateEndpoint(LocalHostEndpointV1 endpoint)
    {
        if (endpoint.ProcessId <= 0
            || endpoint.StartedAt == default
            || !string.Equals(endpoint.ApiVersion, "v1", StringComparison.Ordinal)
            || !Uri.TryCreate(endpoint.BaseUrl, UriKind.Absolute, out var baseAddress)
            || !string.Equals(baseAddress.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || !IPAddress.TryParse(baseAddress.Host, out var address)
            || !address.Equals(IPAddress.Loopback)
            || !string.Equals(baseAddress.AbsolutePath, "/api/v1/", StringComparison.Ordinal)
            || baseAddress.UserInfo.Length > 0
            || baseAddress.Query.Length > 0
            || baseAddress.Fragment.Length > 0)
        {
            throw new LocalHostDiscoveryException(
                "LOCAL_ENDPOINT_INVALID",
                "The Local Host endpoint metadata is invalid.");
        }

        return baseAddress;
    }

    private static void ValidateProcess(LocalHostEndpointV1 endpoint)
    {
        try
        {
            using var process = Process.GetProcessById(endpoint.ProcessId);
            var difference = (process.StartTime.ToUniversalTime() - endpoint.StartedAt.UtcDateTime).Duration();
            if (process.HasExited || difference > TimeSpan.FromSeconds(1))
            {
                throw new LocalHostDiscoveryException(
                    "LOCAL_ENDPOINT_STALE",
                    "The Local Host endpoint belongs to a stale process lifecycle.");
            }
        }
        catch (ArgumentException exception)
        {
            throw new LocalHostDiscoveryException(
                "LOCAL_ENDPOINT_STALE",
                "The Local Host process is not running.",
                exception);
        }
        catch (InvalidOperationException exception)
        {
            throw new LocalHostDiscoveryException(
                "LOCAL_ENDPOINT_STALE",
                "The Local Host process identity could not be validated.",
                exception);
        }
        catch (Win32Exception exception)
        {
            throw new LocalHostDiscoveryException(
                "LOCAL_ENDPOINT_STALE",
                "The Local Host process identity could not be validated.",
                exception);
        }
    }

    private static async Task ValidateHealthAsync(
        HttpClient httpClient,
        Uri baseAddress,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var healthAddress = new Uri(baseAddress.GetLeftPart(UriPartial.Authority) + "/health/live");
            using var response = await httpClient.GetAsync(healthAddress, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                throw new LocalHostDiscoveryException(
                    "LOCAL_HOST_UNHEALTHY",
                    "The Local Host liveness check did not succeed.");
            }

            var health = await response.Content.ReadFromJsonAsync(
                LocalHostHealthJsonContext.Default.LocalHostHealth, timeout.Token);
            if (!string.Equals(health?.Status, "healthy", StringComparison.Ordinal))
            {
                throw new LocalHostDiscoveryException(
                    "LOCAL_HOST_UNHEALTHY",
                    "The Local Host liveness response is invalid.");
            }
        }
        catch (LocalHostDiscoveryException)
        {
            throw;
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LocalHostDiscoveryException(
                "LOCAL_HOST_UNHEALTHY",
                "The Local Host liveness check timed out.",
                exception);
        }
        catch (HttpRequestException exception)
        {
            throw new LocalHostDiscoveryException(
                "LOCAL_HOST_UNHEALTHY",
                "The Local Host liveness check failed.",
                exception);
        }
        catch (JsonException exception)
        {
            throw new LocalHostDiscoveryException(
                "LOCAL_HOST_UNHEALTHY",
                "The Local Host liveness response is invalid.",
                exception);
        }
    }

    private static string ResolveTokenPath(string endpointPath, string tokenReference)
    {
        if (string.IsNullOrWhiteSpace(tokenReference)
            || !string.Equals(Path.GetFileName(tokenReference), tokenReference, StringComparison.Ordinal)
            || tokenReference.Length != 46
            || !tokenReference.StartsWith("session-", StringComparison.Ordinal)
            || !tokenReference.EndsWith(".token", StringComparison.Ordinal)
            || !IsLowerHex(tokenReference.AsSpan(8, 32)))
        {
            throw new LocalHostDiscoveryException(
                "LOCAL_TOKEN_REFERENCE_INVALID",
                "The Local Host token reference is invalid.");
        }

        return Path.Combine(
            Path.GetDirectoryName(endpointPath)
                ?? throw new LocalHostDiscoveryException(
                    "LOCAL_ENDPOINT_INVALID",
                    "The Local Host endpoint path is invalid."),
            tokenReference);
    }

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
}

internal sealed record LocalHostHealth(string Status);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(LocalHostHealth))]
internal partial class LocalHostHealthJsonContext : JsonSerializerContext { }
