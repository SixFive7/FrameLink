using FrameLink.Agent.Firmware;
using System.Text.Json.Serialization;

namespace FrameLink.Agent.Local;

/// <summary>What the page sends the agent over the local channel.</summary>
/// <remarks>
/// Deliberately tiny. This is not a second control protocol — §4.1's four channels are the wire
/// contract and they run over the socket to the Fleet Manager. What travels here is the two facts
/// nothing else on the frame can know: that the page is alive, and what configuration it is
/// actually using.
/// </remarks>
public sealed record PageMessage
{
    /// <summary>The page has loaded and is rendering.</summary>
    public const string KindHello = "hello";

    /// <summary>The page is still rendering. The liveness heartbeat of §2.10.</summary>
    public const string KindAlive = "alive";

    /// <summary>A call has ended — the event trigger for the camera recycle (§2.10).</summary>
    public const string KindCallEnded = "call-ended";

    /// <summary>Somebody pressed "Reboot now" on the repair screen (§2.7 item 4).</summary>
    public const string KindRebootNow = "reboot-now";

    /// <summary>
    /// Somebody pressed "Try again" on the repair screen — §2.5 rung 5, decision 72.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The frame's own half of §2.5 rung 3's retry, for the person standing in front of it rather
    /// than the operator holding a Fleet Manager. It carries no arguments on purpose: the press
    /// means <i>everything that gave up, try again</i>, which is the device-wide form
    /// <see cref="Protocol.RetryRequest"/> already spells as a null resource. Naming a resource
    /// would require the page to know which one, and the person pressing it does not care.
    /// </para>
    /// <para>
    /// <b>It resets the budget through the same path the Fleet Manager's retry uses.</b> There is
    /// one reset in the agent with two callers, so a retry pressed at the frame and a retry pressed
    /// in a browser two hundred kilometres away cannot come to mean different things.
    /// </para>
    /// </remarks>
    public const string KindRetry = "retry";

    /// <summary>
    /// Somebody pressed <b>Restart and try again</b> on the stopped screen.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The operator's second button, and it is a stronger verb than <see cref="KindRetry"/>.</b>
    /// A retry resets the attempt budget and lets the next ordinary pass pick it up; this resets the
    /// budget <i>and</i> restarts the frame, which is what the operator specified: "reboot -> forces
    /// a new retry". It is the same reset with a reboot after it, not a second recovery path.
    /// </para>
    /// <para>
    /// <see cref="KindRetry"/> stays handled because a page can outlive the agent that served it
    /// (§2.10's page-freshness rule exists for exactly that), and a stale page pressing the old
    /// button must still clear the budget rather than doing nothing.
    /// </para>
    /// </remarks>
    public const string KindRestart = "restart";

    /// <summary>
    /// Somebody pressed <b>Shut down</b> on the stopped screen.
    /// </summary>
    /// <remarks>
    /// <b>"Stops everything", in the operator's words.</b> It is the only affordance in the product
    /// that ends with the frame off, and it exists because the alternative a household reaches for
    /// is the wall socket — which is a write-cache and an SD card away from a frame that does not
    /// come back. Nothing schedules it, nothing retries it, and no timer produces it.
    /// </remarks>
    public const string KindShutdown = "shutdown";

    /// <summary>
    /// Somebody at the frame took whatever the firmware screen was offering (decision 91).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>One kind for both meanings, and the meaning is the screen's rather than the message's.</b>
    /// The same press means <i>Yes</i> under the asking screen and <i>OK, put this away</i> under a
    /// finished one, and which it is is decided by what the agent currently has on the panel. The
    /// press also says which screen it was made on (<see cref="Screen"/>), and the agent drops one
    /// that was made on another: a finger that was reaching for <i>OK</i> as the question came up
    /// must not have agreed to a write.
    /// </para>
    /// <para>
    /// The question's other answer, <i>Shut down</i>, is <see cref="KindShutdown"/> and nothing new:
    /// it switches the frame off exactly as the same button does on the stopped screen.
    /// </para>
    /// <para>
    /// It is the browser's half of a gesture the console takes as a hold, and both land on the same
    /// method for the same reason §2.5 rung 5's retry has one reset with three callers.
    /// </para>
    /// </remarks>
    public const string KindArrayFlash = "array-flash";

