using FrameLink.Agent.Firmware;
using FrameLink.Agent.Reconcile;
using FrameLink.Agent.Resources;

namespace FrameLink.Tests;

/// <summary>
/// <b>A yes gets its write, and an authorisation from afar is taken in once</b> (decision 104).
/// </summary>
/// <remarks>The frame is <see cref="FlashFixture"/>'s, so nothing here writes firmware.</remarks>
public sealed class AgentFirmwareOrderTests
{
    private const string Device = "TEST-DEVICE";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // -------------------------------------------------------------------------------------------
    // The write goes first
    // -------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_yes_is_carried_out_before_a_repair_that_would_restart_the_frame()
    {
        // The page went blank while the question stood. Its repair stands earlier in the catalog and
        // ends in a restart, and the yes lives in this process alone: the frame used to restart, forget
        // the yes and ask again.
        using var fixture = new FlashFixture();
        await fixture.ReadyToFlashAsync();
        fixture.Authorise(approved: false);
        var flash = fixture.Flash();
        var page = new Page();
        using var loop = Loop(fixture, flash, page);

        Assert.Equal(PassResult.Escalated, (await loop.PassAsync()).Result);
        await flash.PrepareAsync(Token);

        page.Drawn = false;
        Assert.True(fixture.HoldTheScreen());
        await loop.PassAsync();

        Assert.Equal(1, Writes(fixture));
        Assert.Equal(0, page.Acts);
        Assert.Equal(fixture.Authorisation, fixture.Consumed);

        // The page has its turn right after.
        await loop.PassAsync();

        Assert.Equal(1, page.Acts);
    }

    [Fact]
    public async Task A_write_that_has_to_wait_holds_nothing_else_up()
    {
        using var fixture = new FlashFixture();
        await fixture.ReadyToFlashAsync();
        fixture.Authorise();
        fixture.CallActive = true;
        var flash = fixture.Flash();
        var page = new Page { Drawn = false };
        using var loop = Loop(fixture, flash, page);

        await loop.PassAsync();

        Assert.Equal(0, Writes(fixture));
        Assert.Equal(1, page.Acts);
    }

    [Theory]
    [InlineData("a call")]
    [InlineData("an update")]
    public async Task A_write_that_only_waited_does_not_restart_the_frame(string what)
    {
        // The look at the write finds the frame free, and then something else is first. The write is
        // left, and the restart that follows every change used to come all the same and lose the yes.
        using var fixture = new FlashFixture();
        await fixture.ReadyToFlashAsync();
        fixture.Authorise(approved: false);
        var flash = fixture.Flash();
        using var loop = Loop(fixture, flash, new Page(), beforeTheWrite: () =>
        {
            if (what == "a call")
            {
                fixture.CallActive = true;
            }
            else
            {
                // While the unit is being read, which is past the look at what is waiting.
                fixture.Processes.Before = _ =>
                {
                    fixture.Processes.Before = null;
                    Assert.Null(fixture.Window().GoDown("This frame is about to restart into a new version"));
                };
            }
        });

        Assert.Equal(PassResult.Escalated, (await loop.PassAsync()).Result);
        await flash.PrepareAsync(Token);
        Assert.True(fixture.HoldTheScreen());

        var waited = await loop.PassAsync();

        Assert.Equal(0, Writes(fixture));
        Assert.Empty(loop.Boundary.Crossings);
        Assert.True(flash.YesStands, "the yes was lost");
        Assert.All(waited.Statuses, row => Assert.Equal(ResourceStatusKind.InSync, row.Kind));
        Assert.Null(loop.Journal.Read().Pending);
        Assert.Equal(loop.Clock.UtcNow + new ReconcileOptions().UnevaluableRecheck, waited.NextAttemptUtc);

        // The call is over, or the update came to nothing, and the write goes on where it was.
        fixture.CallActive = false;
        fixture.Window().StayUp();
        await loop.PassAsync();

        Assert.Equal(1, Writes(fixture));
        Assert.Equal(fixture.Authorisation, fixture.Consumed);
    }

