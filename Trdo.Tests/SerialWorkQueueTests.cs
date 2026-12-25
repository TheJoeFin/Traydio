using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Trdo.Services.Playback;

namespace Trdo.Tests;

/// <summary>
/// Covers the queue LibVLC closes its streams on. Closing a stream took 0.8–1s and used to run
/// on the UI thread on every pause. These pin down what moving it off that thread relies on:
/// the caller doesn't wait, closes never overlap, and a failed close doesn't stall later ones.
/// </summary>
[TestClass]
public sealed class SerialWorkQueueTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);

    [TestMethod]
    public void IsIdleBeforeAnythingIsQueued()
    {
        SerialWorkQueue queue = new();

        Assert.IsTrue(queue.Idle.IsCompleted);
    }

    [TestMethod]
    public void EnqueueReturnsWithoutWaitingForTheWork()
    {
        SerialWorkQueue queue = new();
        using ManualResetEventSlim started = new(false);
        using ManualResetEventSlim release = new(false);
        int callerThread = Environment.CurrentManagedThreadId;
        int workThread = 0;

        queue.Enqueue(() =>
        {
            workThread = Environment.CurrentManagedThreadId;
            started.Set();
            release.Wait(Generous);
        });

        // Getting here at all means Enqueue didn't run the blocking work inline.
        Assert.IsTrue(started.Wait(Generous), "The work never started");
        Assert.IsFalse(queue.Idle.IsCompleted);

        release.Set();
        Assert.IsTrue(queue.WaitIdle(Generous));
        Assert.AreNotEqual(callerThread, workThread);
    }

    [TestMethod]
    public void RunsItemsInTheOrderTheyWereQueued()
    {
        SerialWorkQueue queue = new();
        List<int> order = new();
        object gate = new();

        for (int i = 0; i < 50; i++)
        {
            int item = i;
            queue.Enqueue(() =>
            {
                lock (gate)
                {
                    order.Add(item);
                }
            });
        }

        Assert.IsTrue(queue.WaitIdle(Generous));

        List<int> expected = new();
        for (int i = 0; i < 50; i++)
        {
            expected.Add(i);
        }

        CollectionAssert.AreEqual(expected, order);
    }

    [TestMethod]
    public void NeverRunsTwoItemsAtOnce()
    {
        SerialWorkQueue queue = new();
        int running = 0;
        int mostAtOnce = 0;

        for (int i = 0; i < 20; i++)
        {
            queue.Enqueue(() =>
            {
                int now = Interlocked.Increment(ref running);
                int seen;
                do
                {
                    seen = Volatile.Read(ref mostAtOnce);
                }
                while (now > seen && Interlocked.CompareExchange(ref mostAtOnce, now, seen) != seen);

                Thread.Sleep(2);
                Interlocked.Decrement(ref running);
            });
        }

        Assert.IsTrue(queue.WaitIdle(Generous));
        Assert.AreEqual(1, mostAtOnce);
    }

    [TestMethod]
    public void AFailedItemIsReportedAndTheItemsBehindItStillRun()
    {
        List<Exception> errors = new();
        SerialWorkQueue queue = new(ex =>
        {
            lock (errors)
            {
                errors.Add(ex);
            }
        });
        bool laterItemRan = false;

        queue.Enqueue(() => throw new InvalidOperationException("close failed"));
        queue.Enqueue(() => laterItemRan = true);

        Assert.IsTrue(queue.WaitIdle(Generous));
        Assert.IsTrue(laterItemRan);
        Assert.AreEqual(1, errors.Count);
        Assert.IsInstanceOfType<InvalidOperationException>(errors[0]);
        Assert.IsFalse(queue.Idle.IsFaulted);
    }

    [TestMethod]
    public void AThrowingErrorCallbackDoesNotStallTheQueue()
    {
        SerialWorkQueue queue = new(_ => throw new InvalidOperationException("reporting failed"));
        bool laterItemRan = false;

        queue.Enqueue(() => throw new InvalidOperationException("close failed"));
        queue.Enqueue(() => laterItemRan = true);

        Assert.IsTrue(queue.WaitIdle(Generous));
        Assert.IsTrue(laterItemRan);
    }

    [TestMethod]
    public void WaitIdleGivesUpWhileWorkIsStillRunning()
    {
        SerialWorkQueue queue = new();
        using ManualResetEventSlim started = new(false);
        using ManualResetEventSlim release = new(false);

        queue.Enqueue(() =>
        {
            started.Set();
            release.Wait(Generous);
        });

        // Wait for the item to be running first: Task.Wait may run a task that hasn't started
        // yet inline on the waiting thread, which would block this test on the release.
        Assert.IsTrue(started.Wait(Generous), "The work never started");
        Assert.IsFalse(queue.WaitIdle(TimeSpan.FromMilliseconds(50)));

        release.Set();
        Assert.IsTrue(queue.WaitIdle(Generous));
    }

    [TestMethod]
    public async Task IdleCompletesOnlyAfterEverythingQueuedBeforeIt()
    {
        SerialWorkQueue queue = new();
        int completed = 0;

        for (int i = 0; i < 5; i++)
        {
            // Deliberately not awaited: the test is that Idle covers everything queued.
            _ = queue.Enqueue(() =>
            {
                Thread.Sleep(5);
                Interlocked.Increment(ref completed);
            });
        }

        await queue.Idle;

        Assert.AreEqual(5, Volatile.Read(ref completed));
    }
}