    /// <summary>Which of the kinds above this is.</summary>
    public required string Kind { get; init; }

    /// <summary>
    /// Which firmware screen a <see cref="KindArrayFlash"/> press was made on, by
    /// <see cref="StageMessage.FlashPhase"/>'s name.
    /// </summary>
    /// <remarks>
    /// Null from a page that predates the field. Such a press may still put an outcome away, and it
    /// never agrees to a write.
    /// </remarks>
    public string? Screen { get; init; }

    /// <summary>The LiveKit identity the app is configured with.</summary>
    public string? Identity { get; init; }

    /// <summary>The room the app is configured with.</summary>
    public string? Room { get; init; }

    /// <summary>The LiveKit address the app is configured with.</summary>
    public string? LivekitUrl { get; init; }

    /// <summary>The slideshow URL the app is configured with.</summary>
    public string? ImmichKioskUrl { get; init; }

    /// <summary>Whether the app holds a token, never the token itself.</summary>
    /// <remarks>
    /// §2.3's <c>app.config.livekit-token</c> is marked <b>secret</b>. The agent already knows the
    /// token — it issued it — so the only thing the page can add is whether it received one, and
    /// sending the value back would put a credential in a message that is trivially logged.
    /// </remarks>
    public bool HasToken { get; init; }

    /// <summary>
    /// How long ago this document began loading, in milliseconds — the page's <c>performance.now()</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The one fact only the page can supply, and the fact the agent was missing.</b> A reconnect
    /// on this channel is indistinguishable from a page load at the socket layer, which is exactly
    /// how a frame came to report <i>"The page checked in after 0 s"</i> about a document served by
    /// an agent that had already exited. The socket is new; the document is not. This field says
    /// which.
    /// </para>
    /// <para>
    /// <b>Monotonic, and that matters on this hardware.</b> <c>performance.now()</c> counts from the
    /// document's own navigation and is unaffected by the clock stepping — which a Pi with no RTC
    /// does at every boot, the moment <c>systemd-timesyncd</c> answers. A wall-clock instant sent
    /// from the page would be compared against an agent whose clock had moved underneath it.
    /// </para>
    /// <para>
    /// Null from a page that predates the field, and <see cref="Supervise.PageFreshness"/> treats
    /// that as <i>unknown</i> rather than as stale: an agent must not refresh a page it has learned
    /// nothing about.
    /// </para>
    /// </remarks>
    public double? DocumentAgeMs { get; init; }

    /// <summary>Whether the product is in a call at this instant.</summary>
    /// <remarks>
    /// <para>
    /// <b>A level on every check-in, never an edge.</b> <see cref="KindCallEnded"/> is an edge and
    /// has to be, because it triggers the camera recycle at one instant; this is the state, and a
    /// state carried on every heartbeat cannot be lost the way a missed edge is lost for ever. It is
    /// also the signal <see cref="Supervise.Supervisor.CallActive"/> had no producer for — §2.10's
    /// "the daily restart stands down while a call is active" was, until this field, a rule with
    /// nothing to read.
    /// </para>
    /// <para>
    /// It is reported on change as well as on the heartbeat, so the agent's copy is milliseconds
    /// old rather than up to one heartbeat old. The page still holds the deciding vote on anything
    /// that would interrupt a call, because only the page cannot be out of date about itself.
    /// </para>
    /// </remarks>
    public bool InCall { get; init; }
}

/// <summary>What the agent pushes to the page — §2.7's repair screen, rendered in the browser.</summary>
public sealed record StageMessage
{
    /// <summary>Which rung of §2.6's ladder the device is on.</summary>
    /// <remarks>
    /// The rung and nothing else, which is honest and is why it is not what the page paints with:
    /// an adopted frame repairing itself is <c>InSync</c> here and <see cref="Accent"/> is amber.
    /// It stays because it is the one field that says what the <i>Fleet Manager</i> last answered.
    /// </remarks>
    public required string Condition { get; init; }

