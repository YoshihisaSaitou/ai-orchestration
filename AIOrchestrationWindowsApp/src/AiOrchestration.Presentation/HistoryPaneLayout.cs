namespace AiOrchestration.Presentation;

public sealed class HistoryPaneLayout
{
    public const double CompactWidth = 900;
    public const double InspectorWidth = 284;
    private const double DefaultWidth = 268;
    private double _preferredWidth = DefaultWidth;

    public double WidthFor(double workspaceWidth, bool inspecting) =>
        workspaceWidth < CompactWidth ? DefaultWidth : Clamp(_preferredWidth, workspaceWidth, inspecting);

    public double ResizeBy(double delta, double workspaceWidth, bool inspecting)
    {
        var current = WidthFor(workspaceWidth, inspecting);
        if (workspaceWidth < CompactWidth || !double.IsFinite(delta)) return current;

        // Temporary constraints and outward input at a limit must not erase a wider preference.
        var next = Clamp(current + delta, workspaceWidth, inspecting);
        if (next != current) _preferredWidth = next;
        return next;
    }

    private static double Clamp(double width, double workspaceWidth, bool inspecting)
    {
        var reserved = inspecting ? 348 + InspectorWidth : 420;
        return Math.Clamp(width, 240, Math.Min(520, workspaceWidth - reserved));
    }
}
