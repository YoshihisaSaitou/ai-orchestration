using AiOrchestration.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AiOrchestration.Desktop;

public sealed partial class RoleModelsDialog : ContentDialog
{
    public RoleModelsViewModel ViewModel { get; }

    public RoleModelsDialog(RoleModelsViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
    }

    private async void Reload(object sender, RoutedEventArgs args) => await ViewModel.ReloadAsync();
    private void Reset(object sender, RoutedEventArgs args) => ViewModel.Reset();

    private async void Save(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try { args.Cancel = !await ViewModel.SaveAsync(); }
        finally { deferral.Complete(); }
    }
}
