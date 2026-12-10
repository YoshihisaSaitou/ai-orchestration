namespace AiOrchestration.Contracts.Models;

public sealed record LoadedModelV1(string ModelId, string FileName, string? Repository = null, string? Revision = null, string? InstallationId = null);
public sealed record WorkerModelReportV1(string State, LoadedModelV1? Model, DateTimeOffset ObservedAt, long Sequence = 0, bool CanSwitch = false);
public sealed record RuntimeStatusV1(string State, IReadOnlyList<LoadedModelV1> Models);

public sealed record InstalledModelV1(string Id, string Repository, string Revision, string FileName, string Quantization, long Bytes, bool CanLoad = true)
{
    public string Label => Id == "default" ? "起動設定のモデル" : $"{Repository} · {FileName} · {Revision[..8]}" +
        (CanLoad ? "" : "（画像用補助ファイル。本体GGUFが必要です）");
}
public sealed record ModelSwitchV1(Guid RequestId, string InstallationId, string State, string Message);
public sealed record ModelSwitchPollV1(ModelSwitchV1? Request);
public sealed record ModelSwitchResultV1(Guid RequestId, bool Loaded, string Code);
