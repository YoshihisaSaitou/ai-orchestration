using System.Security.Cryptography;
using System.Text;
using AiOrchestration.Application.Ports;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Models;
using AiOrchestration.Infrastructure.Models;

namespace AiOrchestration.Orchestrator.Worker;

// The worker loop is the sole writer. It checks for switches before acquiring the next lease.
public sealed class SwitchableRuntime(LlamaCppRuntimeLaunchOptions defaults, InstalledModelLibrary library,
    TimeSpan startupTimeout) : ILocalModelRuntime, IAsyncDisposable
{
    public Guid Instance { get; } = Guid.NewGuid();
    private LlamaCppRuntimeSession? current;
    public LlamaCppRuntimeSession? Current => Volatile.Read(ref current);
    private string activeId = "default";
    private string activePath = defaults.ModelPath;
    private InstalledModelV1? activeInstallation;
    private ModelSwitchResultV1? lastResult;
    private readonly string selectionFile = Path.Combine(defaults.CredentialDirectoryPath,
        "model-selection-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{defaults.ModelId}\n{defaults.ModelPath}\n{defaults.Port}"))) + ".txt");

    public async Task StartAsync(CancellationToken token)
    {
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
                    activeId = id;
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
        ModelSwitchV1? request;
        try { request = (await client.ClaimSelectionAsync(Instance, token)).Request; }
        catch (LocalApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // A previous Host version still supports ordinary work acquisition.
            return;
        }
        if (request == null) return;
        if (lastResult?.RequestId != request.RequestId)
            lastResult = await SwitchAsync(request, token);
        await client.CompleteSelectionAsync(Instance, lastResult, token);
    }

    private async Task<ModelSwitchResultV1> SwitchAsync(ModelSwitchV1 request, CancellationToken token)
    {

        var previous = activePath;
        var previousInstallation = activeInstallation;
        bool stopped = false;
        try
        {
            var model = request.InstallationId == "default"
                ? (File: defaults.ModelPath, Item: (InstalledModelV1?)null)
                : await library.ResolveAsync(request.InstallationId, token);
            if (request.InstallationId == activeId && Current is { } existing)
            {
                var observed = await RuntimeStatusReporter.ObserveAsync(existing, existing.Identity, token);
                if (observed.State == "loaded")
                {
                    await RememberAsync(activeId, token);
                    return new(request.RequestId, true, "loaded");
                }
            }
            stopped = true;
            await DisposeAsync();
            CheckMemory(model.Item?.Bytes ?? new FileInfo(model.File).Length);
            await LaunchAsync(model.File, model.Item, token);
            await RememberAsync(request.InstallationId, token);
            activeId = request.InstallationId;
            return new(request.RequestId, true, "loaded");
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            if (stopped)
            {
                try
                {
                    await DisposeAsync();
                    await LaunchAsync(previous, previousInstallation, token);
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

    private async Task LaunchAsync(string path, InstalledModelV1? installation, CancellationToken token)
    {
        var next = await LlamaCppRuntimeSession.StartAsync(defaults with { ModelPath = path, Installation = installation }, token);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(startupTimeout);
            while (true)
            {
                try
                {
                    var probe = await next.ProbeAsync(new(defaults.ModelId, TimeSpan.FromSeconds(1)), deadline.Token);
                    if (probe.Health == "healthy" && probe.ModelId == defaults.ModelId) break;
                }
                catch (LocalModelRuntimeException ex) when (ex.Retryable && (ex.InnerException != null || ex.Code != "MODEL_RUNTIME_UNAVAILABLE")) { }
                await Task.Delay(250, deadline.Token);
            }
            activePath = path;
            activeInstallation = installation;
            Volatile.Write(ref current, next);
        }
        catch { await next.DisposeAsync(); throw; }
    }

    public IAsyncEnumerable<LocalModelGenerationEvent> GenerateAsync(LocalModelGenerationRequest request, CancellationToken token) =>
        (Current ?? throw new LocalModelRuntimeException("MODEL_RUNTIME_NOT_READY", "モデルを読み込めません。", true))
            .GenerateAsync(request, token);

    public async ValueTask DisposeAsync()
    {
        var old = Interlocked.Exchange(ref current, null);
        if (old != null) await old.DisposeAsync();
    }
}

