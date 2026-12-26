using AiOrchestration.Contracts.Rag;
using AiOrchestration.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace AiOrchestration.Desktop;

public sealed partial class KnowledgeDialog : ContentDialog
{
    private readonly nint _window;
    public KnowledgeViewModel Editor { get; }
    public RagSelectionV1? Selection { get; private set; }

    public KnowledgeDialog(KnowledgeViewModel editor, Window window)
    {
        Editor = editor;
        _window = WinRT.Interop.WindowNative.GetWindowHandle(window);
        InitializeComponent();
    }

    private async void LoadLibrary(object sender, RoutedEventArgs args)
    {
        if (sender is Button || !Editor.Ready) await Editor.OpenAsync();
    }
    private async void Search(object sender, RoutedEventArgs args) => await Editor.SearchAsync();
    private async void Rebuild(object sender, RoutedEventArgs args) => await Editor.RebuildAsync();
    private void CancelWork(object sender, RoutedEventArgs args) => Editor.Cancel();
    private async void Remove(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: KnowledgeRow row }) await Editor.RemoveAsync(row);
    }

    private async void PickFile(object sender, RoutedEventArgs args)
    {
        var picker = new FileOpenPicker();
        foreach (var extension in RagFiles.Extensions) picker.FileTypeFilter.Add(extension);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, _window);
        if (await picker.PickSingleFileAsync() is { } file) await Editor.ImportAsync(file.Path, false);
    }

    private async void PickFolder(object sender, RoutedEventArgs args)
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, _window);
        if (await picker.PickSingleFolderAsync() is { } folder) await Editor.ImportAsync(folder.Path, true);
    }

    private void Apply(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = !Editor.TrySelect(out var selection);
        Selection = selection;
    }
}
