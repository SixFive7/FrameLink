using FrameLink.Agent.Firmware;
using FrameLink.Agent.Hosting;
using FrameLink.Agent.Local;
using FrameLink.Agent.Reconcile;
using FrameLink.Agent.Resources;
using FrameLink.Agent.Stage;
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
    public async Task A_loop_that_has_ended_waits_on_after_the_hour_and_tells_somebody_once()
    {
        // Nothing but the restart brings that loop back, so there is nothing to go on with without it.
        var clock = new ManualClock();
        var began = clock.UtcNow;
        var said = new List<(RebootWait Wait, TimeSpan After)>();

        var boundary = new SystemRebootBoundary(
            new StubbornSystem(refusals: 1000),
            new RecordingLog(),
            new RebootPatience(clock, new RecordingLog(), wait => said.Add((wait!, clock.UtcNow - began))),
            _ => Task.FromResult<string?>(Installing));

        var request = Request with { NothingElseHelps = true };
        Assert.Equal(RebootCrossing.Restarting, (await boundary.CrossAsync(request, Token)).Crossing);

        Assert.Equal(2, said.Count);
        Assert.Equal(TimeSpan.Zero, said[0].After);
        Assert.False(said[0].Wait.NeedsSomebody);
        Assert.Equal(
            $"This frame wants to restart and has to wait: {Installing}. It restarts by itself as soon as it can.",
            said[0].Wait.Line);

        Assert.Equal(TimeSpan.FromMinutes(60), said[1].After);
        Assert.True(said[1].Wait.NeedsSomebody);
        Assert.Equal(
            $"This frame wants to restart and cannot: {Installing}. That has taken more than an hour, so it has "
                + "probably got stuck. Unplug the frame and plug it in again: that helps.",
            said[1].Wait.Line);

        var told = said[1].Wait.ToEvent("TEST-DEVI-CEID-0001", clock.UtcNow);
        Assert.Equal(DeviceEventKinds.Escalation, told.Kind);
        Assert.Equal("pkg.labwc", told.Resource);
        Assert.Equal(2, told.Attempts);
        Assert.Contains(Installing, told.Summary, StringComparison.Ordinal);
        Assert.Contains("Unplug the frame and plug it in again", told.Summary, StringComparison.Ordinal);
        Assert.Contains("keeps asking", told.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refusal_without_a_known_reason_is_waited_out_as_well_in_the_systems_own_words()
    {
        var said = new List<RebootWait?>();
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
            said.Select(wait => wait?.Why));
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

    // -----------------------------------------------------------------------------------------
    // The two buttons
    // -----------------------------------------------------------------------------------------

    [Theory]
    [InlineData(PowerVerbs.Restart)]
    [InlineData(PowerVerbs.Shutdown)]
    public async Task A_press_while_software_is_being_installed_is_answered_and_changes_nothing(string verb)
    {
        var press = new Press { Lock = Installing };

        Assert.False(await press.AskAsync(verb));

        // Neither verb reaches systemd, no budget is reset, and the frame is free for a write again.
        Assert.Empty(press.System.Asked);
        Assert.Equal(0, press.Resets);
        Assert.Equal(1, press.StayedUp);

        var line = $"Not now — {Installing}. Nothing has been queued and nothing is waiting its turn: "
            + "ask again in a few minutes. Do not unplug it in the meantime.";

        // On the screen the button is on, above everything that was already there.
        Assert.Equal(line, press.Hub.Current.PressRefused);
        Assert.Equal(line, ReconcileVoice.SupportPlain(press.Hub.Current)[0]);

        // And to the Fleet Manager, as what happened and as what is the case now.
        var filed = Assert.Single(press.Filed);
        Assert.Equal($"expected '{verb}', observed 'refused: shutdown-lock'", filed.ToEvent("X", default).Delta);
        Assert.Equal(line, press.Recovery.Refusal?.Wire.Why);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(24)]
    public async Task A_shut_down_refused_under_the_firmware_question_says_why_on_both_screens(int rows)
    {
        // That question is a screen of its own, and it has a "Shut down" on it as well.
        var press = new Press { Lock = Installing };
        press.Hub.Publish(status => status with
        {
            ArrayFlash = ArrayFlashVoice.Asking(answerable: true, contact: null, [new("Found", "a microphone unit")]),
        });
        var before = Screens(press.Hub.Current, rows);

        Assert.False(await press.AskAsync(PowerVerbs.Shutdown));

        var line = press.Hub.Current.PressRefused;
        Assert.NotNull(line);
        var after = Screens(press.Hub.Current, rows);

        // Above everything that was already there when they pressed, also on a short console.
        Assert.Null(before.Page.FlashRefused);
        Assert.Equal(line, after.Page.FlashRefused);
        Assert.DoesNotContain("Not now", before.Console, StringComparison.Ordinal);
        Assert.Contains(line, after.Console, StringComparison.Ordinal);
        Assert.True(
            after.Console.IndexOf(line, StringComparison.Ordinal)
                < after.Console.IndexOf("a microphone unit", StringComparison.Ordinal));

        // The page draws the screen again only for what is on this list, and draws the reason first.
        var page = AgentButtonTests.Asset("frame-stage.js");
        var drawn = page[page.IndexOf("function renderFlash(", StringComparison.Ordinal)..];
        var compared = drawn[..drawn.IndexOf("]);", StringComparison.Ordinal)];
        Assert.Contains("stage.flashRefused", compared, StringComparison.Ordinal);
        Assert.InRange(
            drawn.IndexOf("line(stage.flashRefused", StringComparison.Ordinal),
            drawn.IndexOf("headline(stage.flashHeadline", StringComparison.Ordinal),
            drawn.IndexOf("facts(stage.flashFacts", StringComparison.Ordinal));

        // A screen without that button has nothing to answer.
        press.Hub.Publish(status => status with { ArrayFlash = ArrayFlashVoice.Writing() });
        Assert.Null(Screens(press.Hub.Current, rows).Page.FlashRefused);
    }

    [Fact]
    public async Task The_answer_goes_away_by_itself_when_the_installation_is_over()
    {
        var press = new Press { Lock = Installing };
        Assert.False(await press.AskAsync(PowerVerbs.Shutdown));

        // The first look finds the lock still there.
        await press.LookAsync();
        Assert.NotNull(press.Recovery.Refusal);
        Assert.NotNull(press.Hub.Current.PressRefused);

        press.Lock = null;
        await press.LookAsync();

        Assert.Null(press.Recovery.Refusal);
        Assert.Null(press.Hub.Current.PressRefused);

        // Only the answer. The frame does not switch itself off when nobody is waiting for it any more.
        Assert.Empty(press.System.Asked);
        Assert.All(press.Clock.Delays, delay => Assert.Equal(FrameRecovery.LookAgain, delay));

        Assert.True(await press.AskAsync(PowerVerbs.Shutdown));
        Assert.Equal(["poweroff"], press.System.Asked);
    }

    [Theory]
    [InlineData(null, "refused-by-system", "the system of this frame refuses (" + AccessDenied + ")")]
    [InlineData(Installing, "shutdown-lock", Installing)]
    public async Task A_press_that_systemd_turns_down_is_answered_too(string? found, string heldBy, string why)
    {
        // The lock came between the look and the request, or there is a reason nobody can name.
        var press = new Press { Refusals = 1, LockAfterRefusal = found };

        Assert.False(await press.AskAsync(PowerVerbs.Shutdown));

        Assert.Equal(["poweroff"], press.System.Asked);
        Assert.Equal(1, press.StayedUp);
        Assert.Equal(heldBy, Assert.Single(press.Filed).HeldBy);
        Assert.Contains(why, press.Hub.Current.PressRefused, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_press_over_a_lock_that_has_stood_for_an_hour_is_answered_with_the_plug()
    {
        const string Stuck = "That has taken more than an hour, so it has probably got stuck. Unplug the frame "
            + "and plug it in again: that helps.";

        var press = new Press { Lock = Installing };
        Assert.False(await press.AskAsync(PowerVerbs.Shutdown));
        Assert.DoesNotContain("more than an hour", press.Hub.Current.PressRefused, StringComparison.Ordinal);

        // The hour goes by while the answer is on the screen. "Ask again in a few minutes. Do not unplug
        // it" is the wrong advice from then on, and nobody has to press again to be told so.
        press.TooLong = true;
        await press.LookAsync();

        var line = $"Not now — {Installing}. Nothing has been queued and nothing is waiting its turn. {Stuck}";
        Assert.Equal(line, press.Hub.Current.PressRefused);
        Assert.Equal(line, press.Recovery.Refusal?.Wire.Why);
        Assert.Equal(line, press.Recovery.LastRefusal);
        Assert.Single(press.Filed);

        // Except while a firmware write runs, which the plug would break.
        press.Writing = "a firmware write is running on the microphone unit";
        Assert.DoesNotContain("Unplug the frame", press.Recovery.Refusal?.Wire.Why, StringComparison.Ordinal);
        Assert.Contains("Do not unplug", press.Recovery.Refusal?.Wire.Why, StringComparison.Ordinal);
        press.Writing = null;

        // A press from then on hears it at once.
        Assert.False(await press.AskAsync(PowerVerbs.Restart));
        Assert.Equal(line, press.Hub.Current.PressRefused);

        Assert.DoesNotContain(
            "more than an hour",
            FrameRecovery.RefusalLine("a firmware write is running", FrameRefusal.FirmwareWrite, tooLong: true),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_press_that_goes_through_takes_the_answer_to_the_one_before_it_away()
    {
        var press = new Press { Lock = Installing };
        Assert.False(await press.AskAsync(PowerVerbs.Restart));

        // Sooner than the next look.
        press.Lock = null;
        Assert.True(await press.AskAsync(PowerVerbs.Restart));

        Assert.Null(press.Hub.Current.PressRefused);
        Assert.Null(press.Recovery.Refusal);
        Assert.Equal(1, press.Resets);
        Assert.Equal(["reboot"], press.System.Asked);
    }

    // -----------------------------------------------------------------------------------------
    // The restart into a new version
    // -----------------------------------------------------------------------------------------

    [Fact]
    public async Task The_agent_knows_for_exactly_as_long_as_it_lasts_that_it_is_changing_a_package()
    {
        // The new version starts by ending this process, and apt-get is a child of it.
        AptPackages? packages = null;
        var during = new List<string?>();
        packages = new AptPackages(new Watching(() => during.Add(packages!.Changing)));

        Assert.Null(packages.Changing);

        await packages.InstallAsync("labwc", Token);
        Assert.Null(packages.Changing);
        Assert.All(during, changing => Assert.Equal("labwc is being installed", changing));
        Assert.NotEmpty(during);

        during.Clear();
        await packages.PurgeAsync("cloud-init", Token);
        Assert.Null(packages.Changing);
        Assert.All(during, changing => Assert.Equal("cloud-init is being removed", changing));
        Assert.NotEmpty(during);

        // Also when it goes wrong, or no update would ever come in again.
        packages = new AptPackages(new Watching(() => throw new InvalidOperationException("no such program")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => packages.InstallAsync("labwc", Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => packages.PurgeAsync("labwc", Token));
        Assert.Null(packages.Changing);
    }

    /// <summary>What both screens of this frame show, the console as one line without its box.</summary>
    internal static (string Console, StageMessage Page) Screens(AgentStatus status, int rows = 60)
    {
        var console = AnsiText.Strip(StageRenderer.Render(status, DateTimeOffset.UnixEpoch, tick: 0, 120, rows, colour: false));

        return (
            string.Join(' ', console.Split([' ', '\n', '\r', '│', '║', '|'], StringSplitOptions.RemoveEmptyEntries)),
            BrowserStage.Compose(status, DateTimeOffset.UnixEpoch));
    }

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
    internal sealed class StubbornSystem(int refusals) : ISystemControl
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

    /// <summary>The two buttons of a stopped frame, wired as the host wires them.</summary>
    private sealed class Press
    {
        private readonly Lazy<StubbornSystem> _system;
        private readonly Lazy<FrameRecovery> _recovery;

        public Press()
        {
            _system = new(() => new StubbornSystem(Refusals));
            _recovery = new(() => new FrameRecovery(new FrameRecoveryServices
            {
                ResetBudgets = () =>
                {
                    Resets++;
                    return [];
                },
                SystemControl = System,
                Log = new RecordingLog(),
                GoDown = _ => null,
                StayUp = () => StayedUp++,
                Held = () => Writing,
                Locked = _ => Task.FromResult(System.Asked.Count > 0 ? LockAfterRefusal : Lock),
                TooLong = () => TooLong,
                Clock = Clock,
                Standing = refusal => Hub.Publish(status => status with { PressRefused = refusal?.Line }),
                OnRefused = (refusal, _) =>
                {
                    Filed.Add(refusal);
                    return ValueTask.CompletedTask;
                },
            }));
        }

        /// <summary>How many times systemd says no.</summary>
        public int Refusals { get; init; }

        /// <summary>What holds the machine up before systemd is asked for anything.</summary>
        public string? Lock { get; set; }

        /// <summary>What holds it up once systemd has been asked.</summary>
        public string? LockAfterRefusal { get; init; }

        /// <summary>Whether that has been so for more than an hour.</summary>
        public bool TooLong { get; set; }

        /// <summary>The firmware write that runs, or null.</summary>
        public string? Writing { get; set; }

        public ManualClock Clock { get; } = new() { Hold = true };

        public AgentStatusHub Hub { get; } = new(AgentStatusFactory.Starting() with
        {
            Resources =
            [
                new ResourceStatus
                {
                    Name = "agent.loop.screen-handover",
                    Kind = ResourceStatusKind.Escalated,
                    Delta = "expected hand over the screen, observed: it ended",
                    Attempts = 3,
                    AttemptBudget = 3,
                    Escalations = 1,
                },
            ],
        });

        public List<FrameRefusal> Filed { get; } = [];

        public int Resets { get; private set; }

        public int StayedUp { get; private set; }

        public StubbornSystem System => _system.Value;

        public FrameRecovery Recovery => _recovery.Value;

        public Task<bool> AskAsync(string verb) => verb == PowerVerbs.Restart
            ? Recovery.RestartAsync("Somebody at the frame", Token)
            : Recovery.ShutdownAsync("Somebody at the frame", Token);

        /// <summary>Lets the time to the next look go by, and waits until it has looked.</summary>
        public async Task LookAsync()
        {
            Assert.True(Clock.ReleaseOne());

            // Either it waits for its next look or it is done, and then it takes the answer away.
            while (Clock.HeldCount == 0 && Hub.Current.PressRefused is not null)
            {
                await Task.Delay(5, Token);
            }
        }
    }

    /// <summary>A machine on which every program succeeds, and somebody looks at each start.</summary>
    private sealed class Watching(Action onRun) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken)
        {
            onRun();
            return Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
        }
    }
}
