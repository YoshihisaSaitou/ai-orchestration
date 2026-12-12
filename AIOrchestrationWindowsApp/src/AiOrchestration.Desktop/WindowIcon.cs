using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;

namespace AiOrchestration.Desktop;

internal static class WindowIcon
{
    public static void Apply(AppWindow window)
    {
        try
        {
            window.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Brand", "AiOrchestration.ico"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException or ArgumentException)
        {
            // A missing or damaged icon must not prevent the window from opening.
            System.Diagnostics.Trace.TraceWarning("Window icon unavailable (0x{0:X8}).", error.HResult);
        }
    }
}
