using System.Security.Cryptography;
using FrameLink.Agent.Firmware;
using FrameLink.Agent.Reconcile;
using FrameLink.Agent.State;
using FrameLink.Agent.Update;
using FrameLink.Protocol;

namespace FrameLink.Tests;

/// <summary>
/// <b>A firmware write and a restart never overlap, whichever of the two is first</b> (decision 104).
/// </summary>
/// <remarks>
/// A write that is cut off can leave the microphone unusable, and three things on a frame can cut one
/// off: an update of the agent, a reboot of the reconcile loop, and somebody pressing a button.
/// Nothing here writes firmware; the frame is <see cref="FlashFixture"/>'s.
/// </remarks>
public sealed class AgentGoingDownTests
{
    private static readonly byte[] NewProgram = [1, 2, 3];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_update_that_was_coming_in_when_a_write_began_does_not_restart_the_agent()
    {
        using var card = new TemporaryStore();
        var window = new ArrayFlashWindow(card.Store, new ManualClock());
        var restart = new RecordingRestart();
        IDisposable? write = null;

        // The write begins as the first byte of the new program is read, which is behind both looks
        // the update used to take.
        var server = new ServingOnce(() => write ??= window.Begin("writing the microphone"));
        using var updates = Updates(server, card, window, restart);

        Assert.Equal(UpdateOutcome.StoodDown, await updates.CheckOnceAsync(Token));
        Assert.NotNull(write);
        Assert.Empty(restart.Requests);

        // The new program is on the card already, so once the write is over the next check only has
        // to restart into it.
        write.Dispose();

        Assert.Equal(UpdateOutcome.Applied, await updates.CheckOnceAsync(Token));
        Assert.Single(restart.Requests);
        Assert.Equal(1, server.Downloads);

        // And from here nothing begins any more.
        Assert.Null(window.Begin("writing the microphone"));
    }

    [Fact]
    public async Task A_write_waits_while_an_update_has_its_turn()
    {
        using var fixture = new FlashFixture();
        await fixture.ReadyToFlashAsync();
        fixture.Authorise();
        var flash = fixture.Flash();

        fixture.Hub.Publish(status => status with { UpdateProgress = 0.4 });

        Assert.Equal(ArrayFlashRefusal.AgentRestartPending, (await flash.TickAsync(Token)).Refusal);
        Assert.Null(fixture.Consumed);
        Assert.True((await fixture.Written(flash).ObserveAsync(Token)).InSync, "waiting was called drift");

        fixture.Hub.Publish(status => status with { UpdateProgress = null });

        Assert.True((await flash.TickAsync(Token)).Flashed);
    }

    [Fact]
    public async Task A_frame_that_is_asked_to_restart_in_the_last_moment_before_a_write_does_not_begin_it()
    {
        using var fixture = new FlashFixture();
        await fixture.ReadyToFlashAsync();
        fixture.Authorise();
        var flash = fixture.Flash();

        // While the unit is being read: past the look at what is waiting, ahead of the write.
        fixture.Processes.Before = _ =>
        {
            fixture.Processes.Before = null;
            Assert.Null(fixture.Window().GoDown("Somebody asked this frame to restart"));
        };

        var outcome = await flash.TickAsync(Token);

        Assert.Equal(ArrayFlashRefusal.AgentRestartPending, outcome.Refusal);
        Assert.Contains("Somebody asked this frame to restart", outcome.Summary, StringComparison.Ordinal);
        Assert.Equal(0, Writes(fixture));
        Assert.Null(fixture.Consumed);
    }

    [Fact]
    public async Task Nothing_takes_the_frame_down_between_the_first_try_and_the_last()
    {
        using var fixture = new FlashFixture();
        await fixture.ReadyToFlashAsync();
        fixture.Authorise();
        fixture.ReEnumerate = false;
        var flash = fixture.Flash();
        var answers = new List<string?>();

        // Every tool run from the first write on, the readings between two tries among them. The
        // marker on the card is gone by then: it is about one run of dfu-util.
        fixture.Processes.Before = _ =>
        {
            if (Writes(fixture) > 0)
            {
                answers.Add(fixture.Window().GoDown("an update"));
            }
        };

        await flash.TickAsync(Token);

        Assert.Equal(ArrayFirmwareFlash.MaxAttempts, Writes(fixture));
        Assert.True(answers.Count > ArrayFirmwareFlash.MaxAttempts, "nothing was asked between two tries");
        Assert.All(answers, answer => Assert.NotNull(answer));

        // Over is over: the reboot that proves the write must not be refused.
        Assert.Null(fixture.Window().GoDown("This frame is about to restart"));
    }

