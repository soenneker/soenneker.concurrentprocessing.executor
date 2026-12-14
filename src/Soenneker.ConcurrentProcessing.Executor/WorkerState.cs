using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading.Tasks;
using Soenneker.Extensions.Task;

namespace Soenneker.ConcurrentProcessing.Executor;

internal sealed class WorkerState
{
    [ThreadStatic]
    private static WorkerState? _spare;

    private List<Exception>? _errors;
    private Task[]? _workers;
    private int _count;
    internal int Index = -1;

    internal static WorkerState Rent()
    {
        // Detach before invoking user code, which can start a nested batch.
        WorkerState? state = _spare;
        _spare = null;
        return state ?? new WorkerState();
    }

    internal void AddError(Exception error)
    {
        lock (this)
            (_errors ??= new List<Exception>()).Add(error);
    }

    internal bool Track(Task worker, int capacity)
    {
        // A successful worker exits only after all indices have been claimed.
        if (worker.IsCompletedSuccessfully)
            return false;

        _workers ??= ArrayPool<Task>.Shared.Rent(capacity);
        _workers[_count++] = worker;
        return true;
    }

    internal async ValueTask Finish()
    {
        Task[]? workers = _workers;
        if (workers is not null)
        {
            try
            {
                Task completion = _count == 1 ? workers[0] : Task.WhenAll(workers.AsSpan(0, _count));
                await completion.NoSync();
            }
            finally
            {
                Array.Clear(workers, 0, _count);
                ArrayPool<Task>.Shared.Return(workers);
                _workers = null;
                _count = 0;
            }
        }

        if (_errors is not null)
            throw new AggregateException(_errors);

        Index = -1;
        _spare = this;
    }
}
