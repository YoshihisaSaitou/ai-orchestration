namespace AiOrchestration.Application.Ports;

public sealed class TrainingFailure(string safeMessage) : Exception(safeMessage);