    /// <summary>Whether the product may run (§2.6).</summary>
    public required bool ProductRuns { get; init; }

    /// <summary>
    /// The accent the console paints this same frame with, by name (decision 83).
    /// </summary>
    /// <remarks>
    /// <b>Composed by the agent, never derived by the page.</b> One of <c>green</c>, <c>amber</c>,
    /// <c>blue</c>, <c>red</c> or <c>grey</c> — the name of the value
    /// <c>StagePalette.For(AgentStatus)</c> chose, so the colour on the panel is the same colour on
    /// the console whichever surface the frame is currently showing. A page that does not know the
    /// name renders its ordinary headline colour rather than guessing.
    /// </remarks>
    public string? Accent { get; init; }

    /// <summary>The ladder's headline, for a reader with no computer experience.</summary>
    public string? Headline { get; init; }

    /// <summary>The ladder's second line.</summary>
    public string? Detail { get; init; }

    /// <summary>§2.7 item 1 — what was detected.</summary>
    public string? Detected { get; init; }

    /// <summary>§2.7 item 2 — why it matters.</summary>
    public string? WhyItMatters { get; init; }

    /// <summary>What this frame waits for before it can restart, as a whole sentence, or null.</summary>
    public string? RestartWaits { get; init; }

    /// <summary>§2.7 item 3 — the exact change being made.</summary>
    public string? Action { get; init; }

    /// <summary>§2.7 item 3 — its plain-language gloss.</summary>
    public string? ActionGloss { get; init; }

    /// <summary>The resource being worked on.</summary>
    public string? Resource { get; init; }

    /// <summary>§2.7 item 5 — attempt number.</summary>
    public int Attempt { get; init; }

    /// <summary>§2.7 item 5 — the budget it counts against.</summary>
    public int AttemptBudget { get; init; }

    /// <summary>§2.7 item 4 — seconds left before the verifying reboot, when one is running.</summary>
    public int? CountdownSeconds { get; init; }

    /// <summary>The short device id, for bench matching (§3.3).</summary>
    public string? DeviceId { get; init; }

    /// <summary>
    /// §2.7 item 5 — <c>item x attempt 1 of 3</c>, or null when nothing is in progress.
    /// </summary>
    /// <remarks>
    /// A composed sentence rather than the page assembling one from <see cref="Resource"/>,
    /// <see cref="Attempt"/> and <see cref="AttemptBudget"/>. Those three stay for compatibility
    /// with a page that predates this, but the wording is decided once, in
    /// <see cref="State.ReconcileVoice"/>, so the browser and the console cannot say different
    /// things about the same frame.
    /// </remarks>
    public string? ProgressLine { get; init; }

    /// <summary>
    /// §2.7 item 7 — <c>item z failed after 3 tries, expected a but got b</c>, or null.
    /// </summary>
    /// <remarks>
    /// <b>Non-null is the page's whole signal that the frame has stopped.</b> It is what turns the
    /// attempt counter and its animation off and the retry button on, so a page that renders this
    /// field cannot show a stopped frame as a working one.
    /// </remarks>
    public string? StoppedLine { get; init; }

    /// <summary>Whether anybody has been told yet (§2.7 item 7), or null.</summary>
    public string? EscalationLine { get; init; }

    /// <summary>§2.7 item 8 — who to contact, present whenever the frame has given up.</summary>
    public string? ContactLine { get; init; }

    /// <summary>
    /// §2.7 item 9 — whether the restart-and-try-again button should be offered (decision 72).
    /// </summary>
    /// <remarks>
    /// True exactly when something has given up. A retry with a full budget already available
    /// would reset nothing and teach the person that the button does nothing, which is the same
    /// harm as a button that is not wired up.
    /// </remarks>
    public bool CanRetry { get; init; }

    /// <summary>Whether the second button — <b>shut down</b> — should be offered.</summary>
    /// <remarks>
    /// <b>It appears with the first and never on its own.</b> The two buttons are one decision the
    /// person is being asked to make: try again, or stop. Offering the off switch on a screen that
    /// was not asking anything would put a power-off on a working frame's photographs.
    /// </remarks>
    public bool CanShutdown { get; init; }

