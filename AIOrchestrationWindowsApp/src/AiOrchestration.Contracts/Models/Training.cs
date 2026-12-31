namespace AiOrchestration.Contracts.Models;

public sealed record TrainingExampleV1(string Prompt, string Answer);

public sealed record TrainingRequestV1(string Name, string BaseModel, string License, string Method,
    int Epochs, string Quantization, TrainingExampleV1[] Train, TrainingExampleV1[] Evaluation,
    bool Approved, bool Daily = false, string? ParentId = null);

public sealed record TrainingJobV1(string Id, DateTimeOffset Created, DateTimeOffset Due,
    string Name, string BaseModel, string License, string Method, int Epochs, string Quantization,
    string? ParentId, string DataHash, int TrainCount, int EvaluationCount,
    string State = "queued", int Progress = 0, double? Before = null, double? After = null,
    string? InstallationId = null, string? Error = null);

public sealed record TrainingOverviewV1(string[] Bases, TrainingJobV1[] Jobs, bool Configured);
