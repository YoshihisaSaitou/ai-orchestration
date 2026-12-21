using AiOrchestration.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Windows.ApplicationModel.DataTransfer;

namespace AiOrchestration.Desktop;

public sealed partial class MainWindow
{
    private void BindMessageAction(object sender, RoutedEventArgs args) =>
        ((Button)sender).SetBinding(Control.IsEnabledProperty, new Binding
        {
            Source = ViewModel,
            Path = new PropertyPath(nameof(ChatViewModel.CanManageChat)),
            Mode = BindingMode.OneWay
        });

    private void CopyMessage(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: ChatMessageItemViewModel message }) return;
        try
        {
            var data = new DataPackage();
            data.SetText(message.Content);
            Clipboard.SetContent(data);
            ViewModel.ReportCopyResult(true);
        }
        catch (Exception)
        {
            ViewModel.ReportCopyResult(false);
        }
    }

    private void EditMessage(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: ChatMessageItemViewModel message } button ||
            !ViewModel.CanManageChat || !ViewModel.Messages.Contains(message)) return;
        ViewModel.SelectedMessage = message;
        ViewModel.EditContent = message.Content;
        EditButton.Flyout.ShowAt(button);
    }

    private async void ForkMessage(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: ChatMessageItemViewModel message })
            await ViewModel.ChangeMessagesAsync(message, fork: true);
    }

    private async void RemoveMessage(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: ChatMessageItemViewModel message } || !ViewModel.CanManageChat) return;
        var confirm = new ContentDialog
        {
            XamlRoot = Workspace.XamlRoot,
            Title = "このメッセージを削除しますか？",
            Content = "この1件だけを現在の会話から外します。後続のメッセージと元の記録は残ります。",
            PrimaryButtonText = "削除",
            CloseButtonText = "キャンセル",
            DefaultButton = ContentDialogButton.Close
        };
        if (await confirm.ShowAsync() == ContentDialogResult.Primary)
            await ViewModel.ChangeMessagesAsync(message, fork: false);
    }
}
