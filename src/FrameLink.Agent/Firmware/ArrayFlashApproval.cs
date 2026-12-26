using System.Globalization;
using FrameLink.Agent.Hosting;
using FrameLink.Agent.Local;
using FrameLink.Agent.Reconcile;
using FrameLink.Agent.State;
using FrameLink.Protocol;

namespace FrameLink.Agent.Firmware;

/// <summary>What the frame's own screen is saying about a firmware write, if anything.</summary>
public enum ArrayFlashPhase
{
    /// <summary>Nothing to say. The ordinary state of every frame in the fleet.</summary>
    Idle,

    /// <summary>Somebody at the frame is being asked whether the write may start.</summary>
    Asking,

    /// <summary>Somebody said yes, and the write starts with this frame's next pass.</summary>
    Agreed,

    /// <summary><c>dfu-util</c> is running right now.</summary>
    Writing,

    /// <summary>The write finished and the array came back on the pinned firmware.</summary>
    Succeeded,

    /// <summary>The write finished and the array did not come back on the pinned firmware.</summary>
    Failed,

    // <b>A Wedged phase stood here and is named rather than left as a gap.</b> It was the screen
    // a frame showed when a write had begun and no microphone unit was on the bus at all: the
    // vendor's Safe Mode gesture, five numbered steps, for somebody to perform with their hands. It
    // went on 2026-08-24 with the whole of this project's Safe Mode support — see
    // <see cref="ArrayFlashVoice"/> for the account and for what it costs. A write that did not
    // finish now shows <see cref="Unfinished"/> whether or not the unit came back, because the one
    // thing this frame can honestly say about either case is that it cannot tell.

    /// <summary>A write began and did not finish.</summary>
    Unfinished,
}

/// <summary>One thing the question states as a fact, such as what was found.</summary>
/// <param name="Label">What it is about, in two words at most: the console has eleven columns for it.</param>
/// <param name="Value">What was read, or what would be written.</param>
/// <remarks>
/// <b>Kept apart from the sentences because it is the half that is measured.</b> The operator asked
/// for the screen to say <i>what hardware is detected, what firmware is detected, and what it wants
/// to do</i>. Those are the only names and numbers on any of these screens, and a surface draws them
/// as a small table so that somebody can check them over the telephone.
/// </remarks>
public sealed record ArrayFlashFact(string Label, string Value);

/// <summary>
/// What the frame's screen shows about a firmware write — the whole of it, composed once.
/// </summary>
/// <remarks>
/// <para>
/// <b>Sentences rather than facts, and that is deliberate.</b> §2.7's two stages have to say the
/// same thing about the same frame, and decision 83 records what happens when each surface composes
/// its own version of a state: they disagree, and the one nobody is looking at is the one that is
/// wrong. So the wording is decided in <see cref="ArrayFlashVoice"/>, carried here, and each medium
/// only renders it — the console in a box on <c>/dev/tty8</c>, the browser in a full-screen overlay.
/// </para>
/// <para>
/// <b>The lines are a list because the recovery gesture is a list.</b> Every other screen in this
/// product is a headline and two or three sentences; the one screen that has to be followed with
/// somebody's hands on the hardware is five numbered steps, and flattening those into a paragraph
/// is how a person loses their place half way through holding a button down.
/// </para>
/// </remarks>
public sealed record ArrayFlashPrompt
{
    /// <summary>Which screen this is.</summary>
    public required ArrayFlashPhase Phase { get; init; }

    /// <summary>The one sentence somebody reads from across the room.</summary>
    public required string Headline { get; init; }

    /// <summary>The body, one sentence or one numbered step per entry.</summary>
    public required IReadOnlyList<string> Lines { get; init; }

    /// <summary>What was detected and what would be written, on the question and nowhere else.</summary>
    public IReadOnlyList<ArrayFlashFact> Facts { get; init; } = [];

    /// <summary>
    /// The label on the affordance this screen offers, or null when it offers none.
    /// </summary>
    /// <remarks>
    /// Null from the yes until the write is over: those are the screens in this product with nothing
    /// a person may usefully do, and drawing a button on them would invite exactly the interruption
    /// the whole feature exists to prevent. Null as well on a frame whose panel cannot be touched.
    /// </remarks>
    public string? Affordance { get; init; }

    /// <summary>The label on the question's second answer, which switches the frame off, or null.</summary>
    public string? ShutdownLabel { get; init; }

    /// <summary>How long a finger has to stay on the panel to take that affordance.</summary>
    public TimeSpan Hold { get; init; } = ArrayFlashApproval.ApprovalHold;

    /// <summary>Whether this screen may be answered on this frame's own touchscreen.</summary>
    public bool Answerable { get; init; }

    /// <summary>Whether the accent should read as a refusal rather than as work in progress.</summary>
    public bool Alarming { get; init; }

    /// <summary>
    /// How far a write in flight has got, or null on every screen that is not one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Carried beside the sentences rather than folded into them</b>, because the two surfaces
    /// draw it differently and neither may compose it. The frame's own screen draws a bar with the
    /// stage named underneath, the Fleet Manager draws a bar with the byte count beside it, and both
    /// need the numbers rather than a sentence containing them — while the <i>words</i> around the
    /// bar stay where every other word on these screens is decided, in
    /// <see cref="ArrayFlashVoice"/>.
    /// </para>
    /// <para>
    /// Null on <see cref="ArrayFlashPhase.Writing"/> too, for the instant between the screen going
    /// up and the first reading arriving — which is why every surface treats it as optional rather
    /// than as something a writing screen is guaranteed to have.
    /// </para>
    /// </remarks>
    public ArrayFlashProgress? Progress { get; init; }

    /// <summary>Everything on this screen as one string, so two screens can be compared.</summary>
    /// <remarks>
    /// <b>A record's generated equality is the wrong instrument here, and quietly so.</b>
    /// <see cref="Lines"/> is a list, and the compiler compares it by reference — so two screens
    /// carrying identical sentences are unequal whenever they were built by two calls, which is
    /// every call. Publishing on that would repaint the console and re-send the page a frame on
    /// every tick for as long as a question is up, for a screen whose whole content is fixed. This
    /// is what <see cref="ArrayFlashApproval"/> compares instead.
    /// </remarks>
    public string Signature => string.Join(
        Environment.NewLine,
        [
            Phase.ToString(),
            Headline,
            Affordance ?? string.Empty,
            ShutdownLabel ?? string.Empty,
            Alarming.ToString(),
            Progress?.Signature ?? string.Empty,
            .. Facts.Select(fact => fact.Label + "=" + fact.Value),
            .. Lines,
        ]);
}

