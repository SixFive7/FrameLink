using FrameLink.Agent.Hosting;
using FrameLink.Agent.Local;
using FrameLink.Agent.Reconcile;
using FrameLink.Agent.Resources;
using FrameLink.Agent.Stage;
using FrameLink.Agent.State;
using FrameLink.Agent.Supervise;

namespace FrameLink.Tests;

/// <summary>
/// <b>The two entries that own what is on the panel</b> (decision 96): <c>stage.screen-owner</c>
/// and <c>stage.page-rendered</c>.
/// </summary>
/// <remarks>
/// Both have a fast loop beside them, so testing an entry alone would test the half that cannot go
/// wrong. <see cref="LivingRoom"/> runs all of it in simulated time: the shipping screen handover
/// every two seconds, the shipping browser stage every five, the shipping reconcile loop when it is
/// due, over one card and one login session that comes and goes, through as many boots as it takes.
/// </remarks>
public sealed class AgentStageResourcesTests
{
    [Fact]
    public async Task A_page_that_never_renders_stops_the_frame_after_three_restarts()
    {
        using var frame = new LivingRoom { PageRenders = _ => false };

        await frame.LiveForAsync(TimeSpan.FromHours(1));

        // Three restarts, and then it is over. It used to try every two minutes for as long as the
        // frame had power, and the Fleet Manager reported it healthy throughout.
        Assert.Equal(3, frame.Reboots);
        Assert.True(frame.Loop.HasStopped);
        Assert.Equal(3, frame.LedgerOf(PageRenderedResource.ResourceName).Attempts);
        Assert.True(frame.RowOf(PageRenderedResource.ResourceName).Kind.HasGivenUp());

        // And the panel says so, in the agent's own terminal, with the page's name on it.
        Assert.Equal(TtyTerminal.AgentTerminal, frame.Terminals.Active);
        Assert.Equal(ReconcileVoice.StoppedHeadline, ReconcileVoice.Headline(frame.Hub.Current));
        Assert.StartsWith(
            PageRenderedResource.ResourceName + " failed after 3 tries",
            ReconcileVoice.StoppedLine(frame.Hub.Current),
            StringComparison.Ordinal);

        // Stopped is stopped: no session is started behind that screen either, and nothing
        // "repairs" the login that is being held down on purpose.
        var sessions = frame.SessionsStarted;
        await frame.LiveForAsync(TimeSpan.FromHours(1));
        Assert.Equal(3, frame.Reboots);
        Assert.Equal(sessions, frame.SessionsStarted);
        Assert.Equal(TtyTerminal.AgentTerminal, frame.Terminals.Active);
        Assert.Equal(0, frame.Login.Acts);
    }

    [Fact]
    public async Task A_page_that_comes_back_after_a_restart_leaves_nothing_behind()
    {
        using var frame = new LivingRoom { PageRenders = session => session.Boot > 0 };

        await frame.LiveForAsync(TimeSpan.FromMinutes(30));

        Assert.Equal(1, frame.Reboots);
        Assert.Equal(PassResult.Converged, frame.Last.Result);
        Assert.Equal(ResourceStatusKind.InSync, frame.RowOf(PageRenderedResource.ResourceName).Kind);
        Assert.Equal(0, frame.LedgerOf(PageRenderedResource.ResourceName).Attempts);
        Assert.False(frame.LedgerOf(PageRenderedResource.ResourceName).Unproven);
        Assert.Equal(TtyTerminal.ProductTerminal, frame.Terminals.Active);
        Assert.True(frame.Hub.Current.ProductRuns);
    }

    [Fact]
    public async Task A_page_that_was_only_slow_costs_no_restart()
    {
        // The second look the stage takes by itself, which is what it keeps from before. A frame
        // that is busy right after a boot is just as busy after the next one, so going straight to
        // a restart would turn one slow start into three.
        using var frame = new LivingRoom { PageRenders = session => session.Number > 0 };

        await frame.LiveForAsync(TimeSpan.FromMinutes(30));

        Assert.Equal(0, frame.Reboots);
        Assert.Equal(1, frame.Stage.Teardowns);
        Assert.Equal(PassResult.Converged, frame.Last.Result);
        Assert.True(frame.Hub.Current.ProductRuns);
    }

