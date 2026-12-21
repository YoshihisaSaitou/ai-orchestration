using AiOrchestration.Client;
using AiOrchestration.Contracts.Models;
using AiOrchestration.Application.Runs;
using AiOrchestration.Contracts.Runs;

namespace AiOrchestration.Orchestrator.Worker;

public sealed record OrchestrationWorkerOptions(
    string? EndpointFilePath,
    int LeaseDurationSeconds,
    TimeSpan IdlePollInterval,
    WorkerGenerationOptions? Generation = null,
    PlannerGenerationOptions? Planner = null,
    CriticGenerationOptions? Critic = null,
    VerifierExecutionOptions? Verifier = null,
    bool JudgeEnabled = false)
{
    public bool FastQueuePolling { get; init; } = true;

    // Shorten successful empty polls only. Connection and processing errors retain the full backoff.
    internal TimeSpan EmptyQueueDelay =>
        FastQueuePolling && Generation?.Enabled == true && IdlePollInterval > TimeSpan.FromMilliseconds(250)
            ? TimeSpan.FromMilliseconds(250)
            : IdlePollInterval;
}

public sealed record VerifierExecutionOptions(bool Enabled);

// One lease, sequential model calls. Only the adviser's history write can overlap the next inference.
internal sealed class LeaseModelUsage(Func<WorkerActivityV1, LoadedModelV1, CancellationToken, Task> send)
{
    private Task pending = Task.CompletedTask;

    public async Task ReportAsync(WorkerActivityV1 activity, LoadedModelV1 model, CancellationToken token)
    {
        await pending;
        token.ThrowIfCancellationRequested();
        var report = send(activity, model, token);
        if (activity.AgentName is null)
            await report;
        else
            pending = report;
    }

    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken token)
    {
        try
        {
            return await operation(token);
        }
        finally
        {
            // Keep lease renewal active even if generation failed before the next report.
            await pending;
        }
    }
}