/// <summary>
/// <b>Every word this product says to the person standing in front of a frame about a firmware
/// write</b>, and the register it says them in.
/// </summary>
/// <remarks>
/// <para>
/// <b>The reader is a family member, not an administrator.</b> The rule this repository applies to
/// the plain-language blocks of a build guide — write for somebody with practically no computer
/// experience — is the register here, and it is load-bearing rather than stylistic. The only
/// mitigation that exists for mains loss during a DFU write is a human being who knows not to unplug
/// the frame, and a person who does not understand the sentence cannot act on it. So no sentence
/// carries a version number, a <c>dfu-util</c> or a digest: there is a microphone, it is being
/// updated, it must not lose power, and it takes about two minutes. The question also states what
/// was found and what would be written, as the operator asked, and it does so in a table of its own
/// (<see cref="ArrayFlashFact"/>) that nobody has to understand in order to answer.
/// </para>
/// <para>
/// <b>What each screen must contain is fixed by what it is for.</b> The asking screen names the
/// consequence of getting it wrong in the plainest words available — <i>the microphone can be
/// broken for good</i> — because a warning that hedges is a warning nobody weighs. The writing
/// screen repeats <i>do not unplug</i> for as long as the write lasts, because the person who agreed
/// to it two minutes ago may not be the person who walks past it now. Both completion screens lead
/// with <b>it is now safe to unplug</b>, because the frame asked somebody to stand guard and owes
/// them the moment they are released.
/// </para>
/// <para>
/// <b>There is no recovery screen any more, and its removal is the largest thing on this page.</b>
/// A screen used to stand here for an array that would not enumerate: the vendor's Safe Mode
/// gesture — power off, hold Mute, power on, watch for the blinking red LED — five numbered steps
/// written on the panel because the panel is the surface that still works when the microphone does
/// not. On 2026-08-24 the operator dropped this project's support for Safe Mode entirely: no
/// runbook, no on-screen instructions, no wedged-board detection. A board that has stopped
/// presenting itself over USB goes back to the maintainer.
/// <br/><br/>
/// <b>What that costs, said once and not argued.</b> Safe Mode is firmware in the board's Factory
/// partition that no DFU write can touch, and it is the <i>only</i> route back from a board that
/// has stopped enumerating — which is exactly the state in which the agent's own write cannot help,
/// because that write detaches a working device into DFU mode and there is no working device. After
/// this change the software has no recovery path for that state at all.
/// <br/><br/>
/// <b>The knowledge was not deleted.</b> <c>reference/xvf3800-recovery-model.md</c> is the measured
/// record — what Safe Mode is, what the Factory partition guarantees, what every recovery route
/// actually costs — and it stands unchanged. What went is the product's support for the procedure,
/// not the finding behind it.
/// </para>
/// </remarks>
public static class ArrayFlashVoice
{
    /// <summary>Roughly how long a write takes, in the only unit that helps here.</summary>
    /// <remarks>
    /// Upstream reports the write at about thirty seconds and this repository has never measured
    /// one, so the screen says <i>about two minutes</i> — deliberately generous. A person told two
    /// minutes who waits one is relieved; a person told thirty seconds who waits ninety starts
    /// wondering whether it has hung, and the thing they reach for when they wonder that is the plug.
    /// </remarks>
    public const string Duration = "about two minutes";

    /// <summary>The label on the question's yes.</summary>
    public const string YesButton = "Yes";

    /// <summary>The asking screen — the one decision only a human can make.</summary>
    /// <remarks>
    /// <b>Two answers and no way to put it off, which is the operator's shape.</b> There is no
    /// "later": the frame does nothing else until somebody chooses, so the screen says that instead
    /// of leaving a person to wonder why the photographs are gone. It also says what each answer
    /// does, because the second one leaves the frame off until somebody comes to it.
    /// </remarks>
    /// <param name="answerable">Whether somebody can answer on this frame's own screen.</param>
    /// <param name="contact">Who looks after the frame, for the screen that cannot be answered.</param>
    /// <param name="facts">What was detected and what would be written.</param>
    public static ArrayFlashPrompt Asking(
        bool answerable,
        OperatorContact? contact,
        IReadOnlyList<ArrayFlashFact>? facts = null) => new()
    {
        Phase = ArrayFlashPhase.Asking,
        Headline = "May this frame update its microphone now?",
        Facts = facts ?? [],
        Lines =
        [
            "Somebody who looks after your frames has asked for this update. It takes " + Duration + ".",
            "Do not unplug the frame and do not switch it off while the update runs. If the power goes off "
                + "part-way, the microphone can be broken for good, and somebody will have to come and repair it.",
            "Your photos and everything else on the frame are safe either way.",
            .. answerable
                ? (string[])
                [
                    "This question stays here until somebody chooses, and the frame does nothing else until then.",
                    YesButton + " starts the update. " + ReconcileVoice.ShutdownButton + " switches the frame off. It "
                        + "stays off until somebody unplugs it and plugs it in again, and then it asks this again.",
                ]
                :
                [
                    "This frame's screen cannot be touched, so nobody can answer here. The person who looks after "
                        + "your frames can answer from the Fleet Manager. Nothing is written before that, and the frame "
                        + "does nothing else until then.",
                    ReconcileVoice.ContactLine(contact),
                ],
        ],
        Affordance = answerable ? YesButton : null,
        ShutdownLabel = answerable ? ReconcileVoice.ShutdownButton : null,
        Hold = ArrayFlashApproval.ApprovalHold,
        Answerable = answerable,
    };

    /// <summary>The console's own sentences for taking the screen's affordance.</summary>
    /// <remarks>
    /// <para>
    /// The browser draws buttons and the console cannot: it paints a character grid on a
    /// framebuffer the kernel has turned 90° while the digitiser reports unrotated panel pixels, so
    /// a drawn button would answer somewhere other than where it appears (decision 77). A hold needs
    /// no coordinates, so the question's two answers are two lengths of one hold (decision 94).
    /// </para>
    /// <para>
    /// <b>The lengths are chosen for what a slip costs.</b> The yes is five seconds rather than the
    /// retry's three, because it starts something nothing can undo and a brush past a screen at eye
    /// level in a living room must not be able to reach it. Switching off is ten seconds, which is
    /// what it is on every other screen of this frame. And both are decided when the finger comes
    /// off, so the line under the bar can always say what letting go would do.
    /// </para>
    /// </remarks>
    public static IReadOnlyList<string> HoldLines(ArrayFlashPrompt prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);

        if (prompt.Affordance is null || !prompt.Answerable)
        {
            return [];
        }

        var seconds = (int)prompt.Hold.TotalSeconds;

        if (prompt.ShutdownLabel is not { Length: > 0 } shutdown)
        {
            return
            [
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Hold your finger anywhere on this screen for {seconds} seconds to put this away."),
            ];
        }

        var longer = (int)TouchRetry.ShutdownHold.TotalSeconds;

