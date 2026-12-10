using AiOrchestration.Contracts.Runs;

namespace AiOrchestration.Application.Ports;

public interface IJudgeRepository
{
    Task<JudgeContextV1> ReadJudgeContextAsync(string work, WorkerRoutingRequestV1 request, CancellationToken ct);
    Task<JudgeOutcomeV1> CommitJudgeAsync(string work, JudgeResultV1 result, CancellationToken ct);
}
