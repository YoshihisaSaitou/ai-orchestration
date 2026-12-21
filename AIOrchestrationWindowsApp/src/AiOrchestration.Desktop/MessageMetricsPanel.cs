using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace AiOrchestration.Desktop;

// Keep each metric and its unit together when the conversation pane narrows.
public sealed class MessageMetricsPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize) => LayoutMetrics(availableSize.Width, false);
    protected override Size ArrangeOverride(Size finalSize)
    {
        LayoutMetrics(finalSize.Width, true);
        return finalSize;
    }

    private Size LayoutMetrics(double width, bool arrange)
    {
        const double gap = 4;
        double x = 0, y = 0, height = 0, used = 0;
        foreach (var child in Children)
        {
            if (!arrange) child.Measure(new Size(width, double.PositiveInfinity));
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > width)
            {
                y += height + gap;
                x = height = 0;
            }
            if (arrange) child.Arrange(new Rect(x, y, size.Width, size.Height));
            height = Math.Max(height, size.Height);
            used = Math.Max(used, x + size.Width);
            x += size.Width + gap;
        }
        return new Size(used, y + height);
    }
}
