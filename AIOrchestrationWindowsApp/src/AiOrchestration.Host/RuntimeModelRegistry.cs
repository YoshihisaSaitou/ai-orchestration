using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Host;

public sealed class RuntimeModelRegistry(TimeProvider clock)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ActivityLifetime = TimeSpan.FromSeconds(4);
    private sealed record Entry(WorkerModelReportV1 Report, long Received);
    private readonly Dictionary<Guid, Entry> reports = [];
    private readonly object gate = new();

    public void Record(Guid worker, WorkerModelReportV1 report)
    {
        if (worker == Guid.Empty || report.Sequence <= 0 || report.State is not ("loaded" or "unloaded" or "unknown") ||
            (report.State == "loaded") != (report.Model != null))
            throw new ArgumentException("Invalid worker model state.");
        if (report.Activity is { } a &&
            (a.RunId is not { Length: 36 } || !a.RunId.StartsWith("run_", StringComparison.Ordinal) ||
             !Guid.TryParseExact(a.RunId.AsSpan(4), "N", out _) ||
             (a.AgentName == null ? a.Role is not ("planner" or "worker" or "critic" or "judge")
                : !UserAgentV1.ValidId(a.Role) || !UserAgentV1.ValidName(a.AgentName)) ||
             a.Stage is not ("loading" or "generating") || a.Stage == "generating" && report.Model == null))
            throw new ArgumentException("Invalid worker activity.");
        if (report.Model != null) ValidateModel(report.Model);
        if (report.DefaultModels is { } names)
        {
            foreach (var name in new[] { names.Planner, names.Worker, names.Critic, names.Judge })
                if (name != null && !ValidFileName(name))
                    throw new ArgumentException("Invalid default model file name.");
        }
        RecordValidated(worker, report);
    }

    private static bool ValidFileName(string name) => ValidText(name, 255) &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && Path.GetFileName(name) == name && name is not ("." or "..");

    internal static void ValidateModel(LoadedModelV1 m)
    {
        if (!ValidText(m.ModelId, 200) || !ValidFileName(m.FileName))
            throw new ArgumentException("Invalid runtime model identity.");
        if ((m.Repository != null || m.Revision != null || m.InstallationId != null)
            && (m.Repository is not { Length: > 0 and <= 256 } repo ||
                repo.Split('/') is not [var owner, var name] || !SafeSegment(owner) || !SafeSegment(name)
                || !Hex(m.Revision, 40) || !Hex(m.InstallationId, 64)))
            throw new ArgumentException("Invalid installation identity.");
    }

    private void RecordValidated(Guid worker, WorkerModelReportV1 report)
    {

        lock (gate)
        {
            var now = clock.GetUtcNow();
            var received = clock.GetTimestamp();
            RemoveExpired(received);
            if (report.ObservedAt > now.AddSeconds(2)) throw new ArgumentException("Invalid observation time.");
            if (report.ObservedAt <= now - Lifetime || reports.TryGetValue(worker, out var prior) && prior.Report.Sequence >= report.Sequence) return;
            reports[worker] = new(report, received);
        }
    }

    public Guid? SingleSwitchWorker()
    {
        lock (gate)
        {
            RemoveExpired(clock.GetTimestamp());
            var workers = reports.Where(p => p.Value.Report.CanSwitch).Select(p => p.Key).ToArray();
            return workers.Length == 1 && !reports.Any(p => p.Key != workers[0] && p.Value.Report.State != "unloaded")
                ? workers[0] : null;
        }
    }

    public RuntimeStatusV1 Read()
    {
        lock (gate)
        {
            RemoveExpired(clock.GetTimestamp());
            var models = reports.Values.Select(r => r.Report.Model).OfType<LoadedModelV1>().Distinct()
                .OrderBy(m => m.FileName, StringComparer.Ordinal).ThenBy(m => m.ModelId, StringComparer.Ordinal).ToArray();
            bool unknown = reports.Count == 0 || reports.Values.Any(r => r.Report.State == "unknown");
            string state = models.Length == 0 ? (unknown ? "unknown" : "unloaded") : (unknown ? "partial" : "loaded");
            var now = clock.GetTimestamp();
            var cutoff = clock.GetUtcNow() - ActivityLifetime;
            var activities = new List<RunActivityV1>();
            foreach (var entry in reports.Values)
            {
                if (entry.Report.Activity is { } activity && entry.Report.ObservedAt > cutoff &&
                    clock.GetElapsedTime(entry.Received, now) < ActivityLifetime)
                    activities.Add(new(activity.RunId, activity.Role, activity.Stage,
                        activity.Stage == "generating" ? entry.Report.Model : null, activity.AgentName));
            }
            return new(state, models, activities, unknown ? null : ResolveDefaults());
        }
    }

    private DefaultModelNamesV1? ResolveDefaults()
    {
        // A loaded legacy worker could also acquire the next lease. Never infer from its current session.
        if (reports.Values.Any(r => r.Report is { State: "loaded", DefaultModels: null })) return null;
        var defaults = reports.Values.Select(r => r.Report.DefaultModels).OfType<DefaultModelNamesV1>().ToArray();
        if (defaults.Length == 0) return null;
        string? Unique(Func<DefaultModelNamesV1, string?> select) =>
            defaults.Select(select).OfType<string>().Distinct(StringComparer.Ordinal).Take(2).ToArray()
                is [var name] ? name : null;
        return new(Unique(m => m.Planner), Unique(m => m.Worker), Unique(m => m.Critic), Unique(m => m.Judge));
    }

    private void RemoveExpired(long timestamp)
    {
        foreach (var item in reports.Where(p => clock.GetElapsedTime(p.Value.Received, timestamp) >= Lifetime).ToArray())
            reports.Remove(item.Key);
    }

    private static bool Hex(string? value, int length) => value?.Length == length && value.All(char.IsAsciiHexDigit);
    private static bool SafeSegment(string value) => value.Length > 0 && value is not ("." or "..") &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    public bool HasFreshReport(Guid worker)
    {
        lock (gate)
        {
            RemoveExpired(clock.GetTimestamp());
            return reports.ContainsKey(worker);
        }
    }

    private static bool ValidText(string? value, int limit) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= limit && !value.Any(char.IsControl);
}
