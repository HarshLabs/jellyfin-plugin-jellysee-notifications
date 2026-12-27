namespace Jellyfin.Plugin.JellySeeNotifications.Core;

public static class IterationLoop
{
    // The caller retains its journal, subscriptions, queues and scan across retries.
    public static async Task Run(Func<Task> iteration, Action<string> error, CancellationToken ct,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        delay ??= Task.Delay;
        int failures = 0;
        while (!ct.IsCancellationRequested)
        {
            TimeSpan pause;
            try
            {
                await iteration();
                if (failures != 0) error("none");
                failures = 0; pause = TimeSpan.FromSeconds(1);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is not (StatePersistenceException or OutOfMemoryException))
            {
                error("adapterUnavailable");
                failures = Math.Min(failures + 1, 7);
                pause = TimeSpan.FromSeconds(Math.Min(60, 1 << (failures - 1)));
            }
            await delay(pause, ct);
        }
    }
}

public sealed class ReconcileQueue
{
    private readonly Queue<string> remaining = new();
    private readonly HashSet<string> scoped = new(StringComparer.Ordinal);
    private bool requested;
    public void Request() => requested = true;
    internal void Request(string id) => scoped.Add(id);
    // Keep the unvisited tail, resolving each logical id against today's inventory.
    public Library? Next(IEnumerable<Library> current)
    {
        while (true)
        {
            if (remaining.Count == 0 && (requested || scoped.Count != 0))
            {
                foreach (var library in current.Where(l => requested || scoped.Contains(l.Id)).OrderByDescending(l => l.BaselineComplete).ThenBy(l => l.Id))
                    remaining.Enqueue(library.Id);
                requested = false;
                scoped.Clear();
            }
            if (!remaining.TryDequeue(out var id)) return null;
            if (current.FirstOrDefault(l => l.Id == id) is { } next) return next;
        }
    }
}
