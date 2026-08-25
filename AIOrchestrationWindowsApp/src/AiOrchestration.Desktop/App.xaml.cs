using AiOrchestration.Client;
using Microsoft.UI.Xaml;

namespace AiOrchestration.Desktop;

public partial class App : Application
{
    private readonly HttpClient _httpClient = new();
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
                cancellationToken: cancellationToken));
        _window.Closed += OnWindowClosed;
        _window.Activate();
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _httpClient.Dispose();
        _window = null;
    }
}