    [Fact]
    public async Task Somebody_who_asks_for_another_try_gets_one()
    {
        using var frame = new LivingRoom { PageRenders = _ => false };
        await frame.LiveForAsync(TimeSpan.FromHours(1));
        Assert.True(frame.Loop.HasStopped);

        frame.PageRenders = _ => true;
        Assert.Equal([PageRenderedResource.ResourceName], frame.Loop.ResetExhaustedBudgets());
        await frame.LiveForAsync(TimeSpan.FromMinutes(15));

        // The session was being held down, so the only way back is a restart, and the entry that
        // held it is the one that asks for it.
        Assert.Equal(4, frame.Reboots);
        Assert.False(frame.Loop.HasStopped);
        Assert.True(frame.Hub.Current.ProductRuns);
        Assert.Equal(TtyTerminal.ProductTerminal, frame.Terminals.Active);
    }

    [Fact]
    public async Task The_photos_are_never_announced_over_a_page_that_is_not_there()
    {
        using var frame = new LivingRoom { PageRenders = _ => false };
        var claims = new List<string>();

        frame.EverySecond = () =>
        {
            if (frame.Stage.Phase is BrowserStagePhase.TornDown && frame.Hub.Current.ProductRuns)
            {
                claims.Add($"{frame.Clock.UtcNow:T}: {ReconcileVoice.Headline(frame.Hub.Current)}");
            }
        };

        await frame.LiveForAsync(TimeSpan.FromMinutes(40));

        Assert.True(frame.Reboots > 0);
        Assert.Empty(claims);
    }

    [Fact]
    public async Task Each_counts_as_a_check_in_order_exactly_while_it_is()
    {
        // What the restart allowance measures a frame's progress by.
        using var well = new LivingRoom();
        await well.LiveForAsync(TimeSpan.FromMinutes(10));
        Assert.Equal(well.Rows, well.InOrder[^1]);

        using var pageless = new LivingRoom { PageRenders = _ => false };
        await pageless.LiveForAsync(TimeSpan.FromHours(1));
        Assert.NotEqual(ResourceStatusKind.InSync, pageless.RowOf(PageRenderedResource.ResourceName).Kind);
        Assert.InRange(pageless.InOrder[^1], 0, pageless.Rows - 1);
        Assert.Equal(pageless.RowsInOrder, pageless.InOrder[^1]);

        using var stuck = new LivingRoom { PanelIsStuck = true };
        await stuck.LiveForAsync(TimeSpan.FromHours(1));
        Assert.NotEqual(ResourceStatusKind.InSync, stuck.RowOf(ScreenOwnerResource.ResourceName).Kind);
        Assert.InRange(stuck.InOrder[^1], 0, stuck.Rows - 1);
        Assert.Equal(stuck.RowsInOrder, stuck.InOrder[^1]);
    }

    [Fact]
    public async Task Restarting_the_agent_does_not_put_the_repair_screen_up()
    {
        using var frame = new LivingRoom();
        await frame.LiveForAsync(TimeSpan.FromMinutes(10));
        Assert.True(frame.Hub.Current.ProductRuns);

        // Every update does this: a new process beside a browser that never stopped. The page has
        // not said anything to this process yet, and that is not a fault.
        frame.AgentRestarts();
        await frame.PassAsync();

        Assert.Equal(ResourceStatusKind.InSync, frame.RowOf(PageRenderedResource.ResourceName).Kind);
        Assert.False(frame.Hub.Current.Drifted);
        Assert.Equal(0, frame.Reboots);
    }

    [Fact]
    public async Task A_page_that_still_has_time_does_not_count_as_a_repair_that_worked()
    {
        // The trap this entry was built around. Straight after the restart the page is due and not
        // late, so there is nothing wrong to report. Reading that as "the restart helped" would
        // forget the attempt, and a frame that can never render would restart itself for ever at
        // "attempt 1 of 3".
        using var frame = new LivingRoom { PageRenders = _ => false };
        while (frame.Reboots == 0)
        {
            await frame.LiveForAsync(TimeSpan.FromSeconds(30));
        }

        await frame.LiveForAsync(TimeSpan.FromSeconds(45));

        Assert.Equal(BrowserStagePhase.Awaiting, frame.Stage.Phase);
        Assert.True(frame.LedgerOf(PageRenderedResource.ResourceName).Unproven);
        Assert.Equal(1, frame.Reboots);
    }

