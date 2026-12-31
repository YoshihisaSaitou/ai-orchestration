using System.Net;
using System.Security.Cryptography;
using AiOrchestration.Application.Common;
using AiOrchestration.Application.Ports;
using AiOrchestration.Application.Training;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Models;
using AiOrchestration.Host;
using AiOrchestration.Infrastructure.Models;
using AiOrchestration.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace AiOrchestration.Integration.Tests;

public sealed class TrainingTests
{
    public sealed class CpuTrainingFactAttribute : FactAttribute
    {
        public CpuTrainingFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AO_TEST_TRAIN_BASE")))
                Skip = "Set AO_TEST_TRAIN_BASE to the synthetic fixture created by tests/training/create_tiny_base.py.";
        }
    }

    [CpuTrainingFact]
    public async Task CpuJobPublishesQuantizedModelThroughAuthenticatedHost()
    {
        var root = Directory.CreateTempSubdirectory("ao-ft-cpu-").FullName;
        try
        {
            var source = Environment.GetEnvironmentVariable("AO_TEST_TRAIN_BASE")!;
            var target = Directory.CreateDirectory(Path.Combine(root, "training", "bases", "tiny"));
            foreach (var file in new DirectoryInfo(source).EnumerateFiles())
                file.CopyTo(Path.Combine(target.FullName, file.Name));
            var session = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var options = new LocalHostOptions(SqliteSchema.CreateConnectionString(Path.Combine(root, "test.db")), session,
                endpointFilePath: Path.Combine(root, "endpoint.json"), modelDirectory: Path.Combine(root, "models"));
            await using var app = await LocalHostApplication.BuildAsync(options);
            await app.StartAsync();
            using var http = new HttpClient();
            var api = new LocalApiClient(http, new Uri(new Uri(app.Urls.Single()), "/api/v1/"), session);
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            var token = deadline.Token;
            var request = Request with { Train = [new("rain", "water")], Evaluation = [new("sky", "blue")],
                Quantization = "Q4_K_M" };
            var job = await api.StartTrainingAsync(request, "cpu-training", token);
            using var poll = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (job.State is "queued" or "running" or "publishing")
            {
                await poll.WaitForNextTickAsync(token);
                job = Assert.Single((await api.TrainingAsync(token)).Jobs);
            }
            Assert.True(job.State == "succeeded", job.Error);
            Assert.NotNull(job.Before);
            Assert.NotNull(job.After);
            var installed = Assert.Single(await api.InstalledAsync(token));
            Assert.Equal(job.InstallationId, installed.Id);
            Assert.Equal("Q4_K_M", installed.Quantization);
            await new InstalledModelLibrary(options.ModelDirectory).ResolveAsync(installed.Id, token);
            await app.StopAsync();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    private static readonly TrainingRequestV1 Request = new("demo", "tiny", "test-license", "cpu", 1, "F16",
        [new("Q", "answer")], [new("other", "held out")], true);

    [Fact]
    public void SnapshotRequiresApprovalDistinctEvaluationAndCompatibleParent()
    {
        var now = DateTimeOffset.Parse("2026-01-31T23:59Z");
        var (job, input) = TrainingPlan.Create(Request with { Daily = true }, null, now);
        Assert.Equal(DateTimeOffset.Parse("2026-02-01T00:00Z"), job.Due);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(input)), job.DataHash);
        foreach (var bad in new[] {
            Request with { Approved = false }, Request with { Name = "../bad" },
            Request with { BaseModel = "CON" }, Request with { Epochs = 11 }, Request with { Evaluation = [] },
            Request with { Evaluation = [new(" Q ", "x")] }, Request with { Train = [new("Q", "<think>private")] },
            Request with { Train = [new("Q", new string('x', 4097))] }, Request with { Method = "shell" }
        }) Assert.Throws<ArgumentException>(() => TrainingPlan.Create(bad, null, now));
        var continuation = Request with { ParentId = job.Id };
        Assert.Throws<ArgumentException>(() => TrainingPlan.Create(continuation, job, now));
        var parent = job with { State = "succeeded" };
        Assert.Throws<ArgumentException>(() => TrainingPlan.Create(continuation with { BaseModel = "other" }, parent, now));
        Assert.Equal(job.Id, TrainingPlan.Create(continuation, parent, now).Job.ParentId);
    }

    [Fact]
    public async Task ArtifactIsInvisibleUntilPublishAndVerifiedOnUse()
    {
        var temp = Directory.CreateTempSubdirectory("ao-ft-gguf-");
        try
        {
            var models = Path.Combine(temp.FullName, "models");
            var library = new InstalledModelLibrary(models);
            var engine = new LocalTrainingEngine(temp.FullName, models, library);
            var (job, input) = TrainingPlan.Create(Request, null, DateTimeOffset.UtcNow);
            await engine.SaveAsync(job, input, default);
            await File.WriteAllTextAsync(Path.Combine(temp.FullName, "jobs", job.Id, "base.sha256"), new string('a', 64));
            var stage = Directory.CreateDirectory(Path.Combine(models, "pending_" + job.Id));
            var file = Path.Combine(stage.FullName, LocalTrainingEngine.OutputName(job));
            var header = new byte[64];
            await File.WriteAllBytesAsync(file, header);
            await Assert.ThrowsAsync<TrainingFailure>(() => engine.VerifyArtifactAsync(job, 1, 2, default));
            "GGUF"u8.CopyTo(header);
            header[4] = 3;
            header[8] = header[16] = 1;
            await File.WriteAllBytesAsync(file, header);
            var ready = await engine.VerifyArtifactAsync(job, 1, 2, default);
            Assert.Empty(library.List());
            engine.Publish(ready);
            Assert.Equal("local/demo", Assert.Single(library.List()).Repository);
            Assert.True(await engine.IsPublishedAsync(ready, default));
            var artifact = await library.ResolveAsync(ready.InstallationId!, default);
            header[32]++;
            await File.WriteAllBytesAsync(artifact.File, header);
            Assert.False(await engine.IsPublishedAsync(ready, default));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task ApiProtectsTrainingReplaysAndCancelsWithoutDisclosingExamples()
    {
        var root = Directory.CreateTempSubdirectory("training-api-").FullName;
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "training", "bases", "tiny")).FullName;
            await File.WriteAllTextAsync(Path.Combine(folder, "config.json"), "{}");
            await File.WriteAllTextAsync(Path.Combine(folder, "model.safetensors"), "fixture");
            var session = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var options = new LocalHostOptions(SqliteSchema.CreateConnectionString(Path.Combine(root, "test.db")), session,
                endpointFilePath: Path.Combine(root, "endpoint.json"), modelDirectory: Path.Combine(root, "models"));
            await using var app = await LocalHostApplication.BuildAsync(options);
            await app.StartAsync();
            using var http = new HttpClient();
            var uri = new Uri(new Uri(app.Urls.Single()), "/api/v1/");
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(new Uri(uri, "training"))).StatusCode);
            var api = new LocalApiClient(http, uri, session);
            var request = Request with { Daily = true };
            var invalid = await Assert.ThrowsAsync<LocalApiException>(() =>
                api.StartTrainingAsync(request with { Approved = false }, "test", default));
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            var first = await api.StartTrainingAsync(request, "test", default);
            Assert.Equal(first, await api.StartTrainingAsync(request, "test", default));
            var conflict = await Assert.ThrowsAsync<LocalApiException>(() =>
                api.StartTrainingAsync(request with { Epochs = 3 }, "test", default));
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            var overview = await api.TrainingAsync(default);
            Assert.Equal(first, Assert.Single(overview.Jobs));
            Assert.DoesNotContain("held out", System.Text.Json.JsonSerializer.Serialize(overview));
            Assert.Equal("cancelled", (await api.CancelTrainingAsync(first.Id, default)).State);
            Assert.Equal("cancelled", (await api.CancelTrainingAsync(first.Id, default)).State);
            await app.StopAsync();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task CancelWinsAgainstLateSuccessAndTerminalStatesSurviveRestart()
    {
        await using var database = await SqliteConversationRepositoryTests.TempSqliteDatabase.CreateAsync();
        using var db = new SqliteConversationRepository(database.ConnectionString);
        var engine = new FakeEngine();
        using var service = new TrainingService(db, engine, new SystemClock());
        var job = await service.StartJobAsync(Request, default);
        var running = service.RunAsync(job, default);
        await engine.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.CancelJobAsync(job.Id, default);
        engine.Resume.SetResult();
        await running;
        await service.RunAsync(job, default);
        Assert.Equal(0, engine.Published);
        var second = await service.StartJobAsync(Request, default);
        await service.RunAsync(second, default);
        await service.RunAsync(second, default);
        Assert.Equal(1, engine.Published);
        using var restored = new SqliteConversationRepository(database.ConnectionString);
        Assert.Equal("cancelled", (await restored.TrainingJobsAsync(default, job.Id)).Single().State);
        var done = (await restored.TrainingJobsAsync(default, second.Id)).Single();
        Assert.Equal("succeeded", done.State);
        Assert.Equal(1.0, done.After);
        Assert.Equal(100, done.Progress);
    }

    [Fact]
    public async Task RestartReconcilesPublishedAndInterruptedJobsBeforeNextClaim()
    {
        await using var database = await SqliteConversationRepositoryTests.TempSqliteDatabase.CreateAsync();
        using var db = new SqliteConversationRepository(database.ConnectionString);
        var engine = new FakeEngine();
        using var service = new TrainingService(db, engine, new SystemClock());
        var pending = await service.StartJobAsync(Request, default);
        var queued = await service.StartJobAsync(Request, default);
        Assert.True(await db.StoreTrainingAsync(pending with { State = "publishing", InstallationId = "fixture" },
            "queued", default));
        engine.Publish(pending);
        await service.StartAsync(default);
        try
        {
            await engine.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var recovered = (await db.TrainingJobsAsync(default, pending.Id)).Single();
            Assert.Equal("succeeded", recovered.State);
            Assert.Equal(100, recovered.Progress);
            Assert.Equal("running", (await db.TrainingJobsAsync(default, queued.Id)).Single().State);
            await service.CancelJobAsync(queued.Id, default);
        }
        finally
        {
            engine.Resume.TrySetResult();
            await service.StopAsync(default);
        }
        Assert.Equal(1, engine.Published);
    }

    private sealed class FakeEngine : ITrainingEngine
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Published { get; private set; }
        public string[] Bases() => ["tiny"];
        public bool Configured => true;
        public Task SaveAsync(TrainingJobV1 job, byte[] input, CancellationToken token) => Task.CompletedTask;
        public async Task<TrainingJobV1> PrepareAsync(TrainingJobV1 job, Func<int, Task> progress, CancellationToken token)
        {
            await progress(50);
            Started.TrySetResult();
            await Resume.Task;
            return job with { Before = 2, After = 1, InstallationId = "fixture" };
        }
        public void Publish(TrainingJobV1 job) => Published++;
        public Task<bool> IsPublishedAsync(TrainingJobV1 job, CancellationToken token) => Task.FromResult(Published > 0);
    }
}
