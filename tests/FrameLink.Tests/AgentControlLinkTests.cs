using FrameLink.Agent.Hosting;
using FrameLink.Agent.Identity;
using FrameLink.Agent.Link;
using FrameLink.Agent.State;
using FrameLink.Protocol;

namespace FrameLink.Tests;

/// <summary>
/// The control link's behaviour — the frozen handshake of version2.md §4.2 and the reconnect
/// discipline of §4.1.
/// </summary>
public sealed class AgentControlLinkTests
{
    private static readonly Uri Public = new("https://framelink.example.org/");
    private static readonly Uri Lan = new("http://192.168.1.9:8080/");

    [Fact]
    public async Task The_handshake_runs_on_every_connect_not_only_the_first()
    {
        // §4.2, verbatim: "Every socket opens with a version handshake — on every connect, not
        // just the first." It is how a frame finds out that the answer changed underneath it: an
        // operator pressed Adopt, or Block, or reverted the container tag.
        var server = new RecordingServer(AgentServerScript.Pending());

        await RunAsync(server, attempts: 4);

        Assert.Equal(4, server.Connections.Count);
        Assert.All(server.Connections, connection => Assert.NotNull(connection.Hello));
    }

    [Fact]
    public async Task The_hello_carries_the_identity_the_fleet_manager_needs_to_show_a_row()
    {
        var server = new RecordingServer(AgentServerScript.Pending());

        var (_, identity) = await RunAsync(server, attempts: 1, serial: "10000000abcd1234");

        var hello = server.Connections[0].Hello!;
        Assert.Equal(ProtocolConstants.Version, hello.ProtocolVersion);
        Assert.Equal(identity, hello.DeviceId);
        Assert.Equal("10000000abcd1234", hello.HardwareSerial);
        Assert.NotEmpty(hello.PublicKey);
        Assert.NotEmpty(hello.Nonce);
    }

