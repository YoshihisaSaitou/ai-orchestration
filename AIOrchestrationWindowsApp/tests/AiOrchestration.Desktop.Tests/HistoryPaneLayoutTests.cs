using AiOrchestration.Presentation;

namespace AiOrchestration.Desktop.Tests;

public sealed class HistoryPaneLayoutTests
{
    [Theory]
    [InlineData(899, false, 268)]
    [InlineData(900, false, 480)]
    [InlineData(900, true, 268)]
    [InlineData(1000, true, 368)]
    [InlineData(1152, true, 520)]
    [InlineData(1600, false, 520)]
    public void WidthTracksAvailableSpaceWithoutLosingPreference(double workspace, bool inspecting, double limit)
    {
        var pane = new HistoryPaneLayout();
        Assert.Equal(268, pane.WidthFor(workspace, inspecting));
        Assert.Equal(520, pane.ResizeBy(1000, 1600, false));
        Assert.Equal(limit, pane.WidthFor(workspace, inspecting));
        Assert.Equal(limit, pane.ResizeBy(8, workspace, inspecting));
        Assert.Equal(520, pane.WidthFor(1600, false));
    }

    [Fact]
    public void ResizeStartsFromVisibleWidthAndOnlyChangesThisWindow()
    {
        var pane = new HistoryPaneLayout();
        Assert.Equal(400, pane.ResizeBy(132, 1200, false));
        Assert.Equal(360, pane.ResizeBy(-8, 1000, true));
        Assert.Equal(360, pane.WidthFor(1200, false));
        Assert.Equal(268, pane.ResizeBy(-8, 899, false));
        Assert.Equal(360, pane.ResizeBy(double.NaN, 1200, false));
        Assert.Equal(240, pane.ResizeBy(-500, 900, true));
        Assert.Equal(248, pane.ResizeBy(8, 900, true));
        Assert.Equal(268, new HistoryPaneLayout().WidthFor(1200, false));
    }
}
