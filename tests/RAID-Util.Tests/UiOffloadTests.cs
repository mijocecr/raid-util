using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using RAID_Util.Helpers;
using Xunit;

namespace RAID_Util.Tests;

/// <summary>
/// The GUI must keep painting while disk/RAID operations run. These tests
/// simulate a single-threaded dispatcher and verify the offload helpers do not
/// execute work on that context.
/// </summary>
public class UiOffloadTests
{
    [Fact]
    public void RunAsyncFuncRunsOffTheCallerContext()
    {
        RunOnPump(() => UiOffload.RunAsync(() =>
        {
            Thread.Sleep(150);
            return 42;
        }));
    }

    [Fact]
    public void RunAsyncActionRunsOffTheCallerContext()
    {
        RunOnPump(() => UiOffload.RunAsync(async () =>
        {
            await Task.Delay(150).ConfigureAwait(false);
            return true;
        }));
    }

    private static void RunOnPump<T>(Func<Task<T>> start)
    {
        var context = new PumpSynchronizationContext();
        Exception? failure = null;
        bool heartbeatSeenDuringWork = false;

        var uiThread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(context);

                Task<T> task = start();

                using var heartbeat = new CancellationTokenSource();
                var heartbeatThread = new Thread(() =>
                {
                    while (!heartbeat.IsCancellationRequested)
                    {
                        context.PostHeartbeat();
                        Thread.Sleep(1);
                    }
                });
                heartbeatThread.Start();

                while (!task.IsCompleted)
                {
                    context.PumpOne(TimeSpan.FromMilliseconds(5));
                    if (!task.IsCompleted && context.Heartbeats > 0)
                        heartbeatSeenDuringWork = true;
                }

                heartbeat.Cancel();
                heartbeatThread.Join();
                context.Drain();
                task.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        uiThread.Start();
        Assert.True(uiThread.Join(TimeSpan.FromSeconds(5)), "Caller thread was blocked.");
        Assert.Null(failure);
        Assert.True(heartbeatSeenDuringWork, "The caller's dispatcher was frozen during work.");
        Assert.Equal(0, context.Posts);
    }

    private sealed class PumpSynchronizationContext : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
        private int _heartbeats;
        private int _posts;

        public int Heartbeats => Volatile.Read(ref _heartbeats);
        public int Posts => Volatile.Read(ref _posts);

        public void RegisterHeartbeat() => Interlocked.Increment(ref _heartbeats);
        public void PostHeartbeat() => _queue.Add((_ => RegisterHeartbeat(), null));

        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref _posts);
            _queue.Add((d, state));
        }

        public void PumpOne(TimeSpan timeout)
        {
            if (_queue.TryTake(out var work, (int)timeout.TotalMilliseconds))
                work.Callback(work.State);
        }

        public void Drain()
        {
            while (_queue.TryTake(out var work))
                work.Callback(work.State);
        }
    }
}
