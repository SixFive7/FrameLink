using FrameLink.Agent.Hosting;
using FrameLink.Agent.Identity;
using FrameLink.Agent.Link;
using FrameLink.Agent.Reconcile;
using FrameLink.Agent.State;
using FrameLink.Protocol;
using static FrameLink.Tests.AgentRefusedRestartTests;

namespace FrameLink.Tests;

/// <summary>
/// <b>What a frame says and does while its restart waits, and what it does when the wait never
/// ends</b> (decision 107).
/// </summary>
/// <remarks>
/// The sentence on the screen stood in the narration, which everything else that has something to tell
/// replaces as a whole, and it is told once. And a lock that is never let go kept the photos away for
/// good, behind a repair that had worked.
/// </remarks>
public sealed class AgentRestartWaitTests
{
    private const string Installing =
        "software is being installed on this frame, and breaking that off would leave it half installed";

    private const string Waits =
        $"This frame wants to restart and has to wait: {Installing}. It restarts by itself as soon as it can.";

    private static readonly Uri Server = new("https://fleet.example/");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static RebootRequest Repair => new() { Resource = "pkg.labwc", Change = "installed labwc", Attempt = 1 };

    private static RebootRequest EndedLoop => new()
    {
        Resource = "agent.loop.supervision",
        Change = "it ended",
        Attempt = 1,
        NothingElseHelps = true,
    };

    // -----------------------------------------------------------------------------------------
    // The sentence
    // -----------------------------------------------------------------------------------------

    [Fact]
    public async Task A_missed_connection_does_not_take_the_reason_of_the_wait_off_the_screen()
    {
        var clock = Bounded();
        var hub = new AgentStatusHub(AgentStatusFactory.Green() with
        {
            Drifted = true,
            Narration = new Narration { Detected = "labwc is not there.", Action = "installed labwc" },
        });
        var asking = Patience(hub, clock).For(Repair);

        await asking.WaitAsync(Installing, Token);
        Assert.Contains(Waits, Screens(hub.Current).Console, StringComparison.Ordinal);

        // The server does not answer, once, and the link tells what it has to tell.
        using var key = DeviceKey.From(DeviceIdentity.CreateKeyPair());
        using var stop = new CancellationTokenSource();
        var linkClock = new ManualClock();
        var link = new ControlLink(
            new RecordingServer(AgentServerScript.Pending()) { Refuse = true },
            hub,
            key,
            linkClock,
            NullLog.Instance,
            () => [Server],
            new Backoff(TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(2)));
        linkClock.OnDelay = _ =>
        {
            if (link.CompletedAttempts >= 1)
            {
                stop.Cancel();
            }
        };
        await link.RunAsync(stop.Token);
        Assert.NotEqual("installed labwc", hub.Current.Narration.Action);

        // The same wait goes on. Its reason is no news, so nothing says it a second time.
        await asking.WaitAsync(Installing, Token);

        var screens = Screens(hub.Current);
        Assert.Contains(Waits, screens.Console, StringComparison.Ordinal);
        Assert.Equal(Waits, screens.Page.RestartWaits);
        Assert.False(screens.Page.ProductRuns);
    }

    [Fact]
    public async Task No_photos_come_back_while_the_restart_of_a_loop_that_ended_still_waits()
    {
        // The pass goes on beside that wait and finds every check in order.
        using var harness = new ReconcileHarness(new ScriptedResource("a", "x", "x"));
        var asking = Patience(harness.Hub, harness.Clock).For(EndedLoop);

        harness.Hub.Publish(_ => AgentStatusFactory.Green());
        await asking.WaitAsync(Installing, Token);

        Assert.Equal(PassResult.Converged, (await harness.PassAsync()).Result);
        Assert.False(harness.Hub.Current.Drifted);
        Assert.False(harness.Hub.Current.ProductRuns);

        var screens = Screens(harness.Hub.Current);
        Assert.Contains(Waits, screens.Console, StringComparison.Ordinal);
        Assert.Contains(ReconcileVoice.RepairingHeadline, screens.Console, StringComparison.Ordinal);
        Assert.DoesNotContain("Everything is working", screens.Console, StringComparison.Ordinal);
        Assert.Equal(ReconcileVoice.RepairingHeadline, screens.Page.Headline);
        Assert.False(screens.Page.ProductRuns);

        // And they do once nothing waits any more.
        asking.Over();
        Assert.Null(harness.Hub.Current.RestartWaits);
        Assert.True(harness.Hub.Current.ProductRuns);
    }