public sealed class OrchestrationWorker(
    HttpClient httpClient,
    OrchestrationWorkerOptions options,
    TaskGenerationExecutor generationExecutor,
    PlannerGenerationExecutor plannerExecutor,
    CriticGenerationExecutor criticExecutor,
    DeterministicVerifierExecutor verifierExecutor,
    ILogger<OrchestrationWorker> logger,
    JudgeExecutor? judgeExecutor = null,
    SwitchableRuntime? switchable = null) : BackgroundService
{
    private readonly string _workerId = $"worker_{Guid.CreateVersion7():N}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var client = await LocalHostDiscovery.ConnectAsync(
                    httpClient,
                    options.EndpointFilePath,
                    stoppingToken);
                if (switchable != null) await switchable.ProcessSelectionAsync(client, stoppingToken);
                var workTypes = GetRequestedWorkTypes();
                var request = new WorkerLeaseRequestV1(
                    _workerId,
                    options.LeaseDurationSeconds,
                    workTypes,
                    SupportsRoleModels: switchable != null || workTypes is ["run.verify.v1"],
                    SupportsAgentSelection: true,
                    SupportsUserAgents: options.Generation?.Enabled == true);
                var acquired = await client.AcquireWorkerWorkAsync(request, stoppingToken);
                if (switchable != null)
                {
                    var session = switchable.Current;
                    await switchable.Warmup.OnPollAsync(acquired.Value.WorkItem == null, options.Generation,
                        session, session?.Identity.ModelId, session?.MultiPromptCacheEnabled == true, stoppingToken);
                }
                if (acquired.Value.WorkItem is null)
                {
                    await Task.Delay(options.EmptyQueueDelay, stoppingToken);
                    continue;
                }

                var workItem = acquired.Value.WorkItem;
                if (workItem.WorkType == "run.judge.v1" && judgeExecutor is not null)
                {
                    var context = await client.ReadJudgeContextAsync(workItem.WorkItemId,
                        new(_workerId, workItem.RunId, workItem.RunVersion), stoppingToken);
                    var judge = Assigned(workItem.RoleModels?.Judge) is { } model
                        ? new JudgeExecutor(model, model.ModelId) : judgeExecutor;
                    var result = await RunWithLeaseRenewalAsync(client, workItem.WorkItemId, request,
                        ct => judge.ExecuteAsync(_workerId, workItem, context.Value, ct), stoppingToken);
                    await client.CommitJudgeAsync(workItem.WorkItemId, result with
                    {
                        GenerationModel = switchable?.GenerationFor(workItem.RunId, "judge")
                    }, stoppingToken);
                    continue;
                }
                if (string.Equals(workItem.WorkType, "run.verify.v1", StringComparison.Ordinal))
                {
                    if (options.Verifier?.Enabled != true)
                    {
                        logger.LogWarning(
                            "Verifier execution is disabled for verifying Run {RunId}; retaining the Lease without reading protected context.",
                            workItem.RunId);
                        await HoldLeaseAsync(client, workItem.WorkItemId, request, stoppingToken);
                        continue;
                    }

                    await ExecuteVerifierAsync(client, workItem, stoppingToken);
                    continue;
                }

                if (string.Equals(workItem.WorkType, "run.review.v1", StringComparison.Ordinal))
                {
                    if (options.Critic?.Enabled != true)
                    {
                        logger.LogWarning(
                            "Critic generation is disabled for reviewing Run {RunId}; retaining the Lease without invoking a Runtime.",
                            workItem.RunId);
                        await HoldLeaseAsync(client, workItem.WorkItemId, request, stoppingToken);
                        continue;
                    }

                    await ExecuteCriticAsync(client, workItem, request, stoppingToken);
                    continue;
                }

                if (string.Equals(workItem.RunState, "executing", StringComparison.Ordinal))
                {
                    if (options.Generation?.Enabled != true)
                    {
                        logger.LogWarning(
                            "Worker generation is disabled for executing Run {RunId}; retaining the Lease without acquiring a Task.",
                            workItem.RunId);
                        await HoldLeaseAsync(client, workItem.WorkItemId, request, stoppingToken);
                        continue;
                    }

                    await ExecuteTasksAsync(client, workItem, request, stoppingToken);
                    continue;
                }

                var currentState = workItem.RunState;
                var currentVersion = workItem.RunVersion;
                if (string.Equals(workItem.RunState, "accepted", StringComparison.Ordinal))
                {
                    var started = await client.StartWorkerRoutingAsync(
                        workItem.WorkItemId,
                        new WorkerRoutingRequestV1(_workerId, workItem.RunId, workItem.RunVersion),
                        stoppingToken);
                    currentState = started.Value.State;
                    currentVersion = started.Value.Version;
                }

                if (string.Equals(workItem.RunState, "accepted", StringComparison.Ordinal)
                    || string.Equals(workItem.RunState, "routing", StringComparison.Ordinal))
                {
                    var decision = await client.DecideWorkerRoutingAsync(
                        workItem.WorkItemId,
                        new WorkerRoutingDecisionRequestV1(_workerId, workItem.RunId, currentVersion),
                        stoppingToken);
                    currentState = decision.Value.RunState;
                    currentVersion = decision.Value.RunVersion;
                    logger.LogInformation(
                        "Worker acquired {WorkType} and durably recorded {Route} routing for Run {RunId}.",
                        workItem.WorkType,
                        decision.Value.Route,
                        workItem.RunId);
                }

                if (string.Equals(currentState, "planning", StringComparison.Ordinal))
                {
                    var planningWork = workItem with { RunState = currentState, RunVersion = currentVersion };
                    if (planningWork.RoleModels?.UsePlanner == false || options.Planner?.Enabled == true)
                    {
                        await ExecutePlanningAsync(client, planningWork, request, stoppingToken);
                        continue;
                    }

                    logger.LogWarning(
                        "Planner generation is disabled for planning Run {RunId}; retaining the Lease without committing a Plan.",
                        workItem.RunId);
                }
                await HoldLeaseAsync(client, workItem.WorkItemId, request, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (LocalApiException exception) when (exception.Error.Code == "WORK_LEASE_LOST")
            {
                logger.LogWarning("Worker lost its current lease and will return to acquisition.");
            }
            catch (Exception exception)
            {
                logger.LogWarning(
                    "Worker Queue connection or processing failed with {ExceptionType}; retrying after the bounded poll interval.",
                    exception.GetType().Name);
                await Task.Delay(options.IdlePollInterval, stoppingToken);
            }
        }
    }

    private SwitchableRuntime.InstalledRuntime? Assigned(string? id) =>
        id is null or RoleModelsV1.Default ? null :
        new(switchable ?? throw new InvalidOperationException("Installed models require a managed runtime."), id);

    private PlannerGenerationExecutor PlannerFor(WorkerWorkItemV1 work) =>
        Assigned(work.RoleModels?.Planner) is { } model
            ? new(model, options.Planner! with { ModelId = model.ModelId }) : plannerExecutor;

    private TaskGenerationExecutor GeneratorFor(string? id) =>
        Assigned(id) is { } model
            ? new(model, options.Generation! with { ModelId = model.ModelId }) : generationExecutor;

    private CriticGenerationExecutor CriticFor(WorkerWorkItemV1 work) =>
        Assigned(work.RoleModels?.Critic) is { } model
            ? new(model, options.Critic! with { ModelId = model.ModelId }) : criticExecutor;

    private IReadOnlyList<string>? GetRequestedWorkTypes()
    {
        if (options.Critic?.Enabled != true && options.Verifier?.Enabled != true && !options.JudgeEnabled)
        {
            return null;
        }

        var workTypes = new List<string>();
        if (options.Generation?.Enabled == true || options.Planner?.Enabled == true)
        {
            workTypes.Add("run.execute.v1");
        }
        if (options.Critic?.Enabled == true)
        {
            workTypes.Add("run.review.v1");
        }
        if (options.Verifier?.Enabled == true)
        {
            workTypes.Add("run.verify.v1");
        }
        if (options.JudgeEnabled) workTypes.Add("run.judge.v1");
        return workTypes;
    }

    private async Task ExecuteVerifierAsync(
        LocalApiClient client,
        WorkerWorkItemV1 workItem,
        CancellationToken stoppingToken)
    {
        var context = await client.GetWorkerVerifierContextAsync(
            workItem.WorkItemId,
            new WorkerVerifierContextRequestV1(
                _workerId,
                workItem.RunId,
                workItem.RunVersion,
                "verification-context-v1"),
            stoppingToken);
        var result = verifierExecutor.Execute(_workerId, context.Value);
        var committed = await client.CommitWorkerVerifierResultAsync(
            workItem.WorkItemId,
            result,
            stoppingToken);
        logger.LogInformation(
            "Verifier durably recorded {ClaimCount} bounded Claim results and advanced Run {RunId} to {RunState} with verifier {VerifierVersion}; protected content remains excluded from logs.",
            result.Claims.Count,
            workItem.RunId,
            committed.Value.RunState,
            result.VerifierVersion);
    }

    private async Task ExecuteCriticAsync(
        LocalApiClient client,
        WorkerWorkItemV1 workItem,
        WorkerLeaseRequestV1 leaseRequest,
        CancellationToken stoppingToken)
    {
        var context = await client.GetWorkerCriticContextAsync(
            workItem.WorkItemId,
            new WorkerCriticContextRequestV1(
                _workerId,
                workItem.RunId,
                workItem.RunVersion,
                "critic-context-v1"),
            stoppingToken);
        var generated = await RunWithLeaseRenewalAsync(
            client,
            workItem.WorkItemId,
            leaseRequest,
            cancellationToken => CriticFor(workItem).ExecuteAsync(
                _workerId,
                workItem.WorkItemId,
                context.Value,
                DateTimeOffset.UtcNow,
                cancellationToken),
            stoppingToken);
        if (!generated.Succeeded)
        {
            var failed = await client.CommitWorkerCriticFailureAsync(
                workItem.WorkItemId,
                new WorkerCriticFailureRequestV1(
                    _workerId,
                    workItem.RunId,
                    workItem.RunVersion,
                    "critic-generation-result-v1",
                    generated.ErrorCode!,
                    switchable?.GenerationFor(workItem.RunId, "critic")),
                stoppingToken);
            logger.LogWarning(
                "Critic generation ended with {ErrorCode} for Run {RunId}; protected context and output remain excluded from logs.",
                failed.Value.ErrorCode,
                workItem.RunId);
            return;
        }

        var committed = await client.CommitWorkerCriticResultAsync(
            workItem.WorkItemId,
            generated.Result! with { GenerationModel = switchable?.GenerationFor(workItem.RunId, "critic") },
            stoppingToken);
        logger.LogInformation(
            "Critic durably committed {Decision} and advanced Run {RunId} to {RunState} with prompt template {PromptTemplateVersion}.",
            committed.Value.Decision,
            workItem.RunId,
            committed.Value.RunState,
            CriticGenerationExecutor.PromptTemplateVersion);
    }

    private async Task ExecutePlanningAsync(
        LocalApiClient client,
        WorkerWorkItemV1 workItem,
        WorkerLeaseRequestV1 leaseRequest,
        CancellationToken stoppingToken)
    {
        PlannerGenerationResult generated;
        if (workItem.RoleModels?.UsePlanner == false)
        {
            generated = new(PlanCommitService.DirectPlan(_workerId, workItem.RunId, workItem.RunVersion), null);
        }
        else
        {
            var context = await client.GetWorkerPlannerContextAsync(
                workItem.WorkItemId,
                new WorkerPlannerContextRequestV1(
                    _workerId,
                    workItem.RunId,
                    workItem.RunVersion,
                    "planner-context-v1"),
                stoppingToken);
            generated = await GeneratePlanWithLeaseAsync(
                client,
                workItem,
                leaseRequest,
                context.Value,
                stoppingToken);
        }
        if (!generated.Succeeded)
        {
            var failed = await client.CommitWorkerPlanFailureAsync(
                workItem.WorkItemId,
                new WorkerPlanFailureRequestV1(
                    _workerId,
                    workItem.RunId,
                    workItem.RunVersion,
                    "planner-generation-result-v1",
                    generated.ErrorCode!,
                    switchable?.GenerationFor(workItem.RunId, "planner")),
                stoppingToken);
            logger.LogWarning(
                "Planner generation ended with {ErrorCode} for Run {RunId}; protected request and output content remain excluded from logs.",
                failed.Value.ErrorCode,
                workItem.RunId);
            return;
        }

        var committed = await client.CommitWorkerPlanAsync(
            workItem.WorkItemId,
            generated.Plan!,
            stoppingToken);
        logger.LogInformation(
            "Committed {TaskCount} Tasks for Run {RunId} with plan source {PlanSource}.",
            committed.Value.Tasks.Count,
            workItem.RunId,
            workItem.RoleModels?.UsePlanner == false ? "direct" : PlannerGenerationExecutor.PromptTemplateVersion);
        var executingWork = workItem with
        {
            RunState = committed.Value.RunState,
            RunVersion = committed.Value.RunVersion,
        };
        if (options.Generation?.Enabled == true)
        {
            await ExecuteTasksAsync(client, executingWork, leaseRequest, stoppingToken);
            return;
        }

        await HoldLeaseAsync(client, workItem.WorkItemId, leaseRequest, stoppingToken);
    }

    private Task<PlannerGenerationResult> GeneratePlanWithLeaseAsync(
        LocalApiClient client,
        WorkerWorkItemV1 workItem,
        WorkerLeaseRequestV1 leaseRequest,
        WorkerPlannerContextResponseV1 context,
        CancellationToken stoppingToken) => RunWithLeaseRenewalAsync(
            client,
            workItem.WorkItemId,
            leaseRequest,
            cancellationToken => PlannerFor(workItem).ExecuteAsync(
                _workerId,
                context,
                DateTimeOffset.UtcNow,
                cancellationToken),
            stoppingToken);

    private async Task ExecuteTasksAsync(
        LocalApiClient client,
        WorkerWorkItemV1 workItem,
        WorkerLeaseRequestV1 leaseRequest,
        CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var acquired = await client.AcquireWorkerTaskAsync(
                workItem.WorkItemId,
                new WorkerTaskAcquireRequestV1(_workerId, workItem.RunId, workItem.RunVersion),
                stoppingToken);
            var attempt = acquired.Value.TaskAttempt;
            if (attempt is null)
            {
                var outcome = await client.CommitWorkerRunOutcomeAsync(
                    workItem.WorkItemId,
                    new WorkerRunOutcomeRequestV1(
                        _workerId,
                        workItem.RunId,
                        workItem.RunVersion,
                        "run-task-outcome-v1"),
                    stoppingToken);
                logger.LogInformation(
                    "Worker committed post-Task outcome {RunState} for Run {RunId}; answer content remains excluded from logs.",
                    outcome.Value.RunState,
                    workItem.RunId);
                return;
            }

            var completion = await GenerateWithLeaseAsync(
                client,
                workItem,
                leaseRequest,
                attempt,
                stoppingToken);
            if (completion.Outcome == "failed")
                completion = completion with { GenerationModel = switchable?.GenerationFor(workItem.RunId, completion.FailedRole) };
            var committed = await client.CompleteWorkerTaskAsync(
                workItem.WorkItemId,
                attempt.AttemptId,
                completion,
                stoppingToken);
            logger.LogInformation(
                "Worker committed {Outcome} for Task Attempt {AttemptId} in Run {RunId}; public output content remains excluded from logs.",
                committed.Value.AttemptState,
                committed.Value.AttemptId,
                workItem.RunId);
        }
    }

    private Task<WorkerTaskCompleteRequestV1> GenerateWithLeaseAsync(
        LocalApiClient client,
        WorkerWorkItemV1 workItem,
        WorkerLeaseRequestV1 leaseRequest,
        WorkerTaskAttemptV1 attempt,
        CancellationToken stoppingToken) => RunWithLeaseRenewalAsync(
            client,
            workItem.WorkItemId,
            leaseRequest,
            cancellationToken => GeneratorFor(workItem.RoleModels?.Worker).ExecuteAsync(
                _workerId,
                workItem.RunId,
                workItem.RunVersion,
                attempt,
                DateTimeOffset.UtcNow,
                cancellationToken,
                workItem.RoleModels?.UserAgents,
                GeneratorFor),
            stoppingToken);

    private async Task<T> RunWithLeaseRenewalAsync<T>(
        LocalApiClient client,
        string workItemId,
        WorkerLeaseRequestV1 leaseRequest,
        Func<CancellationToken, Task<T>> operation,
        CancellationToken stoppingToken)
    {
        using var operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var renewalTask = RenewDuringGenerationAsync(
            client,
            workItemId,
            leaseRequest,
            operationCancellation.Token);
        try
        {
            switchable?.ResetGeneration();
            // The worker executes one leased operation at a time, including any repair calls.
            var usage = new LeaseModelUsage((activity, model, token) =>
                RecordUsageAsync(client, workItemId, new(_workerId, activity.RunId, activity.Role, model), token));
            if (switchable != null) switchable.ReportUsageAsync = usage.ReportAsync;
            var operationTask = usage.RunAsync(operation, operationCancellation.Token);
            var completed = await Task.WhenAny(operationTask, renewalTask);
            if (completed == renewalTask)
            {
                operationCancellation.Cancel();
                try
                {
                    await operationTask;
                }
                catch (OperationCanceledException) when (operationCancellation.IsCancellationRequested)
                {
                }

                await renewalTask;
                throw new InvalidOperationException("Lease renewal ended without a terminal outcome.");
            }

            return await operationTask;
        }
        finally
        {
            if (switchable != null) switchable.ReportUsageAsync = null;
            operationCancellation.Cancel();
            try
            {
                await renewalTask;
            }
            catch (OperationCanceledException) when (operationCancellation.IsCancellationRequested)
            {
            }
        }
    }

    private async Task RecordUsageAsync(LocalApiClient client, string workItemId, ModelUsageReportV1 report,
        CancellationToken token)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                await client.RecordModelUsageAsync(workItemId, report, deadline.Token);
                return;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                if (attempt == 0 && ex is HttpRequestException or OperationCanceledException or IOException) continue;
                logger.LogWarning("Model history unavailable for {Role} ({Type}).", report.Role, ex.GetType().Name);
                return;
            }
        }
    }

    private async Task RenewDuringGenerationAsync(
        LocalApiClient client,
        string workItemId,
        WorkerLeaseRequestV1 request,
        CancellationToken cancellationToken)
    {
        var renewalInterval = TimeSpan.FromSeconds(Math.Max(1, options.LeaseDurationSeconds / 2));
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(renewalInterval, cancellationToken);
            await client.RenewWorkerLeaseAsync(workItemId, request, cancellationToken);
        }
    }

    private async Task HoldLeaseAsync(
        LocalApiClient client,
        string workItemId,
        WorkerLeaseRequestV1 request,
        CancellationToken cancellationToken)
    {
        var renewalInterval = TimeSpan.FromSeconds(Math.Max(1, options.LeaseDurationSeconds / 2));
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(renewalInterval, cancellationToken);
            await client.RenewWorkerLeaseAsync(workItemId, request, cancellationToken);
        }
    }
}
