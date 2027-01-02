// Build the Desktop project with CustomAfterMicrosoftCommonTargets pointing to RoleModels.targets.
// This isolated WinUI test uses in-memory settings and never connects to a real Host.
using AiOrchestration.Client;
using AiOrchestration.Contracts.Models;
using AiOrchestration.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace AiOrchestration.Desktop;

public partial class App : Application
{
    public App() => InitializeComponent();

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var root = new Grid { RequestedTheme = ElementTheme.Dark };
        var window = new Window { Content = root, Title = "役割別モデルの表示テスト" };
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        root.Loaded += (_, _) => loaded.TrySetResult();
        window.Activate();
        try
        {
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await CheckAsync(root).WaitAsync(TimeSpan.FromSeconds(30));
            Console.WriteLine("PASS - Web search shared and chat settings, two user-defined agents, live default names, single model, shared and chat settings, three independent agents, four role selectors, keyboard targets, save, disable, reopen and re-enable");
        }
        catch (Exception error)
        {
            Console.WriteLine("FAIL - " + error);
            Environment.ExitCode = 1;
        }
        finally { window.Close(); }
    }

    private static async Task CheckAsync(Grid root)
    {
        var api = new Fixture();
        var defaults = new DefaultModelNamesV1("plan.gguf", "write.gguf", "write.gguf", "judge.gguf");
        var monitor = new CurrentModelViewModel(_ =>
            Task.FromResult(new RuntimeStatusV1("loaded", [new("session", "temporary.gguf")], DefaultModels: defaults)));
        await monitor.RefreshAsync(default);

        static void CheckVisibleName(ComboBox box, string expected)
        {
            box.UpdateLayout();
            var texts = Children(box).OfType<TextBlock>().Where(t => t.ActualWidth > 0).Select(t => t.Text).ToList();
            if (!texts.Any(t => t.Contains(expected)) || texts.Any(t => t.Contains("temporary.gguf")))
                throw new InvalidOperationException($"Expected {expected} in selection: {string.Join(", ", texts)}");
        }
        using (var editor = new RoleModelsViewModel(_ => Task.FromResult<IRoleModelClient>(api), status: monitor))
        {
            var dialog = new RoleModelsDialog(editor) { XamlRoot = root.XamlRoot };
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dialog.Opened += (_, _) => opened.TrySetResult();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dialog.Loaded += (_, _) => ready.TrySetResult();
            var result = dialog.ShowAsync();
            await Task.WhenAll(opened.Task, ready.Task);
            await Task.Yield();
            dialog.UpdateLayout();
            var add = Children(dialog).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "自作エージェントを追加");
            if (!add.IsEnabled || !add.IsTabStop) throw new InvalidOperationException($"Cannot add an agent. enabled={add.IsEnabled}, tab={add.IsTabStop}, canAdd={editor.CanAddAgent}, {editor.Message}, {editor.AgentMessage}");
            foreach (var name in new[] { "校正", "読者" })
            {
                ((IInvokeProvider)new ButtonAutomationPeer(add).GetPattern(PatternInterface.Invoke)).Invoke();
                await Task.Yield();
                dialog.UpdateLayout();
                var inputs = Children(dialog).OfType<TextBox>().ToList();
                inputs.Last(t => t.Header as string == "名前").Text = name;
                inputs.Last(t => t.Header as string == "担当への指示").Text = "短く助言";
                dialog.UpdateLayout();
                var picker = Children(dialog).OfType<ComboBox>().Last(b => AutomationProperties.GetName(b) == name + " のモデル");
                if (!picker.IsTabStop || !picker.IsEnabled || picker.Items.Count != 2) throw new InvalidOperationException("Missing agent picker.");
                picker.SelectedIndex = 1;
            }
            if (!dialog.IsPrimaryButtonEnabled || editor.Agents.Count != 2 || editor.Agents.Any(a => a.Model?.Id != Fixture.Id))
                throw new InvalidOperationException("Invalid agent draft.");
            dialog.Hide();
            await result;
        }
        for (var pass = 0; pass < 7; pass++)
        {
            var chat = pass >= 4;
            using var editor = new RoleModelsViewModel(_ => Task.FromResult<IRoleModelClient>(api),
                chat ? "cht_one" : null, chat ? "チャットA" : null, monitor);
            var dialog = new RoleModelsDialog(editor) { XamlRoot = root.XamlRoot };
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dialog.Loaded += (_, _) => loaded.TrySetResult();
            dialog.Opened += (_, _) => opened.TrySetResult();
            var result = dialog.ShowAsync();
            await Task.WhenAll(opened.Task, loaded.Task);
            // Opened can precede the first measure pass of the dialog popup.
            var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Frame(object? sender, object args) => rendered.TrySetResult();
            CompositionTarget.Rendering += Frame;
            try { await rendered.Task; }
            finally { CompositionTarget.Rendering -= Frame; }
            dialog.UpdateLayout();
            var boxes = Children((DependencyObject)dialog.Content).OfType<ComboBox>().ToList();
            var single = boxes.Single(b => AutomationProperties.GetName(b) == "有効なすべてのAIで使用するモデル");
            boxes.Remove(single);
            if (pass == 0)
            {
                CheckVisibleName(boxes[0], "plan.gguf");
                CheckVisibleName(boxes[1], "write.gguf");
                defaults = defaults with { Worker = "updated.gguf" };
                await monitor.RefreshAsync(default);
                dialog.UpdateLayout();
                CheckVisibleName(boxes[1], "updated.gguf");
                if (dialog.IsPrimaryButtonEnabled) throw new InvalidOperationException("Name refresh modified draft.");
            }
            if (pass is 4 or 6) CheckVisibleName(boxes[1], "updated.gguf");
            if (pass == 5)
            {
                CheckVisibleName(single, "Planner　plan.gguf");
                CheckVisibleName(single, "Worker　updated.gguf");
            }
            if (!single.IsTabStop || single.Items.Count != 2 ||
                single.IsEnabled != (pass == 2 || pass == 5) ||
                single.Visibility != (pass == 2 || pass == 5 ? Visibility.Visible : Visibility.Collapsed) ||
                single.IsEnabled && single.ActualWidth < 100 ||
                single.SelectedIndex != (pass < 2 || pass == 5 ? 0 : 1))
                throw new InvalidOperationException($"Invalid single model selection on pass {pass}.");
            var toggle = Children((DependencyObject)dialog.Content).OfType<ToggleSwitch>().Single();
            var checks = Children((DependencyObject)dialog.Content).OfType<CheckBox>().ToList();
            var scope = checks.Single(c => c.Content as string == "共通設定を使う");
            checks.Remove(scope);
            var web = checks.Single(c => AutomationProperties.GetName(c) == "Web検索");
            checks.Remove(web);
            if (!web.IsTabStop || web.IsEnabled != (!chat || pass == 5) ||
                web.IsChecked != (pass != 0 && pass != 5))
                throw new InvalidOperationException($"Invalid Web search checkbox on pass {pass}.");
            if (chat)
            {
                if (!scope.IsEnabled || !scope.IsTabStop || scope.ActualWidth < 10 ||
                    scope.IsChecked != (pass != 5) || toggle.IsEnabled != (pass == 5) ||
                    boxes[1].SelectedIndex != (pass == 5 ? 1 : 0) || checks[2].IsChecked != (pass != 5))
                    throw new InvalidOperationException($"Invalid chat scope on pass {pass}.");
                if (pass == 6) dialog.Hide();
                else
                {
                    scope.IsChecked = pass == 5;
                    if (pass == 4)
                    {
                        boxes[1].SelectedIndex = 1;
                        web.IsChecked = false;
                        checks[2].IsChecked = false;
                        toggle.IsOn = false;
                        single.SelectedIndex = 0;
                    }
                    if (!dialog.IsPrimaryButtonEnabled || boxes[1].SelectedIndex != (pass == 4 ? 1 : 0))
                        throw new InvalidOperationException("Chat edit did not update preview or save.");
                    var button = Children(dialog).OfType<Button>().Single(b => b.Content as string == "保存");
                    ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
                }
                await result;
                if (api.State.Version != 3) throw new InvalidOperationException("Chat changes affected shared settings.");
                continue;
            }
            if (checks.Count != 3 || checks.Any(c => !c.IsEnabled || !c.IsTabStop || c.IsChecked != (pass != 2)))
                throw new InvalidOperationException("Role choices were not restored.");
            var expectedOn = pass != 2;
            if (!toggle.IsEnabled || !toggle.IsTabStop || toggle.IsOn != expectedOn ||
                AutomationProperties.GetName(toggle) != "役割別モデルを使用" || toggle.ActualWidth < 1)
                throw new InvalidOperationException($"Invalid switch state on open {pass}.");
            if (boxes.Count != 4 || boxes.Any(b => b.IsEnabled != expectedOn || !b.IsTabStop || b.Items.Count != 2 ||
                string.IsNullOrEmpty(AutomationProperties.GetName(b)) || (expectedOn && b.ActualWidth < 100) ||
                b.Visibility != (expectedOn ? Visibility.Visible : Visibility.Collapsed)))
                throw new InvalidOperationException($"Dialog {pass}: " + string.Join(", ", boxes.Select(b =>
                    $"width={b.ActualWidth} enabled={b.IsEnabled} tab={b.IsTabStop} choices={b.Items.Count} name={AutomationProperties.GetName(b)}")));
            if (dialog.IsPrimaryButtonEnabled || boxes[0].SelectedIndex != Math.Min(pass, 1) || boxes[1].SelectedIndex != 0)
                throw new InvalidOperationException("Wrong initial selection or Save state.");
            if (pass == 0)
            {
                web.IsChecked = true;
                if (!dialog.IsPrimaryButtonEnabled || !editor.WebSearch)
                    throw new InvalidOperationException("Web search did not enable Save.");
                boxes[0].SelectedIndex = 1;
                boxes[3].SelectedIndex = 1;
            }
            if (pass is 1 or 2)
            {
                foreach (var check in checks) check.IsChecked = pass == 2;
                if (pass == 1 && (!boxes[1].IsEnabled || boxes.Count(b => b.IsEnabled) != 1))
                    throw new InvalidOperationException("Only Worker should remain selectable.");
                toggle.IsOn = !toggle.IsOn;
                if (pass == 1)
                {
                    dialog.UpdateLayout();
                    CheckVisibleName(single, "updated.gguf");
                    single.SelectedIndex = 1;
                }
                if (boxes.Any(b => b.IsEnabled != toggle.IsOn) || boxes[0].SelectedIndex != 1 ||
                    boxes[3].SelectedIndex != 1 || !toggle.IsEnabled)
                    throw new InvalidOperationException("Switch lost selections or failed to update pickers.");
            }
            if (pass < 3)
            {
                if (!dialog.IsPrimaryButtonEnabled) throw new InvalidOperationException("Save did not enable.");
                var save = Children(dialog).OfType<Button>().Single(b => b.Content as string == "保存");
                ((IInvokeProvider)new ButtonAutomationPeer(save).GetPattern(PatternInterface.Invoke)).Invoke();
            }
            else dialog.Hide();
            await result;
            if (api.State.Models.Planner != Fixture.Id || api.State.Models.Judge != Fixture.Id || api.State.Version != Math.Min(pass + 1, 3) || api.State.Models.Enabled != (pass != 1))
                throw new InvalidOperationException("Save did not preserve the selected IDs.");
        }
    }

    private static IEnumerable<DependencyObject> Children(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var nested in Children(child)) yield return nested;
        }
    }

    private sealed class Fixture : IRoleModelClient
    {
        public static readonly string Id = new('a', 64);
        public RoleModelSettingsV1 State = new(0, RoleModelsV1.Defaults, true, true, SupportsSingleModel: true, SupportsUserAgents: true, SupportsWebSearch: true);
        public Task<RoleModelSettingsV1> ReadRoleModelsAsync(CancellationToken token) => Task.FromResult(State);
        public Task<RoleModelSettingsV1> SaveRoleModelsAsync(long version, RoleModelsV1 models, CancellationToken token) =>
            Task.FromResult(State = new(version + 1, models, true, true, SupportsSingleModel: true, SupportsUserAgents: true, SupportsWebSearch: true));
        private RoleModelSettingsV1? chat;
        public Task<RoleModelSettingsV1> ReadChatRoleModelsAsync(string chatId, CancellationToken token) =>
            Task.FromResult(chat ?? State with { InheritsGlobal = true, GlobalModels = State.Models });
        public Task<RoleModelSettingsV1> SaveChatRoleModelsAsync(string chatId, long version, ChatRoleModelUpdateV1 update, CancellationToken token) =>
            Task.FromResult(chat = new(version + 1, update.Models ?? State.Models, true, true, update.InheritGlobal, State.Models, SupportsSingleModel: true, SupportsUserAgents: true, SupportsWebSearch: true));
        public Task<InstalledModelV1[]> InstalledAsync(CancellationToken token) =>
            Task.FromResult<InstalledModelV1[]>([new(Id, "test/model", new('b', 40), "local-model.gguf", "Q4", 2000000000)]);
    }
}
