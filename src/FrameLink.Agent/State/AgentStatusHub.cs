using FrameLink.Agent.Hosting;

namespace FrameLink.Agent.State;

/// <summary>
/// The single long-lived holder of <see cref="AgentStatus"/>, and the thing every short-lived
/// part of the agent subscribes to.
/// </summary>
/// <remarks>
/// <para>
/// This type is where the v1 LiveKit post-mortem is encoded as a design constraint rather than
/// a comment. That retry loop leaked <i>listener</i> state: every failed connect attached
/// handlers to objects that outlived it, and the accumulation, measured at roughly 15 MB per
/// minute, killed a 2 GB frame in under two hours. The hub is deliberately the only long-lived
/// object a connection attempt is allowed to attach to, it hands back an
/// <see cref="IDisposable"/> rather than exposing an event, and it publishes
/// <see cref="SubscriberCount"/> so that "nothing accumulated" is a fact a test can assert
/// instead of a claim a reviewer has to believe.
/// </para>
/// <para>
/// <b>No subscriber ever runs on the thread that publishes.</b> It used to: a publish called every
/// subscriber in turn and returned when the last one did, so a screen that would not take a frame
/// held up whatever had news, the reconcile loop and a firmware write included. Each subscriber now
/// has a lane of its own, and a publish does two things only: it replaces the snapshot, and it tells
/// each lane that there is something newer. A lane that is stuck holds itself up and nobody else.
/// </para>
/// <para>
/// <b>A subscriber is given the newest state, not every state.</b> A lane does not carry a snapshot.
/// It carries the fact that one is waiting, and it reads <see cref="Current"/> when its turn comes.
/// Three things follow, and none of them depends on care taken by a caller:
/// </para>
/// <list type="bullet">
/// <item><description>
/// <b>Order holds.</b> A lane runs its handler one call at a time and every call reads the snapshot
/// afresh, so an older state can never arrive after a newer one, whichever of two publishers
/// happened to be quicker.
/// </description></item>
/// <item><description>
/// <b>Memory is bounded.</b> There is no queue. However long a subscriber is stuck and however often
/// something is published meanwhile, what is waiting for it is one flag.
/// </description></item>
/// <item><description>
/// <b>The last state always arrives.</b> States that were overtaken before the lane got to them are
/// skipped, and the one that was not overtaken is delivered.
/// </description></item>
/// </list>
/// <para>
/// That is enough for every subscriber the agent has, because an <see cref="AgentStatus"/> is the
/// whole picture rather than a change to it, and the two facts somebody acts on later stay in it
/// once they are there: <see cref="AgentStatus.LastAuthoritative"/> is carried through every silence
/// and <see cref="AgentStatus.RestartPending"/> is never taken back. A subscriber that needed every
/// state in between would need a different mechanism, and it would have to say what to do when that
/// mechanism is full.
/// </para>
/// <para>
/// Lanes are held in an immutable array swapped under a lock, so publishing never holds the lock
/// while signalling and a subscriber that unsubscribes mid-publish cannot corrupt the iteration.
/// </para>
/// </remarks>
public sealed class AgentStatusHub
{
    private readonly Lock _gate = new();
    private readonly IAgentLog _log;
    private Lane[] _lanes = [];
    private AgentStatus _current;
    private long _published;

    /// <summary>Creates a hub holding <paramref name="initial"/>.</summary>
    /// <param name="initial">The first snapshot.</param>
    /// <param name="log">Where a subscriber that failed is named, or null to say nothing.</param>
    public AgentStatusHub(AgentStatus initial, IAgentLog? log = null)
    {
        ArgumentNullException.ThrowIfNull(initial);
        _current = initial;
        _log = log ?? NullLog.Instance;
    }

    /// <summary>The current snapshot.</summary>
    public AgentStatus Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    /// <summary>How many live subscriptions exist.</summary>
    /// <remarks>
    /// Exposed for the reconnect-loop leak test (§4.1, "cleanup per failed attempt ... gets its
    /// own test"). A retry loop that leaks listeners shows up here as a number that only ever
    /// grows.
    /// </remarks>
    public int SubscriberCount
    {
        get
        {
            lock (_gate)
            {
                return _lanes.Length;
            }
        }
    }

    /// <summary>How many times something has been published.</summary>
    /// <remarks>
    /// The one thing a subscriber can no longer tell anybody. It is told about the newest state, so
    /// counting its calls says how often it ran and not how often there was news, and "this did not
    /// publish again" is a rule several parts of the agent have to keep.
    /// </remarks>
    public long Published
    {
        get
        {
            lock (_gate)
            {
                return _published;
            }
        }
    }