    [Fact]
    public async Task A_panel_stuck_on_the_wrong_terminal_is_repaired_and_then_reported()
    {
        using var frame = new LivingRoom { PanelIsStuck = true };

        await frame.LiveForAsync(TimeSpan.FromHours(1));

        // The kernel takes every request and performs none of them. That used to be one line in
        // the journal of a frame that called itself healthy.
        Assert.Equal(3, frame.Reboots);
        Assert.True(frame.Loop.HasStopped);

        var row = frame.RowOf(ScreenOwnerResource.ResourceName);
        Assert.True(row.Kind.HasGivenUp());
        Assert.Contains("tty8 in front", row.Delta, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_healthy_evening_costs_nothing()
    {
        using var frame = new LivingRoom();

        await frame.LiveForAsync(TimeSpan.FromHours(4));

        Assert.Equal(0, frame.Reboots);
        Assert.Equal(PassResult.Converged, frame.Last.Result);
        Assert.Equal(0, frame.Stage.Teardowns);
        Assert.Equal(TtyTerminal.ProductTerminal, frame.Terminals.Active);
    }

    [Fact]
    public async Task Somebody_logged_in_on_another_terminal_is_not_a_fault()
    {
        using var frame = new LivingRoom();
        await frame.LiveForAsync(TimeSpan.FromMinutes(10));

        frame.Terminals.Active = 2;
        await frame.LiveForAsync(TimeSpan.FromHours(1));

        Assert.Equal(0, frame.Reboots);
        Assert.Equal(2, frame.Terminals.Active);
        Assert.Equal(ResourceStatusKind.InSync, frame.RowOf(ScreenOwnerResource.ResourceName).Kind);
    }

    [Fact]
    public async Task A_machine_without_consoles_has_no_wrong_screen()
    {
        var terminals = new RecordingVirtualTerminals { Active = null, Accepts = false };
        using var screen = new ScreenHandover(terminals, new ScriptedProcessRunner(), new ManualClock());
        await screen.ReconcileAsync(TestContext.Current.CancellationToken);

        var observation = await new ScreenOwnerResource(screen).ObserveAsync(TestContext.Current.CancellationToken);

        Assert.Equal(ObservationOutcome.InSync, observation.Outcome);
        Assert.Contains("no virtual consoles", observation.Observed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_kernel_that_refuses_to_switch_is_a_fault_at_once()
    {
        var terminals = new RecordingVirtualTerminals(TtyTerminal.ProductTerminal) { Accepts = false };
        using var screen = new ScreenHandover(terminals, new ScriptedProcessRunner(), new ManualClock());
        await screen.ReconcileAsync(TestContext.Current.CancellationToken);

        var observation = await new ScreenOwnerResource(screen).ObserveAsync(TestContext.Current.CancellationToken);

        Assert.Equal(ObservationOutcome.Drifted, observation.Outcome);
        Assert.Contains("refuses to switch", observation.Observed, StringComparison.Ordinal);
    }

    /// <summary>One login session, as the test decides whether its page renders.</summary>
    /// <param name="Boot">How many times the machine had gone down before it.</param>
    /// <param name="Number">How many sessions there were before it, over every boot.</param>
    internal readonly record struct Session(int Boot, int Number);

    /// <summary>A frame on a shelf: one card, one panel, one login session, and the real agent.</summary>
    private sealed class LivingRoom : IDisposable
    {
        private readonly TemporaryStore _card = new();

        private DateTimeOffset _nextLook;
        private DateTimeOffset _nextTick;
        private DateTimeOffset _nextPass;
        private Desktop _desktop = null!;

        public LivingRoom()
        {
            Login = new LoginResource(this);
            Boot(machineBooted: true);
        }

        public Func<Session, bool> PageRenders { get; set; } = _ => true;

        /// <summary>
        /// The kernel takes every request to switch and performs none, with the agent's text in front.
        /// </summary>
        public bool PanelIsStuck
        {
            get;
            init
            {
                // The first boot is already under way when an object initialiser gets here.
                field = value;
                Terminals.Active = TtyTerminal.AgentTerminal;
            }
        }

        public Action? EverySecond { get; set; }

        public ManualClock Clock { get; } = new();

        public RecordingLog Log { get; } = new();

        /// <summary>The entry that owns the unit the teardown stops.</summary>
        public LoginResource Login { get; }

        public int Reboots { get; private set; }

        public int SessionsStarted { get; private set; }

        public RecordingVirtualTerminals Terminals { get; private set; } = null!;

        public AgentStatusHub Hub { get; private set; } = null!;

        public ScreenHandover Screen { get; private set; } = null!;

        public BrowserStage Stage { get; private set; } = null!;

        public ReconcileLoop Loop { get; private set; } = null!;

        public ReconcileJournal Journal { get; private set; } = null!;

        public LocalChannel Channel { get; private set; } = null!;

        public PassOutcome Last { get; private set; } = null!;

        /// <summary>How many checks each pass said were in order.</summary>
        public List<int> InOrder { get; } = [];

        public int Rows => Last.Statuses.Count;

        public int RowsInOrder => Last.Statuses.Count(status => status.Kind is ResourceStatusKind.InSync);

        public ResourceStatus RowOf(string name) => ReconcileHarness.StatusOf(Last, name);

        public ResourceLedgerEntry LedgerOf(string name) => ReconcileJournal.EntryFor(Journal.Read(), name);

        public void AgentRestarts() => Boot(machineBooted: false);

        public async Task LiveForAsync(TimeSpan duration)
        {
            var until = Clock.UtcNow + duration;
            var token = TestContext.Current.CancellationToken;

            while (Clock.UtcNow < until)
            {
                // Set here and not at construction, so an object initialiser is in time for it.
                Terminals.Completes = !PanelIsStuck;
                _desktop.Step(Clock.UtcNow);

                if (Clock.UtcNow >= _nextLook)
                {
                    await Screen.ReconcileAsync(token);
                    _nextLook = Clock.UtcNow + Screen.PollInterval;
                }

                if (Clock.UtcNow >= _nextTick)
                {
                    await Stage.TickAsync(token);
                    _nextTick = Clock.UtcNow + TimeSpan.FromSeconds(5);
                }

                if (Clock.UtcNow >= _nextPass)
                {
                    await PassAsync();
                }

                EverySecond?.Invoke();
                Clock.UtcNow += TimeSpan.FromSeconds(1);
            }
        }

        public async Task PassAsync()
        {
            Last = await Loop.RunPassAsync(TestContext.Current.CancellationToken);

            if (Last.Result is PassResult.Restarting)
            {
                Reboots++;
                Clock.UtcNow += TimeSpan.FromSeconds(30);
                Boot(machineBooted: true);
                return;
            }

            var ordinary = Clock.UtcNow + new ReconcileOptions().PassInterval;
            _nextPass = Last.NextAttemptUtc is { } next && next < ordinary ? next : ordinary;
        }

        public void Dispose()
        {
            Stage.Detach();
            Screen.Dispose();
            _card.Dispose();
        }

        private void Boot(bool machineBooted)
        {
            if (Stage is not null)
            {
                Stage.Detach();
                Screen.Dispose();
            }

            Channel = new LocalChannel();
            Hub = new AgentStatusHub(AgentStatusFactory.Green());
            Journal = new ReconcileJournal(_card.Store, Log);

            if (machineBooted)
            {
                // The text of a stuck panel is on the agent's terminal, where start-up put it.
                Terminals = new RecordingVirtualTerminals(
                    PanelIsStuck || Reboots > 0 ? TtyTerminal.AgentTerminal : TtyTerminal.ProductTerminal);
                _desktop = new Desktop(this);
                _desktop.Start(Clock.UtcNow);
            }

            var interlock = new SupervisionInterlock();

            BrowserStage? stage = null;
            Screen = new ScreenHandover(
                Terminals,
                _desktop.Processes,
                Clock,
                Log,
                () => stage?.Phase ?? BrowserStagePhase.Console);

            Stage = stage = new BrowserStage(new BrowserStageServices
            {
                Channel = Channel,
                Session = _desktop,
                SystemControl = _desktop,
                Hub = Hub,
                Telemetry = new RecordingTelemetry(),
                Clock = Clock,
                Log = Log,
                Interlock = interlock,
                Screen = Screen,
            });

            Loop = new ReconcileLoop(new ReconcileServices
            {
                Graph = new ResourceGraph(
                [
                    InPlace(DisplayPanelOverlayResource.ResourceName),
                    new ScreenOwnerResource(Screen),
                    InPlace(PackageResource.Prefix + "labwc"),
                    InPlace(PackageResource.Prefix + "chromium"),
                    Login,
                    InPlace(LocalOriginResource.ResourceName),
                    new PageRenderedResource(() => stage),
                ]),
                Interlock = interlock,
                Journal = Journal,
                Boot = _desktop.BootId,
                Reboots = new GoingDown(),
                InOrder = InOrder.Add,
                Countdown = new RebootCountdown(Clock),
                Telemetry = new RecordingTelemetry(),
                Hub = Hub,
                Clock = Clock,
                Log = Log,
                Options = new ReconcileOptions { Countdown = TimeSpan.Zero, AttemptBudget = 3 },
            });

            _nextLook = Clock.UtcNow;
            _nextTick = Clock.UtcNow;
            _nextPass = Clock.UtcNow + TimeSpan.FromSeconds(10);
        }

        private static ScriptedResource InPlace(string name) => new(name, "there", "there");

        /// <summary>The machine under the agent: the login, the compositor, the browser, the page.</summary>
        private sealed class Desktop(LivingRoom frame) : IUserSession, ISystemControl
        {
            private DateTimeOffset? _since;
            private Session _session;

            public ScriptedProcessRunner Processes { get; } = new();

            public MutableBootIdentity BootId { get; } = new($"boot-{frame.Reboots}");

            public string UserName => "framelink";

            public string HomeDirectory => "/home/framelink";

            public bool LoginIsUp => _since is not null;

            private bool BrowserIsUp { get; set; }

            public void Start(DateTimeOffset now)
            {
                _since = now;
                _session = new Session(frame.Reboots, frame.SessionsStarted++);
            }

            /// <summary>Lets the session get as far as it is by now, and the page say so.</summary>
            public void Step(DateTimeOffset now)
            {
                if (_since is not { } since)
                {
                    return;
                }

                Processes.CompositorRunning = now - since >= TimeSpan.FromSeconds(5);
                BrowserIsUp = now - since >= TimeSpan.FromSeconds(10);

                if (now - since >= TimeSpan.FromSeconds(18) && frame.PageRenders(_session))
                {
                    frame.Channel.Receive(new PageMessage { Kind = PageMessage.KindHello }, now);
                }
            }

            public Task<SystemControlResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
            {
                switch (string.Join(' ', arguments))
                {
                    case "stop " + BrowserStage.GettyUnitName:
                        _since = null;
                        BrowserIsUp = false;
                        Processes.CompositorRunning = false;
                        break;
                    case "start " + BrowserStage.GettyUnitName:
                        Start(frame.Clock.UtcNow);
                        break;
                    default:
                        Assert.Fail($"unexpected systemctl {string.Join(' ', arguments)}");
                        break;
                }

                return Task.FromResult(new SystemControlResult(true, string.Empty));
            }

            public Task<ProcessResult> RunAsync(
                string executable,
                IReadOnlyList<string> arguments,
                CancellationToken cancellationToken)
            {
                if (arguments.Contains("is-active"))
                {
                    return Task.FromResult(new ProcessResult(BrowserIsUp ? 0 : 3, BrowserIsUp ? "active" : "inactive", string.Empty));
                }

                Assert.Contains("stop", arguments);
                BrowserIsUp = false;
                return Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
            }

            public Task GiveToUserAsync(string path, CancellationToken cancellationToken) => Task.CompletedTask;

            public Task<SessionReadiness> ReadinessAsync(CancellationToken cancellationToken) =>
                Task.FromResult(SessionReadiness.Up);
        }

        /// <summary>A reboot that really ends the process, which is what every frame does.</summary>
        private sealed class GoingDown : IRebootBoundary
        {
            public Task<RebootOutcome> CrossAsync(RebootRequest request, CancellationToken cancellationToken) =>
                Task.FromResult(new RebootOutcome(RebootCrossing.Restarting));
        }

        /// <summary><c>boot.autologin.getty-tty1</c> as the teardown sees it: the unit it stops.</summary>
        internal sealed class LoginResource(LivingRoom frame) : IResource
        {
            public string Name => ConsoleAutologinResource.ResourceName;

            public string Detected => "Nobody is logged in.";

            public string WhyItMatters => "Because this is a test.";

            public int Acts { get; private set; }

            public ValueTask<ResourceObservation> ObserveAsync(CancellationToken cancellationToken) =>
                ValueTask.FromResult(new ResourceObservation(
                    frame._desktop.LoginIsUp,
                    "active",
                    frame._desktop.LoginIsUp ? "active" : "inactive"));

            public ValueTask<ResourceAction> ActAsync(CancellationToken cancellationToken)
            {
                Acts++;
                return ValueTask.FromResult(new ResourceAction("start the login", "Logging in."));
            }
        }
    }
}
