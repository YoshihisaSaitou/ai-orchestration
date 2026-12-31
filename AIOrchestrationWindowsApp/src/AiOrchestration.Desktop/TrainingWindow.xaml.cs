using AiOrchestration.Client;
using AiOrchestration.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace AiOrchestration.Desktop;

public sealed partial class TrainingWindow : Window
{
    private readonly Func<ChatMessageItemViewModel[]> history;
    private readonly DispatcherTimer refresh = new() { Interval = TimeSpan.FromSeconds(4) };
    public TrainingViewModel Model { get; }

    public TrainingWindow(Func<CancellationToken, Task<ITrainingClient>> connect, Func<ChatMessageItemViewModel[]> history)
    {
        this.history = history;
        Model = new(connect);
        InitializeComponent();
        WindowIcon.Apply(AppWindow);
        Train.PlaceholderText = Evaluation.PlaceholderText = """{"prompt":"質問","answer":"模範回答"}""";
        refresh.Tick += Refresh;
        Root.Loaded += async (_, _) =>
        {
            Base.Focus(FocusState.Programmatic);
            refresh.Start();
            await Model.RefreshAsync();
        };
        Closed += (_, _) =>
        {
            refresh.Stop();
            refresh.Tick -= Refresh;
            Model.Dispose();
        };
    }

    private async void Refresh(object? sender, object args) => await Model.RefreshAsync();

    private void ResetApproval()
    {
        if (Approved != null) Approved.IsChecked = false;
        Model.Changed();
    }

    private void Edit(object sender, TextChangedEventArgs args) => ResetApproval();
    private void Selection(object sender, SelectionChangedEventArgs args) => ResetApproval();
    private void OptionsChanged(object sender, RoutedEventArgs args) => ResetApproval();
    private void EpochChanged(NumberBox sender, NumberBoxValueChangedEventArgs args) => ResetApproval();
    private void ClearParent(object sender, RoutedEventArgs args)
    {
        Model.SelectParent(null);
        ResetApproval();
    }

    private void ContinueTraining(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: TrainingRow row } || !Model.Available) return;
        Model.SelectParent(row.Job);
        Base.SelectedItem = Model.Bases.FirstOrDefault(name => name == row.Job.BaseModel);
        License.Text = row.Job.License;
        ResetApproval();
        TitleInput.Focus(FocusState.Programmatic);
    }

    private static void Append(TextBox box, string value)
    {
        if (value.Length == 0) return;
        box.Text = string.IsNullOrWhiteSpace(box.Text) ? value : box.Text.TrimEnd() + "\n" + value;
    }

    private void Chat(object sender, RoutedEventArgs args) =>
        Append(Train, TrainingData.Lines(TrainingData.Pairs(history())));

    private async void Import(object sender, RoutedEventArgs args)
    {
        var box = sender is Button { Tag: "evaluation" } ? Evaluation : Train;
        var picker = new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        foreach (var extension in new[] { ".jsonl", ".csv", ".txt" }) picker.FileTypeFilter.Add(extension);
        var file = await picker.PickSingleFileAsync();
        if (file != null) await Model.ImportAsync(file.Path, text => Append(box, text));
    }

    private async void Submit(object sender, RoutedEventArgs args)
    {
        await Model.SubmitAsync(TitleInput.Text, Base.SelectedItem as string, License.Text,
            (string)((ComboBoxItem)Method.SelectedItem).Tag,
            double.IsInteger(Epochs.Value) ? (int)Epochs.Value : 0,
            (string)((ComboBoxItem)Quant.SelectedItem).Content,
            Train.Text, Evaluation.Text, Approved.IsChecked == true, Daily.IsChecked == true);
        Approved.IsChecked = false;
    }

    private async void Cancel(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: TrainingRow row }) await Model.CancelAsync(row.Job.Id);
    }
}
