namespace AiOrchestration.Application.Tests;

public class ProjectReferenceTests
{
    [Fact]
    public void ApplicationAssemblyIsLoadable()
    {
        Assert.NotNull(typeof(global::AiOrchestration.Application.AssemblyMarker).Assembly);
    }
}
