using System;
using System.Collections.Generic;
using System.Threading;
using ReLogic.Threading;

namespace Nitrate.API.Threading;

/// <summary>
///     A faster reimplementation of <see cref="FastParallel" />.
/// </summary>
/// <seealso cref="FastParallel" />
public static class FasterParallel
{
    private sealed class RangeTask
    {
        private readonly ParallelForAction action;
        private readonly object? context;
        private readonly CountdownEvent countdownEvent;
        private readonly int fromInclusive;
        private readonly int toExclusive;
        private readonly List<Exception>? exceptions;

        public RangeTask(ParallelForAction action, int fromInclusive, int toExclusive, object? context, CountdownEvent countdownEvent, List<Exception>? exceptions)
        {
            this.action = action;
            this.fromInclusive = fromInclusive;
            this.toExclusive = toExclusive;
            this.context = context;
            this.countdownEvent = countdownEvent;
            this.exceptions = exceptions;
        }

        public void Invoke()
        {
            try
            {
                if (fromInclusive == toExclusive)
                {
                    return;
                }

                action(fromInclusive, toExclusive, context);
            }
            catch (Exception e) when (exceptions is not null)
            {
                // Collect instead of crashing the process with an unhandled
                // worker exception; rethrown as AggregateException after Wait().
                lock (exceptions)
                {
                    exceptions.Add(e);
                }
            }
            finally
            {
                countdownEvent.Signal();
            }
        }
    }

    /// <summary>
    ///     A faster reimplementation of <see cref="FastParallel.For" />.
    /// </summary>
    public static void For(int fromInclusive, int toExclusive, ParallelForAction callback, object? context = null)
    {
        var rangeLength = toExclusive - fromInclusive;

        if (rangeLength == 0)
        {
            return;
        }

        var initialCount = Math.Min(Math.Max(1, Environment.ProcessorCount - 1), rangeLength);
        var rangeLengthPerTask = rangeLength / initialCount;
        var remainder = rangeLength % initialCount;
        CountdownEvent countdownEvent = new(initialCount);
        List<Exception>? exceptions = initialCount > 1 ? [] : null;
        var currentRangeStart = toExclusive;

        try
        {
            for (var i = initialCount - 1; i >= 0; --i)
            {
                var rangeLengthForTask = rangeLengthPerTask;

                if (i < remainder)
                {
                    rangeLengthForTask++;
                }

                currentRangeStart -= rangeLengthForTask;
                var rangeStart = currentRangeStart;
                var rangeEnd = rangeStart + rangeLengthForTask;
                RangeTask rangeTask = new(callback, rangeStart, rangeEnd, context, countdownEvent, exceptions);

                if (i < 1)
                {
                    InvokeTask(rangeTask);
                }
                else
                {
                    ThreadPool.QueueUserWorkItem(InvokeTask, rangeTask);
                }
            }

            countdownEvent.Wait();
        }
        finally
        {
            countdownEvent.Dispose();
        }

        if (exceptions is { Count: > 0 })
        {
            throw new AggregateException(exceptions);
        }
    }

    private static void InvokeTask(object? context)
    {
        (context as RangeTask)?.Invoke();
    }
}
