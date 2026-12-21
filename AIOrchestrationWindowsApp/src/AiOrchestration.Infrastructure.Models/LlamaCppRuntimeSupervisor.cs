using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using AiOrchestration.Application.Ports;
using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Infrastructure.Models;

public sealed record LlamaCppRuntimeLaunchOptions(
    string ExecutablePath,
    string ModelPath,
    string ModelId,
    string CredentialDirectoryPath,
    int Port,
    int ContextSize = 2048,
    int Threads = 4,
    int BatchThreads = 4,
    int ParallelSlots = 1,
    TimeSpan? ShutdownGracePeriod = null,
    InstalledModelV1? Installation = null,
    string? EmbeddingPooling = null,
    string? VisionProjectorPath = null,
    bool DisableBatchPolling = false,
    bool EnableFullSwaCache = false,
    bool EnableMultiPromptCache = false);

public sealed class LlamaCppRuntimeSession : ILocalModelRuntime, ILocalModelRuntimeProbe, IAsyncDisposable
{
    private const string DeniedBrowserOrigin = "https://ai-orchestration.invalid";
    private const int PromptCacheMiB = 256;
    private readonly OpenAiCompatibleLocalModelRuntime _runtime;
    private readonly IRuntimeChildProcess _process;
    private readonly RuntimeApiKeyFileLease _credential;
    private readonly TimeSpan _shutdownGracePeriod;
    private int _lifecycleState = (int)RuntimeLifecycleState.Starting;
    private int _disposed;

    private LlamaCppRuntimeSession(
        Uri endpoint,
        LoadedModelV1 identity,
        OpenAiCompatibleLocalModelRuntime runtime,
        IRuntimeChildProcess process,
        RuntimeApiKeyFileLease credential,
        TimeSpan shutdownGracePeriod)
    {
        Endpoint = endpoint;
        Identity = identity;
        _runtime = runtime;
        _process = process;
        _credential = credential;
        _shutdownGracePeriod = shutdownGracePeriod;
    }

    public Uri Endpoint { get; }
    public LoadedModelV1 Identity { get; }
    public bool MultiPromptCacheEnabled { get; private init; }

    public int ProcessId => _process.Id;

    internal string CredentialFilePath => _credential.FilePath;

    public string State => ((RuntimeLifecycleState)Volatile.Read(ref _lifecycleState)).ToString().ToLowerInvariant();

    public static Task<LlamaCppRuntimeSession> StartAsync(
        LlamaCppRuntimeLaunchOptions options,
        CancellationToken cancellationToken) => StartAsync(options, SystemRuntimeChildProcessFactory.Instance, cancellationToken);

    internal static async Task<LlamaCppRuntimeSession> StartAsync(
        LlamaCppRuntimeLaunchOptions options,
        IRuntimeChildProcessFactory processFactory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(processFactory);
        var validated = Validate(options);
        cancellationToken.ThrowIfCancellationRequested();

        var credential = await RuntimeApiKeyFileLease.CreateAsync(
            validated.CredentialDirectoryPath,
            cancellationToken);
        IRuntimeChildProcess? process = null;
        OpenAiCompatibleLocalModelRuntime? runtime = null;
        try
        {
            var startInfo = BuildStartInfo(validated, credential.FilePath, null, out var multiPromptCache);
            process = processFactory.Start(startInfo);
            var endpoint = new Uri(
                $"http://127.0.0.1:{validated.Port.ToString(CultureInfo.InvariantCulture)}/v1/",
                UriKind.Absolute);
            runtime = new OpenAiCompatibleLocalModelRuntime(
                endpoint,
                new RuntimeApiKeyFileAuthorization(credential.FilePath),
                new OpenAiCompatibleRuntimeOptions { UseManagedRoleFormats = true });
            return new LlamaCppRuntimeSession(
                endpoint,
                new(validated.ModelId, Path.GetFileName(validated.ModelPath), validated.Installation?.Repository,
                    validated.Installation?.Revision, validated.Installation?.Id),
                runtime,
                process,
                credential,
                validated.ShutdownGracePeriod!.Value) { MultiPromptCacheEnabled = multiPromptCache };
        }
        catch
        {
            runtime?.Dispose();
            try
            {
                if (process is not null)
                {
                    await StopProcessAsync(process, validated.ShutdownGracePeriod!.Value);
                }
            }
            finally
            {
                if (process is not null)
                {
                    await process.DisposeAsync();
                }

                await credential.DisposeAsync();
            }
            throw;
        }
    }

    public async Task<LocalModelRuntimeProbe> ProbeAsync(
        LocalModelProbeRequest request,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (_process.HasExited)
        {
            throw new LocalModelRuntimeException(
                "MODEL_RUNTIME_UNAVAILABLE",
                "The local Model Runtime request failed.",
                retryable: true);
        }

        var probe = await _runtime.ProbeAsync(request, cancellationToken);
        if (string.Equals(probe.Health, "healthy", StringComparison.Ordinal))
        {
            Interlocked.CompareExchange(
                ref _lifecycleState,
                (int)RuntimeLifecycleState.Running,
                (int)RuntimeLifecycleState.Starting);
        }

        return probe;
    }