    [Fact]
    public async Task Only_a_persons_yes_for_the_write_that_is_outstanding_goes_first()
    {
        using var fixture = new FlashFixture();
        await fixture.ReadyToFlashAsync();
        var flash = fixture.Flash();
        Assert.False(flash.YesStands, "nothing is authorised");

        fixture.Authorise(approved: false);
        Assert.False(flash.YesStands, "nobody has answered");

        fixture.Approval.Approve(fixture.Authorisation, "somebody at the frame");
        Assert.True(flash.YesStands);

        fixture.Authorise("another ticket", approved: false);
        Assert.False(flash.YesStands, "the yes was for another write");

        // Taken from the settings and still there after a restart, so there is no yes to lose and no
        // reason to change the order in which a frame is set up.
        fixture.AuthoriseUnattended(Device);
        Assert.Null(await flash.PrepareAsync(Token));
        Assert.Equal(fixture.Authorisation, fixture.Approval.ApprovedFor);
        Assert.False(flash.YesStands, "an authorisation from afar is not a yes");
    }

    [Fact]
    public void A_step_that_goes_first_brings_all_it_needs_and_changes_nothing_else()
    {
        using var files = new TemporaryFiles();
        var graph = DeviceCatalog.BuildGraph(AgentResourceGraphTests.Context(files));

        var order = graph.OrderedWithFirst(ArrayFlashWriteResource.ResourceName);
        var at = order.Select((resource, index) => (resource.Name, index)).ToDictionary(row => row.Name, row => row.index);

        Assert.Equal(graph.Count, at.Count);
        Assert.All(order, resource => Assert.All(
            graph.DependenciesOf(resource),
            needed => Assert.True(at[needed] < at[resource.Name], $"{resource.Name} stands before {needed}")));

        // The version gate stays the first of all, and nothing the write does without is left ahead
        // of it.
        Assert.Equal(0, at[AgentVersionResource.ResourceName]);
        Assert.True(at[ArrayFlashWriteResource.ResourceName] < at[PageRenderedResource.ResourceName]);

        Assert.Equal(graph.Ordered, graph.OrderedWithFirst(null));
        Assert.Equal(graph.Ordered, graph.OrderedWithFirst("a step this build does not have"));
    }

    // -------------------------------------------------------------------------------------------
    // An authorisation from afar
    // -------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_unattended_authorisation_waits_quietly_on_a_frame_that_stopped_on_another_step()
    {
        using var fixture = new FlashFixture();
        await fixture.ReadyToFlashAsync();
        fixture.AuthoriseUnattended(Device);
        fixture.Turn = new ArrayFlashTurn(false, "audio.something");
        var flash = fixture.Flash();

        await RunForAnHourAsync(fixture, flash);

        // Every approval wrote the journal to the card and started a pass, and every look started the
        // control tool five times, once a minute for as long as the frame stood still.
        Assert.Null(fixture.Approval.ApprovedFor);
        Assert.Equal(0, fixture.Agreements);
        Assert.Empty(fixture.Processes.Commands);

        // Said to the Fleet Manager once, by the name of the step that is in the way.
        Assert.Contains("audio.something", Assert.Single(fixture.Telemetry.Events).Summary, StringComparison.Ordinal);

        // And taken in as soon as that step is in order.
        fixture.Turn = new ArrayFlashTurn(false, null);
        await RunForAnHourAsync(fixture, flash);

        Assert.Equal(fixture.Authorisation, fixture.Approval.ApprovedFor);
        Assert.Null(fixture.Consumed);
    }

    [Fact]
    public async Task The_pass_that_writes_is_not_stopped_by_what_the_pass_before_it_found()
    {
        // The rows still say that the frame has stopped, because the pass that is running now has not
        // published its own yet. A refusal here would cost the step an attempt and the frame a reboot.
        using var fixture = new FlashFixture();
        await fixture.ReadyToFlashAsync();
        fixture.AuthoriseUnattended(Device);
        fixture.Turn = new ArrayFlashTurn(false, "audio.something");

        Assert.True((await fixture.Flash().TickAsync(Token)).Flashed);
        Assert.Equal(0, fixture.Agreements);
    }

