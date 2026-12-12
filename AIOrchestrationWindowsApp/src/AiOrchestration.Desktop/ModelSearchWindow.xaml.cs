using AiOrchestration.Client;
using AiOrchestration.Contracts.Models;
using AiOrchestration.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AiOrchestration.Desktop;

public sealed partial class ModelSearchWindow : Window
{
    private bool ready;
    public ModelSearchViewModel ViewModel { get; }
    public CurrentModelViewModel CurrentModel { get; }
    public ModelSearchWindow(Func<CancellationToken, Task<IModelSearchClient>> connect, CurrentModelViewModel currentModel)
    {
        CurrentModel = currentModel;
        ViewModel = new(connect);
        InitializeComponent();
        WindowIcon.Apply(AppWindow);
        Root.DataContext = ViewModel;
        Root.Loaded += OnLoaded;
        Closed += (_, _) => { ready = false; ViewModel.Dispose(); };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Root.Loaded -= OnLoaded;
        ready = true;
        Query.Focus(FocusState.Programmatic);
        await Search();
    }
    private Task Search(bool debounce = false) => ready ? ViewModel.SearchAsync(new CatalogQueryV1(Query.Text,
        (Sort.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "match", Format.IsChecked == true, Fits.IsChecked == true),
        debounce: debounce) : Task.CompletedTask;
    private async void QueryChanged(object sender, TextChangedEventArgs e) => await Search(debounce: true);
    private async void SortChanged(object sender, SelectionChangedEventArgs e) => await Search();
    private async void Refresh(object sender, RoutedEventArgs e) => await Search();
    private async void More(object sender, RoutedEventArgs e) => await ViewModel.MoreAsync();
    private async void Pick(object sender, SelectionChangedEventArgs e)
    {
        if (Rows?.SelectedItem is ModelResult row && row != ViewModel.Selected) await ViewModel.SelectAsync(row);
    }
    private async void OpenLibrary(Expander sender, ExpanderExpandingEventArgs args) => await ViewModel.RefreshInstalledAsync();
    private async void RefreshLibrary(object sender, RoutedEventArgs args) => await ViewModel.RefreshInstalledAsync();
    private async void UseModel(object sender, RoutedEventArgs args) => await ViewModel.LoadInstalledAsync();
    private async void Download(object sender, RoutedEventArgs e) => await ViewModel.DownloadAsync();
    private void Cancel(object sender, RoutedEventArgs e) => ViewModel.CancelDownload();
}
