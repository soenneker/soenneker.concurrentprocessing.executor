using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;

namespace Soenneker.ConcurrentProcessing.Executor.Tests;

public class SequentialRegressionTests
{
    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task Pending_workers_are_awaited_after_synchronous_drain(int pending, CancellationToken cancellationToken)
    {
        var executor = new ConcurrentProcessingExecutor(4);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int seen = 0;
        ValueTask batch = executor.Execute<int>([0, 1, 2, 3, 4], (index, _) =>
        {
            seen++;
            return index < pending ? new ValueTask(release.Task) : ValueTask.CompletedTask;
        }, cancellationToken);

        try
        {
            seen.Should().Be(5);
            batch.IsCompleted.Should().BeFalse();
        }
        finally
        {
            release.TrySetResult();
        }

        await batch;
        await executor.Execute<int>([1, 2], (_, _) => ValueTask.CompletedTask, cancellationToken);
    }

    [Test]
    public async ValueTask Retry_preserves_the_final_error_and_advances_to_the_next_item(CancellationToken cancellationToken)
    {
        var executor = new ConcurrentProcessingExecutor(1);
        var failure = new InvalidOperationException();
        int attempts = 0;
        bool completed = false;
        var tasks = new List<Func<CancellationToken, ValueTask>>
        {
            async token =>
            {
                await Task.Yield();
                attempts++;
                if (attempts == 1)
                    throw new ArgumentException();

                throw failure;
            },
            token =>
            {
                completed = true;
                return ValueTask.CompletedTask;
            }
        };

        Func<Task> run = async () => await executor.ExecuteWithRetry(tasks, 2, 0, cancellationToken);
        var result = await run.Should().ThrowAsync<AggregateException>();
        result.Which.InnerExceptions.Should().ContainSingle().Which.Should().BeSameAs(failure);
        attempts.Should().Be(2);
        completed.Should().BeTrue();
    }

    [Test]
    public async ValueTask SequentialFailuresAreAggregatedAfterRemainingItems(CancellationToken cancellationToken)
    {
        var seen = new List<int>();
        var executor = new ConcurrentProcessingExecutor(1);
        Func<Task> run = async () => await executor.Execute<int>(new[] { 0, 1, 2, 3 }, async (i, ct) =>
        {
            await Task.Yield();
            seen.Add(i);
            if (i % 2 == 0) throw new InvalidOperationException(i.ToString());
        }, cancellationToken: cancellationToken);
        var failure = await run.Should().ThrowAsync<AggregateException>();
        failure.Which.InnerExceptions.Count.Should().Be(2);
        seen.Should().Equal(0, 1, 2, 3);
    }

    [Test]
    public async ValueTask CancellationAfterFinalItemIsObserved(CancellationToken cancellationToken)
    {
        using var cts = new CancellationTokenSource();
        var executor = new ConcurrentProcessingExecutor(8);
        Func<Task> run = async () => await executor.Execute<int>(new[] { 0 }, (i, ct) =>
        {
            cts.Cancel();
            return ValueTask.CompletedTask;
        }, cts.Token);
        await run.Should().ThrowAsync<OperationCanceledException>();
    }

    [Test]
    public async ValueTask SynchronousWorkCompletesWithoutSchedulingTasks(CancellationToken cancellationToken)
    {
        var executor = new ConcurrentProcessingExecutor(1);
        int seen = 0;
        ValueTask result = executor.Execute<int>(new[] { 0, 1, 2 }, (i, ct) => { seen++; return ValueTask.CompletedTask; }, cancellationToken: cancellationToken);
        result.IsCompletedSuccessfully.Should().BeTrue();
        await result;
        seen.Should().Be(3);
    }
}
