using System.IO;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Rag;
using AiOrchestration.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace AiOrchestration.Desktop;

public partial class App : Application
{
    public App() => InitializeComponent();

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var root = new Grid();
        var window = new Window { Content = root, Title = "RAG 表示テスト" };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        root.Loaded += (_, _) => ready.TrySetResult();
        window.Activate();
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var editor = new KnowledgeViewModel(_ => Task.FromResult<IRagClient>(new Fixture()),
                "project", "chat", new("STRICT", ["src"], "model"));
            var dialog = new KnowledgeDialog(editor, window) { XamlRoot = root.XamlRoot };
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dialog.Opened += (_, _) => opened.TrySetResult();
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dialog.Loaded += (_, _) => loaded.TrySetResult();
            var show = dialog.ShowAsync();
            await Task.WhenAll(opened.Task, loaded.Task).WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Yield();
            dialog.UpdateLayout();
            var controls = Descendants(dialog).ToList();
            var mode = controls.OfType<ComboBox>().First();
            if (mode.SelectedIndex != 2 || !mode.IsTabStop || !editor.Ready || editor.Model?.Id != "model")
                throw new InvalidOperationException($"Mode {mode.SelectedIndex}, model {editor.Model?.Id}, {editor.Status}");
            var vision = controls.OfType<ComboBox>().Single(c => c.Header as string == "画像の登録方法");
            if (!vision.IsTabStop || vision.SelectedIndex != 0 || vision.Items.Count != 2)
                throw new InvalidOperationException("Vision default");
            vision.SelectedIndex = 1;
            if (editor.VisionModel.Id != "vision") throw new InvalidOperationException("Vision selection");
            var box = controls.OfType<CheckBox>().Single();
            if (!box.IsTabStop || box.IsChecked != true) throw new InvalidOperationException("Selection");
            mode.SelectedIndex = 1;
            controls.OfType<TextBox>().Single(x => x.PlaceholderText == "資料に質問する").Text = "保持";
            await editor.SearchAsync();
            dialog.UpdateLayout();
            if (!editor.TrySelect(out var choice) || choice?.Mode != "AUTO" || !editor.Result.Contains("backup.md"))
                throw new InvalidOperationException(editor.Status);
            box.IsChecked = false;
            if (editor.TrySelect(out _)) throw new InvalidOperationException("Empty selection");
            vision.SelectedIndex = 0;
            var pdf = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.pdf");
            try
            {
                await File.WriteAllTextAsync(pdf, "%PDF-mock");
                await editor.ImportAsync(pdf, false);
                await Task.Yield();
                dialog.UpdateLayout();
                var added = Descendants(dialog).OfType<CheckBox>().Single(c =>
                    Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(c) == Path.GetFileName(pdf));
                if (added.IsChecked != true || !editor.TrySelect(out choice) || choice?.SourceIds.Single() != "added")
                    throw new InvalidOperationException("New reference was not selected");
            }
            finally { File.Delete(pdf); }
            dialog.Hide();
            await show;
            Console.WriteLine("PASS - knowledge dialog, keyboard targets, binding, selection, search, empty validation and added PDF checkbox");
        }
        catch (Exception error) { Console.WriteLine("FAIL - " + error); Environment.ExitCode = 1; }
        finally { window.Close(); }
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var next in Descendants(child)) yield return next;
        }
    }

    private sealed class Fixture : IRagClient
    {
        private readonly List<RagSourceV1> _sources = [new("src", "backup.md", 1, "hash", "model", 2)];
        public Task<RagLibraryV1> LibraryAsync(string project, string chat, CancellationToken token) =>
            Task.FromResult(new RagLibraryV1(_sources.ToArray(), [new("model", "local")], false)
            { VisionModels = [new("vision", "OCR ＋ AI解析")] });
        public Task<RagHitV1[]> SearchAsync(string project, RagQueryV1 query, CancellationToken token) =>
            Task.FromResult<RagHitV1[]>([new("chunk", "src", "backup.md", 1, "hash", "part", "L1", "7世代保持", 1, DateTimeOffset.UtcNow)]);
        public Task<RagSourceV1> ImportAsync(string project, RagImportV1 input, RagSourceV1? original, CancellationToken token)
        {
            var source = new RagSourceV1("added", input.Name, 1, "hash2", input.ProfileId, 1);
            _sources.Add(source);
            return Task.FromResult(source);
        }
        public Task<RagJobV1> ProgressAsync(string job, CancellationToken token) => throw new NotSupportedException();
        public Task RemoveAsync(string chat, RagSourceV1 source, CancellationToken token) => throw new NotSupportedException();
        public Task RebuildAsync(string project, string chat, CancellationToken token) => throw new NotSupportedException();
    }
}