    [Fact]
    public async Task An_unattended_authorisation_does_not_empty_the_count_of_reboots_at_every_boot()
    {
        // The limit of 120 reboots in six hours is the last thing between a frame and an endless
        // chain of them. An approval used to reset it, and an unattended one was given at every boot.
        using var fixture = new FlashFixture();
        await fixture.ReadyToFlashAsync();
        fixture.AuthoriseUnattended(Device);
        fixture.Turn = new ArrayFlashTurn(false, null);

        using var loop = Loop(fixture, fixture.Flash(), new Page());
        loop.Journal.Update(state => state with { Reboots = [loop.Clock.UtcNow, loop.Clock.UtcNow] });

        for (var boot = 0; boot < 3; boot++)
        {
            fixture.RestartApproval();
            Assert.Null(await fixture.Flash().PrepareAsync(Token));
        }

        Assert.Equal(2, loop.Journal.Read().Reboots.Count);

        // A frame that did stop for the question is still set going again, once.
        fixture.RestartApproval();
        fixture.Turn = new ArrayFlashTurn(true, null);
        await fixture.Flash().PrepareAsync(Token);

        Assert.Equal(1, fixture.Agreements);
        Assert.Empty(loop.Journal.Read().Reboots);
    }

    private static int Writes(FlashFixture fixture) => fixture.Processes.Commands.Count(
        line => line.StartsWith(ArrayFirmwareFlash.DfuUtil, StringComparison.Ordinal));

    private static async Task RunForAnHourAsync(FlashFixture fixture, ArrayFirmwareFlash flash)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var until = fixture.Clock.UtcNow + TimeSpan.FromHours(1);

        fixture.Clock.OnDelay = clock =>
        {
            if (clock.UtcNow > until)
            {
                stop.Cancel();
            }
        };

        await flash.RunAsync(stop.Token);
    }

    /// <summary>A pass over the page and the last two steps of the firmware, wired as the host does.</summary>
    private static ReconcileHarness Loop(
        FlashFixture fixture, ArrayFirmwareFlash flash, Page page, Action? beforeTheWrite = null)
    {
        var loop = new ReconcileHarness(
            page, new Loose(fixture.Consent()), new Loose(fixture.Written(flash), beforeTheWrite))
        {
            First = () => flash.YesStands ? ArrayFlashWriteResource.ResourceName : null,
        };

        fixture.OnAgreed = _ => loop.Loop.ResetBudget(ArrayFlashConsentResource.ResourceName);
        return loop;
    }

    /// <summary>The check of the page, with a page that can be made blank.</summary>
    private sealed class Page : IResource
    {
        public string Name => "stage.page";

        public string Detected => "The page is blank.";

        public string WhyItMatters => "Because nobody sees anything.";

        public bool Drawn { get; set; } = true;

        public int Acts { get; private set; }

        public ValueTask<ResourceObservation> ObserveAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(new ResourceObservation(Drawn, "drawn", Drawn ? "drawn" : "blank"));

        public ValueTask<ResourceAction> ActAsync(CancellationToken cancellationToken)
        {
            Acts++;
            return ValueTask.FromResult(new ResourceAction("start it again", "Starting the page again."));
        }
    }

    /// <summary>A step without the steps it needs, which are not what is looked at here.</summary>
    private sealed class Loose(IResource inner, Action? beforeTheFirstAct = null) : IResource
    {
        public string Name => inner.Name;

        public bool IsGate => inner.IsGate;

        public string Detected => inner.Detected;

        public string WhyItMatters => inner.WhyItMatters;

        public ValueTask<ResourceObservation> ObserveAsync(CancellationToken cancellationToken) =>
            inner.ObserveAsync(cancellationToken);

        public ValueTask<ResourceAction> ActAsync(CancellationToken cancellationToken)
        {
            beforeTheFirstAct?.Invoke();
            beforeTheFirstAct = null;
            return inner.ActAsync(cancellationToken);
        }
    }
}