        return
        [
            "To answer, put one finger anywhere on this screen and keep it still. A bar fills up below, and the "
                + "line under it says what happens if you take your finger off at that moment.",
            string.Create(
                CultureInfo.InvariantCulture,
                $"{prompt.Affordance}: keep your finger there for {seconds} seconds, then take it off."),
            string.Create(
                CultureInfo.InvariantCulture,
                $"{shutdown}: keep your finger there for {longer} seconds, then take it off."),
            string.Create(
                CultureInfo.InvariantCulture,
                $"Take your finger off within {seconds} seconds and nothing happens."),
        ];
    }

    /// <summary>The last line of the console's box while a screen waits for somebody.</summary>
    /// <remarks>
    /// <b>Both answers in one line, because this is the line a short console never loses.</b> The box
    /// drops its sentences from the bottom when there are more of them than rows, and the first to go
    /// would be the ones above that say how to answer.
    /// </remarks>
    public static string WaitingFor(ArrayFlashPrompt prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);

        if (!prompt.Answerable || prompt.Affordance is not { } answer)
        {
            return prompt.Phase is ArrayFlashPhase.Asking
                ? "for an answer from the Fleet Manager"
                : "for a retry from the Fleet Manager";
        }

        var seconds = (int)prompt.Hold.TotalSeconds;

        return prompt.ShutdownLabel is { } shutdown
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"hold this screen {seconds} seconds for {answer}, "
                + $"{(int)TouchRetry.ShutdownHold.TotalSeconds} seconds for {shutdown}")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"hold this screen {seconds} seconds to put this away");
    }

    /// <summary>The word beside the bar while a finger is answering the question.</summary>
    public static string HoldBand(TouchCommit commit) => commit switch
    {
        TouchCommit.Restart => "yes",
        TouchCommit.Shutdown => "switch off",
        _ => "nothing yet",
    };

    /// <summary>
    /// The sentence under that bar: what letting go now would do, and what holding on would do.
    /// </summary>
    /// <remarks>
    /// The same shape as <see cref="ReconcileVoice.HoldPromise"/>, from the same
    /// <see cref="TouchRetryState.Commit"/> the release consults, with this screen's two answers in
    /// it. The shorter mark is called <see cref="TouchCommit.Restart"/> there and means yes here.
    /// </remarks>
    public static string HoldPromise(TouchRetryState touch, DateTimeOffset now)
    {
        if (!touch.TwoWay || touch.HoldingSince is null)
        {
            return string.Empty;
        }

        var elapsed = touch.Elapsed(now);

        return touch.Commit(now) switch
        {
            TouchCommit.Shutdown =>
                "Take your finger off now and this frame switches off. It stays off until somebody comes to "
                + "it, unplugs it and plugs it in again.",

            TouchCommit.Restart =>
                "Take your finger off now and the update starts. Keep it there for "
                + ReconcileVoice.Seconds(touch.Hold - elapsed) + " instead and this frame switches off.",

            _ =>
                "Take your finger off now and nothing happens. Keep it there for "
                + ReconcileVoice.Seconds(touch.RestartAt!.Value - elapsed) + " to say yes.",
        };
    }

    /// <summary>The seconds between the yes and the first byte.</summary>
    /// <param name="fromAfar">Whether the yes came from the Fleet Manager instead of from the room.</param>
    public static ArrayFlashPrompt Agreed(bool fromAfar) => new()
    {
        Phase = ArrayFlashPhase.Agreed,
        Headline = fromAfar ? "The microphone update starts in a moment" : "Thank you. The update starts in a moment",
        Lines =
        [
            .. fromAfar ? (string[])["Somebody who looks after your frames has said yes from the Fleet Manager."] : [],
            "The frame checks everything once more first. That can take a minute.",
            "Please leave the frame plugged in and switched on until this screen says that it has finished.",
        ],
    };

    /// <summary>The writing screen. Shown however the write came to be agreed to.</summary>
    /// <param name="progress">How far the write has got, or null before anything is known.</param>
    /// <param name="attempt">
    /// Which write of the operation this is, counting from one. Anything past the first says so on
    /// the screen.
    /// </param>
    /// <remarks>
    /// <para>
    /// It is drawn on a frame nobody approved locally too — an operator bypass means nobody was
    /// standing there when it started, not that nobody will walk past while it runs.
    /// </para>
    /// <para>
    /// <b>The one line that changes is the first one, and it is what turns a static warning into
    /// evidence that something is happening.</b> This screen used to say the same three sentences
    /// for the whole write, so a write in progress and a frame that had died half way through it
    /// looked identical — and the thing a person reaches for when they decide a screen has hung is
    /// the plug, which is the exact outcome the screen exists to prevent. What goes in front of the
    /// warning is therefore a named stage and, while the bytes are moving, how far they have got.
    /// </para>
    /// <para>
    /// <b>A retry says it is a retry, and that sentence exists for the same reason as the stage
    /// line.</b> The operator's decision lets one authorisation write up to
    /// <c>ArrayFirmwareFlash.MaxAttempts</c> times, so somebody standing at a frame can watch the
    /// bar reach the end and then start again from nothing — which, unexplained, is exactly what a
    /// frame that has crashed and restarted its own screen looks like. It is deliberately not
    /// alarming: it says what is happening and repeats that the power must stay on.
    /// </para>
    /// </remarks>
    public static ArrayFlashPrompt Writing(ArrayFlashProgress? progress = null, int attempt = 1) => new()
    {
        Phase = ArrayFlashPhase.Writing,
        Headline = "Updating the microphone. Please do not unplug this frame",
        Lines = attempt > 1
            ?
            [
                StageLine(progress),
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The first try did not take, so the frame is sending it again. This is try {attempt} of "
                    + $"{ArrayFirmwareFlash.MaxAttempts}. Nothing is broken and there is nothing for you to do."),
                "This takes " + Duration + ".",
                "Please leave the frame switched on until this screen says it has finished.",
                "Taking the power away now can break the microphone for good.",
            ]
            :
            [
                StageLine(progress),
                "This takes " + Duration + ".",
                "Please leave the frame switched on until this screen says it has finished.",
                "Taking the power away now can break the microphone for good.",
            ],
        Affordance = null,
        Answerable = false,
        Progress = progress,
    };

    /// <summary>
    /// What a write is doing right now, in words a family member can read from across a room.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Every stage gets a sentence, including the ones with no number behind them.</b> The bar
    /// reaches 100% at the end of the download and then the unit spends time committing what it
    /// received to its own flash, resets, drops off the USB bus and comes back — twenty seconds and
    /// more with nothing measurable happening. A bar sitting at 100% with no words beside it is
    /// worse than no bar at all, because the person watching it concludes the frame has hung.
    /// </para>
    /// <para>
    /// <b>No jargon reaches this screen.</b> <c>dfuMANIFEST</c> is <i>saving the update</i>,
    /// re-enumeration is <i>waiting for the microphone to come back</i>, and the percentage is the
    /// only number on it. The tool's own words are kept — <see cref="ArrayFlashProgress.Line"/>
    /// carries them verbatim — and they go to the Fleet Manager, where somebody who wants them is
    /// already looking.
    /// </para>
    /// </remarks>
    public static string StageLine(ArrayFlashProgress? progress)
    {
        if (progress is null)
        {
            return "Getting the microphone ready.";
        }

        var elapsed = progress.Elapsed >= TimeSpan.FromSeconds(5)
            ? string.Create(CultureInfo.InvariantCulture, $" ({(int)progress.Elapsed.TotalSeconds} seconds so far.)")
            : string.Empty;

        return progress.Stage switch
        {
            ArrayFlashStages.Downloading when progress.Percent is { } percent => string.Create(
                CultureInfo.InvariantCulture,
                $"Sending the update to the microphone: {percent}% done.{elapsed}"),
            ArrayFlashStages.Downloading => "Sending the update to the microphone." + elapsed,
            ArrayFlashStages.Manifesting =>
                "The microphone is saving the update. This is the slowest part, and nothing will seem to happen for a "
                    + "little while." + elapsed,
            ArrayFlashStages.Settling => "The microphone has finished saving the update." + elapsed,
            ArrayFlashStages.Resetting => "Restarting the microphone." + elapsed,
            ArrayFlashStages.ReEnumerating => "Waiting for the microphone to come back." + elapsed,
            ArrayFlashStages.Verifying => "Checking that the microphone has the update." + elapsed,
            _ => "Getting the microphone ready." + elapsed,
        };
    }

    /// <summary>The firmware screen's phase, in the one spelling every surface uses.</summary>
    /// <remarks>
    /// <b>Named rather than numbered, and named once.</b> The browser stage sends it to the page,
    /// the self-report carries it to the Fleet Manager, and a consumer that does not recognise a
    /// name renders what it was sent instead of guessing at a state from an integer whose meaning
    /// moved. Two spellings of the same set would be decision 83's failure with no second
    /// implementation needed to produce it.
    /// </remarks>
    public static string NameOf(ArrayFlashPhase phase) => phase switch
    {
        ArrayFlashPhase.Asking => "asking",
        ArrayFlashPhase.Agreed => "agreed",
        ArrayFlashPhase.Writing => "writing",
        ArrayFlashPhase.Succeeded => "succeeded",
        ArrayFlashPhase.Failed => "failed",
        ArrayFlashPhase.Unfinished => "unfinished",
        _ => "idle",
    };

    /// <summary>The screen a finished write leaves, whichever way it went.</summary>
    /// <remarks>
    /// <para>
    /// <b>It names the restart, because the write is a resource's Act now and every Act crosses a
    /// reboot</b> (§2.4). Before the flash moved into the graph nothing followed the write, and this
    /// screen stayed until somebody pressed it or the agent restarted — decision 93's choice, and
    /// its own account already named an agent restart as the other thing that ends it. What changed
    /// is that the restart now comes soon rather than eventually, and a screen saying <i>it is
    /// finished</i> on a frame that is about to reboot without saying so is a surprise this product
    /// does not otherwise hand people.
    /// </para>
    /// <para>
    /// <b>The line is a prediction and one thing can falsify it</b>: decision 79's reboot floor, or
    /// another hold, can refuse that reboot. A frame in that state says so in its own narration, so
    /// the correction reaches the same panel — and the alternative wording, which would have
    /// described the policy rather than what is about to happen, is not a sentence anybody standing
    /// in a living room can act on.
    /// </para>
    /// <para>
    /// <b>The same screen comes back after that restart, without the line about it.</b> It stays
    /// until somebody acknowledges it, on both outcomes, and the restart arrives seconds after the
    /// write — so the first showing is one almost nobody reads and the second is the one that waits.
    /// </para>
    /// </remarks>
    /// <param name="succeeded">Whether the microphone came back on what it was given.</param>
    /// <param name="answerable">Whether somebody can put the screen away on the frame itself.</param>
    /// <param name="contact">Who looks after the frame, for the outcome that needs somebody.</param>
    /// <param name="beforeRestart">Whether the restart that follows every write is still to come.</param>
    public static ArrayFlashPrompt Finished(
        bool succeeded,
        bool answerable,
        OperatorContact? contact,
        bool beforeRestart = true) => new()
    {
        Phase = succeeded ? ArrayFlashPhase.Succeeded : ArrayFlashPhase.Failed,
        Headline = succeeded ? "The microphone update is complete" : "The microphone update did not work",
        Lines =
        [
            .. succeeded
                ? (string[])["It worked. The microphone is ready to use, and nothing else is needed from you."]
                :
                [
                    "The microphone may not work until somebody has looked at it. Nothing you did caused this, and "
                        + "your photos are safe.",
                    ReconcileVoice.ContactLine(contact),
                ],
            "It is now safe to unplug this frame or switch it off, if you need to.",
            .. beforeRestart
                ? (string[])
                [
                    succeeded
                        ? "This frame restarts by itself in a moment, to check that the microphone comes back on its "
                            + "own. This message comes back after that."
                        : "This frame restarts by itself in a moment. That is part of checking what happened, and it "
                            + "is not another try. This message comes back after that.",
                ]
                : [],
            PutAwayLine(answerable),
        ],
        Affordance = answerable ? "OK" : null,
        Hold = ArrayFlashApproval.DismissHold,
        Answerable = answerable,
        Alarming = !succeeded,
    };

    /// <summary>How long an outcome stays, and what ends it.</summary>
    /// <remarks>
    /// A frame nobody can touch keeps its outcome until the Fleet Manager's retry, so it says that
    /// instead of leaving a person to look for a button that is not there.
    /// </remarks>
    private static string PutAwayLine(bool answerable) => answerable
        ? "This message stays here until somebody puts it away."
        : "This frame's screen cannot be touched. This message stays here until the person who looks after your "
            + "frames tells this frame to try again from the Fleet Manager.";

    /// <summary>A write began and did not finish.</summary>
    /// <remarks>
    /// <b>The honest half of the detection boundary, and now the whole of it.</b> The frame has no
    /// reading that separates a good flash from a bad one beyond the version the unit reports, and a
    /// unit can report the right version while behaving badly. So this screen says a write was
    /// interrupted and says the frame cannot tell whether the microphone is well, rather than
    /// claiming either.
    /// <br/><br/>
    /// <b>It no longer branches on whether the unit is on the bus.</b> It used to: a unit that had
    /// not come back got a different screen carrying the Safe Mode gesture. That screen and the
    /// detection behind it went with this project's Safe Mode support, so both cases now get this
    /// one sentence — which was always the true one, because a unit that is answering is not
    /// thereby well and a unit that is silent is not thereby recoverable by anybody standing at the
    /// frame.
    /// </remarks>
    public static ArrayFlashPrompt Unfinished(bool answerable, OperatorContact? contact) => new()
    {
        Phase = ArrayFlashPhase.Unfinished,
        Headline = "A microphone update was interrupted",
        Lines =
        [
            "This frame started updating its microphone and did not reach the end.",
            "The frame cannot tell whether the microphone is well, and it will not try again on its own.",
            ReconcileVoice.ContactLine(contact),
            PutAwayLine(answerable),
        ],
        Affordance = answerable ? "OK" : null,
        Hold = ArrayFlashApproval.DismissHold,
        Answerable = answerable,
        Alarming = true,
    };

}