    public async IAsyncEnumerable<LocalModelGenerationEvent> GenerateAsync(
        LocalModelGenerationRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if ((RuntimeLifecycleState)Volatile.Read(ref _lifecycleState) != RuntimeLifecycleState.Running
            || _process.HasExited)
        {
            throw new LocalModelRuntimeException(
                "MODEL_RUNTIME_NOT_READY",
                "The local Model Runtime request failed.",
                retryable: true);
        }

        await foreach (var item in _runtime.GenerateAsync(request, cancellationToken))
        {
            yield return item;
        }
    }

    internal Task<string> DescribeAsync(byte[] jpeg, CancellationToken token)
    {
        ThrowIfDisposed();
        if (_process.HasExited || State != "running") throw Application.Rag.RagException.VisionModel();
        return _runtime.DescribeAsync(jpeg, token);
    }

    internal Task<float[]> EmbedAsync(string text, CancellationToken token)
    {
        ThrowIfDisposed();
        if (_process.HasExited || State != "running") throw Application.Rag.RagException.Model();
        return _runtime.EmbedAsync(text, token);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _lifecycleState, (int)RuntimeLifecycleState.Stopping);
        _runtime.Dispose();
        try
        {
            await StopProcessAsync(_process, _shutdownGracePeriod);
        }
        finally
        {
            try
            {
                await _process.DisposeAsync();
            }
            finally
            {
                await _credential.DisposeAsync();
                Interlocked.Exchange(ref _lifecycleState, (int)RuntimeLifecycleState.Stopped);
            }
        }
    }

    internal static ProcessStartInfo BuildStartInfo(
        LlamaCppRuntimeLaunchOptions options,
        string credentialFilePath,
        long? availablePhysicalMemory = null) =>
        BuildStartInfo(options, credentialFilePath, availablePhysicalMemory, out _);

    private static ProcessStartInfo BuildStartInfo(LlamaCppRuntimeLaunchOptions options,
        string credentialFilePath, long? availablePhysicalMemory, out bool multiPromptCache)
    {
        multiPromptCache = false;
        var startInfo = new ProcessStartInfo
        {
            FileName = options.ExecutablePath,
            WorkingDirectory = Path.GetDirectoryName(options.ExecutablePath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (options.EmbeddingPooling != null)
        {
            startInfo.ArgumentList.Add("--embedding");
            AddArgument(startInfo, "--pooling", options.EmbeddingPooling);
            AddArgument(startInfo, "--ubatch-size", 2048);
            AddArgument(startInfo, "--n-gpu-layers", 0);
        }
        if (options.VisionProjectorPath != null)
        {
            AddArgument(startInfo, "--mmproj", options.VisionProjectorPath);
            startInfo.ArgumentList.Add("--no-mmproj-offload");
            AddArgument(startInfo, "--n-gpu-layers", 0);
            AddArgument(startInfo, "--image-max-tokens", 1024);
            startInfo.ArgumentList.Add("--log-disable");
        }
        AddArgument(startInfo, "--model", options.ModelPath);
        AddArgument(startInfo, "--alias", options.ModelId);
        AddArgument(startInfo, "--host", "127.0.0.1");
        AddArgument(startInfo, "--port", options.Port);
        AddArgument(startInfo, "--ctx-size", options.ContextSize);
        AddArgument(startInfo, "--threads", options.Threads);
        AddArgument(startInfo, "--threads-batch", options.BatchThreads);
        if (options.EmbeddingPooling == null && options.VisionProjectorPath == null)
        {
            if (options.DisableBatchPolling) AddArgument(startInfo, "--poll-batch", 0);
            // Retain shared prefixes across role changes only for small, single-slot contexts.
            if (options.EnableFullSwaCache && options.ParallelSlots == 1 && options.ContextSize <= 4096)
            {
                var bytes = new FileInfo(options.ModelPath).Length;
                var available = availablePhysicalMemory ?? HubCatalog.AvailablePhysicalMemory();
                // Reserve an extra GiB beyond the normal model-switch admission threshold.
                var fullSwaMinimum = bytes + bytes / 4 + (2L << 30);
                if (available >= fullSwaMinimum)
                {
                    startInfo.ArgumentList.Add("--swa-full");
                    // Let llama.cpp look up older prompts when alternating roles share only a prefix.
                    if (options.EnableMultiPromptCache && available - fullSwaMinimum >= ((long)PromptCacheMiB << 20))
                    {
                        AddArgument(startInfo, "--slot-prompt-similarity", 1);
                        AddArgument(startInfo, "--cache-ram", PromptCacheMiB);
                        multiPromptCache = true;
                    }
                }
            }
        }
        AddArgument(startInfo, "--parallel", options.ParallelSlots);
        AddArgument(startInfo, "--api-key-file", credentialFilePath);
        AddArgument(startInfo, "--cors-origins", DeniedBrowserOrigin);
        AddArgument(startInfo, "--cors-methods", "GET,POST");
        AddArgument(startInfo, "--cors-headers", "Authorization,Content-Type,Accept");
        startInfo.ArgumentList.Add("--no-cors-credentials");
        startInfo.ArgumentList.Add("--no-webui");
        startInfo.ArgumentList.Add("--no-ui-mcp-proxy");
        return startInfo;
    }

    private static LlamaCppRuntimeLaunchOptions Validate(LlamaCppRuntimeLaunchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var executable = ValidateExistingFile(options.ExecutablePath, nameof(options.ExecutablePath));
        var model = ValidateExistingFile(options.ModelPath, nameof(options.ModelPath));
        if (options.EmbeddingPooling != null && options.VisionProjectorPath != null)
            throw new ArgumentException("Image and embedding sessions are separate.", nameof(options));
        var credentialDirectory = ValidateDirectoryPath(
            options.CredentialDirectoryPath,
            nameof(options.CredentialDirectoryPath));
        if (string.IsNullOrWhiteSpace(options.ModelId)
            || options.ModelId.Length > 200
            || options.ModelId.Any(char.IsControl))
        {
            throw new ArgumentException("The Runtime model identifier is invalid.", nameof(options));
        }
        if (options.Port is < 1024 or > 65535
            || options.ContextSize is < 128 or > 1048576
            || options.Threads is < 1 or > 1024
            || options.BatchThreads is < 1 or > 1024
            || options.ParallelSlots is < 1 or > 128)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The Runtime launch limits are invalid.");
        }

        var grace = options.ShutdownGracePeriod ?? TimeSpan.FromSeconds(2);
        if (grace < TimeSpan.Zero || grace > TimeSpan.FromSeconds(30))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The Runtime shutdown grace period is invalid.");
        }

        return options with
        {
            ExecutablePath = executable,
            ModelPath = model,
            VisionProjectorPath = options.VisionProjectorPath == null ? null :
                ValidateExistingFile(options.VisionProjectorPath, nameof(options.VisionProjectorPath)),
            CredentialDirectoryPath = credentialDirectory,
            ModelId = options.ModelId.Trim(),
            ShutdownGracePeriod = grace,
        };
    }

    private static string ValidateExistingFile(string path, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path))
        {
            throw new ArgumentException("The Runtime path must be absolute.", parameterName);
        }

        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("The configured Runtime file is unavailable.", fullPath);
        }

        return fullPath;
    }

    private static string ValidateDirectoryPath(string path, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path))
        {
            throw new ArgumentException("The Runtime directory path must be absolute.", parameterName);
        }

        return Path.GetFullPath(path);
    }

    private static async Task StopProcessAsync(IRuntimeChildProcess process, TimeSpan gracePeriod)
    {
        if (process.HasExited)
        {
            return;
        }

        var graceful = process.CloseMainWindow();
        if (graceful && gracePeriod > TimeSpan.Zero)
        {
            using var grace = new CancellationTokenSource(gracePeriod);
            try
            {
                await process.WaitForExitAsync(grace.Token);
                return;
            }
            catch (OperationCanceledException) when (!process.HasExited)
            {
            }
        }

        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
        }

        using var termination = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await process.WaitForExitAsync(termination.Token);
    }

    private static void AddArgument(ProcessStartInfo startInfo, string name, string value)
    {
        startInfo.ArgumentList.Add(name);
        startInfo.ArgumentList.Add(value);
    }

    private static void AddArgument(ProcessStartInfo startInfo, string name, int value) =>
        AddArgument(startInfo, name, value.ToString(CultureInfo.InvariantCulture));

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private enum RuntimeLifecycleState
    {
        Starting,
        Running,
        Stopping,
        Stopped,
    }
}

