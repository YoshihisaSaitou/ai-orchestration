namespace AiOrchestration.Host;

// Linked into the two standalone executables. The random id scopes the decision
// to one launch. It never grants API access or replaces endpoint validation.
internal sealed class DesktopLaunch : IDisposable
{
    private readonly EventWaitHandle _activate;
    private readonly EventWaitHandle _cancel;
    private int _decided;
    private readonly string _name;

    private DesktopLaunch(Guid id)
    {
        _name = $@"Local\AiOrchestration-{id:B}";
        _activate = new(false, EventResetMode.ManualReset, _name + "-activate");
        _cancel = new(false, EventResetMode.ManualReset, _name + "-cancel");
    }

    public static DesktopLaunch? Parse(string[] args) =>
        args is ["--parallel-start", var value] && Guid.TryParseExact(value, "B", out var id)
            && id != Guid.Empty ? new DesktopLaunch(id) : null;

    // Only the first discovery attempt may use the prepared process.
    public bool Activate() =>
        Interlocked.CompareExchange(ref _decided, 1, 0) == 0 && _activate.Set();

    public void CancelUnused()
    {
        if (Interlocked.CompareExchange(ref _decided, 1, 0) == 0)
            _cancel.Set();
    }

    public bool WaitForActivation(TimeSpan timeout) =>
        WaitHandle.WaitAny([_cancel, _activate], timeout) == 1;

#if DEBUG
    public void ReportConnected()
    {
        if (EventWaitHandle.TryOpenExisting(_name + "-connected", out var connected))
        {
            using (connected)
                connected.Set();
        }
    }
#endif

    public void Dispose()
    {
        _activate.Dispose();
        _cancel.Dispose();
    }
}
