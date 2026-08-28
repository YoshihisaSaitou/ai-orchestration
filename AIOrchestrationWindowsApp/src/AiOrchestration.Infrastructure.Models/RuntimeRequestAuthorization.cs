using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using AiOrchestration.Contracts.Security;

namespace AiOrchestration.Infrastructure.Models;

public interface IRuntimeRequestAuthorization
{
    ValueTask ApplyAsync(HttpRequestMessage request, CancellationToken cancellationToken);
}

public sealed class RuntimeCredentialFileException(Exception? innerException = null)
    : Exception("The Runtime credential file is invalid.", innerException);

public sealed class RuntimeApiKeyFileAuthorization(string apiKeyFilePath) : IRuntimeRequestAuthorization
{
    private const int ApiKeyCharacters = 43;
    private const int MaximumFileBytes = 128;
    private readonly string _apiKeyFilePath = ValidatePath(apiKeyFilePath);

    public async ValueTask ApplyAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            CurrentUserFileAccess.DemandProtectedDirectoryForCurrentUser(
                Path.GetDirectoryName(_apiKeyFilePath)
                ?? throw new UnauthorizedAccessException("The Runtime credential directory is unavailable."));
            CurrentUserFileAccess.DemandProtectedFileForCurrentUser(_apiKeyFilePath);

            var file = new FileInfo(_apiKeyFilePath);
            if (!file.Exists || file.Length is < 1 or > MaximumFileBytes)
            {
                throw new UnauthorizedAccessException("The Runtime credential file is invalid.");
            }

            var bytes = new byte[checked((int)file.Length)];
            try
            {
                await using var stream = new FileStream(
                    _apiKeyFilePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 128,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                await stream.ReadExactlyAsync(bytes, cancellationToken);
                if (stream.ReadByte() != -1)
                {
                    throw new UnauthorizedAccessException("The Runtime credential file is invalid.");
                }

                var text = Encoding.ASCII.GetString(bytes);
                var value = text.EndsWith("\r\n", StringComparison.Ordinal)
                    ? text[..^2]
                    : text.EndsWith('\n')
                        ? text[..^1]
                        : text;
                if (value.Length != ApiKeyCharacters
                    || value.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_'))
                    || value.Contains('\n', StringComparison.Ordinal)
                    || value.Contains('\r', StringComparison.Ordinal))
                {
                    throw new UnauthorizedAccessException("The Runtime credential file is invalid.");
                }

                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", value);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            throw new RuntimeCredentialFileException(exception);
        }
    }

    private static string ValidatePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path))
        {
            throw new ArgumentException("The Runtime credential path must be absolute.", nameof(path));
        }

        return Path.GetFullPath(path);
    }
}

internal sealed class RuntimeApiKeyFileLease : IAsyncDisposable
{
    private int _disposed;

    private RuntimeApiKeyFileLease(string filePath)
    {
        FilePath = filePath;
    }

    internal string FilePath { get; }

    internal static async Task<RuntimeApiKeyFileLease> CreateAsync(
        string directoryPath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        if (!Path.IsPathFullyQualified(directoryPath))
        {
            throw new ArgumentException("The Runtime credential directory must be absolute.", nameof(directoryPath));
        }

        var directory = Path.GetFullPath(directoryPath);
        CurrentUserFileAccess.EnsureProtectedDirectory(directory);
        CurrentUserFileAccess.DemandProtectedDirectoryForCurrentUser(directory);

        var filePath = Path.Combine(
            directory,
            $"runtime-api-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}.key");
        var randomBytes = RandomNumberGenerator.GetBytes(32);
        byte[]? encodedBytes = null;
        try
        {
            var value = Convert.ToBase64String(randomBytes)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
            encodedBytes = Encoding.ASCII.GetBytes(value + "\n");
            await using (var stream = new FileStream(
                             filePath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.Read,
                             bufferSize: 128,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(encodedBytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            CurrentUserFileAccess.ProtectFile(filePath);
            CurrentUserFileAccess.DemandProtectedFileForCurrentUser(filePath);
            return new RuntimeApiKeyFileLease(filePath);
        }
        catch
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }

            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(randomBytes);
            if (encodedBytes is not null)
            {
                CryptographicOperations.ZeroMemory(encodedBytes);
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && File.Exists(FilePath))
        {
            File.Delete(FilePath);
        }

        return ValueTask.CompletedTask;
    }
}
