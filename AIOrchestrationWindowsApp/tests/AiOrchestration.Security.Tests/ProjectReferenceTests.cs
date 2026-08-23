namespace AiOrchestration.Security.Tests;

public class ProjectReferenceTests
{
    [Fact]
    public void ToolInfrastructureAssemblyIsLoadable()
    {
        Assert.NotNull(typeof(global::AiOrchestration.Infrastructure.Tools.AssemblyMarker).Assembly);
    }
}
