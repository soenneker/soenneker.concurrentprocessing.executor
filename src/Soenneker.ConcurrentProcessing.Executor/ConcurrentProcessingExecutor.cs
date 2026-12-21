using Microsoft.Extensions.Logging;
using Soenneker.ConcurrentProcessing.Executor.Abstract;
using Soenneker.Extensions.Enumerable;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Utils.Delay;
using Soenneker.Utils.Random;
using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.ConcurrentProcessing.Executor;

public sealed class ConcurrentProcessingExecutor : IConcurrentProcessingExecutor
{
    private readonly int _maxConcurrency;
    private readonly ILogger? _logger;

    public ConcurrentProcessingExecutor(int maxConcurrency, ILogger? logger = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrency, 1, nameof(maxConcurrency));
        _maxConcurrency = maxConcurrency;
        _logger = logger;
    }

    public async ValueTask Execute(List<Func<Task>> taskFactories, CancellationToken cancellationToken = default)
    {
        if (taskFactories.IsNullOrEmpty())
            return;

        int workersCount = Math.Min(_maxConcurrency, taskFactories.Count);
        if (workersCount == 1)
        {
            await ExecuteSequential(taskFactories, cancellationToken).NoSync();
            return;
        }

        WorkerState state = WorkerState.Rent();
        for (int w = 0; w < workersCount; w++)
        {
            Task worker = WorkerCore(taskFactories, state, cancellationToken, _logger);
            if (!state.Track(worker, workersCount))
                break;
        }

        await state.Finish().NoSync();
    }

    private async ValueTask ExecuteSequential(List<Func<Task>> factories, CancellationToken cancellationToken)
    {
        List<Exception>? errors = null;
        for (int i = 0; i < factories.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await factories[i]().NoSync();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (_logger is not null)
                    Log.LogWorkerError(_logger, i, ex);
                (errors ??= new List<Exception>()).Add(ex);
            }
        }

        // Match the worker loop's cancellation check after the final item.
        cancellationToken.ThrowIfCancellationRequested();
        if (errors is not null)
            throw new AggregateException(errors);
    }

    private static async Task WorkerCore(List<Func<Task>> taskFactories, WorkerState state,
        CancellationToken cancellationToken, ILogger? logger)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int i = Interlocked.Increment(ref state.Index); // must return incremented value
            if ((uint)i >= (uint)taskFactories.Count)
                break;

            try
            {
                await taskFactories[i]()
                    .NoSync();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (logger is not null)
                    Log.LogWorkerError(logger, i, ex);

                state.AddError(ex);
            }
        }
    }

    public async ValueTask ExecuteWithRetry(List<Func<CancellationToken, ValueTask>> tasks, int maxRetries = 5, int initialDelayMs = 200,
        CancellationToken cancellationToken = default)
    {
        if (tasks.IsNullOrEmpty())
            return;

        ArgumentOutOfRangeException.ThrowIfLessThan(maxRetries, 1, nameof(maxRetries));
        ArgumentOutOfRangeException.ThrowIfNegative(initialDelayMs, nameof(initialDelayMs));

        int workersCount = Math.Min(_maxConcurrency, tasks.Count);

        WorkerState state = WorkerState.Rent();
        for (int w = 0; w < workersCount; w++)
        {
            Task worker = RetryWorkerCore(tasks, state, maxRetries, initialDelayMs, cancellationToken, _logger);
            if (!state.Track(worker, workersCount))
                break;
        }

        await state.Finish().NoSync();
    }

    private static async Task RetryWorkerCore(List<Func<CancellationToken, ValueTask>> tasks, WorkerState state,
        int maxRetries, int initialDelayMs, CancellationToken cancellationToken, ILogger? logger)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int i = Interlocked.Increment(ref state.Index);
            if ((uint)i >= (uint)tasks.Count)
                break;

            try
            {
                // No closure: ValueTuple state + static delegate
                (Func<CancellationToken, ValueTask> Task, CancellationToken Ct) opState = (Task: tasks[i], Ct: cancellationToken);

                await RetryWithBackoff(static s => s.Task(s.Ct), opState, maxRetries, initialDelayMs, cancellationToken)
                    .NoSync();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (logger is not null)
                    Log.LogRetryFailed(logger, i, maxRetries, ex);

                state.AddError(ex);
            }
        }
    }

    public async ValueTask Execute<TState>(IReadOnlyList<TState> states, Func<TState, CancellationToken, ValueTask> work,
        CancellationToken cancellationToken = default)
    {
        if (states is null)
            throw new ArgumentNullException(nameof(states));

        if (work is null)
            throw new ArgumentNullException(nameof(work));

        if (states.Count == 0)
            return;

        int workersCount = Math.Min(_maxConcurrency, states.Count);
        if (workersCount == 1)
        {
            await ExecuteSequential(states, work, cancellationToken).NoSync();
            return;
        }

        WorkerState state = WorkerState.Rent();
        for (int w = 0; w < workersCount; w++)
        {
            Task worker = GenericWorkerCore(states, work, state, cancellationToken, _logger);
            if (!state.Track(worker, workersCount))
                break;
        }

        await state.Finish().NoSync();
    }

    private async ValueTask ExecuteSequential<TState>(IReadOnlyList<TState> states,
        Func<TState, CancellationToken, ValueTask> work, CancellationToken cancellationToken)
    {
        List<Exception>? errors = null;
        for (int i = 0; i < states.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await work(states[i], cancellationToken).NoSync();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (_logger is not null)
                    Log.LogWorkerError(_logger, i, ex);
                (errors ??= new List<Exception>()).Add(ex);
            }
        }

        // Match the worker loop's cancellation check after the final item.
        cancellationToken.ThrowIfCancellationRequested();
        if (errors is not null)
            throw new AggregateException(errors);
    }

    private static async Task GenericWorkerCore<TState>(IReadOnlyList<TState> states, Func<TState, CancellationToken, ValueTask> work, WorkerState state,
        CancellationToken cancellationToken, ILogger? logger)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int i = Interlocked.Increment(ref state.Index);
            if ((uint)i >= (uint)states.Count)
                break;

            try
            {
                await work(states[i], cancellationToken)
                    .NoSync();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (logger is not null)
                    Log.LogWorkerError(logger, i, ex);

                state.AddError(ex);
            }
        }
    }

    private static async ValueTask RetryWithBackoff<TState>(Func<TState, ValueTask> operation, TState operationState, int maxRetries, int initialDelayMs,
        CancellationToken cancellationToken, int maxDelayMs = 30_000)
    {
        Exception? last = null;

        // Wait using the current delay value, then increase for the next failure.
        int delay = Math.Clamp(initialDelayMs, 1, maxDelayMs);

        for (var attempt = 1; attempt <= maxRetries; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await operation(operationState)
                    .NoSync();
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                last = ex;

                if (attempt == maxRetries)
                    break;

                int jitter = RandomUtil.Next(0, delay + 1);

                await DelayUtil.Delay(jitter, null, cancellationToken)
                               .NoSync();

                delay = Math.Min(delay << 1, maxDelayMs);
            }
        }

        ExceptionDispatchInfo.Capture(last!)
                             .Throw();
    }
}
