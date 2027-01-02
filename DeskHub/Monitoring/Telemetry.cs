using System.Diagnostics;
namespace DeskHub.Monitoring;

internal sealed class Telemetry : IDisposable
{
    readonly CancellationTokenSource stop = new();
    readonly AutoResetEvent refresh = new(false);
    readonly Task worker;
    int pending;
    Reading[] history = [];
    internal event Action? Changed;
    internal Reading[] History => Volatile.Read(ref history);
    internal void Refresh() => refresh.Set();
    internal Telemetry(Action<Action> dispatch, Action<Reading> publish)
    {
        worker = Task.Factory.StartNew(() =>
        {
            using var probe = new SystemProbe();
            var queue = new Queue<Reading>();
            while (!stop.IsCancellationRequested)
            {
                var start = Stopwatch.GetTimestamp();
                Reading next;
                try { next = probe.Read(); }
                catch (Exception ex) { Debug.WriteLine(ex); next = new Reading(DateTime.Now); }
                while (queue.Count > 0 && (next.Time - queue.Peek().Time).TotalSeconds > 60) queue.Dequeue();
                queue.Enqueue(next);
                Volatile.Write(ref history, queue.ToArray());
                // The round screen stays live even while the desktop UI is busy.
                publish(next);
                if (!stop.IsCancellationRequested && Interlocked.Exchange(ref pending, 1) == 0)
                    dispatch(() =>
                    {
                        Volatile.Write(ref pending, 0);
                        if (!stop.IsCancellationRequested) Changed?.Invoke();
                    });
                int elapsed = (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (refresh.WaitOne(Math.Max(50, 1000 - elapsed)) && !stop.IsCancellationRequested)
                {
                    int gap = 250 - (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (gap > 0) stop.Token.WaitHandle.WaitOne(gap);
                }
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }
    public void Dispose()
    {
        stop.Cancel();
        refresh.Set();
        if (worker.Wait(1500)) { refresh.Dispose(); stop.Dispose(); }
    }
}