    /// <summary>The label on the restart button, worded once by the agent.</summary>
    public string? RestartLabel { get; init; }

    /// <summary>The label on the shutdown button, worded once by the agent.</summary>
    public string? ShutdownLabel { get; init; }

    /// <summary>
    /// The plain half of the stopped screen — the part a person with no computer experience acts
    /// on.
    /// </summary>
    /// <remarks>
    /// Composed in <see cref="State.ReconcileVoice"/> so the page and the console say the same
    /// thing, and a list rather than a paragraph so a surface can space the sentences apart.
    /// </remarks>
    public IReadOnlyList<string>? SupportPlain { get; init; }

    /// <summary>The technical block, one <c>key: value</c> pair per entry.</summary>
    /// <remarks>
    /// Rendered in a monospaced block and never wrapped into prose: this is the thing somebody
    /// photographs and sends on, and its shape is half of what makes it readable.
    /// </remarks>
    public IReadOnlyList<string>? SupportTechnical { get; init; }

    /// <summary>The heading above <see cref="SupportTechnical"/>.</summary>
    public string? TechnicalHeading { get; init; }

    /// <summary>
    /// §2.10's annotation, rendered only at fault level.
    /// </summary>
    /// <remarks>
    /// "Below fault level it is operator-facing only. At fault level it also renders on the frame
    /// as the small persistent overlay §2.6 gives <c>NoContact</c>." So this field is null for the
    /// ordinary case of a frame that restarted its browser once last night, and carries a sentence
    /// for a frame that is visibly blinking every ten minutes.
    /// </remarks>
    public string? SupervisionOverlay { get; init; }

    /// <summary>
    /// Which firmware screen the frame is showing, by name, or null (decision 91).
    /// </summary>
    /// <remarks>
    /// <b>Non-null is the page's whole signal that this frame overrides
    /// <see cref="ProductRuns"/>.</b> Every other narration field is hidden on a converged frame,
    /// because a converged frame is showing photographs and nothing needs saying. The one screen
    /// that must appear on a frame with nothing wrong with it is the one asking somebody not to
    /// unplug it for the next two minutes, so this field is checked before that, and the page
    /// renders these four fields and nothing else while it is set.
    /// </remarks>
    public string? FlashPhase { get; init; }

    /// <summary>The firmware screen's headline, already worded for a non-technical reader.</summary>
    public string? FlashHeadline { get; init; }

    /// <summary>Why the press that was just made under this screen did nothing, or null.</summary>
    /// <remarks>Drawn right under the headline: it is the answer to what somebody just did.</remarks>
    public string? FlashRefused { get; init; }

    /// <summary>What was detected and what would be written, on the question only.</summary>
    /// <remarks>
    /// Apart from the sentences, so that the page can draw them as a small table. They arrive
    /// labelled and worded by the agent, like everything else here.
    /// </remarks>
    public IReadOnlyList<ArrayFlashFact>? FlashFacts { get; init; }

    /// <summary>Its body, one sentence or one numbered step per entry.</summary>
    /// <remarks>
    /// A list rather than a paragraph because the recovery screen is a numbered gesture somebody
    /// performs with their hands, and a person following it needs to keep their place in it.
    /// </remarks>
    public IReadOnlyList<string>? FlashLines { get; init; }

    /// <summary>The label on the button this screen offers, or null when it offers none.</summary>
    /// <remarks>
    /// Null from the yes until the write is over. Those are the screens in this product with nothing
    /// a person may usefully do, and a button on them would invite exactly the interruption the
    /// whole feature exists to prevent. Null as well on a frame whose panel cannot be touched.
    /// </remarks>
    public string? FlashAffordance { get; init; }

    /// <summary>The label on the question's second button, which switches the frame off, or null.</summary>
    public string? FlashShutdown { get; init; }

