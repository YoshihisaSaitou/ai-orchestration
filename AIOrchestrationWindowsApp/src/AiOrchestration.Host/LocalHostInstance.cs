namespace AiOrchestration.Host;

public static class LocalHostInstance
{
    public static FileStream? TryAcquire(string dataDirectory)
    {
        try
        {
            return File.Open(Path.Combine(dataDirectory, "host.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error) when ((error.HResult & 0xffff) == 32) // ERROR_SHARING_VIOLATION
        {
            return null;
        }
    }
}
