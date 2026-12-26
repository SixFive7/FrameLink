using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using FrameLink.Control;
using FrameLink.Control.Agent;
using FrameLink.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace FrameLink.Tests;

/// <summary>
/// Presence and liveness (§3.5), asserted against a running server.
/// </summary>
/// <remarks>
/// <para>
/// "Presence is the socket" is only a true statement if something proves the socket is
/// really there. A pulled plug leaves a half-open TCP connection that accepts writes forever,
/// so without ping/pong the online list would be accurate for polite disconnections and
/// wrong for exactly the failure everybody actually has.
/// </para>
/// <para>
/// The tests of the ping loop run on a <see cref="SteppedClock"/>, at the intervals that ship. They
/// used to run on real time with the intervals shrunk to 80 and 500 milliseconds, and then "the
/// frame answered in time" was also a statement about this machine: on a busy one a healthy frame
/// missed the half second about one run in three. Now an interval passes when the test says so, and
/// it says so once the previous answer has arrived.
/// </para>
/// </remarks>
public sealed class ControlPresenceTests
{
    private const string Password = "a-long-operator-passphrase-for-the-fleet";

    /// <summary>What a Fleet Manager runs with when nobody configures anything.</summary>
    private static readonly ControlOptions Shipped = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>The shipped liveness, for a server on a clock of its own.</summary>
    /// <remarks>
    /// Every other test in this file, and in the Fleet Manager suite, takes the host default, under
    /// which a silent socket is left alone. Naming the values here is what keeps "the server hangs
    /// up on a silent frame" an asserted behaviour rather than an ambient hazard.
    /// </remarks>
    private static ControlOptions Liveness(ControlOptions options) => options with
    {
        PingInterval = Shipped.PingInterval,
        PongDeadline = Shipped.PongDeadline,
    };

    [Fact]
    public async Task An_adopted_device_is_online_while_its_socket_is_open_and_not_after()
    {
        await using var server = await ControlServer.StartAsync(Password);
        using var key = DeviceIdentity.CreateKeyPair();
        var deviceId = await AdoptedDeviceAsync(server, key);

        var agent = await server.ConnectAgentAsync(key);
        Assert.Equal(HandshakeStatus.Ok, agent.Result.Status);
        Assert.True(await server.WaitForDeviceAsync(deviceId, d => d.Online));

        await agent.DisposeAsync();

        // Nothing is polled and no heartbeat row is aged out; the entry goes when the socket
        // does. Which is also why "offline since" is just the last contact timestamp.
        Assert.True(await server.WaitForDeviceAsync(deviceId, d => !d.Online));
    }

    [Fact]
    public async Task A_pending_device_is_never_online()
    {
        await using var server = await ControlServer.StartAsync(Password);
        using var key = DeviceIdentity.CreateKeyPair();

        await using var agent = await server.ConnectAgentAsync(key);
        Assert.Equal(HandshakeStatus.Pending, agent.Result.Status);

        // It holds no socket, so it holds no presence. §3.3: a pending record allocates no
        // resources, on an endpoint that is deliberately open to the internet.
        Assert.True(await agent.WaitForCloseAsync());

        await server.SignInAsync(Password);
        var devices = await server.ListDevicesAsync();
        Assert.False(Assert.Single(devices.Devices).Online);
    }

    [Fact]
    public async Task A_device_that_answers_its_pings_stays_connected()
    {
        var clock = new SteppedClock();
        await using var server = await ControlServer.StartAsync(Password, Liveness, clock: clock);
        using var key = DeviceIdentity.CreateKeyPair();
        var deviceId = await AdoptedDeviceAsync(server, key);

        await using var agent = await server.ConnectAgentAsync(key);
        Assert.Equal(HandshakeStatus.Ok, agent.Result.Status);
        var connection = await OnlineAsync(server, clock, deviceId);

        // Twenty-five pings, which is ten minutes and ten deadlines. A healthy frame must not be
        // disconnected by the very mechanism that exists to notice unhealthy ones, and the frame
        // says nothing in all that time except its answers, so the answers are what it lives on.
        for (var sequence = 1; sequence <= 25; sequence++)
        {
            clock.Advance(Shipped.PingInterval);
            await AnswerPingAsync(server, connection, agent, sequence);
        }

        // On the connection it started with. A frame that had been dropped and had come straight
        // back would read as online here just the same.
        Assert.True(agent.IsOpen);
        Assert.Same(connection, server.ConnectionOf(deviceId));
        Assert.True(await server.WaitForDeviceAsync(deviceId, d => d.Online));
    }

