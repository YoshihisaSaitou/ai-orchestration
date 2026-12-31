using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using AiOrchestration.Application.Ports;
using AiOrchestration.Application.Training;
using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Infrastructure.Models;

public sealed class LocalTrainingEngine(string root, string models, InstalledModelLibrary library) : ITrainingEngine
{
    private static string? Tool(string key)
    {
        var file = Environment.GetEnvironmentVariable("AO_TRAIN_" + key);
        return file != null && Path.IsPathFullyQualified(file) && !file.StartsWith(@"\\", StringComparison.Ordinal)
            && File.Exists(file) ? file : null;
    }

    private static string Script => Path.Combine(AppContext.BaseDirectory, "train_local.py");
    public bool Configured => Tool("PYTHON") != null && Tool("CONVERTER") != null && File.Exists(Script);

    private static string Folder(string parent, string name)
    {
        if (!TrainingPlan.Identifier(name)) throw new InvalidDataException();
        var path = Path.Combine(parent, name);
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        return path;
    }

    private string Job(string id) => Folder(Folder(root, "jobs"), id);
    private string Base(string name) => Folder(Folder(root, "bases"), name);
    private string Stage(string id) => Folder(models, "pending_" + id);

    public string[] Bases()
    {
        var path = Folder(root, "bases");
        if (!Directory.Exists(path)) return [];
        return new DirectoryInfo(path).EnumerateDirectories()
            .Where(d => TrainingPlan.Identifier(d.Name) && !d.Attributes.HasFlag(FileAttributes.ReparsePoint)
                && File.Exists(Path.Combine(d.FullName, "config.json")) && d.EnumerateFiles("*.safetensors").Any())
            .Select(d => d.Name).Order(StringComparer.Ordinal).ToArray();
    }

    public async Task SaveAsync(TrainingJobV1 job, byte[] input, CancellationToken token)
    {
        var path = Job(job.Id);
        Directory.CreateDirectory(path);
        await using var file = new FileStream(Path.Combine(path, "examples.json"), FileMode.CreateNew, FileAccess.Write);
        await file.WriteAsync(input, token);
    }

    public async Task<TrainingJobV1> PrepareAsync(TrainingJobV1 job, Func<int, Task> progress, CancellationToken token)
    {
        if (!Configured || job.Quantization != "F16" && Tool("QUANTIZER") == null)
            throw new TrainingFailure("学習用Python、GGUF変換または量子化ツールが未設定です。");
        var work = Job(job.Id);
        var source = Base(job.BaseModel);
        var bytes = new DirectoryInfo(source).EnumerateFiles("*.safetensors").Sum(f => f.Length);
        if (bytes == 0 || HubCatalog.AvailablePhysicalMemory() < bytes * 3 + (512L << 20))
            throw new TrainingFailure("ベースの重みまたは統合用の空きメモリが不足しています。");
        var python = Tool("PYTHON")!;
        List<string> args = ["-I", Script, source, job.Method, job.Epochs.ToString(), job.DataHash];
        if (job.ParentId != null) args.Add(Job(job.ParentId));
        await ExecuteAsync(work, python, args, progress, token);
        var metrics = JsonSerializer.Deserialize<double[]>(await File.ReadAllBytesAsync(Path.Combine(work, "metrics.json"), token));
        if (metrics is not { Length: 2 } || !metrics.All(x => double.IsFinite(x) && x >= 0)) throw new InvalidDataException();
        var stage = Stage(job.Id);
        Directory.CreateDirectory(stage);
        var filename = OutputName(job);
        var output = Path.Combine(stage, filename);
        var half = job.Quantization == "F16" ? output : Path.Combine(work, "half.gguf");
        await ExecuteAsync(work, python, ["-E", "-s", Tool("CONVERTER")!, Path.Combine(work, "merged"),
            "--outfile", half, "--outtype", "f16"], null, token);
        await progress(90);
        if (job.Quantization != "F16")
            await ExecuteAsync(work, Tool("QUANTIZER")!, [half, output, job.Quantization], null, token);
        await progress(95);
        return await VerifyArtifactAsync(job, metrics[0], metrics[1], token);
    }

    // Keep user-defined names out of the file classification rules for vision projectors.
    internal static string OutputName(TrainingJobV1 job) => $"trained-{job.Id[3..]}-{job.Quantization}.gguf";

    internal async Task<TrainingJobV1> VerifyArtifactAsync(TrainingJobV1 job, double before, double after,
        CancellationToken token)
    {
        var work = Job(job.Id);
        var stage = Stage(job.Id);
        var filename = OutputName(job);
        var output = Path.Combine(stage, filename);
        if (File.GetAttributes(output).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        await using var stream = File.OpenRead(output);
        var header = new byte[24];
        await stream.ReadExactlyAsync(header, token);
        if (!header.AsSpan(0, 4).SequenceEqual("GGUF"u8) || BitConverter.ToUInt32(header, 4) != 3 ||
            BitConverter.ToUInt64(header, 8) == 0 || BitConverter.ToUInt64(header, 16) == 0 || stream.Length <= header.Length)
            throw new TrainingFailure("生成ファイルが対応GGUFではありません。");
        stream.Position = 0;
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token));
        var repository = "local/" + job.Name;
        var revision = hash[..40];
        var variant = new CatalogVariantV1(job.Id, job.Quantization,
            [new(filename, stream.Length, hash)], stream.Length, 0, "unknown", true);
        var manifest = new
        {
            Repository = repository, Commit = revision, job.License, AcceptedAt = job.Created, Variant = variant,
            Source = "local-training", job.Id, job.ParentId, job.DataHash, job.BaseModel,
            BaseHash = await File.ReadAllTextAsync(Path.Combine(work, "base.sha256"), token)
        };
        await File.WriteAllBytesAsync(Path.Combine(stage, "manifest.json"), JsonSerializer.SerializeToUtf8Bytes(manifest), token);
        return job with { Before = before, After = after,
            InstallationId = HubDownload.InstallationId(repository, revision, variant.Id) };
    }

    public void Publish(TrainingJobV1 job) =>
        Directory.Move(Stage(job.Id), Folder(models, job.InstallationId!));

    public async Task<bool> IsPublishedAsync(TrainingJobV1 job, CancellationToken token)
    {
        try { await library.ResolveAsync(job.InstallationId!, token); return true; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }

    private static async Task ExecuteAsync(string directory, string executable, List<string> args,
        Func<int, Task>? progress, CancellationToken token)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment["HF_HUB_OFFLINE"] = "1";
        start.Environment["TRANSFORMERS_OFFLINE"] = "1";
        start.Environment.Remove("HF_TOKEN");
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException();
        try
        {
            var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            while (await process.StandardOutput.ReadLineAsync(token) is { } line)
                if (progress != null && int.TryParse(line, out var percent) && percent is > 0 and <= 80)
                    await progress(percent);
            await process.WaitForExitAsync(token);
            await drain;
            if (process.ExitCode != 0)
                throw new TrainingFailure(progress == null ? "GGUF変換・量子化に失敗しました。対応形式と依存関係を確認してください。" :
                    process.ExitCode switch
                    {
                        11 => "CUDAを利用できません。",
                        12 => "テンプレート非対応または1024トークン超過です。",
                        13 => "損失が有限値ではありません。",
                        14 => "データ、親またはベースが変更されています。",
                        15 => "重み、空き容量またはGPUメモリを確認してください。",
                        _ => "学習に失敗しました。Python環境、対応モデルとメモリを確認してください。"
                    });
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }
}
