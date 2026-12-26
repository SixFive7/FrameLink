using System.Globalization;
using FrameLink.Agent.Hosting;
using FrameLink.Agent.Reconcile;
using FrameLink.Agent.Stage;

namespace FrameLink.Agent.Resources;

/// <summary>
/// <c>stage.screen-owner</c>: the panel shows whichever of its two pictures it should be showing.
/// </summary>
/// <remarks>
/// <para>
/// <b>The entry owns the truth, and the loop beside it owns the speed</b> (decision 96).
/// <see cref="ScreenHandover"/> still looks every two seconds and still switches by itself, because
/// a pass runs every five minutes and five minutes is how long a blank panel would stay in
/// somebody's living room after a compositor died. It also still runs once at start-up, before any
/// pass, so that the first thing painted lands on a screen somebody can see. What neither of those
/// could do is fail out loud: a panel stuck on the wrong terminal wrote one line in the journal and
/// the frame went on reporting itself healthy, with a login prompt where the photos should be.
/// </para>
/// <para>
/// <b>So this asks the kernel, never the loop's memory.</b> What should be in front is decided by
/// the same expression the loop uses (<see cref="ScreenHandover.Decide"/>), and what is in front is
/// read from <c>/sys</c> at that moment. A switch that is still under way is not a fault: the loop
/// is given all the time its own settings allow it (<see cref="ScreenHandover.MayTake"/>) before
/// the wrong terminal counts as drift.
/// </para>
/// <para>
/// <b>Two states are nobody's fault and must not reboot a frame.</b> A machine without virtual
/// consoles has nothing to switch and is in sync. Somebody who brought another terminal forward at
/// the keyboard is holding the panel on purpose (§5.5), and the frame waits for them like the loop
/// does.
/// </para>
/// </remarks>
public sealed class ScreenOwnerResource : IResource
{
    /// <summary>The resource id.</summary>
    public const string ResourceName = "stage.screen-owner";

    private readonly ScreenHandover? _screen;

    /// <summary>Creates the resource.</summary>
    /// <param name="screen">
    /// What moves the panel, or null where a catalog is built without one.
    /// </param>
    public ScreenOwnerResource(ScreenHandover? screen) => _screen = screen;

    /// <inheritdoc/>
    public string Name => ResourceName;

    /// <summary>
    /// The panel itself: until its overlay has been written there is no picture to be the wrong one.
    /// </summary>
    public IReadOnlyList<string> DependsOn => [DisplayPanelOverlayResource.ResourceName];

    /// <inheritdoc/>
    public string Detected => "This frame's screen is showing the wrong picture.";

    /// <inheritdoc/>
    public string WhyItMatters =>
        "You would be looking at a login prompt or an empty screen instead of what this frame wants to show you.";

