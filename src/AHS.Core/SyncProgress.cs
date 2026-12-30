namespace HSAssist.Core;

/// <summary>
/// Reports progress on the calling thread, in order. (<see cref="Progress{T}"/> posts reports
/// to the thread pool, where they can arrive late and out of order in a console app.)
/// </summary>
public sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
