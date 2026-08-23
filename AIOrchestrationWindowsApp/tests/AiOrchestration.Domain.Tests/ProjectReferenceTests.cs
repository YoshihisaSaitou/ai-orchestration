namespace AiOrchestration.Domain.Tests;

public class ProjectReferenceTests
{
    [Fact]
    public void DomainAssemblyIsLoadable()
    {
        Assert.NotNull(typeof(global::AiOrchestration.Domain.AssemblyMarker).Assembly);
    }
}