    [Fact]
    public async Task A_quiet_moment_on_the_socket_is_not_a_disconnection()
    {
        // The reproduction TestAgent's one uninterrupted read loop was written from, kept so it
        // cannot come back. Waiting a while for a frame that does not arrive has to be an
        // observation about traffic and nothing else. Implemented as a cancelled socket read it is
        // instead an abort (cancelling a ClientWebSocket receive tears the connection down rather
        // than abandoning the read), so every timed receive in this suite quietly held the power to
        // kill the connection the test around it was about to assert against. It only fired when a
        // frame was late, which is why it presented as a flake rather than as a failure.
        await using var server = await ControlServer.StartAsync(
            Password,
            options => options with { PingInterval = TimeSpan.FromHours(1) });

        using var key = DeviceIdentity.CreateKeyPair();
        var deviceId = await AdoptedDeviceAsync(server, key);

        await using var agent = await server.ConnectAgentAsync(key);
        Assert.Equal(HandshakeStatus.Ok, agent.Result.Status);

        // Drain the connect-time frames, so the wait that follows genuinely finds an empty socket
        // rather than a queued frame. Two of them now: the settings push, and the operator contact
        // of §2.7 item 8 (decision 71).
        Assert.NotNull(await agent.ReceiveAsync());
        Assert.NotNull(await agent.ReceiveAsync());

        Assert.Null(await agent.ReceiveAsync(TimeSpan.FromMilliseconds(50)));
        Assert.True(agent.IsOpen);
        Assert.True(await server.WaitForDeviceAsync(deviceId, d => d.Online));
    }

    [Fact]
    public async Task A_device_that_stops_answering_is_torn_down_and_goes_offline()
    {
        var clock = new SteppedClock();
        await using var server = await ControlServer.StartAsync(Password, Liveness, clock: clock);
        using var key = DeviceIdentity.CreateKeyPair();
        var deviceId = await AdoptedDeviceAsync(server, key);

        await using var agent = await server.ConnectAgentAsync(key);
        Assert.Equal(HandshakeStatus.Ok, agent.Result.Status);
        var connection = await OnlineAsync(server, clock, deviceId);

        clock.Advance(Shipped.PingInterval);
        await AnswerPingAsync(server, connection, agent, 1);

        // From here on the agent never sends anything again: the half-open case a pulled plug
        // produces. The socket stays writable, so only a missed answer can reveal it.
        await GoesSilentAsync(server, clock, connection, agent);
    }

    [Fact]
    public async Task A_server_that_was_asleep_does_not_hang_up_on_the_frames_it_finds_again()
    {
        // The product fault the busy machine brought out. The server used to take the time since the
        // last message for the time the frame had been silent, so whatever kept the server from
        // running was charged to the frame: a laptop lid, a paused container, a virtual machine that
        // was moved, a processor with no time left. The first tick afterwards found the deadline
        // long passed and hung up on every frame in the fleet, none of which had been asked anything.
        var clock = new SteppedClock();
        await using var server = await ControlServer.StartAsync(Password, Liveness, clock: clock);
        using var key = DeviceIdentity.CreateKeyPair();
        var deviceId = await AdoptedDeviceAsync(server, key);

        await using var agent = await server.ConnectAgentAsync(key);
        var connection = await OnlineAsync(server, clock, deviceId);

        clock.Advance(Shipped.PingInterval);
        await AnswerPingAsync(server, connection, agent, 1);

        clock.Sleep(TimeSpan.FromMinutes(10));

        // It is asked first. The timer goes off once for everything it missed and once more right
        // after, and the ordinary rhythm follows.
        for (var sequence = 2; sequence <= 6; sequence++)
        {
            await AnswerPingAsync(server, connection, agent, sequence);
            clock.Advance(Shipped.PingInterval);
        }

        Assert.True(agent.IsOpen);
        Assert.Same(connection, server.ConnectionOf(deviceId));
    }

    [Fact]
    public async Task A_frame_that_died_while_the_server_was_asleep_is_still_found_out()
    {
        // The other half, without which the test above would also pass on a server that had stopped
        // looking. Not having asked is a reason to ask first, not a reason to believe.
        var clock = new SteppedClock();
        await using var server = await ControlServer.StartAsync(Password, Liveness, clock: clock);
        using var key = DeviceIdentity.CreateKeyPair();
        var deviceId = await AdoptedDeviceAsync(server, key);

        await using var agent = await server.ConnectAgentAsync(key);
        var connection = await OnlineAsync(server, clock, deviceId);

        clock.Sleep(TimeSpan.FromMinutes(10));
        Assert.NotNull(await agent.ReceiveKindAsync(ControlWire.KindPing));

        // Three more turns of the timer: the one it still owed, and the two that bring the silence
        // it has counted itself past the deadline.
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.NotNull(await agent.ReceiveKindAsync(ControlWire.KindPing));
        clock.Advance(Shipped.PingInterval);
        Assert.NotNull(await agent.ReceiveKindAsync(ControlWire.KindPing));
        Assert.Same(connection, server.ConnectionOf(deviceId));

        clock.Advance(Shipped.PingInterval);
        Assert.True(await agent.WaitForCloseAsync());
        Assert.True(await server.WaitForDeviceAsync(deviceId, d => !d.Online));
    }