// == ArrayFlashRecovery was removed on 2026-08-24, and this is the account of it =============
//
// It held two lists and ran neither: `SafeModeSteps`, the Mute-hold gesture as the panel worded it,
// and `OperatorSteps`, the sequence a person followed afterwards — confirm Safe Mode by the third
// alt setting, erase with 4mb_all_ff.bin, expect that erase to stop at 96% with an error that is
// not a failure, power-cycle, write the fallback, read the version twice, remove the marker. Its
// doc comment carried the two procedural details that were easy to get wrong and a correction to a
// vendor claim this repository had made up.
//
// The operator removed this project's support for Safe Mode entirely: no runbook here, no
// `fl.py array runbook`, no on-screen recovery instructions, no wedged-board detection. A board that
// has stopped presenting itself over USB goes back to the maintainer. Half of these steps had
// already gone with the recovery kit — the erase image and the fallback firmware are no longer
// pinned, so four of the seven named files this frame does not carry.
//
// WHAT IT COSTS, said once. Safe Mode is firmware in the board's Factory partition that no DFU
// write can touch, and it is the only route back from a board that has stopped enumerating — the
// exact state in which ArrayFirmwareFlash cannot help, because its write detaches a *working*
// device into DFU mode. The software now has no recovery path for that state.
//
// WHAT WAS NOT DELETED. reference/xvf3800-recovery-model.md is the measured record of all of it:
// what the Factory partition guarantees, what the erase image did and did not do, the exact
// arithmetic behind the 96% stop, and which recoveries need the gesture. It is unchanged. Nothing
// in the flash path gates on any of this, so its absence cannot refuse a write — that was checked
// rather than assumed.

