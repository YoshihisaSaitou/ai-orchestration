using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;

namespace AiOrchestration.Desktop;

public sealed partial class HistoryResizeSurface : Grid
{
    public HistoryResizeSurface() =>
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
}
