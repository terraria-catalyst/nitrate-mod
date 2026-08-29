using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using ReLogic.Threading;

namespace Nitrate.API.Threading;

/// <summary>
///     A faster reimplementation of <see cref="FastParallel" />.
/// </summary>
/// <remarks>
///     Work items and per-invocation state are pooled: steady-state calls
///     allocate nothing (vanilla <see cref="FastParallel" /> allocates a
///     CountdownEvent plus a closure per call).
/// </remarks>
/// <seealso cref="FastParallel" />
public static class FasterParallel
{
    private sealed class ForState
    {
        public int Remaining;
        public List<Exception>? Exceptions;
        public readonly ManualResetEventSlim Done = new(initialState: false, spinCount: 200);

        public void Reset(int initialCount)
        {
            Remaining = initialCount;
            Exceptions?.Clear();
            Exceptions = null;
            Done.Reset();
        }
    }

    private sealed class RangeTask
    {
        private ParallelForAction action = null!;
        private object? context;
        private ForState state = null!;
        private int fromInclusive;
        private int toExclusive;

        public void Update(ParallelForAction action, int fromInclusive, int toExclusive, object? context, ForState state)
        {
            this.action = action;
            this.fromInclusive = fromInclusive;
            this.toExclusive = toExclusive;
            this.context = context;
            this.state = state;
        }

        public void Invoke()
        {
            try
            {
                if (fromInclusive != toExclusive)
                {
                    action(fromInclusive, toExclusive, context);
                }
            }
            catch (Exception e)
            {
                // Collect instead of crashing the process with an unhandled
                // worker exception; rethrown as AggregateException after the
                // wait completes.
                lock (state)
                {
                    (state.Exceptions ??= new List<Exception>()).Add(e);
                }
            }
            finally
            {
                // Return to the pool BEFORE signaling: once Done is set every
                // task is guaranteed to be pooled, so the woken caller can
                // safely rent them again.
                task_pool.Add(this);

                if (Interlocked.Decrement(ref state.Remaining) == 0)
                {
                    state.Done.Set();
                }
            }
        }
    }

    private static readonly ConcurrentBag<RangeTask> task_pool = new();
    private static readonly ConcurrentBag<ForState> state_pool = new();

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

        if (!state_pool.TryTake(out var state))
        {
            state = new ForState();
        }

        state.Reset(initialCount);
        var currentRangeStart = toExclusive;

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

            if (!task_pool.TryTake(out var rangeTask))
            {
                rangeTask = new RangeTask();
            }

            rangeTask.Update(callback, rangeStart, rangeEnd, context, state);

            if (i < 1)
            {
                InvokeTask(rangeTask);
            }
            else
            {
                ThreadPool.UnsafeQueueUserWorkItem(InvokeTask, rangeTask, preferLocal: false);
            }
        }

        // The inline task (i == 0) was counted in initialCount, so wait until
        // the last worker signals Done. Blocking (rather than yield-spinning)
        // frees the core for workers and matches vanilla FastParallel's
        // CountdownEvent.Wait() behavior; the event itself is pooled, so
        // steady-state calls still allocate nothing. Do NOT use a SpinWait
        // loop here: its escalation reaches Thread.Sleep(1), whose real
        // duration is bounded by the OS timer granularity (up to 15.6ms),
        // stalling every For call and tanking the frame rate.
        state.Done.Wait();

        if (state.Exceptions is { Count: > 0 })
        {
            var exceptions = new List<Exception>(state.Exceptions);
            state.Reset(0);
            state_pool.Add(state);
            throw new AggregateException(exceptions);
        }

        state_pool.Add(state);
    }

    private static void InvokeTask(object? context)
    {
        (context as RangeTask)?.Invoke();
    }
}
