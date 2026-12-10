using AiOrchestration.Application.Runs;
using AiOrchestration.Contracts.Runs;

namespace AiOrchestration.Application.Tests;

public sealed class DeterministicVerifierExecutorTests
{
    private readonly DeterministicVerifierExecutor _executor = new();

    [Theory]
    [InlineData("2 + 3 = 5", "verified", "5")]
    [InlineData("2 * 3 = 7", "contradicted", "6")]
    [InlineData("1 / 0 = 0", "error", "arithmetic_error")]
    public void DecimalArithmeticPreservesDistinctOutcomes(string text, string status, string observed)
    {
        var claim = Assert.Single(_executor.Execute("worker_test", Context(text)).Claims);

        Assert.Equal("arithmetic", claim.ClaimType);
        Assert.Equal("decimal-arithmetic-v1", claim.Method);
        Assert.Equal(status, claim.Status);
        Assert.Equal(observed, claim.Observed);
    }

    [Theory]
    [InlineData("{\"answer\":42}", "verified", "valid_json")]
    [InlineData("{\"answer\":}", "contradicted", "invalid_json")]
    public void JsonSyntaxIsCheckedWithoutClaimingSchemaValidation(string text, string status, string observed)
    {
        var claim = Assert.Single(_executor.Execute("worker_test", Context(text)).Claims);

        Assert.Equal("json", claim.ClaimType);
        Assert.Equal("json-syntax-v1", claim.Method);
        Assert.Equal(status, claim.Status);
        Assert.Equal(observed, claim.Observed);
    }

    [Fact]
    public void UnsupportedTextRemainsNotRun()
    {
        var claim = Assert.Single(_executor.Execute("worker_test", Context("A factual prose claim.")).Claims);

        Assert.Equal("text", claim.ClaimType);
        Assert.Equal("unsupported-v1", claim.Method);
        Assert.Equal("not_run", claim.Status);
        Assert.Null(claim.Observed);
    }

    private static WorkerVerifierContextResponseV1 Context(string candidateText) => new(
        "verification-context-v1",
        "run_test",
        5,
        "ans_test",
        $"sha256:{new string('a', 64)}",
        candidateText,
        "crv_test");
}