    [Fact]
    public async Task Setting_the_clock_of_the_server_forward_does_not_hang_up_on_a_frame()
    {
        // A host that starts without the right time and gets it from the network a minute later is
        // ordinary, and it used to read as that much silence on every socket at once.
        var clock = new SteppedClock();
        await using var server = await ControlServer.StartAsync(Password, Liveness, clock: clock);
        using var key = DeviceIdentity.CreateKeyPair();
        var deviceId = await AdoptedDeviceAsync(server, key);

        await using var agent = await server.ConnectAgentAsync(key);
        var connection = await OnlineAsync(server, clock, deviceId);

        clock.Advance(Shipped.PingInterval);
        await AnswerPingAsync(server, connection, agent, 1);

        clock.SetWallClock(TimeSpan.FromHours(1));

        for (var sequence = 2; sequence <= 4; sequence++)
        {
            clock.Advance(Shipped.PingInterval);
            await AnswerPingAsync(server, connection, agent, sequence);
        }

        Assert.Same(connection, server.ConnectionOf(deviceId));
    }

    [Fact]
    public async Task Setting_the_clock_of_the_server_back_does_not_keep_a_dead_frame_online()
    {
        // The same mistake the other way round: a frame whose plug had been pulled stayed on the
        // screen as online until the clock had caught up with where it had been.
        var clock = new SteppedClock();
        await using var server = await ControlServer.StartAsync(Password, Liveness, clock: clock);
        using var key = DeviceIdentity.CreateKeyPair();
        var deviceId = await AdoptedDeviceAsync(server, key);

        await using var agent = await server.ConnectAgentAsync(key);
        var connection = await OnlineAsync(server, clock, deviceId);

        clock.Advance(Shipped.PingInterval);
        await AnswerPingAsync(server, connection, agent, 1);

        clock.SetWallClock(TimeSpan.FromHours(-1));

        await GoesSilentAsync(server, clock, connection, agent);
    }

    [Fact]
    public async Task A_frame_is_not_called_silent_while_the_server_is_busy_with_what_it_said()
    {
        // The server reads a frame's messages one at a time and stores each before it reads the
        // next (AgentConnection.OnInbound says why), so while a store is slow the frame's answers
        // lie unread in the socket. That is this server not listening, not the frame not speaking.
        var clock = new SteppedClock();
        using var socket = new ScriptedSocket();
        var storing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var connection = new AgentConnection(
            "AAAA-AAAA-AAAA-AAAA",
            socket,
            Shipped,
            clock,
            NullLogger<AgentConnection>.Instance)
        {
            OnInbound = (_, _, _) =>
            {
                storing.SetResult();
                return stored.Task;
            },
        };

        var running = connection.RunAsync(Token);
        await clock.WaitForTimerAsync(Shipped.PingInterval);

        socket.Deliver(
            ControlWire.KindAgentStatus,
            new AgentStatusUpdate { DeviceId = connection.DeviceId, Status = "InSync(linux-arm64)" },
            ProtocolJson.Default.AgentStatusUpdate);
        await storing.Task.WaitAsync(Patience.Limit, Token);

        // Four minutes over one message, with the frame answering all the while.
        for (var sequence = 1; sequence <= 10; sequence++)
        {
            clock.Advance(Shipped.PingInterval);
            Assert.Equal(sequence, ControlWire.SequenceOf(await socket.NextSentAsync(ControlWire.KindPing)));
            socket.Deliver(
                ControlWire.KindPong,
                new AgentPong { Sequence = sequence },
                ProtocolJson.Default.AgentPong);
        }

        Assert.False(socket.Aborted);
        Assert.Equal(0, connection.AnsweredPing);

        // Done, and the answers are read after all.
        stored.SetResult();
        await socket.EverythingReadAsync();
        clock.Advance(Shipped.PingInterval);
        Assert.Equal(11, ControlWire.SequenceOf(await socket.NextSentAsync(ControlWire.KindPing)));
        Assert.Equal(10, connection.AnsweredPing);

        // And from there the frame counts as any other: two more turns without a word are its last.
        clock.Advance(Shipped.PingInterval);
        Assert.Equal(12, ControlWire.SequenceOf(await socket.NextSentAsync(ControlWire.KindPing)));
        Assert.False(socket.Aborted);

        clock.Advance(Shipped.PingInterval);
        await running.WaitAsync(Patience.Limit, Token);
        Assert.True(socket.Aborted);
    }

    public static TheoryData<string> WaysNeverToEnd => ["stops when asked", "does not stop", "holds the thread"];

