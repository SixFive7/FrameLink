using FrameLink.Agent.Reconcile;
using FrameLink.Agent.Stage;
using FrameLink.Agent.State;

namespace FrameLink.Tests;

/// <summary>
/// <b>A frame says that all is well when it has looked and found it so</b> (decision 107).
/// </summary>
/// <remarks>
/// The console of an emulated frame said "Everything is working" and "photos are showing" above a row
/// that read <c>pkg.labwc attempt 1 of 3</c>, through a whole installation and again after the restart.
/// The end of a pass was the only moment at which a drift reached the headline.
/// </remarks>
public sealed class AgentRepairingScreenTests
{
    private static readonly DateTimeOffset When = new(2026, 12, 26, 8, 0, 0, TimeSpan.Zero);

    private static ReconcileOptions Options => new()
    {
        Countdown = TimeSpan.FromSeconds(5),
        AttemptBudget = 3,
    };

    private static ReconcileJournalState Green => new() { FirstInSyncUtc = When };

    [Fact]
    public async Task While_a_check_is_being_repaired_neither_screen_says_that_all_is_well()
    {
        var seen = new List<string>();
        ReconcileHarness? harness = null;

        var resource = new Looked("pkg.labwc", () => Look("act"));
        using var cleared = new ReconcileHarness(Options, resource);
        harness = cleared;
        harness.Hub.Publish(_ => AgentStatusFactory.Green());

        // A frame that has been in order before counts down to a restart.
        harness.Journal.Update(_ => Green);
        harness.Clock.OnDelay = _ => Look("countdown");
        harness.Boundary.OnBoot = (_, _) =>
        {
            Look("restart");
            return Task.CompletedTask;
        };

        Assert.True(harness.Hub.Current.ProductRuns);

        await harness.ConvergeAsync();

        Assert.Equal(["act", "countdown", "restart"], seen.Distinct());

        // And when all is well it says so.
        Assert.True(harness.Hub.Current.ProductRuns);
        Assert.Contains("photos are showing", Console(harness.Hub.Current), StringComparison.Ordinal);

        void Look(string moment)
        {
            var status = harness!.Hub.Current;
            var console = Console(status);
            var page = BrowserStage.Compose(status, harness.Clock.UtcNow);

            Assert.DoesNotContain("Everything is working", console, StringComparison.Ordinal);
            Assert.DoesNotContain("photos are showing", console, StringComparison.Ordinal);
            Assert.Contains(ReconcileVoice.RepairingHeadline, console, StringComparison.Ordinal);
            Assert.Equal(ReconcileVoice.RepairingHeadline, page.Headline);
            Assert.False(page.ProductRuns, "the photos cover the repair");

            seen.Add(moment);
        }
    }

    [Fact]
    public async Task A_repair_that_only_waited_gives_the_screen_back_before_the_rest_of_the_walk()
    {
        // A firmware write waits for a call that has just begun, and the call must not stand behind a
        // repair screen until ninety other checks have been looked at.
        var during = new List<bool>();
        var after = new List<bool>();
        ReconcileHarness? harness = null;

        var waits = new Looked("firmware.written", () => during.Add(harness!.Hub.Current.ProductRuns)) { Waits = true };
        var next = new Looked("next", () => { }) { OnLook = () => after.Add(harness!.Hub.Current.ProductRuns) };

        using var cleared = new ReconcileHarness(Options, waits, next);
        harness = cleared;
        harness.Hub.Publish(_ => AgentStatusFactory.Green());

        await harness.PassAsync();

        Assert.Equal([false], during);
        Assert.True(after[0]);
    }

    [Fact]
    public void A_frame_that_restarts_halfway_a_repair_does_not_begin_by_saying_that_all_is_well()
    {
        const int Budget = 3;

        var pending = new PendingApply
        {
            Resource = "pkg.labwc",
            Attempt = 1,
            Expected = "installed",
            Change = "installed labwc",
            BootId = "boot-1",
            WrittenUtc = When,
        };

        Assert.False(ReconcileLoop.HasOpenRepairs(Green, Budget));
        Assert.True(ReconcileLoop.HasOpenRepairs(new ReconcileJournalState(), Budget), "it has never been in order");
        Assert.True(ReconcileLoop.HasOpenRepairs(Green with { Pending = pending }, Budget));

        // Between two attempts, and after somebody asked it to try again.
        Assert.True(Open(new ResourceLedgerEntry { Resource = "pkg.labwc", Attempts = 1 }));
        Assert.True(Open(new ResourceLedgerEntry { Resource = "pkg.labwc", Escalations = 1 }));

        // Repaired and holding since.
        Assert.False(Open(new ResourceLedgerEntry { Resource = "pkg.labwc", Reversions = 1, HeldSinceUtc = When }));

        // A loop of the agent runs again once the frame has restarted, unless it has given up.
        Assert.False(Open(new ResourceLedgerEntry { Resource = "agent.loop.supervision", Attempts = 1 }));
        Assert.True(Open(new ResourceLedgerEntry { Resource = "agent.loop.supervision", Attempts = 3, Escalations = 1 }));

        static bool Open(ResourceLedgerEntry entry) =>
            ReconcileLoop.HasOpenRepairs(Green with { Ledger = [entry] }, Budget);
    }

    private static string Console(AgentStatus status) =>
        AnsiText.Strip(StageRenderer.Render(status, When, tick: 0, 100, 40, colour: false));

    /// <summary>Something that is wrong until it is repaired, and lets the test look on.</summary>
    private sealed class Looked(string name, Action onAct) : IResource
    {
        private bool _done;

        public bool Waits { get; init; }

        public Action? OnLook { get; init; }

        public string Name => name;

        public string Detected => $"{name} is not there.";

        public string WhyItMatters => "The photos need it.";

        public ValueTask<ResourceObservation> ObserveAsync(CancellationToken cancellationToken)
        {
            OnLook?.Invoke();
            return ValueTask.FromResult(new ResourceObservation(_done, "there", _done ? "there" : "missing"));
        }

        public ValueTask<ResourceAction> ActAsync(CancellationToken cancellationToken)
        {
            onAct();
            _done = true;
            return ValueTask.FromResult(new ResourceAction($"made {name}", $"Making {name}.") { Waited = Waits });
        }
    }
}
