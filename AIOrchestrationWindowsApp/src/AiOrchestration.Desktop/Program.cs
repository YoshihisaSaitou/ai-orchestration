using AiOrchestration.Client;

namespace AiOrchestration.Desktop;

internal static class Program
{
    // This client only addresses the verified loopback Host.
    internal static HttpClient Http { get; } = new(new SocketsHttpHandler { UseProxy = false });
    internal static CancellationTokenSource Lifetime { get; } = new();
    internal static Func<CancellationToken, Task<ILocalApiClient>> Connect { get; private set; } = null!;

    private static readonly CancellationTokenSource Startup = new();

    internal static Host.DesktopLaunch? Launch { get; private set; }

    internal static void EndStartup()
    {
        Launch?.CancelUnused();
        Startup.Cancel();
    }

    [STAThread]
    private static void Main(string[] args)
    {
        // Let the bundled Host start while WinUI initializes its dispatcher and XAML.
        using var launch = Host.DesktopLaunch.Parse(args);
        Launch = launch;
        using var priority = new Host.StartupPriority(launch is not null);
        using var startup = Startup;
        using var restore = startup.Token.Register(priority.Restore);
        startup.CancelAfter(TimeSpan.FromSeconds(30));
        using (Http)
        using (Lifetime)
        {
            try
            {
                Connect = LocalHostStartup.PrepareConnection(Http, StartBundledHost, Lifetime.Token);
                XamlGeneratedProgram.XamlGeneratedMain();
            }
            finally
            {
                EndStartup();
                Lifetime.Cancel();
            }
        }
    }

    private static void StartBundledHost()
    {
        if (Launch?.Activate() == true)
            return;
        var directory = Path.Combine(AppContext.BaseDirectory, "Host");
        var executable = Path.Combine(directory, "AiOrchestration.Host.exe");
        try
        {
            using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(executable)
            {
                WorkingDirectory = directory,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new LocalHostDiscoveryException("LOCAL_HOST_START_FAILED",
                "同梱の Local Host を起動できません。インストール状態を確認してください。", error);
        }
    }
}