    [Theory]
    [MemberData(nameof(WaysNeverToEnd))]
    public async Task A_message_the_server_is_never_done_with_costs_the_connection(string how)
    {
        // A frame is not called silent while the server is busy, so without a limit on being busy it
        // stayed online for ever, on the news of the day the work got stuck (decision 106).
        var clock = new SteppedClock();
        using var socket = new ScriptedSocket();
        using var thread = new ManualResetEventSlim();
        var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var connection = new AgentConnection(
            "AAAA-AAAA-AAAA-AAAA",
            socket,
            Shipped,
            clock,
            NullLogger<AgentConnection>.Instance)
        {
            OnInbound = (_, _, cancel) =>
            {
                begun.SetResult();

                if (how == "holds the thread")
                {
                    thread.Wait(CancellationToken.None);
                }

                return how == "stops when asked" ? never.Task.WaitAsync(cancel) : never.Task;
            },
        };

        // There before the server starts to read, as the first word of a frame often is.
        socket.Deliver(
            ControlWire.KindAgentStatus,
            new AgentStatusUpdate { DeviceId = connection.DeviceId, Status = "InSync(linux-arm64)" },
            ProtocolJson.Default.AgentStatusUpdate);
        var running = Task.Run(() => connection.RunAsync(Token), Token);
        await clock.WaitForTimerAsync(Shipped.PingInterval);
        await begun.Task.WaitAsync(Patience.Limit, Token);

        var turns = 0;
        while (!socket.Aborted && turns < 100)
        {
            clock.Advance(Shipped.PingInterval);
            turns++;
            await Task.WhenAny(socket.NextSentAsync(ControlWire.KindPing), socket.AbortedAsync());
        }

        // Five minutes of it, and the turn before that in which it was noticed.
        Assert.Equal(13, turns);

        if (how != "stops when asked")
        {
            await clock.WaitForTimerAsync(Shipped.CloseTimeout);
            clock.Advance(Shipped.CloseTimeout);
        }

        await running.WaitAsync(Patience.Limit, Token);
        thread.Set();
        never.SetResult();
    }

