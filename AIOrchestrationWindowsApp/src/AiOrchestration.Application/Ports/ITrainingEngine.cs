using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Application.Ports;

public interface ITrainingEngine
{
    string[] Bases();
    bool Configured { get; }
    Task SaveAsync(TrainingJobV1 job, byte[] input, CancellationToken token);
    Task<TrainingJobV1> PrepareAsync(TrainingJobV1 job, Func<int, Task> progress, CancellationToken token);
    void Publish(TrainingJobV1 job);
    Task<bool> IsPublishedAsync(TrainingJobV1 job, CancellationToken token);
}
