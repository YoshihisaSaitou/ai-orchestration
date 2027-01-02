using System.ComponentModel;
using System.Diagnostics;

namespace AiOrchestration.Host;

// Keep the Host responsive to the Desktop startup deadline on a busy machine.
internal sealed class StartupPriority : IDisposable
{
    private readonly Process _process = Process.GetCurrentProcess();
    private bool _raised;

    public StartupPriority(bool boostedByLauncher = false)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                return;

            if (boostedByLauncher && _process.PriorityClass == ProcessPriorityClass.AboveNormal)
                _raised = true;
            else if (_process.PriorityClass == ProcessPriorityClass.Normal)
            {
                _process.PriorityClass = ProcessPriorityClass.AboveNormal;
                _raised = true;
            }
        }
        catch (Win32Exception)
        {
            // Priority changes are optional under restricted process policies.
        }
    }

    public void Restore()
    {
        if (!_raised)
        {
            return;
        }

        try
        {
            _process.Refresh();
            if (_process.PriorityClass == ProcessPriorityClass.AboveNormal)
            {
                _process.PriorityClass = ProcessPriorityClass.Normal;
            }

            _raised = false;
        }
        catch (Win32Exception)
        {
            // A failed reset must not prevent connection. Dispose retries at shutdown.
        }
    }

    public void Dispose()
    {
        Restore();
        _process.Dispose();
    }
}
