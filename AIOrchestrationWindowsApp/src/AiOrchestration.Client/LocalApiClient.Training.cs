using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Client;

public interface ITrainingClient
{
    Task<TrainingOverviewV1> TrainingAsync(CancellationToken token);
    Task<TrainingJobV1> StartTrainingAsync(TrainingRequestV1 request, string key, CancellationToken token);
    Task<TrainingJobV1> CancelTrainingAsync(string id, CancellationToken token);
}

public sealed partial class LocalApiClient : ITrainingClient
{
    public async Task<TrainingOverviewV1> TrainingAsync(CancellationToken token) =>
        (await SendAsync<TrainingOverviewV1>(HttpMethod.Get, "training", null, null, null, token)).Value;

    public async Task<TrainingJobV1> StartTrainingAsync(TrainingRequestV1 request, string key, CancellationToken token) =>
        (await SendAsync<TrainingJobV1>(HttpMethod.Post, "training", request, key, null, token)).Value;

    public async Task<TrainingJobV1> CancelTrainingAsync(string id, CancellationToken token) =>
        (await SendAsync<TrainingJobV1>(HttpMethod.Post, $"training/{Escape(id)}/cancel", null, null, null, token)).Value;
}
