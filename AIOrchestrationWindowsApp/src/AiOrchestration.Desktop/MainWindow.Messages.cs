using AiOrchestration.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Automation;
using Windows.System;
using Windows.ApplicationModel.DataTransfer;

namespace AiOrchestration.Desktop;

public sealed partial class MainWindow
{
    private Func<Uri, Task<bool>> _openWebReference = async uri =>
        await Launcher.LaunchUriAsync(uri, new LauncherOptions { IgnoreAppUriHandlers = true });

    private void RenderMessageBody(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        var body = (TextBlock)sender;
        body.Inlines.Clear();
        if (args.NewValue is not ChatMessageItemViewModel message) return;
        var links = WebReferenceLink.Find(message);
        if (links.Count == 0)
        {
            body.Text = message.Content;
            return;
        }

        var offset = 0;
        foreach (var link in links)
        {
            body.Inlines.Add(new Run { Text = message.Content[offset..link.Start] });
            var url = link.Destination.OriginalString;
            var hyperlink = new Hyperlink();
            hyperlink.Inlines.Add(new Run { Text = url });
            AutomationProperties.SetName(hyperlink, $"既定のブラウザで開く {url}");
            hyperlink.Click += async (_, _) => await OpenWebReferenceAsync(link.Destination);
            body.Inlines.Add(hyperlink);
            offset = link.Start + url.Length;
        }
        if (offset < message.Content.Length)
            body.Inlines.Add(new Run { Text = message.Content[offset..] });
    }

    private async Task OpenWebReferenceAsync(Uri destination)
    {
        try
        {
            if (await _openWebReference(destination)) return;
        }
        catch (Exception)
        {
            // Windows can throw if the browser association is unavailable.
        }
        ViewModel.ReportWebReferenceFailure();
    }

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