    [Fact]
    public async Task A_server_that_slept_was_not_busy()
    {
        var clock = new SteppedClock();
        using var socket = new ScriptedSocket();
        var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var connection = new AgentConnection(
            "AAAA-AAAA-AAAA-AAAA",
            socket,
            Shipped,
            clock,
            NullLogger<AgentConnection>.Instance)
        {
            OnInbound = (_, _, _) =>
            {
                begun.SetResult();
                return stored.Task;
            },
        };

        var running = connection.RunAsync(Token);
        await clock.WaitForTimerAsync(Shipped.PingInterval);
        socket.Deliver(
            ControlWire.KindAgentStatus,
            new AgentStatusUpdate { DeviceId = connection.DeviceId, Status = "InSync(linux-arm64)" },
            ProtocolJson.Default.AgentStatusUpdate);
        await begun.Task.WaitAsync(Patience.Limit, Token);
        clock.Advance(Shipped.PingInterval);
        await socket.NextSentAsync(ControlWire.KindPing);

        clock.Sleep(TimeSpan.FromHours(1));
        await socket.NextSentAsync(ControlWire.KindPing);

        Assert.False(socket.Aborted);
        stored.SetResult();
        connection.RequestClose();
        await running.WaitAsync(Patience.Limit, Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_peer_that_never_answers_a_close_does_not_keep_its_connection(bool adopted)
    {
        // Closing waits for the other side, and the address is open to the internet: a stranger who
        // said hello and then nothing used to hold a connection for as long as they liked.
        var clock = new SteppedClock();
        await using var server = await ControlServer.StartAsync(Password, Liveness, clock: clock);
        using var key = DeviceIdentity.CreateKeyPair();
        var deviceId = DeviceIdentity.FingerprintOf(key.ExportSubjectPublicKeyInfo());

        if (adopted)
        {
            await AdoptedDeviceAsync(server, key);
        }

        using var socket = new ScriptedSocket { AnswersAClose = false };
        Answer(socket, key, deviceId);
        var run = server.Services.GetRequiredService<AgentSocketHandler>().HandleAsync(socket, "127.0.0.1", Token);

        if (adopted)
        {
            await clock.WaitForTimerAsync(Shipped.PingInterval);
            server.ConnectionOf(deviceId)!.RequestClose();
        }

        await clock.WaitForTimerAsync(Shipped.CloseTimeout);
        Assert.False(run.IsCompleted);

        // The first may be the wait for the server's own work, which is over at once.
        for (var limit = 0; limit < 3 && !socket.Aborted; limit++)
        {
            clock.Advance(Shipped.CloseTimeout);
            await Task.WhenAny(run, clock.WaitForTimerAsync(Shipped.CloseTimeout));
        }

        await run.WaitAsync(Patience.Limit, Token);
        Assert.True(socket.Aborted);
        Assert.Null(server.ConnectionOf(deviceId));
    }

    [Fact]
    public async Task An_attempt_that_was_held_up_does_not_push_out_the_newer_one()
    {
        // The frame gave the first attempt up and made another, and the first one's answer got
        // through the server last. It used to take the place of the live connection.
        await using var server = await ControlServer.StartAsync(Password);
        using var key = DeviceIdentity.CreateKeyPair();
        var deviceId = await AdoptedDeviceAsync(server, key);

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var old = new ScriptedSocket();
        using var newer = new ScriptedSocket();
        var handler = server.Services.GetRequiredService<AgentSocketHandler>();

        Answer(old, key, deviceId, async () =>
        {
            stalled.TrySetResult();
            await release.Task;
        });
        var oldRun = handler.HandleAsync(old, "127.0.0.1", Token);
        await stalled.Task.WaitAsync(Patience.Limit, Token);

        Answer(newer, key, deviceId);
        var newerRun = handler.HandleAsync(newer, "127.0.0.1", Token);
        await newer.NextSentAsync(ControlWire.KindSettings);
        var held = server.ConnectionOf(deviceId);
        Assert.NotNull(held);

        release.SetResult();
        await oldRun.WaitAsync(Patience.Limit, Token);

        Assert.Same(held, server.ConnectionOf(deviceId));
        Assert.False(newerRun.IsCompleted);
        Assert.Equal(WebSocketState.Open, newer.State);

        // And one that arrives after it still takes its place.
        using var newest = new ScriptedSocket();
        Answer(newest, key, deviceId);
        var newestRun = handler.HandleAsync(newest, "127.0.0.1", Token);
        await newerRun.WaitAsync(Patience.Limit, Token);
        Assert.NotSame(held, server.ConnectionOf(deviceId));

        server.ConnectionOf(deviceId)!.RequestClose();
        await newestRun.WaitAsync(Patience.Limit, Token);
    }

    [Fact]
    public async Task The_server_actually_sends_pings_rather_than_only_expecting_pongs()
    {
        await using var server = await ControlServer.StartAsync(Password);
        using var key = DeviceIdentity.CreateKeyPair();
        await AdoptedDeviceAsync(server, key);

        await using var agent = await server.ConnectAgentAsync(key);

        // The settings frame and the contact come first, then the probe itself.
        var ping = await agent.ReceiveKindAsync(ControlWire.KindPing);

        Assert.NotNull(ping);
        Assert.Equal(ProtocolConstants.ChannelControl, ping.Channel);
        Assert.NotNull(ping.PayloadAs(ProtocolJson.Default.AgentPing));
    }

    [Fact]
    public async Task Changing_a_fleet_default_reaches_a_device_that_is_already_connected()
    {
        await using var server = await ControlServer.StartAsync(Password);
        using var key = DeviceIdentity.CreateKeyPair();
        await AdoptedDeviceAsync(server, key);

        await using var agent = await server.ConnectAgentAsync(key);
        Assert.Equal(HandshakeStatus.Ok, agent.Result.Status);
        var initial = await NextSettingsAsync(agent);
        Assert.DoesNotContain("backlight.evening", initial.Values.Keys);

        var response = await server.Client.PutAsJsonAsync(
            "/api/settings/backlight.evening",
            new SettingValueRequest { Value = "30" },
            ControlJson.Default.SettingValueRequest,
            Token);
        response.EnsureSuccessStatusCode();

        var pushed = await NextSettingsAsync(agent);

        Assert.Equal("30", pushed.Values["backlight.evening"]);
    }

    [Fact]
    public async Task An_override_pushed_to_a_live_device_beats_the_fleet_default()
    {
        await using var server = await ControlServer.StartAsync(Password);
        using var key = DeviceIdentity.CreateKeyPair();
        var deviceId = await AdoptedDeviceAsync(server, key);

        (await server.Client.PutAsJsonAsync(
            "/api/settings/volume",
            new SettingValueRequest { Value = "60" },
            ControlJson.Default.SettingValueRequest,
            Token)).EnsureSuccessStatusCode();

        await using var agent = await server.ConnectAgentAsync(key);
        var initial = await NextSettingsAsync(agent);
        Assert.Equal("60", initial.Values["volume"]);

        (await server.Client.PutAsJsonAsync(
            $"/api/devices/{deviceId}/settings/volume",
            new SettingValueRequest { Value = "25" },
            ControlJson.Default.SettingValueRequest,
            Token)).EnsureSuccessStatusCode();

        var overridden = await NextSettingsAsync(agent);

        Assert.Equal("25", overridden.Values["volume"]);
        Assert.True(overridden.Revision > initial.Revision);
    }

    [Fact]
    public async Task An_override_is_refused_for_a_device_that_is_only_pending()
    {
        await using var server = await ControlServer.StartAsync(Password);
        using var key = DeviceIdentity.CreateKeyPair();
        await using (var agent = await server.ConnectAgentAsync(key))
        {
            Assert.Equal(HandshakeStatus.Pending, agent.Result.Status);
        }

        await server.SignInAsync(Password);
        var deviceId = DeviceIdentity.FingerprintOf(key.ExportSubjectPublicKeyInfo());

        var response = await server.Client.PutAsJsonAsync(
            $"/api/devices/{deviceId}/settings/volume",
            new SettingValueRequest { Value = "25" },
            ControlJson.Default.SettingValueRequest,
            Token);

        var error = await response.ReadAsync(ControlJson.Default.ApiError);
        var view = await (await server.Client.GetAsync($"/api/devices/{deviceId}/settings", Token))
            .ReadAsync(ControlJson.Default.DeviceSettingsResponse);

        // The operator is stopped at the door rather than allowed to stage configuration
        // against a device they have not adopted. §3.3 admits no partial trust.
        Assert.Equal(System.Net.HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("not-adopted", error.Error);
        Assert.Empty(view.Overrides);
        Assert.Empty(view.Effective);
    }

    [Fact]
    public async Task Blocking_a_connected_device_hangs_up_on_it()
    {
        await using var server = await ControlServer.StartAsync(Password);
        using var key = DeviceIdentity.CreateKeyPair();
        var deviceId = await AdoptedDeviceAsync(server, key);

        await using var agent = await server.ConnectAgentAsync(key);
        Assert.Equal(HandshakeStatus.Ok, agent.Result.Status);

        (await server.Client.PostAsync($"/api/devices/{deviceId}/block", null, Token))
            .EnsureSuccessStatusCode();

        // Blocking has to take effect now, not at the next reconnect. Its handshake is then
        // answered `blocked`, which is what stops the product on the frame (§2.6).
        Assert.True(await agent.WaitForCloseAsync());
        Assert.True(await server.WaitForDeviceAsync(deviceId, d => !d.Online));
    }

    [Theory]
    [InlineData("block")]
    [InlineData("forget")]
    public async Task A_press_that_lands_while_a_frame_is_being_let_in_still_puts_it_out(string press)
    {
        // Between "you are adopted" leaving for the frame and its connection being filed, the
        // operator's routes find nothing to hang up on. The frame then stayed connected, collecting
        // its settings, for as long as its socket happened to last. The press is made here at that
        // exact moment: while the server is sending the verdict.
        await using var server = await ControlServer.StartAsync(Password);
        using var key = DeviceIdentity.CreateKeyPair();
        var deviceId = await AdoptedDeviceAsync(server, key);

        using var socket = new ScriptedSocket();
        var nonce = DeviceIdentity.NewNonce();
        socket.WhenSent = async envelope =>
        {
            if (envelope.Kind == WireMessage.KindChallenge)
            {
                var challenge = envelope.PayloadAs(ProtocolJson.Default.HandshakeChallenge)!;
                socket.Deliver(
                    WireMessage.KindProof,
                    new HandshakeProof
                    {
                        Signature = Convert.ToBase64String(key.SignData(
                            DeviceIdentity.ChallengeBytes(nonce, challenge.Nonce, deviceId),
                            HashAlgorithmName.SHA256)),
                    },
                    ProtocolJson.Default.HandshakeProof);
            }

            if (envelope.Kind == WireMessage.KindResult)
            {
                Assert.Equal(HandshakeStatus.Ok, envelope.PayloadAs(ProtocolJson.Default.HandshakeResult)?.Status);

                using var response = press == "block"
                    ? await server.Client.PostAsync($"/api/devices/{deviceId}/block", null, Token)
                    : await server.Client.DeleteAsync($"/api/devices/{deviceId}", Token);
                response.EnsureSuccessStatusCode();
            }
        };

        socket.Deliver(
            WireMessage.KindHello,
            new HandshakeHello
            {
                ProtocolVersion = ProtocolConstants.Version,
                AgentVersion = "0.0.1+test",
                DeviceId = deviceId,
                PublicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),
                Nonce = nonce,
            },
            ProtocolJson.Default.HandshakeHello);

        var handling = server.Services.GetRequiredService<AgentSocketHandler>()
            .HandleAsync(socket, "127.0.0.1", Token);
        var settings = socket.NextSentAsync(ControlWire.KindSettings);

        // Put out at once, and before it was handed anything: its settings carry the token that
        // lets it into a call.
        var first = await Task.WhenAny(handling, settings).WaitAsync(Patience.Limit, Token);
        Assert.Same(handling, first);
        await handling;
        Assert.Null(server.ConnectionOf(deviceId));
    }

    [Fact]
    public async Task Hanging_up_on_a_connection_that_has_already_gone_is_not_an_error()
    {
        // The registry hands a connection out and the socket ends by itself a moment later. This
        // used to throw, and in the one place where a new connection displaces an old one it threw
        // out of the new one's own setup, which left that one filed as online with nobody reading it.
        using var socket = new ScriptedSocket();
        var connection = new AgentConnection(
            "AAAA-AAAA-AAAA-AAAA",
            socket,
            Shipped,
            TimeProvider.System,
            NullLogger<AgentConnection>.Instance);

        await connection.DisposeAsync();

        connection.RequestClose();
    }

    /// <summary>The device's connection, once the server's ping loop is counting on it.</summary>
    private static async Task<AgentConnection> OnlineAsync(ControlServer server, SteppedClock clock, string deviceId)
    {
        var connection = server.ConnectionOf(deviceId);
        Assert.NotNull(connection);
        await clock.WaitForTimerAsync(Shipped.PingInterval);
        return connection;
    }

    /// <summary>Takes the ping that has to be there, answers it, and waits until the server has read that.</summary>
    private static async Task AnswerPingAsync(
        ControlServer server,
        AgentConnection connection,
        TestAgent agent,
        long sequence)
    {
        var ping = await agent.ReceiveKindAsync(ControlWire.KindPing);
        Assert.True(ping is not null, $"the connection was gone before ping {sequence}");
        Assert.Equal(sequence, ControlWire.SequenceOf(ping));

        await agent.PongAsync(sequence);
        Assert.True(
            await server.WaitForAnswerAsync(connection, sequence),
            $"the connection was gone before the answer to ping {sequence} arrived");
    }

    /// <summary>Says nothing any more, and sees the server hang up at the deadline and not before it.</summary>
    /// <remarks>
    /// Sixty seconds of deadline at a ping every twenty-five is two pings that go unanswered and a
    /// third turn of the timer that hangs up.
    /// </remarks>
    private static async Task GoesSilentAsync(
        ControlServer server,
        SteppedClock clock,
        AgentConnection connection,
        TestAgent agent)
    {
        for (var unanswered = 1; unanswered <= 2; unanswered++)
        {
            clock.Advance(Shipped.PingInterval);
            Assert.NotNull(await agent.ReceiveKindAsync(ControlWire.KindPing));
        }

        Assert.True(agent.IsOpen);
        Assert.Same(connection, server.ConnectionOf(connection.DeviceId));

        clock.Advance(Shipped.PingInterval);

        Assert.True(await agent.WaitForCloseAsync());
        Assert.True(await server.WaitForDeviceAsync(connection.DeviceId, d => !d.Online));
    }

    /// <summary>Has a socket say what a frame says in the handshake, and stop at the answer if asked.</summary>
    private static void Answer(ScriptedSocket socket, ECDsa key, string deviceId, Func<Task>? beforeTheResult = null)
    {
        var nonce = DeviceIdentity.NewNonce();
        socket.WhenSent = async envelope =>
        {
            if (envelope.Kind == WireMessage.KindChallenge)
            {
                var challenge = envelope.PayloadAs(ProtocolJson.Default.HandshakeChallenge)!;
                var signature = key.SignData(
                    DeviceIdentity.ChallengeBytes(nonce, challenge.Nonce, deviceId), HashAlgorithmName.SHA256);
                socket.Deliver(
                    WireMessage.KindProof,
                    new HandshakeProof { Signature = Convert.ToBase64String(signature) },
                    ProtocolJson.Default.HandshakeProof);
            }
            else if (envelope.Kind == WireMessage.KindResult && beforeTheResult is not null)
            {
                await beforeTheResult();
            }
        };

        socket.Deliver(
            WireMessage.KindHello,
            new HandshakeHello
            {
                ProtocolVersion = ProtocolConstants.Version,
                AgentVersion = "0.0.1+test",
                DeviceId = deviceId,
                PublicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),
                Nonce = nonce,
            },
            ProtocolJson.Default.HandshakeHello);
    }

    private static async Task<SettingsPush> NextSettingsAsync(TestAgent agent)
    {
        var envelope = await agent.ReceiveKindAsync(ControlWire.KindSettings);
        Assert.NotNull(envelope);

        var settings = envelope.PayloadAs(ProtocolJson.Default.SettingsPush);
        Assert.NotNull(settings);
        return settings;
    }

    private static async Task<string> AdoptedDeviceAsync(ControlServer server, ECDsa key)
    {
        var deviceId = DeviceIdentity.FingerprintOf(key.ExportSubjectPublicKeyInfo());

        await using (var first = await server.ConnectAgentAsync(key))
        {
            Assert.Equal(HandshakeStatus.Pending, first.Result.Status);
        }

        await server.SignInAsync(Password);
        var response = await server.Client.PostAsync(
            $"/api/devices/{deviceId}/adopt?name=Kitchen%20frame",
            content: null,
            Token);
        response.EnsureSuccessStatusCode();

        return deviceId;
    }
}

/// <summary>
/// The server's end of a socket whose other end is the test itself.
/// </summary>
/// <remarks>
/// For the moments a real socket cannot be held still at: between two sends, or while a message
/// that has arrived has not been read. It carries whole envelopes and does nothing of its own.
/// </remarks>
internal sealed class ScriptedSocket : WebSocket
{
    private readonly Channel<byte[]> _toServer = Channel.CreateUnbounded<byte[]>();
    private readonly Channel<WireEnvelope> _fromServer = Channel.CreateUnbounded<WireEnvelope>();
    private readonly CancellationTokenSource _aborted = new();
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _delivered;
    private int _taken;
    private bool _asking;
    private bool _draining;
    private WebSocketState _state = WebSocketState.Open;

