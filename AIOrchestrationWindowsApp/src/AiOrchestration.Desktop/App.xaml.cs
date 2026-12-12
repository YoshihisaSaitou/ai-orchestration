using AiOrchestration.Client;
using Microsoft.UI.Xaml;

namespace AiOrchestration.Desktop;

public partial class App : Application
{
    private readonly HttpClient _httpClient = new();
    private readonly HttpClient _catalogHttp = new() { Timeout = Timeout.InfiniteTimeSpan };
    private Window? _window;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow(async cancellationToken =>
            await Task.Run(() => LocalHostStartup.ConnectAsync(_httpClient, StartBundledHost,
                cancellationToken: cancellationToken), cancellationToken),
            async cancellationToken => await LocalHostDiscovery.ConnectAsync(_catalogHttp, cancellationToken: cancellationToken),
            async token =>
            {
                var client = await LocalHostDiscovery.ConnectAsync(_httpClient, cancellationToken: token);
                return await client.ReadRuntimeStatusAsync(token);
            });
        _window.Closed += OnWindowClosed;
        _window.Activate();
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _httpClient.Dispose();
        _catalogHttp.Dispose();
        _window = null;
    }

    private static void StartBundledHost()
    {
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