    [Fact]
    public async Task The_end_of_one_wait_does_not_take_another_one_off_the_screen()
    {
        var hub = new AgentStatusHub(AgentStatusFactory.Green());
        var patience = Patience(hub, new ManualClock());
        var loop = patience.For(EndedLoop);
        var repair = patience.For(Repair);

        await loop.WaitAsync("the first reason", Token);
        await repair.WaitAsync("the second reason", Token);
        Assert.Contains("the second reason", hub.Current.RestartWaits, StringComparison.Ordinal);

        repair.Over();
        Assert.Contains("the first reason", hub.Current.RestartWaits, StringComparison.Ordinal);

        loop.Over();
        Assert.Null(hub.Current.RestartWaits);
    }

    [Fact]
    public void It_stands_on_every_screen_that_the_frame_can_have_up()
    {
        var stopped = AgentStatusFactory.Green() with
        {
            Drifted = true,
            Resources =
            [
                new ResourceStatus
                {
                    Name = "audio.default",
                    Kind = ResourceStatusKind.Escalated,
                    Attempts = 3,
                    AttemptBudget = 3,
                    Escalations = 1,
                },
            ],
        };

        foreach (var status in new[] { AgentStatusFactory.Green(), AgentStatusFactory.Starting(), stopped })
        {
            var screens = Screens(status with { RestartWaits = Waits });

            Assert.Contains(Waits, screens.Console, StringComparison.Ordinal);
            Assert.Equal(Waits, screens.Page.RestartWaits);
        }

        var page = AgentButtonTests.Asset("frame-stage.js");
        Assert.True(
            page.IndexOf("line(stage.restartWaits", StringComparison.Ordinal)
                > page.IndexOf("if (stage.productRuns)", StringComparison.Ordinal));
    }

    // -----------------------------------------------------------------------------------------
    // A lock that never goes
    // -----------------------------------------------------------------------------------------

    [Fact]
    public async Task A_repair_that_worked_gets_its_photos_back_after_an_hour_without_the_restart()
    {
        using var frame = new Frame(new ScriptedResource("pkg.labwc", "installed", "missing"));

        var waited = await frame.Loop.RunPassAsync(Token);

        // An hour of asking every ten seconds, and one attempt spent, because it has to end somewhere.
        Assert.Equal(PassResult.Pending, waited.Result);
        Assert.Equal(361, frame.System.Asked.Count);
        Assert.Equal(1, frame.Entry.Attempts);
        Assert.Null(frame.Hub.Current.RestartWaits);
        Assert.Null(frame.Journal.Read().Pending);

        // A restart that never came is none of the restarts this frame has taken.
        Assert.Empty(frame.Journal.Read().Reboots);

        frame.Clock.UtcNow = waited.NextAttemptUtc!.Value;
        var looked = await frame.Loop.RunPassAsync(Token);

        Assert.Equal(PassResult.Converged, looked.Result);
        Assert.True(frame.Hub.Current.ProductRuns);
        Assert.Equal(0, frame.Entry.Attempts);
        Assert.Equal(1, frame.Resource.Acts);

        // Nothing starts over by itself.
        Assert.Equal(PassResult.Converged, (await frame.Loop.RunPassAsync(Token)).Result);
        Assert.Equal(361, frame.System.Asked.Count);
    }

    [Fact]
    public async Task A_repair_that_did_not_work_is_tried_three_times_behind_the_lock_and_then_stops()
    {
        using var frame = new Frame(new ScriptedResource("pkg.labwc", "installed", "missing") { ActHasNoEffect = true });
        var began = frame.Clock.UtcNow;

        PassOutcome outcome;
        var passes = 0;

        do
        {
            outcome = await frame.Loop.RunPassAsync(Token);
            frame.Clock.UtcNow = outcome.NextAttemptUtc ?? frame.Clock.UtcNow;
        }
        while (outcome.Result is PassResult.Pending && ++passes < 20);

        Assert.Equal(PassResult.Escalated, outcome.Result);
        Assert.True(frame.Loop.HasStopped);
        Assert.Equal(3, frame.Resource.Acts);
        Assert.Equal(3 * 361, frame.System.Asked.Count);
        Assert.InRange(frame.Clock.UtcNow - began, TimeSpan.FromHours(3), TimeSpan.FromHours(4));
        Assert.Empty(frame.Journal.Read().Reboots);

        // Stopped is stopped: it asks for no restart any more.
        await frame.Loop.RunPassAsync(Token);
        Assert.Equal(3 * 361, frame.System.Asked.Count);
    }

