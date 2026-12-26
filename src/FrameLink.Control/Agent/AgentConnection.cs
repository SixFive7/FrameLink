using System.Net.WebSockets;
using System.Text.Json.Serialization.Metadata;
using FrameLink.Protocol;

namespace FrameLink.Control.Agent;

/// <summary>
/// One adopted device's live socket: the logical channels of §4.1 and the liveness
/// discipline of §3.5.
/// </summary>
/// <remarks>
/// Only ever created after a handshake answered <c>ok</c>. Every other outcome is answered
/// and closed, so no pending, blocked, unconfigured or version-mismatched device ever reaches
/// this class — which is where "a pending device receives nothing" stops being a rule
/// somebody has to remember and becomes a fact about the object graph.
/// </remarks>
public sealed class AgentConnection(
    string deviceId,
    WebSocket socket,
    ControlOptions options,
    TimeProvider clock,
    ILogger logger) : IAsyncDisposable
{
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _closing = new();
    private long _lastInbound = clock.GetTimestamp();
    private long _pingSequence;
    private long _answeredPing;

    // Which message is being handled, by number, and 0 while none is.
    private long _handling;
    private long _messages;

    /// <summary>The proven identity this socket is bound to.</summary>
    public string DeviceId { get; } = deviceId;

    /// <summary>When the socket was adopted into the registry.</summary>
    public DateTimeOffset ConnectedUtc { get; } = clock.GetUtcNow();

    /// <summary>
    /// When the socket arrived, as <see cref="AgentConnectionRegistry.NextArrival"/> counts.
    /// </summary>
    public long Arrival { get; init; }

    /// <summary>The last ping this device has answered, or zero before its first answer.</summary>
    /// <remarks>
    /// Liveness itself does not need it, because any traffic proves the socket. It is what lets
    /// somebody watching from outside tell "the answer has arrived" from "the answer is on its way",
    /// which is a difference no amount of waiting can settle.
    /// </remarks>
    public long AnsweredPing => Interlocked.Read(ref _answeredPing);

    /// <summary>
    /// Invoked for every inbound message that is not a pong.
    /// </summary>
    /// <remarks>
    /// Awaited inside the receive loop rather than fired and forgotten, which serialises the
    /// telemetry writes for one device against that device's own socket. A drained offline
    /// buffer arrives as a burst of ordered events (§4.1), and storing them concurrently would
    /// be the one way to lose that order after the agent went to the trouble of preserving it.
    /// </remarks>
    public Func<string, WireEnvelope, CancellationToken, Task>? OnInbound { get; init; }

    /// <summary>Sends a payload on a logical channel.</summary>
    /// <remarks>
    /// Serialised through a lock because a WebSocket permits exactly one send at a time, and
    /// this connection has at least two writers: the ping timer and whatever the operator
    /// does in the GUI.
    /// </remarks>
    public async Task SendAsync<TPayload>(
        string kind,
        TPayload payload,
        JsonTypeInfo<TPayload> payloadTypeInfo,
        string? channel,
        CancellationToken cancellationToken)
    {
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (socket.State is WebSocketState.Open)
            {
                await WireSocket
                    .SendAsync(socket, kind, payload, payloadTypeInfo, channel, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Pumps the socket until it closes, fails, or misses its pong deadline.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token);

        var receiving = ReceiveLoopAsync(linked.Token);
        var probing = LivenessLoopAsync(linked.Token);

        await Task.WhenAny(receiving, probing).ConfigureAwait(false);
        await linked.CancelAsync().ConfigureAwait(false);

        // Both loops are awaited even though only one of them ended the connection, so that
        // neither is left running against a socket that is about to be disposed. Work on a message
        // that does not stop when it is asked to is left behind: the connection has to end all the
        // same, because until it does the device reads as online (decision 106).
        await SwallowAsync(receiving.WaitAsync(options.CloseTimeout, clock, CancellationToken.None)).ConfigureAwait(false);
        await SwallowAsync(probing).ConfigureAwait(false);
    }

    /// <summary>Asks the connection to shut down without waiting for it.</summary>
    /// <remarks>
    /// Harmless on a connection that has already gone. Everybody who calls this was handed the
    /// connection by the registry a moment earlier, and in that moment it can have ended by itself.
    /// </remarks>
    public void RequestClose()
    {
        try
        {
            _closing.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Closed already, which is what was asked for.
        }
    }

    /// <summary>Closes the socket politely if it is still open, then releases everything.</summary>
    public async ValueTask DisposeAsync()
    {
        await WireSocket.CloseAsync(socket, "closing", options.CloseTimeout, clock).ConfigureAwait(false);

        _closing.Dispose();
        _sendLock.Dispose();
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        // On a thread of its own. The first message may be here already, and a write to a disk that
        // hangs holds the thread, which would otherwise be the one that starts the liveness loop.
        await Task.Yield();

        while (!cancellationToken.IsCancellationRequested)
        {
            var envelope = await WireSocket
                .ReceiveAsync(socket, options.MaxFrameBytes, cancellationToken)
                .ConfigureAwait(false);

            if (envelope is null)
            {
                return;
            }

            // Any inbound traffic proves the socket is alive, not just a pong. A device that
            // is busy streaming telemetry has already answered the question a ping asks.
            Interlocked.Exchange(ref _lastInbound, clock.GetTimestamp());
            await DispatchAsync(envelope, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task DispatchAsync(WireEnvelope envelope, CancellationToken cancellationToken)
    {
        if (string.Equals(envelope.Kind, ControlWire.KindPong, StringComparison.Ordinal))
        {
            // The timestamp is already refreshed by the caller; which ping it answers is all the
            // news a pong carries.
            Interlocked.Exchange(ref _answeredPing, ControlWire.SequenceOf(envelope));
            return;
        }

        // Unknown kinds reach the handler too and are ignored there rather than closing the
        // socket: the envelope is frozen so that a newer peer stays legible, and hanging up on
        // an unrecognised Kind would throw that away.
        logger.InboundMessage(DeviceId, envelope.Kind, envelope.Channel);

        if (OnInbound is { } handler)
        {
            // Nothing is read from the socket until the handler is done, so an answer that arrives
            // meanwhile lies waiting. That wait is this server's, and the liveness loop leaves it out.
            Volatile.Write(ref _handling, ++_messages);
            try
            {
                await handler(DeviceId, envelope, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Exchange(ref _lastInbound, clock.GetTimestamp());
                Volatile.Write(ref _handling, 0);
            }
        }
    }

    /// <summary>Asks the device whether it is there, and gives up on one that stops answering.</summary>
    /// <remarks>
    /// <para>
    /// <b>The silence is counted, one interval at a time, and never read off as "now minus the last
    /// message".</b> That subtraction also charges the device for time in which this server was not
    /// asking: a host that slept, a container that was paused, a processor too busy to run the tick.
    /// The first tick afterwards then found a minute of silence behind it and called away a healthy
    /// frame that had not been asked anything, and on a host that had slept it called away the whole
    /// fleet at once. A late tick counts as one interval and no more, so what adds up to the deadline
    /// is only ever time in which a question was out and could have been answered.
    /// </para>
    /// <para>
    /// The timestamp rather than the time of day, for the same reason. Setting the clock of the host
    /// forward would otherwise read as silence on every socket, and setting it back would keep a
    /// frame whose plug was pulled online for as long as the clock had been wrong.
    /// </para>
    /// </remarks>
    private async Task LivenessLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(options.PingInterval, clock);

        var silence = TimeSpan.Zero;
        var busy = TimeSpan.Zero;
        var busyWith = 0L;
        var countedTo = clock.GetTimestamp();
        var lastHeard = Interlocked.Read(ref _lastInbound);

        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            var handling = Volatile.Read(ref _handling);
            var heard = Interlocked.Read(ref _lastInbound);
            var now = clock.GetTimestamp();

            if (handling != 0)
            {
                // Counted like the silence, and for the same reason: a server that slept was not busy.
                busy = handling == busyWith ? busy + Counted(countedTo, now) : TimeSpan.Zero;
                silence = TimeSpan.Zero;
                countedTo = now;

                if (busy >= options.MessageDeadline)
                {
                    logger.MessageDeadlineMissed(DeviceId, busy);
                    socket.Abort();
                    return;
                }
            }
            else if (heard != lastHeard)
            {
                silence = TimeSpan.Zero;
                countedTo = heard;
            }

            silence += Counted(countedTo, now);
            countedTo = now;
            lastHeard = heard;
            busyWith = handling;

            if (silence >= options.PongDeadline)
            {
                // This is the half-open TCP case §3.5 is about. The socket still accepts
                // writes and will do so forever, so nothing except a missed answer can tell
                // us the frame is gone. Abort rather than close: there is no peer to complete
                // a closing handshake with.
                logger.PongDeadlineMissed(DeviceId, silence);
                socket.Abort();
                return;
            }

            var ping = new AgentPing
            {
                Sequence = Interlocked.Increment(ref _pingSequence),
                SentUtc = clock.GetUtcNow(),
            };

            await SendAsync(
                    ControlWire.KindPing,
                    ping,
                    ProtocolJson.Default.AgentPing,
                    ProtocolConstants.ChannelControl,
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>The time between two moments, as at most one interval between pings.</summary>
    private TimeSpan Counted(long from, long to)
    {
        var passed = clock.GetElapsedTime(from, to);
        return passed < options.PingInterval ? passed : options.PingInterval;
    }

    private static async Task SwallowAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected: the sibling loop ended the connection and cancelled this one.
        }
        catch (WebSocketException)
        {
            // Expected: the peer vanished mid-read or mid-write.
        }
        catch (TimeoutException)
        {
            // Left behind on purpose.
        }
    }
}