/// <summary>
/// <b>The interlock no software can provide, provided by a person</b> — decision 91's largest
/// unguarded risk, answered the only way it can be answered.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists when five interlocks already do.</b> Every other guard in front of the DFU
/// write protects against software: an hourly self-update killing <c>dfu-util</c> through the
/// cgroup, a reconcile pass rebooting the machine, a second write onto a half-written partition, an
/// unverified image, a re-authorisation nobody meant. <b>Mains loss is not software, and no
/// interlock on this frame can reach it.</b> The frame cannot hold its own power on, cannot see a
/// hand approaching the plug and cannot survive the wall switch. The only mitigation that exists is
/// a human being standing next to the frame who has been told, in words they understand, that taking
/// the power away in the next two minutes can destroy the microphone — and who has said they will
/// not.
/// </para>
/// <para>
/// <b>The question stands until somebody answers it, and no clock is involved.</b> It has three
/// answers: <i>Yes</i> at the frame, <i>Shut down</i> at the frame, and the Fleet Manager's own yes,
/// which accepts that nobody is standing there. Until 2026-12-26 the question hid itself after
/// thirty minutes and rested for six hours, so that a household which was out got its photographs
/// back. The operator ruled the other way on 2026-08-24 — <i>everything stops until the user grants
/// to flash the device or presses the shutdown button</i> — and both windows went, together with the
/// wake-up that existed only to end the second one. This class holds no clock at all now, which is
/// what makes "it stands" a property of the code instead of a promise about a number.
/// </para>
/// <para>
/// <b>What is on the panel is derived from this class's own state, never the other way round.</b>
/// Three threads reach it: the loop beside the reconciler, the write's progress pump, and whichever
/// surface a press arrived on. Each of them moves the state under one lock and then repaints, and a
/// repaint composes whatever the state says at that instant — so a repaint that started before a
/// press cannot put the question back up after it.
/// </para>
/// <para>
/// <b>A press answers the screen it was made on.</b> Every press names the screen it saw, and one
/// that names another is ignored. Without that, a finger reaching for <i>OK</i> on a finished screen
/// as a new question replaced it would have agreed to a write nobody had read about.
/// </para>
/// <para>
/// <b>The approval is bound to one authorisation string and lives in memory.</b> Approving flash A
/// does not approve flash B, because <see cref="ApprovedFor"/> is compared against the exact
/// authorisation the flash is about to spend; and an agent restart between the yes and the write
/// loses the approval and asks again, which is the safe direction to fail in. A durable "somebody
/// said yes" would outlive the person who said it, and what the write actually needs is somebody in
/// the room <i>now</i>.
/// </para>
/// <para>
/// <b>The outcome is the opposite case, and it is durable.</b> §2.4 restarts the frame seconds after
/// a write, so a completion screen kept in memory was gone before anybody had read it. It is written
/// to <see cref="ResultFileName"/> before it is shown, put back up when the agent starts, and
/// forgotten when somebody acknowledges it.
/// </para>
/// </remarks>
public sealed class ArrayFlashApproval
{
    /// <summary>How long a finger stays down to agree to a write.</summary>
    public static TimeSpan ApprovalHold { get; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a finger stays down to put a finished screen away.</summary>
    public static TimeSpan DismissHold { get; } = TimeSpan.FromSeconds(3);

    /// <summary>Where an outcome nobody has acknowledged yet is kept across the restart.</summary>
    public const string ResultFileName = "array-flash.result";

    // <b>An AskWindow, a RestWindow and a CompletionLinger stood here and are named rather than left
    // as a gap.</b> Thirty minutes of asking, six hours of rest, and fifteen minutes after which a
    // finished screen took itself away. Their shared reason was that a frame nobody is standing at
    // should not hold a household's photographs hostage. The operator decided the other way on all
    // three: the question stands until it is answered and an outcome stands until it is
    // acknowledged. The trade is deliberate. What is bought is that nobody can miss the one
    // operation on this frame that cannot be undone; what is paid is that an unanswered question
    // keeps the photographs away for as long as it goes unanswered, and that is what the Fleet
    // Manager's remote answer is for.

    private readonly AgentStatusHub _hub;
    private readonly IAgentLog _log;
    private readonly IStateStore? _store;
    private readonly Lock _gate = new();

    private ArrayFlashPhase _screen;
    private bool _aside;
    private long _writing;
    private int _attempt = 1;
    private string? _approvedFor;
    private string? _asked;
    private bool _fromAfar;
    private bool _beforeRestart;
    private bool _interruptionSeen;
    private IReadOnlyList<ArrayFlashFact> _facts = [];
    private ArrayFlashProgress? _progress;

    /// <summary>Creates the approval over one frame's screen.</summary>
    /// <param name="hub">Where the screen is published.</param>
    /// <param name="log">The journal.</param>
    /// <param name="store">
    /// Where an unacknowledged outcome survives the restart that follows every write, or null where
    /// there is nothing durable to keep one in.
    /// </param>
    /// <remarks>
    /// An outcome left by an earlier process is read here and shown by the first
    /// <see cref="Refresh"/>, so that construction publishes nothing.
    /// </remarks>
    public ArrayFlashApproval(AgentStatusHub hub, IAgentLog log, IStateStore? store = null)
    {
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentNullException.ThrowIfNull(log);

        _hub = hub;
        _log = log;
        _store = store;
        _screen = Remembered();
    }

    /// <summary>
    /// What to do the instant somebody agrees — the budget reset that lets the pass resume.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Without this the frame could never come back from its own question.</b>
    /// <c>firmware.xvf3800.consent</c> is a gate, so a frame nobody has agreed to a write on stops
    /// the pass and escalates — and §2.5 rung 2 means an escalated resource is not observed again
    /// until somebody resets its budget. A household pressing <i>yes</i> would otherwise be agreeing
    /// to a write on a frame that had stopped listening for the answer.
    /// </para>
    /// <para>
    /// It is §2.5 rung 5's press reaching the same reset path the Fleet Manager's retry reaches,
    /// which is what decision 72 requires of every surface that offers one. The default does nothing,
    /// which is correct where there is no loop to reset — the suite, and any catalog built off a
    /// frame.
    /// </para>
    /// </remarks>
    public Action<string>? Agreed { get; init; }

    /// <summary>
    /// Why an authorised write is waiting for something other than a person, or null.
    /// </summary>
    /// <remarks>
    /// <see cref="ArrayFlashConsentResource"/> reads it. A frame authorised in the middle of a call
    /// must not stop and ask until the call is over, and the one definition of what counts as waiting
    /// is <see cref="ArrayFirmwareFlash.Deferral"/>, which is built after the catalog this approval
    /// is part of.
    /// </remarks>
    public Func<string?>? Waiting { get; init; }

    /// <summary>The authorisation somebody agreed to, or null.</summary>
    public string? ApprovedFor
    {
        get
        {
            lock (_gate)
            {
                return _approvedFor;
            }
        }
    }

    /// <summary>What is on the frame's screen right now, or null.</summary>
    public ArrayFlashPrompt? Prompt => _hub.Current.ArrayFlash;

    /// <summary>Whether this class has a screen, on the panel or put aside for a moment.</summary>
    public bool Engaged
    {
        get
        {
            lock (_gate)
            {
                return _screen is not ArrayFlashPhase.Idle;
            }
        }
    }

    /// <summary>Whether this frame's panel can answer at all.</summary>
    public bool Answerable => _hub.Current.Touch.Available;

    /// <summary>
    /// What a finger resting on the panel means while one of these screens is up, or null.
    /// </summary>
    /// <remarks>
    /// The console draws no buttons, so its two answers are two lengths of one hold (decision 94).
    /// It is composed from the prompt that is on the panel, so the seconds counted, the words beside
    /// the bar and what the release does are one decision.
    /// </remarks>
    public TouchAsk? OnPanel()
    {
        if (Prompt is not { Affordance: { Length: > 0 } affordance } prompt)
        {
            return null;
        }

        var seen = ArrayFlashVoice.NameOf(prompt.Phase);

        return new TouchAsk(
            $"answering the microphone screen ({affordance})",
            prompt.Hold,
            () => Answer("a hold on the panel", seen))
        {
            ShutdownAt = prompt.ShutdownLabel is null ? null : TouchRetry.ShutdownHold,
        };
    }

    /// <summary>
    /// Puts the question on the screen, where it stays until somebody answers it.
    /// </summary>
    /// <param name="authorisation">The exact authorisation an approval would be bound to.</param>
    /// <param name="facts">What was detected on this frame, and what would be written to it.</param>
    public void Ask(string authorisation, IReadOnlyList<ArrayFlashFact>? facts = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(authorisation);

        bool replaced;
        bool raised;

        lock (_gate)
        {
            // A write that is running owns the panel, whatever a look that began before it says; and
            // a yes that arrived while that look was under way has already answered it.
            if (_screen is ArrayFlashPhase.Writing
                || string.Equals(_approvedFor, authorisation, StringComparison.Ordinal))
            {
                return;
            }

            raised = _screen is not ArrayFlashPhase.Asking
                || !string.Equals(_asked, authorisation, StringComparison.Ordinal);

            // A new question takes over from an outcome nobody acknowledged. Somebody has decided
            // what happens next, and the outcome itself is in the event trail and the journal.
            replaced = _screen is ArrayFlashPhase.Succeeded or ArrayFlashPhase.Failed;

            _screen = ArrayFlashPhase.Asking;
            _asked = authorisation;
            _facts = facts ?? [];
        }

        if (raised)
        {
            _log.Info(
                "A firmware write is authorised on this frame, and the screen is asking whoever is standing in "
                + "front of it to agree to it. The question stays until it is answered, and nothing is written "
                + "before that.");
        }

        if (replaced)
        {
            Remember(ArrayFlashPhase.Idle);
        }

        Paint();
    }

    /// <summary>Records that this exact write was agreed to, and by what.</summary>
    /// <param name="authorisation">The authorisation the agreement is bound to.</param>
    /// <param name="how">Who agreed, for the journal.</param>
    /// <param name="fromAfar">Whether the yes came from the Fleet Manager instead of from the room.</param>
    /// <param name="wake">
    /// Whether the frame has stopped for this yes and has to be set going again. That reset also
    /// clears the count of recent reboots, so it is only for a yes that ends a stop (decision 104).
    /// </param>
    /// <remarks>
    /// A question that is on the panel gives way to a screen that says the update is about to start.
    /// The write begins with the frame's next pass, which reads the whole frame first, and those
    /// seconds used to show a stopped frame saying that nobody had agreed yet.
    /// </remarks>
    public void Approve(string authorisation, string how, bool fromAfar = false, bool wake = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(authorisation);

        lock (_gate)
        {
            _approvedFor = authorisation;

            if (_screen is ArrayFlashPhase.Asking)
            {
                _screen = ArrayFlashPhase.Agreed;
                _fromAfar = fromAfar;
            }
        }

        _log.Info($"The firmware write on this frame was agreed to: {how}.");
        Paint();

        // After the record and outside the lock. The reset walks the journal and logs, and holding
        // this class's gate across it would put the frame's screen and the reconcile ledger behind
        // one lock for no reason anybody could name later.
        if (wake)
        {
            Agreed?.Invoke(authorisation);
        }
    }

    /// <summary>Takes the affordance currently on screen, whatever it is.</summary>
    /// <param name="source">Which surface the press came from, for the journal.</param>
    /// <param name="seen">
    /// Which screen the person was looking at, by <see cref="ArrayFlashVoice.NameOf"/>'s name, or
    /// null from a page too old to say.
    /// </param>
    /// <returns>Whether anything was taken.</returns>
    /// <remarks>
    /// One entry point for both surfaces and both meanings. The console reaches it by a hold and the
    /// browser by a button, and which of <i>Yes</i> and <i>OK</i> it means is decided by what is on
    /// the screen. A press that names a different screen does nothing, and a press that names none
    /// can put an outcome away and can never agree to a write.
    /// </remarks>
    public bool Answer(string source, string? seen)
    {
        if (Prompt is not { Affordance: not null })
        {
            return false;
        }

        string? asked = null;
        bool stale;

        lock (_gate)
        {
            if (_aside || _screen is ArrayFlashPhase.Idle or ArrayFlashPhase.Agreed or ArrayFlashPhase.Writing)
            {
                return false;
            }

            stale = seen is null
                ? _screen is ArrayFlashPhase.Asking
                : !string.Equals(seen, ArrayFlashVoice.NameOf(_screen), StringComparison.Ordinal);

            if (!stale && _screen is ArrayFlashPhase.Asking)
            {
                asked = _asked;
            }
        }

        if (stale)
        {
            _log.Info(
                $"A press on the firmware screen was ignored ({source}): it was made on the "
                + $"'{seen ?? "unnamed"}' screen, and that is not the one this frame is showing.");
            return false;
        }

        if (asked is { Length: > 0 })
        {
            Approve(asked, $"somebody at the frame agreed to it on the panel ({source})");
            return true;
        }

        return Acknowledge($"at the frame ({source})");
    }

    /// <summary>
    /// Puts an outcome away because the Fleet Manager asked this frame to try again, on a frame
    /// nobody can touch.
    /// </summary>
    /// <remarks>
    /// An outcome stays until it is acknowledged, and a frame without a touchscreen offers no way to
    /// do that. The retry is the one press that reaches such a frame. A frame whose panel works keeps
    /// its outcome, because the person it is addressed to can still read it and press.
    /// </remarks>
    /// <returns>Whether anything was put away.</returns>
    public bool AcknowledgeFromAfar() =>
        !Answerable && Acknowledge("by a retry from the Fleet Manager, because this frame has no touchscreen");

    /// <summary>
    /// Claims the screen for a write that is about to start, and publishes nothing.
    /// </summary>
    /// <returns>
    /// The epoch every later <see cref="Writing(long, ArrayFlashProgress?)"/> for this write must
    /// present.
    /// </returns>
    /// <remarks>
    /// <para>
    /// <b>Claiming and painting are separated because only one of them is safe on the writing
    /// thread.</b> This moves a number under a lock that is held for a few instructions at a time,
    /// and returns. A repaint composes a screen and publishes it. The hub no longer runs the console
    /// or the browser on the thread that publishes, and the rule does not lean on that: the write's
    /// own task takes the epoch here and never publishes again until the write is over, and every
    /// frame in between is drawn by <see cref="ArrayFlashProgressPump"/>, on a task of its own.
    /// </para>
    /// <para>
    /// <b>The epoch is what stops a late frame resurrecting a finished write.</b> The pump is
    /// deliberately never waited for, so a publish that was in flight when the write ended can
    /// arrive after <see cref="Finished"/> has already put the outcome on the screen. Every
    /// screen-taking call on this class moves the epoch on, and a progress frame presenting an old
    /// one is dropped rather than drawn.
    /// </para>
    /// </remarks>
    public long BeginWriting(int attempt = 1)
    {
        long epoch;
        bool stale;

        lock (_gate)
        {
            _attempt = attempt;
            _progress = null;
            stale = _screen is ArrayFlashPhase.Succeeded or ArrayFlashPhase.Failed;
            epoch = ++_writing;
        }

        if (stale)
        {
            // The outcome of an earlier write, on a frame where nobody was asked about this one. It
            // must not come back up if the power goes during the write that is about to start.
            Remember(ArrayFlashPhase.Idle);
        }

        return epoch;
    }

    /// <summary>Shows the write-in-progress screen, with whatever is known about it so far.</summary>
    /// <param name="epoch">The value <see cref="BeginWriting"/> returned for this write.</param>
    /// <param name="progress">How far it has got, or null before anything is known.</param>
    public void Writing(long epoch, ArrayFlashProgress? progress = null)
    {
        lock (_gate)
        {
            if (_writing != epoch)
            {
                return;
            }

            _screen = ArrayFlashPhase.Writing;
            _progress = progress;
        }

        Paint();
    }

    /// <summary>Which write of the operation is on the screen, counting from one.</summary>
    public int Attempt
    {
        get
        {
            lock (_gate)
            {
                return _attempt;
            }
        }
    }

    /// <summary>Recomposes the current screen from what is true now.</summary>
    /// <remarks>
    /// <para>
    /// <b>Both facts a screen is composed from can arrive after it goes up.</b> The touchscreen is
    /// found by a watch of its own, with no ordering between that and the first look at the
    /// authorisation, so a screen composed a moment too early tells a household its panel cannot be
    /// touched while they are touching it. And the operator's name and telephone number arrive over
    /// the link (decision 71). Recomposing costs one string comparison, and nothing is published
    /// when nothing has changed.
    /// </para>
    /// <para>
    /// It is also what puts an outcome from before the restart back on the panel, and what corrects
    /// one: <c>firmware.xvf3800.verified</c> looks at the unit again after the restart, and the
    /// screen must not say <i>it worked</i> over a frame that has just found out that it did not.
    /// </para>
    /// </remarks>
    public void Refresh()
    {
        Correct();
        Paint();
    }

    /// <summary>Lets the panel show something more urgent, and keeps this class's screen for later.</summary>
    /// <remarks>
    /// Somebody's conversation, or the restart into a new agent. A write in progress is never put
    /// aside: it is the one screen somebody has to be able to read at any moment.
    /// </remarks>
    public void StepAside()
    {
        lock (_gate)
        {
            _aside = true;
        }

        Paint();
    }

    /// <summary>Puts back whatever <see cref="StepAside"/> hid.</summary>
    /// <remarks>
    /// A yes given just before the interruption is acted on now, so the reset that starts the pass
    /// is asked for again: the pass that ran during the call saw a write that was waiting, and left
    /// it alone.
    /// </remarks>
    public void Return()
    {
        string? resumed = null;

        lock (_gate)
        {
            if (_aside && _screen is ArrayFlashPhase.Agreed)
            {
                resumed = _approvedFor;
            }

            _aside = false;
        }

        Refresh();

        if (resumed is { Length: > 0 })
        {
            Agreed?.Invoke(resumed);
        }
    }

    /// <summary>Shows the outcome, and leaves it there until somebody acknowledges it.</summary>
    public void Finished(bool succeeded)
    {
        var outcome = succeeded ? ArrayFlashPhase.Succeeded : ArrayFlashPhase.Failed;

        lock (_gate)
        {
            // The epoch moves with the screen. The progress pump is never waited for — waiting on it
            // is exactly the coupling this feature exists to avoid — so a frame it had already
            // composed can arrive after this line, and this is what makes it a no-op instead of a
            // write-in-progress screen drawn over a finished one.
            _writing++;
            _approvedFor = null;
            _asked = null;
            _beforeRestart = true;
            _screen = outcome;
        }

        // Kept before it is shown. The frame restarts seconds from now, and an outcome that was only
        // ever painted is one nobody has read.
        Remember(outcome);
        Paint();
    }

    /// <summary>Shows the screen for a frame whose previous write did not finish.</summary>
    /// <remarks>
    /// Once somebody has acknowledged it, it stays away until the agent starts again. The marker
    /// behind it is on the card and only a person removes it, so every start says it once more.
    /// </remarks>
    public void Interrupted()
    {
        lock (_gate)
        {
            if (_interruptionSeen)
            {
                return;
            }

            // Whatever this class was showing is over: a frame that starts with the marker on its
            // card writes nothing until somebody has removed it.
            _writing++;
            _screen = ArrayFlashPhase.Unfinished;
        }

        Paint();
    }

    /// <summary>Takes the question away. The ordinary end of every look that has nothing to ask.</summary>
    /// <remarks>
    /// <para>
    /// <b>It clears the question and nothing else.</b> A completed or interrupted write's screen is
    /// not a question and is never taken away by a tick: it stays until somebody acknowledges it, on
    /// both outcomes. So every caller can go on ending its tick with this call and none of them can
    /// silently retire a result.
    /// </para>
    /// <para>
    /// A yes goes with the question it answered. The next write of the same authorisation asks
    /// again, because whoever agreed to this one may have left the room by then.
    /// </para>
    /// </remarks>
    public void Withdraw()
    {
        lock (_gate)
        {
            _approvedFor = null;

            if (_screen is not (ArrayFlashPhase.Asking or ArrayFlashPhase.Agreed))
            {
                return;
            }

            _screen = ArrayFlashPhase.Idle;
        }

        Paint();
    }

    /// <summary>Puts an outcome away because somebody has read it.</summary>
    private bool Acknowledge(string how)
    {
        lock (_gate)
        {
            if (_screen is not (ArrayFlashPhase.Succeeded or ArrayFlashPhase.Failed or ArrayFlashPhase.Unfinished))
            {
                return false;
            }

            _interruptionSeen |= _screen is ArrayFlashPhase.Unfinished;
            _screen = ArrayFlashPhase.Idle;

            // For the same reason Finished does it: whatever takes the screen away wins over a
            // progress frame that was already in flight when it did.
            _writing++;
        }

        _log.Info($"The firmware screen was put away {how}.");
        Remember(ArrayFlashPhase.Idle);
        Paint();
        return true;
    }

    /// <summary>Brings an outcome from before the restart in line with what the unit says after it.</summary>
    private void Correct()
    {
        var verdict = _hub.Current.Resources
            .FirstOrDefault(row => string.Equals(row.Name, ArrayFlashVerifiedResource.ResourceName, StringComparison.Ordinal))
            ?.Kind;

        var measured = verdict switch
        {
            ResourceStatusKind.InSync => ArrayFlashPhase.Succeeded,
            { } kind when kind.HasGivenUp() => ArrayFlashPhase.Failed,
            _ => ArrayFlashPhase.Idle,
        };

        lock (_gate)
        {
            // Never before the restart: until then the rows on the hub are the ones from the pass
            // that did the writing, and they say what was true before it.
            if (_beforeRestart
                || measured is ArrayFlashPhase.Idle
                || measured == _screen
                || _screen is not (ArrayFlashPhase.Succeeded or ArrayFlashPhase.Failed))
            {
                return;
            }

            _screen = measured;
        }

        _log.Info(
            "The microphone unit was looked at again after the restart, and the outcome on this frame's screen now "
            + $"says '{ArrayFlashVoice.NameOf(measured)}'.");
        Remember(measured);
    }

    /// <summary>The outcome an earlier process left for somebody to read, or nothing.</summary>
    private ArrayFlashPhase Remembered()
    {
        var kept = Guarded(() => _store?.ReadText(ResultFileName)?.Trim());

        return string.Equals(kept, ArrayFlashVoice.NameOf(ArrayFlashPhase.Succeeded), StringComparison.Ordinal)
            ? ArrayFlashPhase.Succeeded
            : string.Equals(kept, ArrayFlashVoice.NameOf(ArrayFlashPhase.Failed), StringComparison.Ordinal)
                ? ArrayFlashPhase.Failed
                : ArrayFlashPhase.Idle;
    }

    /// <summary>Keeps an outcome for after the restart, or forgets it.</summary>
    private void Remember(ArrayFlashPhase outcome) => Guarded(() =>
    {
        if (outcome is ArrayFlashPhase.Idle)
        {
            _store?.Delete(ResultFileName);
        }
        else
        {
            _store?.WriteText(ResultFileName, ArrayFlashVoice.NameOf(outcome) + "\n");
        }

        return null;
    });

    /// <summary>A card that cannot be read or written costs a screen, and never a write.</summary>
    private string? Guarded(Func<string?> work)
    {
        try
        {
            return work();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"The outcome of a firmware write could not be kept or read back: {exception.Message}");
            return null;
        }
    }