    /// <inheritdoc/>
    public async ValueTask<ResourceObservation> ObserveAsync(CancellationToken cancellationToken)
    {
        if (_screen is null)
        {
            return new ResourceObservation(
                true,
                "the right terminal in front",
                "nothing here switches the screen, so there is nothing to put right");
        }

        ScreenReading reading;

        try
        {
            reading = await _screen.LookAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ProcessTimeoutException exception)
        {
            // Silence is no answer and so no fault: nothing is known about the panel, and a restart
            // would be spent on a slow pgrep (decision 107). What was last known goes on standing.
            // Reported as waiting, the row would take the photos away for that one pgrep and name the
            // Fleet Manager as what this frame waits for.
            return ResourceObservation.Standing("the right terminal in front", exception.Message);
        }

        var expected = string.Create(
            CultureInfo.InvariantCulture,
            $"tty{reading.WantedTerminal} in front, {(reading.Wanted is ScreenOwner.Product ? "with the desktop on it" : "with the agent's own text on it")}");

        return reading.State switch
        {
            ScreenState.Right => new ResourceObservation(true, expected, InFront(reading)),
            ScreenState.NoConsoles => new ResourceObservation(
                true,
                expected,
                "this machine has no virtual consoles, so there is nothing to switch"),
            ScreenState.SomebodyElse => ResourceObservation.Standing(
                expected,
                $"{InFront(reading)}, because somebody chose it at the keyboard; it is left to them"),
            ScreenState.Switching => ResourceObservation.Standing(
                expected,
                $"{InFront(reading)}, and the switch is under way"),
            _ => new ResourceObservation(false, expected, reading.CanSwitch
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"{InFront(reading)}, for {(int)reading.WrongFor.TotalSeconds} s already")
                : $"{InFront(reading)}, and the kernel refuses to switch"),
        };
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One switch, asked for the way the loop asks for it, and then §2.4's reboot. The switch alone
    /// has by now been tried every few seconds without success; what is new is the restart, which
    /// ends whatever was holding the panel.
    /// </remarks>
    public async ValueTask<ResourceAction> ActAsync(CancellationToken cancellationToken)
    {
        if (_screen is null)
        {
            return new ResourceAction("nothing here switches the screen", "There is no screen to put right.");
        }

        var reading = await _screen.LookAsync(cancellationToken).ConfigureAwait(false);
        var switched = await _screen.SwitchAsync(reading.Wanted, cancellationToken).ConfigureAwait(false);

        return new ResourceAction(
            string.Create(
                CultureInfo.InvariantCulture,
                $"bring tty{reading.WantedTerminal} to the front{(switched ? string.Empty : " (it did not come)")}"),
            "Putting the right picture back on this frame's screen.");
    }

    private static string InFront(ScreenReading reading) => reading.Foreground is { } terminal
        ? string.Create(CultureInfo.InvariantCulture, $"tty{terminal} in front")
        : "the kernel does not say which terminal is in front";
}

/// <summary>
/// <c>stage.page-rendered</c>: the page the browser opened has said that it is on the screen.
/// </summary>
/// <remarks>
/// <para>
/// <b>Every other check in the browser block can pass while the panel is white.</b> labwc is up,
/// the unit reports <c>active</c>, the process has all its arguments, and the page is an empty
/// rectangle. Only the page can say it rendered, and until this entry existed the frame heard that
/// it had not and told nobody but its own screen.
/// </para>
/// <para>
/// <b>§2.7's fallback rule is split along the line between a reflex and a repair</b> (decision 96).
/// The reflex stays in <see cref="BrowserStage"/>, which looks every five seconds: it takes a page
/// that did not render off the screen within its deadline, puts the explanation there instead, and
/// tries the session once more by itself. It has to be fast, and it touches four units that other
/// entries own, under the window that keeps those entries from calling it drift. The repair is
/// here. When the second page fails as well the stage stops trying and holds the session down, this
/// entry reports the drift, and from there on it is a fault like any other: a restart, a look at
/// what came back, three tries, and then a frame that has stopped and says so. What it replaces is
/// a loop that tried every two minutes for ever.
/// </para>
/// <para>
/// <b>The verdict comes minutes after the boot that it is about.</b> Right after a restart there is
/// no browser yet, and then a page that still has time. Neither proves anything, so the attempt
/// stays unjudged (<see cref="ResourceLedgerEntry.Unproven"/>) until the page has rendered or has
/// failed twice.
/// </para>
/// <para>
/// <b>It waits for the programs and for the page's own address, and for nothing the teardown takes
/// down.</b> An entry that depended on the running browser, on labwc or on the login behind them
/// would be blocked by exactly the session it has to bring back, and the frame would sit on its
/// explanation for ever.
/// </para>
/// </remarks>
public sealed class PageRenderedResource : IResource
{
    /// <summary>The resource id.</summary>
    public const string ResourceName = "stage.page-rendered";

    private const string Expected = "the page has said that it is on the screen";

    private readonly Func<BrowserStage?> _stage;

    /// <summary>Creates the resource.</summary>
    /// <param name="stage">
    /// The stage that waits for the page. Late, because it is built after the catalog.
    /// </param>
    public PageRenderedResource(Func<BrowserStage?> stage)
    {
        ArgumentNullException.ThrowIfNull(stage);
        _stage = stage;
    }

    /// <inheritdoc/>
    public string Name => ResourceName;

    /// <inheritdoc/>
    public IReadOnlyList<string> DependsOn =>
    [
        PackageResource.Prefix + "labwc",
        PackageResource.Prefix + "chromium",
        LocalOriginResource.ResourceName,
    ];

    /// <inheritdoc/>
    public string Detected => "The screen came up but nothing was drawn on it.";

    /// <inheritdoc/>
    public string WhyItMatters => "You would be looking at an empty screen instead of your photos.";

    /// <inheritdoc/>
    public async ValueTask<ResourceObservation> ObserveAsync(CancellationToken cancellationToken)
    {
        if (_stage() is not { } stage)
        {
            return ResourceObservation.Unevaluable(Expected, "nothing is waiting for a page here");
        }

        PageReading reading;

        try
        {
            reading = await stage.LookAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ProcessTimeoutException exception)
        {
            // One slow systemctl says nothing about a page that was on the screen a moment ago.
            return ResourceObservation.Standing(Expected, exception.Message);
        }

        return reading.State switch
        {
            PageState.Rendered => new ResourceObservation(true, Expected, reading.Observed),

            // In sync as far as anybody can know, because nothing is late. Reported as waiting it
            // would put the repair screen up for half a minute after every restart of the agent,
            // on a frame with nothing wrong with it.
            PageState.Due => ResourceObservation.Standing(Expected, reading.Observed),
            PageState.Failed => new ResourceObservation(false, Expected, reading.Observed),
            _ => ResourceObservation.Unevaluable(Expected, reading.Observed),
        };
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The restart that follows every Act is the whole repair here: the compositor, the browser and
    /// its profile, which lives in memory, and the page all begin again from nothing. So what is
    /// left to do before it is to make sure that the explanation, and the countdown under it, are
    /// what the panel shows meanwhile.
    /// </remarks>
    public async ValueTask<ResourceAction> ActAsync(CancellationToken cancellationToken)
    {
        if (_stage() is { } stage)
        {
            await stage.KeepExplainingAsync(cancellationToken).ConfigureAwait(false);
        }

        return new ResourceAction(
            "restart the frame, so that labwc, Chromium and the page all start from nothing",
            "Starting this frame again, because an empty screen came up twice in a row.");
    }
}
