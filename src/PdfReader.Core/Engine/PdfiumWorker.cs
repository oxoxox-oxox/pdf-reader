using System.Collections.Concurrent;

namespace PdfReader.Core.Engine;

/// <summary>
/// Single dedicated background thread for all PDFium calls in the process.
/// PDFium is not thread-safe; serializing on one prioritized thread avoids crashes
/// while keeping the WPF UI thread locked at 60/120fps.
/// </summary>
public sealed class PdfiumWorker
{
    public static PdfiumWorker Shared { get; } = new();

    private sealed class WorkItem
    {
        public required Action Execute { get; init; }
        public int Priority { get; init; }
    }

    private readonly object _queueLock = new();
    private readonly PriorityQueue<WorkItem, (int Priority, long Sequence)> _queue = new();
    private readonly ManualResetEventSlim _signal = new(false);
    private readonly Thread _thread;
    private long _sequence;
    private bool _initialized;

    private PdfiumWorker()
    {
        PdfiumNative.EnsureResolver();
        _thread = new Thread(RunLoop)
        {
            Name = "PdfiumWorker",
            IsBackground = true
        };
        _thread.Start();
    }

    /// <summary>
    /// Enqueues a PDFium task. Lower priority value runs earlier (0 = critical/open, 1 = high-res render, 2 = low-res/prefetch).
    /// </summary>
    public Task<T> RunAsync<T>(Func<T> func, int priority = 1, CancellationToken cancellationToken = default)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        if (cancellationToken.IsCancellationRequested)
        {
            tcs.TrySetCanceled(cancellationToken);
            return tcs.Task;
        }

        Enqueue(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetCanceled(cancellationToken);
                return;
            }

            try
            {
                var result = func();
                tcs.TrySetResult(result);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }, priority);

        return tcs.Task;
    }

    public Task RunAsync(Action action, int priority = 1, CancellationToken cancellationToken = default) =>
        RunAsync<object?>(() =>
        {
            action();
            return null;
        }, priority, cancellationToken);

    private void Enqueue(Action action, int priority)
    {
        lock (_queueLock)
        {
            var seq = Interlocked.Increment(ref _sequence);
            _queue.Enqueue(new WorkItem { Execute = action, Priority = priority }, (priority, seq));
            _signal.Set();
        }
    }

    private void RunLoop()
    {
        while (true)
        {
            WorkItem? item = null;
            lock (_queueLock)
            {
                if (_queue.Count > 0)
                {
                    item = _queue.Dequeue();
                }
                else
                {
                    _signal.Reset();
                }
            }

            if (item == null)
            {
                _signal.Wait();
                continue;
            }

            EnsureInitialized();
            item.Execute();
        }
    }

    private void EnsureInitialized()
    {
        if (_initialized)
            return;

        PdfiumNative.FPDF_InitLibrary();
        _initialized = true;
    }
}