    /// <summary>
    /// How full a progress bar should be drawn, from 0 to 1, or null when nothing is measurable.
    /// </summary>
    /// <remarks>
    /// <b>Null is a value with a meaning, not an absence.</b> Only the download stage of a firmware
    /// write has a quantity behind it; the unit committing the image to its own flash, resetting and
    /// coming back on the USB bus takes tens of seconds with nothing to measure. A page that drew an
    /// empty bar through those would say the write had gone backwards, and one that drew a full bar
    /// would say it had finished — so the page is required to draw the stage's name and no bar at
    /// all when this is null.
    /// </remarks>
    public double? FlashProgress { get; init; }

    /// <summary>Which stage of a write is running, by name, or null.</summary>
    /// <remarks>
    /// The stage's own name in the agent's spelling, for a page that wants to key an animation or a
    /// label off it. The <i>sentence</i> a person reads is already in <see cref="FlashLines"/>,
    /// worded once by the agent, and this is not a second copy of it.
    /// </remarks>
    public string? FlashStage { get; init; }

    /// <summary>
    /// An instruction to the product, rather than anything about the device's condition.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Null on every ordinary frame. It carries <c>toggle</c> when the call button is pressed —
    /// v1's <c>{"cmd":"toggle"}</c>, which used to arrive over a WebSocket server the GPIO daemon
    /// ran on <c>127.0.0.1:8889</c>. The catalog retires that port outright ("an internal detail of
    /// the v1 split between daemon and SPA; with both inside one binary there is no port"), so the
    /// press rides the one local origin the page is already connected to. It carries <c>hangup</c> when
    /// the button is pressed while this frame's own screen covers a call (decision 107).
    /// </para>
    /// <para>
    /// It carries <c>reload</c> when §2.10's page-refresh behaviour has found the running document
    /// to be one a previous agent served. That command is handled inside <c>frame-stage.js</c> and
    /// deliberately not re-broadcast as an app event: the whole point of a stale page is that the
    /// app on it may be the part that is out of date, and the file that must keep working when the
    /// rest does not is the file that has to act on this.
    /// </para>
    /// <para>
    /// It travels on a full, current stage frame rather than in a message of its own so that a page
    /// which does not understand commands still renders the truth instead of a default condition.
    /// </para>
    /// </remarks>
    public string? Command { get; init; }
}

/// <summary>The configuration document the app fetches from the local origin (§2.1).</summary>
/// <remarks>
/// Field-for-field the five keys of v1's <c>app/config.json</c>, because the app that reads it is
/// unchanged. What moved is where the values come from: the catalog's "Guide 10 step 2's
/// <c>config.json</c> file — superseded by Fleet-Manager-supplied values held in
/// <c>/var/lib/fl-agent</c>; the five fields survive as the five <c>app.config.*</c> resources."
/// </remarks>
public sealed record AppConfigDocument
{
    /// <summary>The frame's LiveKit participant identity.</summary>
    public required string Identity { get; init; }

    /// <summary>The room every household device joins.</summary>
    public required string Room { get; init; }

    /// <summary>The LiveKit WebSocket address.</summary>
    public required string LivekitUrl { get; init; }

    /// <summary>The slideshow URL, with its full display query string.</summary>
    public required string ImmichKioskUrl { get; init; }

    /// <summary>The LiveKit access token. <b>Secret.</b></summary>
    [JsonPropertyName("token")]
    public required string Token { get; init; }
}

/// <summary>What the page last told the agent it is using.</summary>
/// <param name="At">When it said so.</param>
/// <param name="Identity">Its LiveKit identity.</param>
/// <param name="Room">Its room.</param>
/// <param name="LivekitUrl">Its LiveKit address.</param>
/// <param name="ImmichKioskUrl">Its slideshow URL.</param>
/// <param name="HasToken">Whether it holds a token.</param>
public readonly record struct AppReport(
    DateTimeOffset At,
    string? Identity,
    string? Room,
    string? LivekitUrl,
    string? ImmichKioskUrl,
    bool HasToken);