    /// <summary>Runs inside the server's send, before that send is over.</summary>
    public Func<WireEnvelope, Task>? WhenSent { get; set; }

    /// <summary>Whether the server gave up on this socket rather than closing it.</summary>
    public bool Aborted => _aborted.IsCancellationRequested;

    /// <summary>Whether the other side answers when the server closes.</summary>
    public bool AnswersAClose { get; init; } = true;

    /// <inheritdoc/>
    public override WebSocketCloseStatus? CloseStatus => null;

    /// <inheritdoc/>
    public override string? CloseStatusDescription => null;

    /// <inheritdoc/>
    public override WebSocketState State => _state;

    /// <inheritdoc/>
    public override string? SubProtocol => null;

    /// <summary>Puts a message in front of the server.</summary>
    public void Deliver<TPayload>(
        string kind,
        TPayload payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TPayload> typeInfo)
    {
        lock (_gate)
        {
            _delivered++;
        }

        Assert.True(_toServer.Writer.TryWrite(WireMessage.Encode(kind, payload, typeInfo)));
    }

    /// <summary>The next envelope of this kind that the server sends; others are passed over.</summary>
    public async Task<WireEnvelope> NextSentAsync(string kind)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(Patience.Limit);

        while (true)
        {
            var envelope = await _fromServer.Reader.ReadAsync(guard.Token);
            if (envelope.Kind == kind)
            {
                return envelope;
            }
        }
    }

