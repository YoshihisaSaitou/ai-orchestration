using System.Net;
using System.Net.Sockets;
using AiOrchestration.Application.Rag;
using AiOrchestration.Contracts.Rag;

namespace AiOrchestration.Infrastructure.Models;

public sealed class LocalRagVision(InstalledModelLibrary library, string? executable) : IRagVision, IAsyncDisposable
{
    internal const string Alias = "rag-vision";
    internal Func<long> AvailableMemory { get; init; } = HubCatalog.AvailablePhysicalMemory;
    internal TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(180);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private LlamaCppRuntimeSession? _session;
    private string? _current;
    private CancellationTokenSource? _idle;
    private bool _disposed;

    public RagModelV1[] Models() => !File.Exists(executable) ? [] : library.List().Where(m => m.IsVision)
        .Select(m => new RagModelV1(m.Id, $"OCR ＋ AI解析 · {m.FileName} · {m.Revision[..8]}")).ToArray();

    public async Task<string> DescribeAsync(string id, byte[] jpeg, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (Timeout == TimeSpan.Zero) deadline.Cancel();
        else deadline.CancelAfter(Timeout);
        try
        {
            await _gate.WaitAsync(deadline.Token);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _idle?.Cancel();
                _idle = null;
                if (_current != id || _session == null)
                {
                    await StopAsync();
                    await LoadAsync(id, deadline.Token);
                    _current = id;
                }
                var result = await _session!.DescribeAsync(jpeg, deadline.Token);
                _idle = new CancellationTokenSource();
                _ = ReleaseIdleAsync(_idle);
                return result;
            }
            catch
            {
                await StopAsync();
                throw;
            }
            finally { _gate.Release(); }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            token.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested)
                throw new RagException("RAG_VISION_TIMEOUT", "画像解析が制限時間を超えました。軽いモデルでお試しください。", 504);
            if (ex is RagException) throw;
            throw RagException.VisionModel();
        }
    }

    private async Task LoadAsync(string id, CancellationToken token)
    {
        var pair = await library.ResolveVisionAsync(id, token);
        if (AvailableMemory() < GgufVariants.VisionRam(pair.Item.Bytes))
            throw new RagException("RAG_VISION_MEMORY", "画像解析用モデルを起動する空きメモリが不足しています。", 503);
        int port;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        var credentials = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AiOrchestration", "runtime");
        _session = await LlamaCppRuntimeSession.StartAsync(new(executable!, pair.Model, Alias, credentials, port,
            ContextSize: 4096, VisionProjectorPath: pair.Projector), token);
        await RagRuntimeStartup.WaitAsync(_session, Alias, token);
    }

    private async Task ReleaseIdleAsync(CancellationTokenSource idle)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), idle.Token);
            await _gate.WaitAsync();
            try
            {
                if (idle != _idle) return;
                _idle = null;
                await StopAsync();
            }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException) when (idle.IsCancellationRequested) { }
        finally { idle.Dispose(); }
    }

    private async Task StopAsync()
    {
        var session = _session;
        _session = null;
        _current = null;
        if (session != null) await session.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            _disposed = true;
            _idle?.Cancel();
            _idle = null;
            await StopAsync();
        }
        finally { _gate.Release(); }
    }
}