/// <summary>
/// <b>The local channel</b> — the page's only way of saying it is alive, and the agent's only way
/// of putting §2.7's narration into the browser.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why silence here is the honest liveness signal (§2.10).</b> An OOM-killed renderer leaves an
/// "Aw, Snap!" tab while systemd still reports <c>chromium-kiosk.service</c> <c>active</c>, so
/// <c>Restart=</c> never fires and every unit-level check says the browser is fine. The page is
/// gone; only the page can say so. Measured on v1: a SIGKILLed renderer healed in exactly 90 s
/// against this signal.
/// </para>
/// <para>
/// <b>No sockets in here.</b> The channel is state and fan-out; <see cref="LocalOrigin"/> owns the
/// transport and registers a send delegate per connected page. That split is what lets the
/// liveness rule, the fallback rule and the whole of supervision be asserted without a listening
/// port, and it is the same seam discipline every other Linux surface in the agent has.
/// </para>
/// <para>
/// v1's equivalent was a WebSocket server on <c>127.0.0.1:8889</c> inside the GPIO daemon. The
/// catalog retires the port outright — "an internal detail of the v1 split between daemon and SPA;
/// with both inside one binary there is no port" — so this rides the one local origin instead, and
/// the browser sees one scheme, host and port for the app, the repair screen and the channel.
/// </para>
/// </remarks>
public sealed class LocalChannel
{
    private readonly Lock _gate = new();
    private readonly List<Peer> _peers = [];
    private long _checkIns;

    /// <summary>Raised when the page reports a call has ended (§2.10's event trigger).</summary>
    public event Action? CallEnded;

    /// <summary>Raised when somebody presses "Reboot now" on the repair screen (§2.7 item 4).</summary>
    public event Action? RebootRequested;

    /// <summary>Raised when somebody presses "Try again" at the frame (§2.5 rung 5).</summary>
    public event Action? RetryRequested;
    /// <summary>Raised when the page asks for the restart of §2.5 rung 5's two buttons.</summary>
    public event Action? RestartRequested;

    /// <summary>Raised when the page asks the frame to switch itself off.</summary>
    public event Action? ShutdownRequested;


    /// <summary>
    /// Raised when somebody at the frame answers the firmware screen (decision 91).
    /// </summary>
    /// <remarks>
    /// Carries the screen the press was made on and nothing else. What the press means is a property
    /// of what the agent has on the panel, and the name is what lets the agent see that the two are
    /// not the same screen.
    /// </remarks>
    public event Action<string?>? ArrayFlashAnswered;

    /// <summary>When the page last said anything at all.</summary>
    /// <remarks>
    /// Null until the first check-in of this process. That null is load-bearing for §2.7's
    /// fallback rule: "the page has never checked in" and "the page checked in and went quiet" are
    /// different faults, and only the first one means the browser never rendered.
    /// </remarks>
    public DateTimeOffset? LastCheckInUtc
    {
        get
        {
            lock (_gate)
            {
                return _lastCheckInUtc;
            }
        }
    }

    /// <summary>What the page last reported about its own configuration.</summary>
    public AppReport? LastReport
    {
        get
        {
            lock (_gate)
            {
                return _lastReport;
            }
        }
    }

    /// <summary>
    /// How long ago the running document began loading, as the page last reported it.
    /// </summary>
    /// <remarks>
    /// Null means the page has said nothing about it — either nothing has checked in yet, or what
    /// is running predates the field. Both are <i>unknown</i> and neither is evidence of staleness.
    /// </remarks>
    public TimeSpan? DocumentAge
    {
        get
        {
            lock (_gate)
            {
                return _documentAge;
            }
        }
    }

    /// <summary>Whether the product is in a call, as the page last reported.</summary>
    /// <remarks>
    /// False until a page says otherwise, which is the safe default in the direction that matters:
    /// the two behaviours that read this — the daily restart and the page refresh — are the ones
    /// that <i>defer</i> for a call, and a frame with no page at all has no call to protect.
    /// </remarks>
    public bool InCall
    {
        get
        {
            lock (_gate)
            {
                return _inCall;
            }
        }
    }

    /// <summary>How many pages are connected right now.</summary>
    public int Peers
    {
        get
        {
            lock (_gate)
            {
                return _peers.Count;
            }
        }
    }

    /// <summary>How many messages the page has sent since this process started.</summary>
    public long CheckIns => Interlocked.Read(ref _checkIns);

