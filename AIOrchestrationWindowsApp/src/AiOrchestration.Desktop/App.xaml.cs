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
            await LocalHostDiscovery.ConnectAsync(
                _httpClient,
                cancellationToken: cancellationToken),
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
}
