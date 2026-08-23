namespace AiOrchestration.Desktop.Tests;

public class ProjectReferenceTests
{
    [Fact]
    public void DesktopClientBoundaryIsLoadableWithoutUiRuntime()
    {
        Assert.NotNull(typeof(global::AiOrchestration.Client.AssemblyMarker).Assembly);
    }
}