    private DateTimeOffset? _lastCheckInUtc;
    private AppReport? _lastReport;
    private TimeSpan? _documentAge;
    private bool _inCall;

    /// <summary>Registers a connected page. Disposing the handle unregisters it.</summary>
    public IDisposable Attach(Func<StageMessage, CancellationToken, Task> send)
    {
        ArgumentNullException.ThrowIfNull(send);

        var peer = new Peer(send);

        lock (_gate)
        {
            _peers.Add(peer);
        }

        return new Attachment(this, peer);
    }

    /// <summary>Records one message from the page.</summary>
    public void Receive(PageMessage message, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(message);

        lock (_gate)
        {
            _lastCheckInUtc = at;
            _inCall = message.InCall;

            // Only a reading that arrived replaces the last one. A page that stops reporting its
            // document age has not told us the document got younger, and letting a null overwrite a
            // real reading would turn "this page predates the field" into a fact about a page that
            // does not predate it.
            if (message.DocumentAgeMs is { } age and >= 0)
            {
                _documentAge = TimeSpan.FromMilliseconds(age);
            }

            if (message.Identity is not null
                || message.Room is not null
                || message.LivekitUrl is not null
                || message.ImmichKioskUrl is not null)
            {
                _lastReport = new AppReport(
                    at,
                    message.Identity,
                    message.Room,
                    message.LivekitUrl,
                    message.ImmichKioskUrl,
                    message.HasToken);
            }
        }

        Interlocked.Increment(ref _checkIns);

        switch (message.Kind)
        {
            case PageMessage.KindCallEnded:
                CallEnded?.Invoke();
                break;
            case PageMessage.KindRebootNow:
                RebootRequested?.Invoke();
                break;
            case PageMessage.KindRetry:
                RetryRequested?.Invoke();
                break;
            case PageMessage.KindRestart:
                RestartRequested?.Invoke();
                break;
            case PageMessage.KindShutdown:
                ShutdownRequested?.Invoke();
                break;
            case PageMessage.KindArrayFlash:
                ArrayFlashAnswered?.Invoke(message.Screen);
                break;
            default:
                break;
        }
    }

    /// <summary>
    /// Forgets every check-in, as if no page had ever connected.
    /// </summary>
    /// <remarks>
    /// Called when the graphical session is torn down (§2.7's fallback rule) and when it is
    /// brought back. Without it the next arming would measure its deadline against a check-in from
    /// the <i>previous</i> browser, and a session that never renders at all would look healthy on
    /// the strength of the one before it.
    /// </remarks>
    public void Forget()
    {
        lock (_gate)
        {
            _lastCheckInUtc = null;
            _lastReport = null;
            _documentAge = null;
            _inCall = false;
        }
    }

    /// <summary>Pushes one narration frame to every connected page.</summary>
    /// <remarks>
    /// A page whose send throws is dropped rather than retried. It is a browser that has gone
    /// away, and the liveness rule above is what notices — a send loop that kept trying would be
    /// the v1 LiveKit retry leak in a new place.
    /// </remarks>
    public async Task PublishAsync(StageMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        Peer[] peers;
        lock (_gate)
        {
            peers = [.. _peers];
        }

        foreach (var peer in peers)
        {
            try
            {
                await peer.Send(message, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is IOException
                or ObjectDisposedException
                or InvalidOperationException
                or System.Net.WebSockets.WebSocketException)
            {
                Detach(peer);
            }
        }
    }

    private void Detach(Peer peer)
    {
        lock (_gate)
        {
            _peers.Remove(peer);
        }
    }

    private sealed class Peer(Func<StageMessage, CancellationToken, Task> send)
    {
        public Func<StageMessage, CancellationToken, Task> Send { get; } = send;
    }

    private sealed class Attachment(LocalChannel channel, Peer peer) : IDisposable
    {
        private Peer? _peer = peer;

        public void Dispose()
        {
            var held = Interlocked.Exchange(ref _peer, null);
            if (held is not null)
            {
                channel.Detach(held);
            }
        }
    }
}
