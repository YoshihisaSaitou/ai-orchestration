using AiOrchestration.Presentation;
using AiOrchestration.Contracts.Models;
using AiOrchestration.Client;

namespace AiOrchestration.Desktop.Tests;

public sealed class TrainingEditorTests
{
    [Fact]
    public void PublicPairsAndQuotedCsvRoundTripWithoutSystemMessages()
    {
        var rows = TrainingData.Pairs([
            new("1", "b", "system", "", "private", null),
            new("2", "b", "user", "", "a,b", null),
            new("3", "b", "assistant", "", "例", null)]).ToArray();
        Assert.Equal(new TrainingExampleV1("a,b", "例"), Assert.Single(rows));
        Assert.Equal(rows, TrainingData.Parse("prompt,answer\n\"a,b\",例", ".csv"));
        Assert.Equal(rows, TrainingData.Parse(TrainingData.Lines(rows), ".jsonl"));
        Assert.Equal(rows, TrainingData.Parse("a,b\r\n例", ".txt"));
        Assert.Throws<FormatException>(() => TrainingData.Parse("question only", ".txt"));
    }

    [Fact]
    public async Task ApprovalBusyAndDisposalPreventDuplicateSubmission()
    {
        var calls = 0;
        var pending = new TaskCompletionSource<ITrainingClient>(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new TrainingViewModel(token => { calls++; return pending.Task.WaitAsync(token); });
        Task Submit(bool approved) => model.SubmitAsync("a", "b", "license", "cpu", 1, "F16", "", "", approved, false);
        await Submit(false);
        Assert.Equal(0, calls);
        var request = Submit(true);
        Assert.False(model.Available);
        await Submit(true);
        Assert.Equal(1, calls);
        model.Dispose();
        await request;
        Assert.False(model.Available);
    }
}
