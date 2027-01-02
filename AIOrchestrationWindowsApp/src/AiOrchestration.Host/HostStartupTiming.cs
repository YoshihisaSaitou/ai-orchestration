using System.Diagnostics;

namespace AiOrchestration.Host;

internal sealed class HostStartupTiming(Guid id)
{
    private readonly long start = Stopwatch.GetTimestamp();
    private readonly DateTime entry = DateTime.UtcNow;
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string Stage, long Ms)> marks = new();

    public static HostStartupTiming? Start()
    {
#if DEBUG
        return Create(Environment.GetEnvironmentVariable("AO_STARTUP_TIMING"),
            Environment.GetEnvironmentVariable("AO_HOST_TIMING_ID"));
#else
        return null;
#endif
    }

    internal static HostStartupTiming? Create(string? enabled, string? key) =>
        enabled == "1" && Guid.TryParseExact(key, "N", out var value) ? new(value) : null;

    public void Mark(string stage) =>
        marks.Enqueue((stage, (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds));

    // Only called after publication. No request, endpoint, environment or log contents.
    public void Report()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            var path = Path.Combine(Path.GetTempPath(), $"ao-host-start-{id:N}.txt");
            using var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write));
            writer.WriteLine($"runtime={(long)(entry - process.StartTime.ToUniversalTime()).TotalMilliseconds}");
            foreach (var (stage, ms) in marks)
                writer.WriteLine($"{stage}={ms}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or
            System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
        {
            // Optional diagnostics must never prevent the running host from serving requests.
        }
    }
}
