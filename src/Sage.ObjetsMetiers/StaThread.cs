using System.Collections.Concurrent;

namespace Sage.ObjetsMetiers;

/// <summary>
/// Thread unique en STA sur lequel tous les appels aux Objets métiers s'exécutent, l'un après l'autre.
/// Les Objets métiers sont des objets COM : pas de parallélisme, et toujours le même thread.
/// </summary>
internal sealed class StaThread : IDisposable
{
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;

    public StaThread()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "Sage-STA" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    private void Loop()
    {
        foreach (var work in _queue.GetConsumingEnumerable())
            work();
    }

    public Task<T> RunAsync<T>(Func<T> func, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Add(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                tcs.SetResult(func());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        return tcs.Task;
    }

    public Task RunAsync(Action action, CancellationToken ct) =>
        RunAsync<object?>(() => { action(); return null; }, ct);

    public void Dispose()
    {
        _queue.CompleteAdding();
        _thread.Join(TimeSpan.FromSeconds(30));
    }
}
