namespace AiOrchestration.Contract.Tests;

public class ProjectReferenceTests
{
    [Fact]
    public void ContractsAssemblyIsLoadable()
    {
        Assert.NotNull(typeof(global::AiOrchestration.Contracts.AssemblyMarker).Assembly);
    }
}