    [Fact]
    public async Task A_card_that_refuses_the_mark_of_a_write_leaves_the_frame_free_to_restart()
    {
        using var fixture = new FlashFixture();
        await fixture.ReadyToFlashAsync();
        fixture.Authorise();
        var flash = fixture.Flash();

        // The card takes the spent authorisation and then not this one file: something has its name.
        Directory.CreateDirectory(fixture.Files.Store.PathOf(ArrayFlashWindow.MarkerFileName));

        Assert.NotNull(await Record.ExceptionAsync(() => flash.TickAsync(Token)));

        Assert.Equal(0, Writes(fixture));
        Assert.False(fixture.Window().IsOpen);
        Assert.Null(fixture.Window().Reason);
        Assert.Null(fixture.Window().GoDown("This frame is about to restart"));
    }

    [Theory]
    [InlineData(PowerVerbs.Restart, true)]
    [InlineData(PowerVerbs.Restart, false)]
    [InlineData(PowerVerbs.Shutdown, true)]
    [InlineData(PowerVerbs.Shutdown, false)]
    public async Task A_press_holds_the_write_back_for_as_long_as_the_frame_is_going_down(string verb, bool accepted)
    {
        using var fixture = new FlashFixture();
        await fixture.ReadyToFlashAsync();
        fixture.Authorise();
        var flash = fixture.Flash();
        var window = fixture.Window();
        var recovery = Recovery(window, new RecordingSystemControl { Succeed = accepted }, () => []);

        Assert.Equal(accepted, verb == PowerVerbs.Restart
            ? await recovery.RestartAsync("Somebody at the frame", Token)
            : await recovery.ShutdownAsync("Somebody at the frame", Token));

        // systemd takes seconds to stop everything, and the agent runs on through them.
        Assert.Equal(accepted, (await flash.TickAsync(Token)).Refusal is ArrayFlashRefusal.AgentRestartPending);
        Assert.Equal(accepted ? 0 : 1, Writes(fixture));

        if (accepted)
        {
            Assert.Contains(PowerVerbs.Describe(verb), flash.Deferral()?.Why, StringComparison.Ordinal);
            Assert.Null(fixture.Consumed);
        }
    }

    [Fact]
    public async Task A_press_that_could_not_even_reset_the_steps_leaves_the_frame_free()
    {
        using var card = new TemporaryStore();
        var window = new ArrayFlashWindow(card.Store, new ManualClock());
        var recovery = Recovery(
            window,
            new RecordingSystemControl(),
            () => throw new IOException("No space left on device"));

        await Assert.ThrowsAsync<IOException>(() => recovery.RestartAsync("Somebody at the frame", Token));

        Assert.Null(window.GoingDown);
    }

    [Fact]
    public async Task A_press_during_a_write_is_still_refused_and_takes_nothing()
    {
        using var card = new TemporaryStore();
        var window = new ArrayFlashWindow(card.Store, new ManualClock());
        var systemControl = new RecordingSystemControl();
        var recovery = Recovery(window, systemControl, () => []);

        using (window.Begin("writing the microphone"))
        {
            Assert.False(await recovery.ShutdownAsync("Somebody at the frame", Token));
            Assert.NotNull(recovery.Refusal);
            Assert.Empty(systemControl.Commands);
        }

        Assert.Null(recovery.Refusal);
        Assert.Null(window.GoingDown);
    }

