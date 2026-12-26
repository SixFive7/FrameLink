using FrameLink.Agent.Hosting;
using FrameLink.Agent.Reconcile;
using FrameLink.Agent.State;
using FrameLink.Protocol;

namespace FrameLink.Tests;

/// <summary>
/// <b>systemd says no to a restart, and the frame gets over it</b> (decision 107).
/// </summary>
/// <remarks>
/// On an emulated frame a loop of the agent ended while <c>apt</c> was installing the compositor. The
/// restart was refused with "Access denied", because <c>apt</c> keeps the machine up while <c>dpkg</c>
/// runs, and the frame stopped until a person came, over a repair that had worked.
/// </remarks>
public sealed class AgentRefusedRestartTests
{
    /// <summary>What <c>busctl</c> prints while <c>apt</c> installs something, on systemd 257.</summary>
    private const string AptHoldsIt =
        """{"type":"a(ssssuu)","data":[[["sleep","Network Manager","keeps the network","delay",0,640],["shutdown","APT","APT is installing or removing packages","block",0,1234]]]}""";

    private const string AccessDenied = "Call to Reboot failed: Access denied";

    private const string Installing =
        "software is being installed on this frame, and breaking that off would leave it half installed";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ReconcileOptions Options => new()
    {
        Countdown = TimeSpan.Zero,
        AttemptBudget = 3,
    };

    private static RebootRequest Request => new() { Resource = "pkg.labwc", Change = "installed labwc", Attempt = 2 };

    // -----------------------------------------------------------------------------------------
    // The frame's own restart
    // -----------------------------------------------------------------------------------------

    [Fact]
    public async Task A_repair_whose_restart_is_refused_spends_nothing_and_restarts_when_it_may()
    {
        using var store = new TemporaryStore();
        var log = new RecordingLog();
        var clock = new ManualClock();
        var system = new StubbornSystem(refusals: 7);
        var journal = new ReconcileJournal(store.Store, log);
        var resource = new ScriptedResource("pkg.labwc", "installed", "missing");

        var loop = new ReconcileLoop(new ReconcileServices
        {
            Graph = new ResourceGraph([resource]),
            Journal = journal,
            Boot = new MutableBootIdentity(),
            Reboots = Floor(system, journal, clock, log),
            Countdown = new RebootCountdown(clock),
            Telemetry = new RecordingTelemetry(),
            Hub = new AgentStatusHub(AgentStatusFactory.Starting()),
            Clock = clock,
            Log = log,
            Options = Options,
        })
        {
            DeviceId = "TEST-DEVI-CEID-0001",
        };

        var outcome = await loop.RunPassAsync(Token);

        Assert.Equal(PassResult.Restarting, outcome.Result);
        Assert.Equal(8, system.Asked.Count);
        Assert.Equal(1, resource.Acts);
        Assert.False(loop.HasStopped);

        // What the next start finds is a change that still has to be proven, on its first attempt, and
        // one restart on the count rather than eight.
        var state = journal.Read();
        Assert.Equal(1, state.Pending?.Attempt);
        Assert.Equal(0, ReconcileJournal.EntryFor(state, "pkg.labwc").Escalations);
        Assert.Single(state.Reboots);

        // Nothing goes past the lock, although root could.
        Assert.All(system.Asked, verb => Assert.Equal("reboot", verb));
    }

    [Fact]
    public async Task A_loop_that_ends_while_software_is_being_installed_does_not_stop_the_frame_for_good()
    {
        // The fault itself, from the end of the loop on.
        using var store = new TemporaryStore();
        var log = new RecordingLog();
        var clock = new ManualClock();
        var system = new StubbornSystem(refusals: 5);
        var journal = new ReconcileJournal(store.Store, log);
        var allowance = new RebootAllowance(store.Store, log, Options.AttemptBudget);
        allowance.Refill();

        const string Why = "pgrep -x labwc did not answer within 30 seconds";
        var ranFor = TimeSpan.FromMinutes(4);

        var outcome = await AgentLoopFailures.RestartOrStopAsync(
            journal,
            Options,
            allowance,
            Floor(system, journal, clock, log),
            AgentLoopFailures.Record(journal, Options, "screen-handover", "hand over the screen", Why, ranFor),
            ranFor,
            Why,
            log,
            Token);

        Assert.True(outcome.Restarting);
        Assert.False(outcome.Verdict.Stopped);
        Assert.Null(outcome.Refusal);

        var entry = ReconcileJournal.EntryFor(journal.Read(), "agent.loop.screen-handover");
        Assert.Equal(1, entry.Attempts);
        Assert.Equal(0, entry.Escalations);
        Assert.False(ReconcileLoop.HasGivenUp(entry, Options.AttemptBudget));

        // Six times of asking are one restart of the three.
        Assert.Equal(Options.AttemptBudget - 1, allowance.Remaining());
    }

