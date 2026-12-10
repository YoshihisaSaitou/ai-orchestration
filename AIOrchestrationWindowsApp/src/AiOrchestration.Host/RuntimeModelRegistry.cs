using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Host;

public sealed class RuntimeModelRegistry(TimeProvider clock)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(15);
    private sealed record Entry(WorkerModelReportV1 Report, long Received);
    private readonly Dictionary<Guid, Entry> reports = [];
    private readonly object gate = new();

    public void Record(Guid worker, WorkerModelReportV1 report)
    {
        if (worker == Guid.Empty || report.Sequence <= 0 || report.State is not ("loaded" or "unloaded" or "unknown") ||
            (report.State == "loaded") != (report.Model != null))
            throw new ArgumentException("Invalid worker model state.");
        if (report.Model is { } m && (!ValidText(m.ModelId, 200) || !ValidText(m.FileName, 255) ||
            m.FileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Path.GetFileName(m.FileName) != m.FileName))
            throw new ArgumentException("Invalid runtime model identity.");
        if (report.Model is { } model && (model.Repository != null || model.Revision != null || model.InstallationId != null)
            && (model.Repository is not { Length: > 0 and <= 256 } repo ||
                repo.Split('/') is not [var owner, var name] || !SafeSegment(owner) || !SafeSegment(name)
                || !Hex(model.Revision, 40) || !Hex(model.InstallationId, 64)))
            throw new ArgumentException("Invalid installation identity.");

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
            return new(state, models);
        }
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
