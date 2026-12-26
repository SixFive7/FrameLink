using FrameLink.Agent.State;

namespace FrameLink.Tests;

/// <summary>
/// The status hub never runs a subscriber on the thread that publishes, and what that costs a
/// subscriber: it is given the newest state, not every state.
/// </summary>
/// <remarks>
/// Every order of events here is made by a signal. The time limits are only what ends a test that
/// has already failed, so a loaded machine can make these slow and cannot make them red.
/// </remarks>
public sealed class AgentStatusHubTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void A_subscriber_that_does_not_return_holds_up_nobody_who_publishes()
    {
        // The fault itself: the reconcile loop, the link and a firmware write all publish, and each
        // of them used to stand still for as long as the screen did.
        var hub = new AgentStatusHub(AgentStatusFactory.Starting());
        using var gate = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        var left = false;

        using var subscription = hub.Subscribe(_ =>
        {
            entered.Set();
            gate.Wait(Patience.Limit);
            Volatile.Write(ref left, true);
        });

        hub.Publish(status => status with { Attempt = 1 });
        Assert.True(entered.Wait(Patience.Limit, Token), "the subscriber should have been called");

        // Asked after the first one, so that a hub which does wait costs this test one wait and not
        // a thousand.
        Assert.False(Volatile.Read(ref left), "a publish waited for a subscriber that had not returned");

        for (var attempt = 2; attempt <= 1000; attempt++)
        {
            hub.Publish(status => status with { Attempt = attempt });
        }

        Assert.False(Volatile.Read(ref left), "a publish waited for a subscriber that had not returned");
        Assert.Equal(1000, hub.Current.Attempt);

        gate.Set();
    }

    [Fact]
    public async Task A_subscriber_that_was_stuck_is_given_the_newest_state_and_nothing_older()
    {
        // Both halves of "bounded": a thousand publishes leave one call owed, and that call carries
        // the last of them.
        var hub = new AgentStatusHub(AgentStatusFactory.Starting());
        using var gate = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        var caughtUp = Signal();
        var seen = new List<int>();

        using var subscription = hub.Subscribe(status =>
        {
            seen.Add(status.Attempt);

            if (!entered.IsSet)
            {
                entered.Set();
                gate.Wait(Patience.Limit);
            }

            if (status.Attempt == 1000)
            {
                caughtUp.TrySetResult();
            }
        });

        hub.Publish(status => status with { Attempt = 1 });
        Assert.True(entered.Wait(Patience.Limit, Token), "the subscriber should have been called");

        for (var attempt = 2; attempt <= 1000; attempt++)
        {
            hub.Publish(status => status with { Attempt = attempt });
        }

        gate.Set();
        await caughtUp.Task.WaitAsync(Patience.Limit, Token);

        Assert.Equal([1, 1000], seen);
    }

    [Fact]
    public async Task States_arrive_in_order_however_many_threads_publish()
    {
        // Called on the publisher's thread, a subscriber could be handed the second of two states
        // before the first, because nothing held between the swap and the call. A screen would then
        // show the older of the two until something else changed.
        const int Publishers = 4;
        const int Each = 500;

        var hub = new AgentStatusHub(AgentStatusFactory.Starting() with { Attempt = 0 });
        var last = Signal();
        var seen = new List<int>();

        // With a settle, because the last state can be delivered twice: once for the publish before
        // it, which reads the newest, and once for its own. The list is read when both are in.
        using var subscription = hub.Subscribe(
            status =>
            {
                seen.Add(status.Attempt);

                if (status.Attempt == Publishers * Each)
                {
                    last.TrySetResult();
                }
            },
            settle: Patience.Limit);

        await Task.WhenAll(Enumerable.Range(0, Publishers).Select(_ => Task.Run(
            () =>
            {
                for (var publish = 0; publish < Each; publish++)
                {
                    hub.Publish(status => status with { Attempt = status.Attempt + 1 });
                }
            },
            Token)));

        await last.Task.WaitAsync(Patience.Limit, Token);
        subscription.Dispose();

        Assert.Equal(Publishers * Each, hub.Published);
        Assert.Equal(seen.Order(), seen);
        Assert.Equal(Publishers * Each, seen[^1]);
    }

    [Fact]
    public async Task A_subscriber_that_is_still_sending_is_not_asked_to_send_again()
    {
        // The browser's half. Its handler starts a send to a page and used to be forgotten, so a
        // page that had stopped reading was owed one send for every publish since.
        var hub = new AgentStatusHub(AgentStatusFactory.Starting());
        var firstSend = Signal();
        var started = Signal();
        var secondSend = Signal();
        var sends = 0;

        using var subscription = hub.Subscribe(_ =>
        {
            if (Interlocked.Increment(ref sends) == 1)
            {
                started.TrySetResult();
                return firstSend.Task;
            }

            secondSend.TrySetResult();
            return Task.CompletedTask;
        });

        // Off this thread, so that a hub which waited for the send would fail the test and not hang it.
        await Task.Run(() => hub.Publish(status => status with { Attempt = 1 }), Token).WaitAsync(Patience.Limit, Token);
        await started.Task.WaitAsync(Patience.Limit, Token);

        for (var attempt = 2; attempt <= 100; attempt++)
        {
            hub.Publish(status => status with { Attempt = attempt });
        }

        Assert.Equal(1, Volatile.Read(ref sends));

        firstSend.SetResult();
        await secondSend.Task.WaitAsync(Patience.Limit, Token);

        Assert.Equal(2, Volatile.Read(ref sends));
    }

    [Fact]
    public async Task A_subscriber_that_throws_is_told_again_and_troubles_nobody_else()
    {
        var log = new RecordingLog();
        var hub = new AgentStatusHub(AgentStatusFactory.Starting(), log);
        var firstFailed = Signal();
        var failedAgain = Signal();
        var other = Signal();
        var calls = 0;

        using var failing = hub.Subscribe(_ =>
        {
            (Interlocked.Increment(ref calls) == 1 ? firstFailed : failedAgain).TrySetResult();
            throw new IOException("/dev/tty8: input/output error");
        });

        using var healthy = hub.Subscribe(status =>
        {
            if (status.Attempt == 2)
            {
                other.TrySetResult();
            }
        });

        hub.Publish(status => status with { Attempt = 1 });
        await firstFailed.Task.WaitAsync(Patience.Limit, Token);

        hub.Publish(status => status with { Attempt = 2 });
        await failedAgain.Task.WaitAsync(Patience.Limit, Token);
        await other.Task.WaitAsync(Patience.Limit, Token);

        Assert.Single(log.Lines, line => line.Contains("could not take a change", StringComparison.Ordinal));
    }

    [Fact]
    public void Letting_go_of_a_subscriber_that_keeps_something_waits_for_the_last_state()
    {
        // What a restart relies on: the state published while the card was still busy with the one
        // before it, a moment before the agent stops.
        var hub = new AgentStatusHub(AgentStatusFactory.Starting());
        using var gate = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        var kept = 0;

        var subscription = hub.Subscribe(
            status =>
            {
                entered.Set();
                gate.Wait(Patience.Limit);
                Volatile.Write(ref kept, status.Attempt);
            },
            settle: Patience.Limit);

        hub.Publish(status => status with { Attempt = 1 });
        Assert.True(entered.Wait(Patience.Limit, Token), "the subscriber should have been called");
        hub.Publish(status => status with { Attempt = 2 });

        gate.Set();
        subscription.Dispose();

        Assert.Equal(2, Volatile.Read(ref kept));
        Assert.Equal(0, hub.SubscriberCount);
    }

    [Fact]
    public void Letting_go_of_a_subscriber_that_never_finishes_does_not_hold_up_a_restart()
    {
        var log = new RecordingLog();
        var hub = new AgentStatusHub(AgentStatusFactory.Starting(), log);
        using var gate = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        var left = false;

        var subscription = hub.Subscribe(
            _ =>
            {
                entered.Set();
                gate.Wait(Patience.Limit);
                Volatile.Write(ref left, true);
            },
            settle: TimeSpan.FromMilliseconds(50));

        hub.Publish(status => status with { Attempt = 1 });
        Assert.True(entered.Wait(Patience.Limit, Token), "the subscriber should have been called");

        subscription.Dispose();

        Assert.False(Volatile.Read(ref left), "letting go waited for a subscriber that had not returned");
        Assert.Contains("still being kept", log.Transcript, StringComparison.Ordinal);

        gate.Set();
    }

    [Fact]
    public void A_subscription_that_was_let_go_is_never_told_again()
    {
        var hub = new AgentStatusHub(AgentStatusFactory.Starting());
        var told = 0;

        var subscription = hub.Subscribe(_ => Interlocked.Increment(ref told), settle: Patience.Limit);

        hub.Publish(status => status with { Attempt = 1 });
        subscription.Dispose();
        subscription.Dispose();
        hub.Publish(status => status with { Attempt = 2 });

        Assert.Equal(1, Volatile.Read(ref told));
        Assert.Equal(0, hub.SubscriberCount);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