    /// <summary>Waits until the server has given up on this socket.</summary>
    public async Task AbortedAsync()
    {
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = _aborted.Token.Register(aborted.SetResult);
        await aborted.Task.WaitAsync(Patience.Limit, TestContext.Current.CancellationToken);
    }

    /// <summary>Waits until the server has dealt with everything delivered and is asking for more.</summary>
    /// <remarks>Once per socket, and with nothing delivered after it: that is all it has to do.</remarks>
    public Task EverythingReadAsync()
    {
        lock (_gate)
        {
            _draining = true;
            SignalWhenDrained();
        }

        return _drained.Task.WaitAsync(Patience.Limit, TestContext.Current.CancellationToken);
    }

    /// <inheritdoc/>
    public override async Task<WebSocketReceiveResult> ReceiveAsync(
        ArraySegment<byte> buffer,
        CancellationToken cancellationToken)
    {
        // Asking for the next message is what says the one before it has been dealt with.
        lock (_gate)
        {
            _asking = true;
            SignalWhenDrained();
        }

        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _aborted.Token);
        var message = await _toServer.Reader.ReadAsync(either.Token);

        lock (_gate)
        {
            _asking = false;
            _taken++;
        }

        message.CopyTo(buffer.AsSpan());
        return new WebSocketReceiveResult(message.Length, WebSocketMessageType.Text, endOfMessage: true);
    }

    /// <inheritdoc/>
    public override async Task SendAsync(
        ArraySegment<byte> buffer,
        WebSocketMessageType messageType,
        bool endOfMessage,
        CancellationToken cancellationToken)
    {
        var envelope = WireMessage.Decode(buffer.AsSpan());
        Assert.NotNull(envelope);

        if (WhenSent is { } whenSent)
        {
            await whenSent(envelope);
        }

        Assert.True(_fromServer.Writer.TryWrite(envelope));
    }

    /// <inheritdoc/>
    public override void Abort()
    {
        _state = WebSocketState.Aborted;
        _aborted.Cancel();
    }

    /// <inheritdoc/>
    public override Task CloseAsync(
        WebSocketCloseStatus closeStatus,
        string? statusDescription,
        CancellationToken cancellationToken)
    {
        if (!AnswersAClose)
        {
            _state = WebSocketState.CloseSent;
            return Task.Delay(Timeout.Infinite, cancellationToken);
        }

        _state = WebSocketState.Closed;
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public override Task CloseOutputAsync(
        WebSocketCloseStatus closeStatus,
        string? statusDescription,
        CancellationToken cancellationToken) =>
        CloseAsync(closeStatus, statusDescription, cancellationToken);

    /// <inheritdoc/>
    public override void Dispose() => _aborted.Dispose();

    private void SignalWhenDrained()
    {
        if (_draining && _asking && _taken == _delivered)
        {
            _drained.TrySetResult();
        }
    }
}
