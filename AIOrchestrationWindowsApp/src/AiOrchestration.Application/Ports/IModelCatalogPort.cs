using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Application.Ports;

public interface IModelCatalogPort
{
    Task<CatalogPageV1> SearchAsync(CatalogQueryV1 query, CancellationToken token);
    Task<CatalogDetailV1> GetAsync(string repository, string? commit, bool includeReadme, CancellationToken token);
}

public interface IModelDownloadPort
{
    Task<CatalogSavedV1> DownloadAsync(string repository, CatalogDownloadV1 request, CancellationToken token);
}

public sealed class CatalogException(string code, string message, int status, bool retryable = false) : Exception(message)
{
    public string Code { get; } = code;
    public int Status { get; } = status;
    public bool Retryable { get; } = retryable;
}
