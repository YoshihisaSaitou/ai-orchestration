namespace AiOrchestration.Desktop.Tests;

public class ProjectReferenceTests
{
    [Fact]
    public void DesktopPresentationAndClientBoundariesAreLoadableWithoutUiRuntime()
    {
        Assert.NotNull(typeof(global::AiOrchestration.Client.AssemblyMarker).Assembly);
        Assert.NotNull(typeof(global::AiOrchestration.Presentation.ChatViewModel).Assembly);
    }
}
