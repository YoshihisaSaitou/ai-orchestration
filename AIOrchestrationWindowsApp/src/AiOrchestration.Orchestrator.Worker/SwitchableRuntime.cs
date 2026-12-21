using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using AiOrchestration.Application.Ports;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Models;
using AiOrchestration.Contracts.Runs;
using AiOrchestration.Infrastructure.Models;

namespace AiOrchestration.Orchestrator.Worker;

// The worker loop is the sole writer. It checks for switches before acquiring the next lease.
public sealed class SwitchableRuntime(LlamaCppRuntimeLaunchOptions defaults, InstalledModelLibrary library,
    TimeSpan startupTimeout, WorkerModelAssignments? assignments = null) : ILocalModelRuntime, IAsyncDisposable
{
    public Guid Instance { get; } = Guid.NewGuid();
    // Bound the automatic setting only. The supervisor validates explicit thread counts.
    internal static int DefaultBatchThreads(int logicalProcessors) => Math.Clamp(logicalProcessors, 1, 8);

    internal QuotePromptWarmup Warmup { get; } = new();
    public bool CanSwitch => assignments?.IsFixed != true;
    private readonly SemaphoreSlim generationGate = new(1, 1);
    private readonly SemaphoreSlim statusChanged = new(0, 1);
    internal Func<WorkerActivityV1, LoadedModelV1, CancellationToken, Task>? ReportUsageAsync { get; set; }
    // One leased operation at a time. The current loaded model may belong to a previous call.
    private (string RunId, string Role, string FileName)? generation;
    internal void ResetGeneration() => generation = null;
    internal GenerationModelV1 GenerationFor(string runId, string? role) =>
        new(generation is { } g && g.RunId == runId && g.Role == role && GenerationModelV1.ValidFileName(g.FileName)
            ? g.FileName : null);

    private WorkerActivityV1? activity;
    public WorkerActivityV1? Activity => Volatile.Read(ref activity);

    internal Task WaitForStatusChangeAsync(CancellationToken token) =>
        statusChanged.WaitAsync(TimeSpan.FromSeconds(Activity == null ? 5 : 1), token);

    // Single writer under generationGate. Coalesce transitions without delaying generation.
    private void SetActivity(WorkerActivityV1? value)
    {
        Volatile.Write(ref activity, value);
        if (statusChanged.CurrentCount == 0) statusChanged.Release();
    }

    private LlamaCppRuntimeSession? current;
    public LlamaCppRuntimeSession? Current => Volatile.Read(ref current);
    // Only a successful shared selection changes these defaults. Current can be a temporary Run session.
    private InstalledModelV1? shared;
    private string ActiveId => shared?.Id ?? RoleModelsV1.Default;
    public DefaultModelNamesV1 DefaultModels
    {
        get
        {
            var selected = Volatile.Read(ref shared)?.FileName;
            if (assignments == null)
            {
                var file = selected ?? Path.GetFileName(defaults.ModelPath);
                return new(file, file, file, file);
            }
            var launch = assignments.DefaultModels;
            if (selected == null) return launch;
            return new(launch.Planner == null ? null : selected, launch.Worker == null ? null : selected,
                launch.Critic == null ? null : selected, launch.Judge == null ? null : selected);
        }
    }

    private ModelSwitchResultV1? lastResult;
    private readonly string selectionFile = Path.Combine(defaults.CredentialDirectoryPath,
        "model-selection-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{defaults.ModelId}\n{defaults.ModelPath}\n{defaults.Port}"))) + ".txt");

    public async Task StartAsync(CancellationToken token)
    {
        if (assignments is { IsFixed: true })
        {
            await LoadFixedAsync(assignments.InitialId, assignments.InitialPath, token);
            return;
        }
        if (File.Exists(selectionFile))
        {
            try
            {
                var id = (await File.ReadAllTextAsync(selectionFile, token)).Trim();
                if (id != "default")
                {
                    var model = await library.ResolveAsync(id, token);
                    CheckMemory(model.Item.Bytes);
                    await LaunchAsync(model.File, model.Item, token);
                    Volatile.Write(ref shared, model.Item);
                    return;
                }
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                Console.Error.WriteLine("Saved model unavailable. Starting the configured model.");
            }
        }
        await LaunchAsync(defaults.ModelPath, null, token);
    }

    public async Task ProcessSelectionAsync(LocalApiClient client, CancellationToken token)
    {
        if (!CanSwitch) return;
        ModelSwitchV1? request;
        try { request = (await client.ClaimSelectionAsync(Instance, token)).Request; }
        catch (LocalApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // A previous Host version still supports ordinary work acquisition.
            return;
        }
        if (request == null) return;
        await Warmup.StopAsync();
        if (lastResult?.RequestId != request.RequestId)
            lastResult = await SwitchAsync(request, token);
        await client.CompleteSelectionAsync(Instance, lastResult, token);
    }

    private async Task<ModelSwitchResultV1> SwitchAsync(ModelSwitchV1 request, CancellationToken token)
    {

        var previous = ActiveId;
        bool stopped = false;
        try
        {
            var model = request.InstallationId == "default"
                ? (File: defaults.ModelPath, Item: (InstalledModelV1?)null)
                : await library.ResolveAsync(request.InstallationId, token);
            if (request.InstallationId == ActiveId && Current is { } existing
                && existing.Identity.ModelId == defaults.ModelId && (existing.Identity.InstallationId ?? "default") == ActiveId)
            {
                var observed = await RuntimeStatusReporter.ObserveAsync(existing, existing.Identity, token);
                if (observed.State == "loaded")
                {
                    await RememberAsync(ActiveId, token);
                    return new(request.RequestId, true, "loaded");
                }
            }
            stopped = true;
            await DisposeAsync();
            CheckMemory(model.Item?.Bytes ?? new FileInfo(model.File).Length);
            await LaunchAsync(model.File, model.Item, token);
            await RememberAsync(request.InstallationId, token);
            Volatile.Write(ref shared, model.Item);
            if (statusChanged.CurrentCount == 0) statusChanged.Release();
            return new(request.RequestId, true, "loaded");
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            if (stopped)
            {
                try
                {
                    await DisposeAsync();
                    await LoadSelectionAsync(defaults.ModelId, previous, token);
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    return new(request.RequestId, false, "restore_failed");
                }
            }
            return new(request.RequestId, false, ex is InsufficientMemoryException ? "memory"
                : ex is InvalidDataException ? "integrity" : "load_failed");
        }
    }

    private async Task RememberAsync(string id, CancellationToken token)
    {
        var temp = selectionFile + "." + Instance.ToString("N") + ".tmp";
        await File.WriteAllTextAsync(temp, id, token);
        File.Move(temp, selectionFile, overwrite: true);
    }

    private static void CheckMemory(long bytes)
    {
        long available = HubCatalog.AvailablePhysicalMemory();
        if (available > 0 && bytes + bytes / 4 + (1L << 30) > available)
            throw new InsufficientMemoryException();
    }

    private async Task LaunchAsync(string path, InstalledModelV1? installation, CancellationToken token, string? modelId = null)
    {
        var options = defaults with { ModelId = modelId ?? defaults.ModelId, ModelPath = path, Installation = installation };
        var next = await LlamaCppRuntimeSession.StartAsync(options, token);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(startupTimeout);
            while (true)
            {
                try
                {
                    var probe = await next.ProbeAsync(new(options.ModelId, TimeSpan.FromSeconds(1)), deadline.Token);
                    if (probe.Health == "healthy" && probe.ModelId == options.ModelId) break;
                }
                catch (LocalModelRuntimeException ex) when (ex.Retryable && (ex.InnerException != null || ex.Code != "MODEL_RUNTIME_UNAVAILABLE")) { }
                await Task.Delay(250, deadline.Token);
            }
            deadline.Token.ThrowIfCancellationRequested();
            Volatile.Write(ref current, next);
        }
        catch { await next.DisposeAsync(); throw; }
    }

    private async Task LoadFixedAsync(string id, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await DisposeAsync();
        token.ThrowIfCancellationRequested();
        CheckMemory(new FileInfo(path).Length);
        await LaunchAsync(path, null, token, id);
    }

    public sealed class InstalledRuntime(SwitchableRuntime owner, string installationId) : ILocalModelRuntime
    {
        public string ModelId { get; } = "installed-" + installationId;

        public IAsyncEnumerable<LocalModelGenerationEvent> GenerateAsync(LocalModelGenerationRequest request,
            CancellationToken cancellationToken) =>
            owner.GenerateCoreAsync(request with { ModelId = ModelId }, installationId, cancellationToken);
    }

    private async Task LoadSelectionAsync(string modelId, string selection, CancellationToken token)
    {
        if (selection == RoleModelsV1.Default)
        {
            string? path = defaults.ModelPath;
            if (assignments is { IsFixed: true } && (!assignments.TryResolve(modelId, out path) || path == null))
                throw new LocalModelRuntimeException("MODEL_RUNTIME_NOT_CONFIGURED", "モデルの割り当てがありません。", false);
            await LoadFixedAsync(modelId, path, token);
            return;
        }

        var model = await library.ResolveAsync(selection, token);
        token.ThrowIfCancellationRequested();
        await DisposeAsync();
        token.ThrowIfCancellationRequested();
        CheckMemory(model.Item.Bytes);
        await LaunchAsync(model.File, model.Item, token, modelId);
    }

    private async Task<LlamaCppRuntimeSession> GetSessionAsync(LocalModelGenerationRequest request, string? installationId,
        CancellationToken token)
    {
        var selection = installationId ?? ActiveId;
        var identity = Current?.Identity;
        if (identity?.ModelId != request.ModelId || (identity.InstallationId ?? RoleModelsV1.Default) != selection)
        {
            var remaining = request.Deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) throw GenerationTimeout();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(remaining);
            try
            {
                await LoadSelectionAsync(request.ModelId, selection, deadline.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw GenerationTimeout();
            }
            catch (LocalModelRuntimeException) { throw; }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                throw new LocalModelRuntimeException("MODEL_RUNTIME_UNAVAILABLE", "モデルを起動できません。", true);
            }
        }
        token.ThrowIfCancellationRequested();
        if (request.Deadline <= DateTimeOffset.UtcNow) throw GenerationTimeout();
        return Current ?? throw new LocalModelRuntimeException("MODEL_RUNTIME_NOT_READY", "モデルを読み込めません。", true);
    }

    private static LocalModelRuntimeException GenerationTimeout() =>
        new("MODEL_TIMEOUT", "生成期限を超えました。", true);

    public IAsyncEnumerable<LocalModelGenerationEvent> GenerateAsync(LocalModelGenerationRequest request, CancellationToken token) =>
        GenerateCoreAsync(request, null, token);

    private async IAsyncEnumerable<LocalModelGenerationEvent> GenerateCoreAsync(LocalModelGenerationRequest request,
        string? installationId, [EnumeratorCancellation] CancellationToken token)
    {
        ResetGeneration();
        // Keep the same session for the whole stream, including early iterator disposal.
        var remaining = request.Deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero || !await generationGate.WaitAsync(remaining, token))
            throw GenerationTimeout();
        try
        {
            var role = request.OutputFormat switch
            {
                RoleOutputFormat.Planner => "planner",
                RoleOutputFormat.Critic => "critic",
                RoleOutputFormat.Judge => "judge",
                null => request.AgentId ?? "worker",
                _ => null
            };
            var loading = request.RunId != null && role != null
                ? new WorkerActivityV1(request.RunId, role, "loading", request.AgentName) : null;
            if (loading != null) SetActivity(loading);
            var session = await GetSessionAsync(request, installationId, token);
            var generating = loading == null ? null : loading with { Stage = "generating" };
            if (generating != null)
            {
                generation = (generating.RunId, generating.Role, session.Identity.FileName);
                SetActivity(generating);
            }
            var report = ReportUsageAsync;
            await foreach (var item in session.GenerateAsync(request, token))
            {
                // Even a one-token response may start and finish between live status polls.
                if (report != null && generating != null)
                {
                    await report(generating, session.Identity, token);
                    report = null;
                }
                yield return item;
            }
        }
        finally
        {
            if (Activity != null) SetActivity(null);
            generationGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Warmup.StopAsync();
        var old = Interlocked.Exchange(ref current, null);
        if (old != null) await old.DisposeAsync();
    }
}