    /// <summary>What this class's state looks like on the panel, given everything else on the frame.</summary>
    private ArrayFlashPrompt? Compose(AgentStatus status)
    {
        var answerable = status.Touch.Available;

        lock (_gate)
        {
            if (_screen is ArrayFlashPhase.Writing)
            {
                return ArrayFlashVoice.Writing(_progress, _attempt);
            }

            if (_aside)
            {
                return null;
            }

            return _screen switch
            {
                ArrayFlashPhase.Asking => ArrayFlashVoice.Asking(answerable, status.Contact, _facts),
                ArrayFlashPhase.Agreed => ArrayFlashVoice.Agreed(_fromAfar),
                ArrayFlashPhase.Succeeded or ArrayFlashPhase.Failed => ArrayFlashVoice.Finished(
                    _screen is ArrayFlashPhase.Succeeded,
                    answerable,
                    status.Contact,
                    _beforeRestart),
                ArrayFlashPhase.Unfinished => ArrayFlashVoice.Unfinished(answerable, status.Contact),
                _ => null,
            };
        }
    }

    /// <summary>Publishes this class's state, when it differs from what is on the panel.</summary>
    /// <remarks>
    /// <b>Composed inside the hub's own update, so the last repaint to land is also the newest.</b>
    /// The hub's lock is taken first and this class's second, here and everywhere: nothing in this
    /// file touches the hub while holding <see cref="_gate"/>.
    /// </remarks>
    private void Paint()
    {
        var current = _hub.Current;

        if (string.Equals(current.ArrayFlash?.Signature, Compose(current)?.Signature, StringComparison.Ordinal))
        {
            return;
        }

        _hub.Publish(status => status with { ArrayFlash = Compose(status) });
    }
}