    [Fact]
    public async Task A_refused_restart_gives_back_its_own_place_on_the_count_and_no_other()
    {
        using var store = new TemporaryStore();
        var clock = Bounded();
        var journal = new ReconcileJournal(store.Store, new RecordingLog());
        journal.Update(state => state with { Reboots = [clock.UtcNow, clock.UtcNow.AddHours(-1)] });

        var floor = new RebootFloor(
            new Answers(RebootCrossing.Refused),
            journal,
            clock,
            new RecordingLog(),
            limit: 120,
            window: TimeSpan.FromHours(6));

        await floor.CrossAsync(Repair, Token);
        Assert.Equal(2, journal.Read().Reboots.Count);
    }

    [Fact]
    public async Task Behind_a_firmware_write_that_never_ends_a_repair_goes_on_too_and_nobody_is_told_to_unplug()
    {
        var clock = Bounded();
        var said = new List<RebootWait?>();
        var hold = new RebootHold(
            new Answers(RebootCrossing.Restarting),
            () => "the microphone is being written, and that cannot be undone",
            new RebootPatience(clock, new RecordingLog(), said.Add, () => true));

        var outcome = await hold.CrossAsync(Repair, Token);

        Assert.Equal(RebootCrossing.Refused, outcome.Crossing);
        Assert.Null(said[^1]);

        var told = Assert.Single(said, wait => wait is { NeedsSomebody: true });
        Assert.NotNull(told);

        foreach (var words in said.OfType<RebootWait>().Select(wait => wait.Line)
            .Append(told.ToEvent("X", clock.UtcNow).Summary))
        {
            Assert.DoesNotContain("Unplug the frame", words, StringComparison.Ordinal);
        }

        Assert.Contains("more than an hour", told.Line, StringComparison.Ordinal);
        Assert.Contains("Do not unplug", told.Line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_repair_behind_the_same_lock_says_at_once_that_it_has_got_stuck()
    {
        var clock = Bounded();
        var apt = new LogindLocks { Pid = 1234 };
        var shutdownLock = new ShutdownLock(apt, clock);
        var said = new List<RebootWait?>();
        var patience = new RebootPatience(clock, new RecordingLog(), said.Add, () => shutdownLock.TooLong);

        var boundary = new SystemRebootBoundary(
            new StubbornSystem(int.MaxValue),
            new RecordingLog(),
            patience,
            shutdownLock.ReasonAsync);

        Assert.Equal(RebootCrossing.Refused, (await boundary.CrossAsync(Repair, Token)).Crossing);
        Assert.False(said[0]!.TooLong);
        said.Clear();

        // The next attempt waits an hour of its own, but the lock is the one from before.
        await boundary.CrossAsync(Repair with { Attempt = 2 }, Token);
        Assert.Contains("Unplug the frame", said[0]!.Line, StringComparison.Ordinal);
        Assert.False(said[0]!.NeedsSomebody);
        said.Clear();

        // Another program on another night is another lock, and "ask again later" is right again.
        apt.Pid = 77;
        await boundary.CrossAsync(Repair, Token);
        Assert.False(said[0]!.TooLong);
    }

    [Fact]
    public async Task The_age_of_a_lock_counts_from_the_first_look_that_found_it()
    {
        var clock = Bounded();
        var logind = new LogindLocks { Pid = 1234 };
        var shutdownLock = new ShutdownLock(logind, clock);

        Assert.False(shutdownLock.TooLong);
        Assert.Equal(Installing, await shutdownLock.ReasonAsync(Token));

        clock.UtcNow += TimeSpan.FromMinutes(59);
        Assert.False(shutdownLock.TooLong);

        // A look without an answer says nothing about it.
        logind.Answers = false;
        Assert.Null(await shutdownLock.ReasonAsync(Token));
        logind.Answers = true;

        clock.UtcNow += TimeSpan.FromMinutes(1);
        await shutdownLock.ReasonAsync(Token);
        Assert.True(shutdownLock.TooLong);

        // Let go, and taken again by the next one.
        logind.Pid = null;
        Assert.Null(await shutdownLock.ReasonAsync(Token));
        Assert.False(shutdownLock.TooLong);

        logind.Pid = 1234;
        await shutdownLock.ReasonAsync(Token);
        Assert.False(shutdownLock.TooLong);
    }

    [Fact]
    public async Task A_restart_that_systemd_refuses_without_a_reason_counts_its_own_hour_for_a_press_as_well()
    {
        var patience = new RebootPatience(Bounded(), new RecordingLog());
        var asking = patience.For(EndedLoop);

        await asking.WaitAsync("the system of this frame refuses", Token);
        Assert.False(patience.TooLong);

        for (var i = 0; i < 360; i++)
        {
            Assert.True(await asking.WaitAsync("the system of this frame refuses", Token));
        }

        Assert.True(patience.TooLong);
        asking.Over();
        Assert.False(patience.TooLong);
    }

    /// <summary>
    /// A clock that stops a wait without an end. Its delays take no time, so such a wait would not hang
    /// but fill the memory of the machine that runs this.
    /// </summary>
    private static ManualClock Bounded() => new()
    {
        OnDelay = clock => Assert.True(clock.Delays.Count < 5_000, "This waits for ever."),
    };

    /// <summary>The patience, wired to the screen as the host wires it.</summary>
    private static RebootPatience Patience(AgentStatusHub hub, ManualClock clock) => new(
        clock,
        NullLog.Instance,
        wait => hub.Publish(status => status with { RestartWaits = wait?.Line }));

    /// <summary>A frame with one check, on which systemd refuses every restart.</summary>
    private sealed class Frame : IDisposable
    {
        private readonly TemporaryStore _store = new();

        public Frame(ScriptedResource resource)
        {
            var log = new RecordingLog();
            Resource = resource;
            Journal = new ReconcileJournal(_store.Store, log);
            Hub = new AgentStatusHub(AgentStatusFactory.Green());
            Loop = new ReconcileLoop(new ReconcileServices
            {
                Graph = new ResourceGraph([resource]),
                Journal = Journal,
                Boot = new MutableBootIdentity(),
                Reboots = new RebootFloor(
                    new SystemRebootBoundary(
                        System,
                        log,
                        Patience(Hub, Clock),
                        _ => Task.FromResult<string?>(Installing)),
                    Journal,
                    Clock,
                    log,
                    limit: 120,
                    window: TimeSpan.FromHours(6)),
                Countdown = new RebootCountdown(Clock),
                Telemetry = new RecordingTelemetry(),
                Hub = Hub,
                Clock = Clock,
                Log = log,
                Options = new ReconcileOptions { Countdown = TimeSpan.Zero, AttemptBudget = 3 },
            })
            {
                DeviceId = "TEST-DEVI-CEID-0001",
            };
        }

        public ScriptedResource Resource { get; }

        public StubbornSystem System { get; } = new(int.MaxValue);

        public ManualClock Clock { get; } = Bounded();

        public ReconcileJournal Journal { get; }

        public AgentStatusHub Hub { get; }

        public ReconcileLoop Loop { get; }

        public ResourceLedgerEntry Entry => ReconcileJournal.EntryFor(Journal.Read(), Resource.Name);

        public void Dispose() => _store.Dispose();
    }

    /// <summary>A boundary that always gives the same answer.</summary>
    private sealed class Answers(RebootCrossing crossing) : IRebootBoundary
    {
        public Task<RebootOutcome> CrossAsync(RebootRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new RebootOutcome(crossing));
    }

    /// <summary>A <c>busctl</c> that lists the lock of one <c>apt</c>, or none.</summary>
    private sealed class LogindLocks : IProcessRunner
    {
        public int? Pid { get; set; }

        public bool Answers { get; set; } = true;

        public Task<ProcessResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken) => Task.FromResult(new ProcessResult(
                Answers ? 0 : 1,
                $$"""{"type":"a(ssssuu)","data":[[{{(Pid is { } pid ? $$"""["shutdown","APT","APT is busy","block",0,{{pid}}]""" : string.Empty)}}]]}""",
                string.Empty));
    }
}
