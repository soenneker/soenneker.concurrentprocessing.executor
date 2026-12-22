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
    private Task? _first;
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

        // A single suspended worker can coexist with a worker that finishes
        // the remaining items synchronously. Only rent storage for a second task.
        if (_workers is null)
        {
            if (_first is null)
            {
                _first = worker;
                return true;
            }

            _workers = ArrayPool<Task>.Shared.Rent(capacity);
            _workers[0] = _first;
            _first = null;
            _count = 1;
        }

        _workers[_count++] = worker;
        return true;
    }

    internal ValueTask Finish()
    {
        Task? completion = _first;
        _first = null;
        if (_workers is { } workers)
        {
            try
            {
                // WhenAll consumes the span immediately. The task references can
                // be returned to the pool before any asynchronous wait.
                completion = Task.WhenAll(workers.AsSpan(0, _count));
            }
            finally
            {
                Array.Clear(workers, 0, _count);
                ArrayPool<Task>.Shared.Return(workers);
                _workers = null;
                _count = 0;
            }
        }

        if (completion is not null && !completion.IsCompletedSuccessfully)
            return WaitForWorkers(completion);

        Complete();
        return ValueTask.CompletedTask;
    }

    private async ValueTask WaitForWorkers(Task completion)
    {
        await completion.NoSync();
        Complete();
    }

    private void Complete()
    {
        if (_errors is not null)
            throw new AggregateException(_errors);

        Index = -1;
        _spare = this;
    }
}
