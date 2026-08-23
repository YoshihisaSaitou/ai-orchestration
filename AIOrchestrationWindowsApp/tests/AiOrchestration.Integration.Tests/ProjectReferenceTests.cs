namespace AiOrchestration.Integration.Tests;

public class ProjectReferenceTests
{
    [Fact]
    public void ClientAssemblyIsLoadable()
    {
        Assert.NotNull(typeof(global::AiOrchestration.Client.AssemblyMarker).Assembly);
    }
}