    [Theory]
    [InlineData(RebootCrossing.Restarting, true)]
    [InlineData(RebootCrossing.Refused, false)]
    [InlineData(RebootCrossing.Crossed, false)]
    public async Task A_reboot_of_the_loop_keeps_writes_away_until_it_turns_out_not_to_happen(
        RebootCrossing crossing,
        bool stillGoing)
    {
        using var card = new TemporaryStore();
        var window = new ArrayFlashWindow(card.Store, new ManualClock());
        var boundary = new Asking(() =>
        {
            Assert.Null(window.Begin("a write that comes in at the last moment"));
            return crossing;
        });

        var hold = new RebootHold(
            boundary,
            () => window.GoDown("This frame is about to restart"),
            new RebootPatience(new ManualClock(), new RecordingLog()),
            window.StayUp);

        var outcome = await hold.CrossAsync(
            new RebootRequest { Resource = "audio.default", Change = "set it", Attempt = 1 },
            Token);

        Assert.Equal(crossing, outcome.Crossing);
        Assert.Equal(stillGoing, window.GoingDown is not null);
    }

    [Fact]
    public void One_caller_that_stays_up_says_nothing_about_another_that_is_going_down()
    {
        using var card = new TemporaryStore();
        var window = new ArrayFlashWindow(card.Store, new ManualClock());

        Assert.Null(window.GoDown("This frame is about to restart into new software"));
        Assert.Null(window.GoDown("Somebody asked this frame to restart"));
        window.StayUp();

        Assert.Null(window.Begin("writing the microphone"));

        window.StayUp();

        Assert.NotNull(window.Begin("writing the microphone"));
    }

    private static int Writes(FlashFixture fixture) => fixture.Processes.Commands.Count(
        line => line.StartsWith(ArrayFirmwareFlash.DfuUtil, StringComparison.Ordinal));

    /// <summary>The two buttons, wired to the window as the host wires them.</summary>
    private static FrameRecovery Recovery(
        ArrayFlashWindow window,
        RecordingSystemControl systemControl,
        Func<IReadOnlyList<string>> reset) => new(new FrameRecoveryServices
        {
            ResetBudgets = reset,
            SystemControl = systemControl,
            Log = new RecordingLog(),
            Held = () => window.Reason,
            GoDown = verb => window.GoDown($"Somebody asked this frame to {PowerVerbs.Describe(verb)}"),
            StayUp = window.StayUp,
        });

    /// <summary>The update service, wired to the window as the host wires it.</summary>
    private static UpdateService Updates(
        IReleaseSource server,
        TemporaryStore card,
        ArrayFlashWindow window,
        RecordingRestart restart)
    {
        Directory.CreateDirectory(card.Root);
        var program = Path.Combine(card.Root, "fl-agent");
        File.WriteAllText(program, "the old program");

        return new UpdateService(
            server,
            new FileBinarySwap(program, new RecordingPermissions(), new RecordingLog()),
            new ManualClock(),
            new AgentStatusHub(AgentStatusFactory.Green()),
            restart,
            new RecordingLog(),
            () => [new Uri("https://framelink.example.org/")],
            "1.0",
            "linux-arm64")
        {
            StandDown = () => window.Reason,
            TakeDown = () => window.GoDown("This frame is about to restart into new software"),
        };
    }

    private sealed class Asking(Func<RebootCrossing> answer) : IRebootBoundary
    {
        public Task<RebootOutcome> CrossAsync(RebootRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new RebootOutcome(answer()));
    }

    /// <summary>A server with one new program, whose body says when its first byte is asked for.</summary>
    private sealed class ServingOnce(Action onFirstByte) : IReleaseSource
    {
        public int Downloads { get; private set; }

        public Task<AgentRelease?> GetReleaseAsync(
            Uri endpoint,
            string runtimeIdentifier,
            CancellationToken cancellationToken) => Task.FromResult<AgentRelease?>(new AgentRelease
            {
                Version = "2.0",
                RuntimeIdentifier = "linux-arm64",
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(NewProgram)),
                SizeBytes = NewProgram.Length,
                Url = "/agent/binary",
            });

        public Task<Stream?> DownloadAsync(Uri endpoint, AgentRelease release, CancellationToken cancellationToken)
        {
            Downloads++;
            return Task.FromResult<Stream?>(new Body(onFirstByte));
        }

        private sealed class Body(Action onFirstByte) : MemoryStream(NewProgram, writable: false)
        {
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                onFirstByte();
                return base.ReadAsync(buffer, cancellationToken);
            }
        }
    }
}