    /// <summary>
    /// Tells <paramref name="onChanged"/> the newest state after every change, on a lane of its own,
    /// until the returned handle is disposed.
    /// </summary>
    /// <param name="onChanged">
    /// What to do with it. It may block or throw: neither reaches a publisher or another subscriber.
    /// A handler that blocks holds one thread of the pool for as long as it does.
    /// </param>
    /// <param name="settle">
    /// How long disposing the handle waits for a state that was published and not delivered yet.
    /// Zero, the default, drops it, which is right for anything that only shows a state. A
    /// subscriber that keeps something for the next start of the agent has to pass a time here,
    /// because the last thing published before a restart is exactly what that start will read.
    /// </param>
    public IDisposable Subscribe(Action<AgentStatus> onChanged, TimeSpan settle = default)
    {
        ArgumentNullException.ThrowIfNull(onChanged);

        return Attach(
            status =>
            {
                onChanged(status);
                return Task.CompletedTask;
            },
            settle);
    }

    /// <summary>
    /// The same for a handler that has something to wait for. The next state is not delivered until
    /// the task it returned has finished, so a receiver that has stopped taking anything holds one
    /// send and not one for every publish since.
    /// </summary>
    /// <param name="onChanged">What to do with the newest state.</param>
    /// <param name="settle">How long disposing the handle waits for the last delivery.</param>
    public IDisposable Subscribe(Func<AgentStatus, Task> onChanged, TimeSpan settle = default)
    {
        ArgumentNullException.ThrowIfNull(onChanged);

        return Attach(onChanged, settle);
    }

    /// <summary>
    /// Replaces the snapshot and tells every subscriber's lane, without waiting for any of them.
    /// </summary>
    public AgentStatus Publish(Func<AgentStatus, AgentStatus> update)
    {
        ArgumentNullException.ThrowIfNull(update);

        AgentStatus published;
        Lane[] lanes;

        lock (_gate)
        {
            published = update(_current);
            ArgumentNullException.ThrowIfNull(published);
            _current = published;
            _published++;
            lanes = _lanes;
        }

        foreach (var lane in lanes)
        {
            lane.Signal();
        }

        return published;
    }

    private Lane Attach(Func<AgentStatus, Task> handler, TimeSpan settle)
    {
        var lane = new Lane(this, handler, settle);

        lock (_gate)
        {
            _lanes = [.. _lanes, lane];
        }

        return lane;
    }

    private void Detach(Lane lane)
    {
        lock (_gate)
        {
            var index = Array.IndexOf(_lanes, lane);
            if (index < 0)
            {
                return;
            }

            var remaining = new Lane[_lanes.Length - 1];
            Array.Copy(_lanes, remaining, index);
            Array.Copy(_lanes, index + 1, remaining, index, _lanes.Length - index - 1);
            _lanes = remaining;
        }
    }

    /// <summary>One subscriber, and the one piece of work at a time that serves it.</summary>
    private sealed class Lane : IDisposable
    {
        private readonly AgentStatusHub _hub;
        private readonly TimeSpan _settle;

        // Held for a few instructions at a time and never across a call to the handler, which is
        // what makes Signal safe on any publisher's thread.
        private readonly Lock _gate = new();

        // Null once the subscription is over. Cleared rather than flagged, so that work still queued
        // on the pool holds nothing of a connection attempt that has already been released.
        private Func<AgentStatus, Task>? _handler;
        private bool _waiting;
        private bool _failing;
        private Task? _running;

        public Lane(AgentStatusHub hub, Func<AgentStatus, Task> handler, TimeSpan settle)
        {
            _hub = hub;
            _handler = handler;
            _settle = settle;
        }

        /// <summary>Notes that there is a newer state. Never waits and never calls the handler.</summary>
        public void Signal()
        {
            lock (_gate)
            {
                if (_handler is null)
                {
                    return;
                }

                _waiting = true;
                _running ??= Task.Run(DeliverAsync);
            }
        }

        public void Dispose()
        {
            _hub.Detach(this);

            if (_settle > TimeSpan.Zero)
            {
                Settle();
            }

            lock (_gate)
            {
                _handler = null;
                _waiting = false;
            }
        }

        private void Settle()
        {
            Task? running;

            lock (_gate)
            {
                running = _running;
            }

            // Bounded, because a card that has stopped answering must not be able to keep a frame
            // from restarting. What is lost then is what a power cut at this instant would lose.
            if (running is not null && !running.Wait(_settle))
            {
                _hub._log.Warn(
                    $"The last change to this frame's status was still being kept after {_settle.TotalSeconds:0} s, "
                    + "so the agent stops without it.");
            }
        }

        private async Task DeliverAsync()
        {
            while (true)
            {
                Func<AgentStatus, Task> handler;

                lock (_gate)
                {
                    if (!_waiting || _handler is not { } current)
                    {
                        _running = null;
                        return;
                    }

                    _waiting = false;
                    handler = current;
                }

                try
                {
                    await handler(_hub.Current).ConfigureAwait(false);
                    _failing = false;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
                {
                    // Said once per run of failures. The next change is delivered all the same,
                    // because a subscriber that could not take one state may well take the next.
                    if (!_failing)
                    {
                        _failing = true;
                        _hub._log.Warn(
                            "Something that follows this frame's status could not take a change and will be told "
                            + $"again at the next one: {exception.GetType().Name}: {exception.Message}");
                    }
                }
            }
        }
    }
}