internal interface IRuntimeChildProcessFactory
{
    IRuntimeChildProcess Start(ProcessStartInfo startInfo);
}

internal interface IRuntimeChildProcess : IAsyncDisposable
{
    int Id { get; }

    bool HasExited { get; }

    bool CloseMainWindow();

    void Kill(bool entireProcessTree);

    Task WaitForExitAsync(CancellationToken cancellationToken);
}

internal sealed class SystemRuntimeChildProcessFactory : IRuntimeChildProcessFactory
{
    internal static readonly SystemRuntimeChildProcessFactory Instance = new();

    public IRuntimeChildProcess Start(ProcessStartInfo startInfo)
    {
        var process = new Process { StartInfo = startInfo };
        var started = false;
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("The local Model Runtime process could not be started.");
            }
            started = true;

            process.OutputDataReceived += static (_, _) => { };
            process.ErrorDataReceived += static (_, _) => { };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return new SystemRuntimeChildProcess(process);
        }
        catch
        {
            if (started && !process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }

            process.Dispose();
            throw;
        }
    }
}

internal sealed class SystemRuntimeChildProcess(Process process) : IRuntimeChildProcess
{
    public int Id => process.Id;

    public bool HasExited => process.HasExited;

    public bool CloseMainWindow() => process.CloseMainWindow();

    public void Kill(bool entireProcessTree) => process.Kill(entireProcessTree);

    public Task WaitForExitAsync(CancellationToken cancellationToken) => process.WaitForExitAsync(cancellationToken);

    public ValueTask DisposeAsync()
    {
        process.Dispose();
        return ValueTask.CompletedTask;
    }
}
