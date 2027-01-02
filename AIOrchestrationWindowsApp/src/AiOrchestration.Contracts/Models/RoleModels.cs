using System.Text.Json.Serialization;

namespace AiOrchestration.Contracts.Models;

public sealed record UserAgentV1(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("instructions")] string Instructions,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonRequired, JsonPropertyName("enabled")] bool Enabled)
{
    public const int Limit = 4;

    public static bool ValidId(string? id) => id is { Length: 38 } && id.StartsWith("agent_", StringComparison.Ordinal)
        && id.AsSpan(6).IndexOfAnyExcept("0123456789abcdef") < 0;

    public static bool ValidName(string? name) => name is { Length: >= 1 and <= 32 } && name.Trim() == name
        && name.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_');

    public static string? Validate(IReadOnlyList<UserAgentV1> agents)
    {
        if (agents.Count > Limit) return $"自作エージェントは{Limit}件までです。";
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var agent in agents)
        {
            if (agent == null || !ValidId(agent.Id) || !ids.Add(agent.Id)) return "担当のIDが無効です。";
            if (!ValidName(agent.Name)) return "名前は32文字以内で、文字・数字・半角スペース・_・- を使ってください。前後に空白は使えません。";
            if (!names.Add(agent.Name)) return "自作エージェントの名前が重複しています。";
            if (string.IsNullOrWhiteSpace(agent.Instructions) || agent.Instructions.Length > 1000 ||
                agent.Instructions.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
                return "各担当への指示を1000文字以内で入力してください。";
        }
        return null;
    }
}

public sealed record RoleModelsV1(
    [property: JsonPropertyName("planner")] string Planner,
    [property: JsonPropertyName("worker")] string Worker,
    [property: JsonPropertyName("critic")] string Critic,
    [property: JsonPropertyName("judge")] string Judge)
{
    [JsonPropertyName("webSearch")]
    public bool WebSearch { get; init; }

    // Existing settings and pre-toggle callers omit this field.
    [JsonPropertyName("enabled")]
    public bool Enabled { get; init; } = true;

    [JsonPropertyName("singleModel")]
    public string SingleModel { get; init; } = Default;

    [JsonPropertyName("usePlanner")]
    public bool UsePlanner { get; init; } = true;
    [JsonPropertyName("useCritic")]
    public bool UseCritic { get; init; } = true;
    [JsonPropertyName("useJudge")]
    public bool UseJudge { get; init; } = true;

    [JsonPropertyName("userAgents"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UserAgentV1[]? UserAgents { get; init; }

    public RoleModelsV1 ForExecution(bool includeDisabled = false) => this with
    {
        Planner = UsePlanner ? Effective(Planner) : Default,
        Worker = Effective(Worker),
        Critic = UseCritic ? Effective(Critic) : Default,
        Judge = UseJudge ? Effective(Judge) : Default,
        SingleModel = Enabled ? Default : SingleModel,
        UserAgents = UserAgents?.Where(a => includeDisabled || a.Enabled)
            .Select(a => a with { Model = Effective(a.Model) }).ToArray()
    };

    private string Effective(string assignment) => Enabled ? assignment : SingleModel;

    public bool RequiresSnapshot() => UserAgents?.Any(a => a.Enabled) == true || !UsePlanner || !UseCritic || !UseJudge ||
        (Enabled ? Planner != Default || Worker != Default || Critic != Default || Judge != Default : SingleModel != Default);

    public const string Default = "default";
    public static RoleModelsV1 Defaults { get; } = new(Default, Default, Default, Default);
}

public sealed record RoleModelSettingsV1(long Version, RoleModelsV1 Models, bool SupportsToggle = false, bool SupportsAgentSelection = false,
    bool InheritsGlobal = false, RoleModelsV1? GlobalModels = null, bool SupportsSingleModel = false, bool SupportsUserAgents = false,
    bool SupportsWebSearch = false);

public sealed record ChatRoleModelUpdateV1([property: JsonRequired] bool InheritGlobal, RoleModelsV1? Models = null);