    [Fact]
    public async Task The_frame_says_at_once_what_it_waits_for_and_tells_somebody_once_when_it_lasts()
    {
        var clock = new ManualClock();
        var began = clock.UtcNow;
        var said = new List<(RebootWait Wait, TimeSpan After)>();

        var boundary = new SystemRebootBoundary(
            new StubbornSystem(refusals: 1000),
            new RecordingLog(),
            new RebootPatience(clock, new RecordingLog(), wait => said.Add((wait, clock.UtcNow - began))),
            _ => Task.FromResult<string?>(Installing));

        Assert.Equal(RebootCrossing.Restarting, (await boundary.CrossAsync(Request, Token)).Crossing);

        Assert.Equal(2, said.Count);
        Assert.Equal(TimeSpan.Zero, said[0].After);
        Assert.False(said[0].Wait.NeedsSomebody);
        Assert.Equal(
            $"This frame wants to restart and has to wait: {Installing}. It restarts by itself as soon as it can.",
            said[0].Wait.Line);

        Assert.Equal(TimeSpan.FromMinutes(60), said[1].After);
        Assert.True(said[1].Wait.NeedsSomebody);

        var told = said[1].Wait.ToEvent("TEST-DEVI-CEID-0001", clock.UtcNow);
        Assert.Equal(DeviceEventKinds.Escalation, told.Kind);
        Assert.Equal("pkg.labwc", told.Resource);
        Assert.Equal(2, told.Attempts);
        Assert.Contains(Installing, told.Summary, StringComparison.Ordinal);
        Assert.Contains("goes on by itself", told.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refusal_without_a_known_reason_is_waited_out_as_well_in_the_systems_own_words()
    {
        var said = new List<RebootWait>();
        var reasons = new Queue<string?>([Installing, null, null]);

        var boundary = new SystemRebootBoundary(
            new StubbornSystem(refusals: 3),
            new RecordingLog(),
            new RebootPatience(new ManualClock(), new RecordingLog(), said.Add),
            _ => Task.FromResult(reasons.Dequeue()));

        Assert.Equal(RebootCrossing.Restarting, (await boundary.CrossAsync(Request, Token)).Crossing);

        // Another reason is news; the same one again is not.
        Assert.Equal(
            [Installing, $"the system of this frame refuses ({AccessDenied})"],
            said.Select(wait => wait.Why));
    }

    [Fact]
    public async Task An_agent_that_is_asked_to_stop_does_not_go_on_waiting_for_its_restart()
    {
        using var stopping = new CancellationTokenSource();
        var system = new StubbornSystem(refusals: int.MaxValue);
        var clock = new ManualClock
        {
            OnDelay = clock =>
            {
                if (clock.Delays.Count == 3)
                {
                    stopping.Cancel();
                }
            },
        };

        var boundary = new SystemRebootBoundary(
            system,
            new RecordingLog(),
            new RebootPatience(clock, new RecordingLog()),
            _ => Task.FromResult<string?>(null));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => boundary.CrossAsync(Request, stopping.Token));
        Assert.Equal(3, system.Asked.Count);
    }

    // -----------------------------------------------------------------------------------------
    // Who holds it
    // -----------------------------------------------------------------------------------------

    [Theory]
    [InlineData(AptHoldsIt, Installing)]
    [InlineData(
        """{"type":"a(ssssuu)","data":[[["idle:shutdown","backup","writing","block",0,7]]]}""",
        "another program keeps this frame from going down (backup: writing)")]
    [InlineData(
        """{"type":"a(ssssuu)","data":[[["shutdown","backup","writing","block",0,7],["shutdown","APT","x","block",0,8]]]}""",
        Installing)]

    // Holds a restart up for some seconds, holds it for anybody but root, holds something else.
    [InlineData("""{"type":"a(ssssuu)","data":[[["shutdown","Unattended Upgrades Shutdown","x","delay",0,7]]]}""", null)]
    [InlineData("""{"type":"a(ssssuu)","data":[[["shutdown","somebody","x","block-weak",0,7]]]}""", null)]
    [InlineData("""{"type":"a(ssssuu)","data":[[["sleep","somebody","x","block",0,7]]]}""", null)]
    [InlineData("""{"type":"a(ssssuu)","data":[[]]}""", null)]

    // No answer.
    [InlineData("", null)]
    [InlineData("Failed to connect to bus", null)]
    [InlineData("""{"type":"a(ssssuu)"}""", null)]
    [InlineData("""{"data":[]}""", null)]
    [InlineData("""{"data":[[["shutdown"]]]}""", null)]
    [InlineData("""{"data":[[[1,2,3,4]]]}""", null)]
    [InlineData("[]", null)]
    public void The_lock_is_read_from_what_logind_lists(string printed, string? reason) =>
        Assert.Equal(reason, ShutdownLock.ReasonIn(printed));

    /// <summary>The way a restart of the frame goes, without the firmware hold in front of it.</summary>
    private static RebootFloor Floor(
        StubbornSystem system,
        ReconcileJournal journal,
        ManualClock clock,
        RecordingLog log) => new(
            new SystemRebootBoundary(
                system,
                log,
                new RebootPatience(clock, log),
                _ => Task.FromResult<string?>(Installing)),
            journal,
            clock,
            log,
            limit: 120,
            window: TimeSpan.FromHours(6));

    /// <summary>A systemd that refuses a number of times and then does as it is asked.</summary>
    private sealed class StubbornSystem(int refusals) : ISystemControl
    {
        public List<string> Asked { get; } = [];

        public Task<SystemControlResult> RunAsync(
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken)
        {
            Asked.Add(string.Join(' ', arguments));

            return Task.FromResult(Asked.Count <= refusals
                ? new SystemControlResult(false, AccessDenied)
                : new SystemControlResult(true, string.Empty));
        }
    }
}
