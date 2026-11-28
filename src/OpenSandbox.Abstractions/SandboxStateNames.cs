namespace OpenSandbox.Abstractions;

public static class SandboxStateNames
{
    public const string Creating = "Creating";
    public const string Running = "Running";
    public const string Paused = "Paused";
    public const string Resuming = "Resuming";
    public const string Stopping = "Stopping";
    public const string Stopped = "Stopped";
    public const string Deleting = "Deleting";
    public const string Deleted = "Deleted";
    public const string Error = "Error";

    /// <summary>
    /// True when a sandbox holds active compute (CPU/memory) reservations on its hosting node.
    /// Stopped (hibernated) and Deleted sandboxes release compute capacity while keeping disk state.
    /// </summary>
    public static bool ConsumesComputeCapacity(string? state)
    {
        return !string.Equals(state, Stopped, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(state, Deleted, StringComparison.OrdinalIgnoreCase);
    }
}