    [Fact]
    public async Task Every_connection_signs_a_fresh_challenge()
    {
        // The proof binds to both nonces, so a captured one is worthless on the next connection.
        var server = new RecordingServer(AgentServerScript.Pending());

        await RunAsync(server, attempts: 3);

        var nonces = server.Connections.Select(c => c.Hello!.Nonce).ToList();
        var proofs = server.Connections.Select(c => c.Proof!.Signature).ToList();

        Assert.Equal(3, nonces.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(3, proofs.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task The_proof_verifies_against_the_device_id_the_agent_claimed()
    {
        var server = new RecordingServer(AgentServerScript.Pending());

        var (_, identity) = await RunAsync(server, attempts: 1);

        var connection = server.Connections[0];
        Assert.True(DeviceIdentity.VerifyProof(
            connection.Hello!.PublicKey,
            identity,
            connection.Hello.Nonce,
            connection.ServerNonce!,
            connection.Proof!.Signature));
    }

    [Fact]
    public async Task A_pending_verdict_puts_the_frame_on_the_adoption_rung()
    {
        var server = new RecordingServer(AgentServerScript.Pending());

        var (hub, _) = await RunAsync(server, attempts: 1);

        Assert.Equal(HandshakeStatus.Pending, hub.Current.LastAuthoritative!.Cause);
        Assert.False(hub.Current.ProductRuns);
    }

    [Fact]
    public async Task Adoption_pushed_over_the_live_connection_flips_the_frame_without_reconnecting()
    {
        // §3.5 makes connection presence *be* online status, so a pending frame holds the socket
        // open — which is also what lets the operator's Adopt land on the screen in the same
        // second rather than at the next backoff tick.
        var server = new RecordingServer(AgentServerScript.Pending(), AgentServerScript.Ok("Hallway"));

        var (hub, _) = await RunAsync(server, attempts: 1);

        Assert.Equal(HandshakeStatus.Ok, hub.Current.LastAuthoritative!.Cause);
        Assert.True(hub.Current.ProductRuns);
        Assert.Single(server.Connections);
    }

    [Fact]
    public async Task A_verdict_hands_the_served_version_to_whoever_asked_to_be_told()
    {
        var seen = new List<HandshakeResult>();
        var server = new RecordingServer(AgentServerScript.Ok(servedVersion: "0.4.0"));

        await RunAsync(server, attempts: 1, onVerdict: (verdict, _) =>
        {
            seen.Add(verdict);
            return Task.CompletedTask;
        });

        Assert.Equal("0.4.0", Assert.Single(seen).ServedAgentVersion);
    }

    [Fact]
    public async Task What_goes_wrong_with_a_verdict_does_not_end_the_connection_loop()
    {
        // A verdict makes the agent write to its card and send what it kept there, and a full card
        // refuses. That exception used to leave the loop, and a frame without this loop restarts.
        var server = new RecordingServer(AgentServerScript.Ok());

        await RunAsync(server, attempts: 2, onVerdict: (_, _) => throw new IOException("No space left on device"));

        Assert.Equal(2, server.Connections.Count);
    }

    [Fact]
    public async Task A_frame_that_was_green_keeps_showing_photos_when_the_server_goes_quiet()
    {
        // §2.6: rejection is an answer, silence is not. This is that rule reached through the real
        // loop rather than through the ladder in isolation.
        var server = new RecordingServer(AgentServerScript.Ok());

        var (hub, _) = await RunAsync(server, attempts: 1);
        Assert.True(hub.Current.ProductRuns);

        server.Refuse = true;
        var afterOutage = await ContinueAsync(server, hub, attempts: 3);

        Assert.Equal(DeviceState.NoContact, afterOutage.Current.Condition.State);
        Assert.True(afterOutage.Current.ProductRuns);
    }

    [Fact]
    public async Task A_throttled_frame_keeps_its_photos_and_the_answer_it_was_last_given()
    {
        // §3.3's per-device budget, from the frame's side. Being asked to knock less often is not
        // being told anything about adoption, so a green frame stays green — and stays green
        // through the outage after it, which is the failure this would otherwise cause: a throttle
        // recorded as the last authoritative answer makes §2.6's "was it fully green" compute
        // false, and the photos go off because a server asked for a pause.
        var green = new RecordingServer(AgentServerScript.Ok());
        var (hub, _) = await RunAsync(green, attempts: 1);
        Assert.True(hub.Current.ProductRuns);

        var throttling = new RecordingServer(AgentServerScript.RateLimited());
        var afterThrottle = await ContinueAsync(throttling, hub, attempts: 3);

        Assert.Equal(HandshakeStatus.Ok, afterThrottle.Current.LastAuthoritative!.Cause);
        Assert.Equal(DeviceState.NoContact, afterThrottle.Current.Condition.State);
        Assert.True(afterThrottle.Current.ProductRuns);
    }

    [Fact]
    public async Task A_throttle_is_repeated_to_the_reader_in_the_servers_own_words()
    {
        // Legible rather than silent: the frame did get an answer, and the sentence the server
        // chose is the one on the screen. What it is not is a rung of the ladder — §1.2.3 wants
        // every abnormal state named, and "the server is busy" is not a state this frame is in.
        var throttling = new RecordingServer(AgentServerScript.RateLimited());

        var (hub, _) = await RunAsync(throttling, attempts: 2);

        Assert.Contains(
            "reconnected too often",
            hub.Current.Condition.ServerMessage ?? string.Empty,
            StringComparison.Ordinal);
        Assert.Equal(DeviceStateLadder.SilenceCause, hub.Current.Condition.Cause);
        Assert.Null(hub.Current.LastAuthoritative);
    }

    [Fact]
    public async Task A_throttle_pushed_down_a_live_session_is_ignored_rather_than_believed()
    {
        // The other door a result can come through. Nothing sends one here today, but a build that
        // believed it would let a message about knocking replace a message about adoption, and the
        // frame would go dark mid-session with the socket still open.
        var server = new RecordingServer(AgentServerScript.Ok("Hallway"), AgentServerScript.RateLimited());

        var (hub, _) = await RunAsync(server, attempts: 1);

        Assert.Equal(HandshakeStatus.Ok, hub.Current.LastAuthoritative!.Cause);
        Assert.True(hub.Current.ProductRuns);
    }

    [Fact]
    public async Task A_frame_that_was_never_adopted_shows_nothing_when_the_server_goes_quiet()
    {
        var server = new RecordingServer(AgentServerScript.Pending());

        var (hub, _) = await RunAsync(server, attempts: 1);
        server.Refuse = true;
        var afterOutage = await ContinueAsync(server, hub, attempts: 3);

        Assert.Equal(DeviceState.NoContact, afterOutage.Current.Condition.State);
        Assert.False(afterOutage.Current.ProductRuns);
    }

    [Fact]
    public async Task The_endpoints_are_tried_in_order_with_the_public_url_leading()
    {
        // §4.3: the list is ordered by preference, so a failure rotates to the LAN address and the
        // public URL leads again on the attempt after.
        var server = new RecordingServer(AgentServerScript.Pending()) { Refuse = true };
        var hub = new AgentStatusHub(AgentStatusFactory.Starting());
        using var key = DeviceKey.From(DeviceIdentity.CreateKeyPair());
        var clock = new ManualClock();
        using var stop = new CancellationTokenSource();

        var link = new ControlLink(server, hub, key, clock, NullLog.Instance, () => [Public, Lan], Fast());
        clock.OnDelay = _ =>
        {
            if (link.CompletedAttempts >= 4)
            {
                stop.Cancel();
            }
        };

        await link.RunAsync(stop.Token);

        Assert.Equal([Public, Lan, Public, Lan], server.Attempted);
    }

    [Fact]
    public async Task A_frame_with_no_address_yet_waits_and_says_so_rather_than_spinning()
    {
        var server = new RecordingServer(AgentServerScript.Pending());
        var hub = new AgentStatusHub(AgentStatusFactory.Starting());
        using var key = DeviceKey.From(DeviceIdentity.CreateKeyPair());
        var clock = new ManualClock();
        using var stop = new CancellationTokenSource();

        var link = new ControlLink(server, hub, key, clock, NullLog.Instance, () => [], Fast());
        clock.OnDelay = _ =>
        {
            if (clock.Delays.Count >= 3)
            {
                stop.Cancel();
            }
        };

        await link.RunAsync(stop.Token);

        Assert.Empty(server.Attempted);
        Assert.Contains("No Fleet Manager address", hub.Current.Condition.ServerMessage!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_captive_portal_is_reported_as_the_wrong_endpoint_rather_than_a_crash()
    {
        var factory = new TrackingTransportFactory { Behaviour = ServerBehaviour.SendGarbage };
        var hub = new AgentStatusHub(AgentStatusFactory.Starting());
        using var key = DeviceKey.From(DeviceIdentity.CreateKeyPair());
        var clock = new ManualClock();
        using var stop = new CancellationTokenSource();

        var link = new ControlLink(factory, hub, key, clock, NullLog.Instance, () => [Public], Fast());
        clock.OnDelay = _ =>
        {
            if (link.CompletedAttempts >= 2)
            {
                stop.Cancel();
            }
        };

        await link.RunAsync(stop.Token);

        Assert.Equal(DeviceState.NoContact, hub.Current.Condition.State);
        Assert.False(hub.Current.Connected);
    }

    private static Backoff Fast() => new(TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(2));

    [Fact]
    public async Task A_retry_pushed_down_a_live_socket_reaches_the_reconciler()
    {
        // §2.5 rung 3's whole delivery path in one assertion. It matters that this is a *message*
        // rather than anything the frame can do to itself: the attempt ledger is durable across
        // the reboot §2.4 takes and the update §2.8 brings, so nothing an operator can reach from
        // the frame's own side clears it.
        var server = new RecordingServer(AgentServerScript.Ok());
        var received = new List<RetryRequest>();

        server.PushAfterHandshake.Enqueue(WireMessage.Encode(
            ControlWire.KindRetry,
            new RetryRequest
            {
                DeviceId = "AAAA-AAAA-AAAA-AAAA",
                Resource = "boot.autologin.getty-tty1",
                RequestedUtc = DateTimeOffset.UnixEpoch,
            },
            ProtocolJson.Default.RetryRequest,
            ProtocolConstants.ChannelControl));

        await RunAsync(server, attempts: 1, onRetry: received.Add);

        var retry = Assert.Single(received);
        Assert.Equal("boot.autologin.getty-tty1", retry.Resource);
    }

    [Fact]
    public async Task A_retry_the_payload_of_which_cannot_be_read_does_not_take_the_socket_with_it()
    {
        // The same forward-compatibility the package inventory bought going the other way: a newer
        // server that reshapes this payload must cost an ignored message, not a reconnect storm on
        // every frame in the fleet.
        var server = new RecordingServer(AgentServerScript.Ok());
        var received = new List<RetryRequest>();

        server.PushAfterHandshake.Enqueue(WireMessage.EncodeRaw(
            ControlWire.KindRetry,
            System.Text.Json.JsonElement.Parse("\"not an object\""),
            ProtocolConstants.ChannelControl));

        var (hub, _) = await RunAsync(server, attempts: 1, onRetry: received.Add);

        Assert.Empty(received);
        Assert.Single(server.Connections);
        Assert.NotNull(hub);
    }

    [Fact]
    public async Task A_shutdown_pushed_down_a_live_socket_reaches_the_power_switch_and_not_the_retry()
    {
        // Decision 94, and the whole reason it is a kind of its own. A shutdown that arrived on the
        // retry's path would clear budgets and reconcile a frame whose operator had asked for it to
        // be off, so the dispatch is asserted from both sides: the shutdown hook is called, and the
        // retry hook is not.
        var server = new RecordingServer(AgentServerScript.Ok());
        var shutdowns = new List<ShutdownRequest>();
        var retries = new List<RetryRequest>();

        server.PushAfterHandshake.Enqueue(WireMessage.Encode(
            ControlWire.KindShutdown,
            new ShutdownRequest
            {
                DeviceId = "AAAA-AAAA-AAAA-AAAA",
                RequestedUtc = DateTimeOffset.UnixEpoch,
            },
            ProtocolJson.Default.ShutdownRequest,
            ProtocolConstants.ChannelControl));

        await RunAsync(server, attempts: 1, onRetry: retries.Add, onShutdown: shutdowns.Add);

        var shutdown = Assert.Single(shutdowns);
        Assert.Equal("AAAA-AAAA-AAAA-AAAA", shutdown.DeviceId);
        Assert.Equal(DateTimeOffset.UnixEpoch, shutdown.RequestedUtc);
        Assert.Empty(retries);
    }

    [Fact]
    public async Task A_shutdown_nothing_is_listening_for_is_skipped_rather_than_guessed_at()
    {
        // The degradation this kind was chosen for, asserted rather than assumed: a build with no
        // shutdown hook wired does nothing at all and keeps its socket. An agent that instead fell
        // through to the retry would be the failure the kind exists to prevent, and one that dropped
        // the connection would be a reconnect storm across a fleet on the day the server learns a
        // new verb.
        var server = new RecordingServer(AgentServerScript.Ok());
        var retries = new List<RetryRequest>();

        server.PushAfterHandshake.Enqueue(WireMessage.Encode(
            ControlWire.KindShutdown,
            new ShutdownRequest { DeviceId = "AAAA-AAAA-AAAA-AAAA", RequestedUtc = DateTimeOffset.UnixEpoch },
            ProtocolJson.Default.ShutdownRequest,
            ProtocolConstants.ChannelControl));

        var (hub, _) = await RunAsync(server, attempts: 1, onRetry: retries.Add);

        Assert.Empty(retries);
        Assert.Single(server.Connections);
        Assert.NotNull(hub);
    }

    [Fact]
    public async Task A_shutdown_the_payload_of_which_cannot_be_read_does_not_take_the_socket_with_it()
    {
        var server = new RecordingServer(AgentServerScript.Ok());
        var shutdowns = new List<ShutdownRequest>();

        server.PushAfterHandshake.Enqueue(WireMessage.EncodeRaw(
            ControlWire.KindShutdown,
            System.Text.Json.JsonElement.Parse("\"not an object\""),
            ProtocolConstants.ChannelControl));

        var (hub, _) = await RunAsync(server, attempts: 1, onShutdown: shutdowns.Add);

        Assert.Empty(shutdowns);
        Assert.Single(server.Connections);
        Assert.NotNull(hub);
    }

    [Fact]
    public void The_hello_carries_what_the_loop_is_now_and_not_what_it_was_at_startup()
    {
        // The defect, at the layer that composes the sentence. `AgentStatusText` used to be a
        // string set once when the process started; a frame that had converged, or given up, went
        // on claiming `Progressing` on every connect for as long as the process lived.
        var hub = new AgentStatusHub(AgentStatusFactory.Starting());
        using var uplink = new AgentUplink();
        using var reporter = new AgentStatusReporter(hub, uplink, NullLog.Instance, "AAAA-BBBB-CCCC-DDDD", "linux-arm64");

        Assert.Equal("linux-arm64", reporter.Hello());

        Reconcile(hub, LoopStateNames.Reconciling);
        Assert.Equal("Progressing(linux-arm64)", reporter.Hello());

        Reconcile(hub, LoopStateNames.Converged);
        Assert.Equal("InSync(linux-arm64)", reporter.Hello());

        Reconcile(hub, LoopStateNames.Escalated);
        Assert.Equal("Escalated(linux-arm64)", reporter.Hello());
    }

    [Fact]
    public async Task A_self_report_that_has_not_changed_is_not_sent_again()
    {
        // A pass on a converged frame publishes to the hub every few minutes and says the same
        // thing every time (§2.2 — a pass is a sweep of observations). Re-sending on each of those
        // would put a message on the wire per frame per pass to say nothing at all.
        var hub = new AgentStatusHub(AgentStatusFactory.Starting());
        using var uplink = new AgentUplink();
        using var looked = new SemaphoreSlim(0);
        using var reporter = Watched(hub, uplink, looked);
        await using var transport = new RecordingUplink();
        using var attached = uplink.Attach(transport);

        using var stop = new CancellationTokenSource();
        var running = reporter.RunAsync(stop.Token);

        // A pass that observes the same thing twice, a change, and then a different loop state that
        // is the same §2.3 term: backing off is progressing, and the operator's row does not move.
        await PassAsync(hub, looked, LoopStateNames.Converged);
        await PassAsync(hub, looked, LoopStateNames.Converged);
        await PassAsync(hub, looked, LoopStateNames.Reconciling);
        await PassAsync(hub, looked, LoopStateNames.BackingOff);

        // Once more, because the reporter deals with one pass at a time: having looked at this one,
        // it is done with all of the above.
        await PassAsync(hub, looked, LoopStateNames.BackingOff);

        await stop.CancelAsync();
        await running;

        Assert.Equal(2, transport.Sent.Count);
        Assert.Equal(2, reporter.Sent);
        Assert.Equal("InSync(linux-arm64)", StatusOf(transport.Sent[0]));
        Assert.Equal("Progressing(linux-arm64)", StatusOf(transport.Sent[1]));
    }

    [Fact]
    public async Task A_frame_with_no_session_buffers_nothing_and_lets_the_next_hello_say_it()
    {
        // Deliberately unlike every other thing the agent sends (§4.1). A self-report is the
        // current picture, and §4.2 puts a handshake on every connect — so a buffered one could
        // only ever arrive stale, behind the hello that already said the same thing or better.
        var hub = new AgentStatusHub(AgentStatusFactory.Starting());
        using var uplink = new AgentUplink();
        using var looked = new SemaphoreSlim(0);
        using var reporter = Watched(hub, uplink, looked);

        using var stop = new CancellationTokenSource();
        var running = reporter.RunAsync(stop.Token);

        // Twice for the same reason as above: at the second look it is done with the first.
        await PassAsync(hub, looked, LoopStateNames.Escalated);
        await PassAsync(hub, looked, LoopStateNames.Escalated);

        await stop.CancelAsync();
        await running;

        Assert.Equal(0, reporter.Sent);
        Assert.Equal("Escalated(linux-arm64)", reporter.Hello());
    }

    [Fact]
    public async Task The_route_to_the_server_is_open_by_the_time_the_frame_says_it_is_connected()
    {
        // The order of two lines, and a frame that converged while it was connecting depended on it.
        // Saying "connected" is what wakes the reporter, and on a frame that has settled it is the
        // last thing that does. A reporter that looked before the route was open found no session,
        // dropped the change, and the fleet list went on calling a converged frame half-way until its
        // loop had something new to say.
        var hub = new AgentStatusHub(AgentStatusFactory.Starting());
        using var identity = DeviceKey.From(DeviceIdentity.CreateKeyPair());
        using var uplink = new AgentUplink();
        using var stop = new CancellationTokenSource();
        using var held = new ManualResetEventSlim(false);

        // The hub is held from the moment the answer is on its way to the frame, so the frame cannot
        // say anything, and it is let go when the route is open. A frame that wants to say
        // "connected" first is therefore still waiting to say it when the limit runs out.
        var saidBefore = true;
        var opened = false;
        var holding = Task.CompletedTask;
        var server = new RecordingServer(AgentServerScript.Ok())
        {
            OnVerdict = () =>
            {
                holding = Task.Run(() => hub.Publish(status =>
                {
                    held.Set();
                    saidBefore = status.Connected;
                    opened = SpinWait.SpinUntil(() => uplink.IsConnected, Patience.Limit);
                    return status;
                }));

                Assert.True(held.Wait(Patience.Limit), "the hub was never held");
            },
        };

        var clock = new ManualClock { OnDelay = _ => stop.Cancel() };
        var link = new ControlLink(server, hub, identity, clock, NullLog.Instance, () => [Public], Fast())
        {
            Uplink = uplink,
        };

        await link.RunAsync(stop.Token);
        await holding;

        Assert.False(saidBefore, "the frame said it was connected before it had its answer");
        Assert.True(opened, "the frame wanted to say it was connected before its route was open");
    }

    /// <summary>A reporter that says when it has looked at what the frame would now report.</summary>
    /// <remarks>
    /// The refusal is the last thing it reads for that (<see cref="AgentStatusReporter.Current"/>), so
    /// it doubles as the signal, and "it sent nothing" can be asserted about a look that was really
    /// taken instead of about 50 milliseconds in which it may not have run.
    /// </remarks>
    private static AgentStatusReporter Watched(AgentStatusHub hub, AgentUplink uplink, SemaphoreSlim looked) =>
        new(hub, uplink, NullLog.Instance, "AAAA-BBBB-CCCC-DDDD", "linux-arm64", refusal: () =>
        {
            looked.Release();
            return null;
        });

    /// <summary>One pass of the loop, and the reporter's look at it.</summary>
    private static async Task PassAsync(AgentStatusHub hub, SemaphoreSlim looked, string loopState)
    {
        Reconcile(hub, loopState);
        Assert.True(
            await looked.WaitAsync(Patience.Limit, TestContext.Current.CancellationToken),
            "the reporter never looked at the pass");
    }

    private static void Reconcile(AgentStatusHub hub, string loopState) =>
        hub.Publish(status => status with
        {
            Reconcile = status.Reconcile with { LoopState = loopState },
        });

    private static string? StatusOf(ReadOnlyMemory<byte> frame) =>
        WireMessage.Decode(frame.Span)?.PayloadAs(ProtocolJson.Default.AgentStatusUpdate)?.Status;

    private static async Task<(AgentStatusHub Hub, string DeviceId)> RunAsync(
        RecordingServer server,
        int attempts,
        string? serial = null,
        Func<HandshakeResult, CancellationToken, Task>? onVerdict = null,
        Action<RetryRequest>? onRetry = null,
        Action<ShutdownRequest>? onShutdown = null)
    {
        var hub = new AgentStatusHub(AgentStatusFactory.Starting());
        using var key = DeviceKey.From(DeviceIdentity.CreateKeyPair());
        using var stop = new CancellationTokenSource();
        var clock = new ManualClock();

        var link = new ControlLink(server, hub, key, clock, NullLog.Instance, () => [Public], Fast(), onVerdict)
        {
            HardwareSerial = serial,
            OnRetry = onRetry,
            OnShutdown = onShutdown,
        };

        clock.OnDelay = _ =>
        {
            if (link.CompletedAttempts >= attempts)
            {
                stop.Cancel();
            }
        };

        await link.RunAsync(stop.Token);
        return (hub, key.DeviceId);
    }

    private static async Task<AgentStatusHub> ContinueAsync(RecordingServer server, AgentStatusHub hub, int attempts)
    {
        using var key = DeviceKey.From(DeviceIdentity.CreateKeyPair());
        using var stop = new CancellationTokenSource();
        var clock = new ManualClock();

        var link = new ControlLink(server, hub, key, clock, NullLog.Instance, () => [Public], Fast());
        clock.OnDelay = _ =>
        {
            if (link.CompletedAttempts >= attempts)
            {
                stop.Cancel();
            }
        };

        await link.RunAsync(stop.Token);
        return hub;
    }
}

/// <summary>
/// A Fleet Manager that answers the frozen handshake and remembers what it was told.
/// </summary>
/// <remarks>
/// Keeps strong references to every connection on purpose — the opposite of
/// <see cref="TrackingTransportFactory"/>, which keeps only weak ones. Here the point is to
/// inspect what the agent said; there the point is to prove nothing is holding on.
/// </remarks>
internal sealed class RecordingServer : IControlTransportFactory
{
    private readonly Queue<HandshakeResult> _verdicts;
    private readonly HandshakeResult _last;

    public RecordingServer(params HandshakeResult[] verdicts)
    {
        _verdicts = new Queue<HandshakeResult>(verdicts);
        _last = verdicts[^1];
    }

    public bool Refuse { get; set; }

    /// <summary>Frames to push down the live socket once the handshake is done.</summary>
    /// <remarks>
    /// The operator acting on a frame that is already connected — pressing retry, changing a
    /// setting. Scripted here rather than through <see cref="_verdicts"/> because those are
    /// handshake results and these are ordinary control traffic; conflating them would make a
    /// test of the dispatch a test of the handshake.
    /// </remarks>
    public Queue<byte[]> PushAfterHandshake { get; } = new();

    /// <summary>Called when a handshake is about to be answered, before the frame has the answer.</summary>
    public Action? OnVerdict { get; init; }

    public List<RecordedConnection> Connections { get; } = [];

    public List<Uri> Attempted { get; } = [];

    public ValueTask<IControlTransport> ConnectAsync(Uri endpoint, CancellationToken cancellationToken)
    {
        Attempted.Add(endpoint);

        if (Refuse)
        {
            throw new IOException("Connection refused.");
        }

        var connection = new RecordedConnection(this);
        Connections.Add(connection);
        return ValueTask.FromResult<IControlTransport>(connection);
    }

    public HandshakeResult NextVerdict() => _verdicts.Count > 0 ? _verdicts.Dequeue() : _last;

    public bool HasMoreVerdicts => _verdicts.Count > 0;
}

/// <summary>One scripted server-side connection.</summary>
internal sealed class RecordedConnection : IControlTransport
{
    private readonly RecordingServer _server;
    private readonly Queue<byte[]> _outbound = new();
    private bool _greeted;

    public RecordedConnection(RecordingServer server) => _server = server;

    public HandshakeHello? Hello { get; private set; }

    public HandshakeProof? Proof { get; private set; }

    public string? ServerNonce { get; private set; }

    public bool IsDisposed { get; private set; }

    public ValueTask SendAsync(ReadOnlyMemory<byte> utf8, CancellationToken cancellationToken)
    {
        var envelope = WireMessage.Decode(utf8.Span)
            ?? throw new InvalidOperationException("The agent sent something that is not FrameLink traffic.");

        if (string.Equals(envelope.Kind, WireMessage.KindHello, StringComparison.Ordinal))
        {
            Hello = envelope.PayloadAs(ProtocolJson.Default.HandshakeHello);
            ServerNonce = DeviceIdentity.NewNonce();
            _outbound.Enqueue(WireMessage.Encode(
                WireMessage.KindChallenge,
                new HandshakeChallenge { Nonce = ServerNonce },
                ProtocolJson.Default.HandshakeChallenge));
        }
        else if (string.Equals(envelope.Kind, WireMessage.KindProof, StringComparison.Ordinal))
        {
            Proof = envelope.PayloadAs(ProtocolJson.Default.HandshakeProof);
            _server.OnVerdict?.Invoke();
            _outbound.Enqueue(WireMessage.Encode(
                WireMessage.KindResult,
                _server.NextVerdict(),
                ProtocolJson.Default.HandshakeResult));
            _greeted = true;
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<ReadOnlyMemory<byte>?> ReceiveAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_outbound.Count > 0)
        {
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(_outbound.Dequeue());
        }

        if (_greeted && _server.PushAfterHandshake.Count > 0)
        {
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(_server.PushAfterHandshake.Dequeue());
        }

        // Once the handshake is done, push any remaining scripted verdicts down the live socket —
        // this is the operator pressing Adopt while the frame is connected.
        if (_greeted && _server.HasMoreVerdicts)
        {
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(WireMessage.Encode(
                WireMessage.KindResult,
                _server.NextVerdict(),
                ProtocolJson.Default.HandshakeResult));
        }

        return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
    }

    public ValueTask DisposeAsync()
    {
        IsDisposed = true;
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// A live session as far as <see cref="AgentUplink"/> is concerned: it records and never answers.
/// </summary>
/// <remarks>
/// Deliberately not <see cref="RecordedConnection"/>. That one plays a scripted handshake for the
/// reconnect loop; this one exists for the other thing an attempt publishes its transport for —
/// the long-lived senders that write to a session they do not own — and the only question those
/// tests ask is what bytes went up.
/// </remarks>
internal sealed class RecordingUplink : IControlTransport
{
    private readonly List<ReadOnlyMemory<byte>> _sent = [];
    private readonly Lock _gate = new();

    /// <summary>Every frame this transport was handed, in order.</summary>
    public IReadOnlyList<ReadOnlyMemory<byte>> Sent
    {
        get
        {
            lock (_gate)
            {
                return [.. _sent];
            }
        }
    }

    /// <inheritdoc/>
    public ValueTask SendAsync(ReadOnlyMemory<byte> utf8, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _sent.Add(utf8);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask<ReadOnlyMemory<byte>?> ReceiveAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
