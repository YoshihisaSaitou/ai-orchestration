using System.ComponentModel;
using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Presentation;

public sealed class UserAgentViewModel : INotifyPropertyChanged
{
    private readonly RoleModelsViewModel owner;
    private UserAgentV1 agent;
    private readonly bool preview;

    internal UserAgentViewModel(RoleModelsViewModel owner, UserAgentV1 agent, bool preview)
    {
        this.owner = owner;
        this.agent = agent;
        this.preview = preview;
        Choices = owner.WorkerChoices;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    internal UserAgentV1 Definition => agent;
    public IReadOnlyList<RoleModelOption> Choices { get; }
    public bool CanEdit => !preview && owner.CanEditAgents;
    public bool ShowModel => owner.UseRoleModels;
    public bool CanSelect => CanEdit && Enabled && ShowModel;
    public string ModelLabel => $"{Name} のモデル";
    public string Name
    {
        get => agent.Name;
        set => Update(agent with { Name = value }, nameof(Name));
    }
    public string Instructions
    {
        get => agent.Instructions;
        set => Update(agent with { Instructions = value }, nameof(Instructions));
    }
    public bool Enabled
    {
        get => agent.Enabled;
        set => Update(agent with { Enabled = value }, nameof(Enabled));
    }
    public RoleModelOption? Model
    {
        get => Choices.FirstOrDefault(item => item.Id == agent.Model);
        set
        {
            if (CanSelect && value != null && Choices.Contains(value))
                Update(agent with { Model = value.Id }, nameof(Model));
        }
    }

    public void Remove() => owner.RemoveAgent(this);
    internal void Reset() => Update(agent with { Model = RoleModelsV1.Default }, nameof(Model));

    private void Update(UserAgentV1 value, string property)
    {
        if (!CanEdit || value == agent) return;
        agent = value;
        PropertyChanged?.Invoke(this, new(property));
        if (property == nameof(Name)) PropertyChanged?.Invoke(this, new(nameof(ModelLabel)));
        if (property == nameof(Enabled)) PropertyChanged?.Invoke(this, new(nameof(CanSelect)));
        owner.AgentChanged();
    }

    internal void Refresh()
    {
        PropertyChanged?.Invoke(this, new(nameof(CanEdit)));
        PropertyChanged?.Invoke(this, new(nameof(CanSelect)));
        PropertyChanged?.Invoke(this, new(nameof(ShowModel)));
    }
}
