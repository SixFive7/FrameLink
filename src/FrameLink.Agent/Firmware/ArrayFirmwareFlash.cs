using System.Globalization;
using System.Text;
using FrameLink.Agent.Hosting;
using FrameLink.Agent.Resources;
using FrameLink.Agent.Telemetry;
using FrameLink.Protocol;

namespace FrameLink.Agent.Firmware;

/// <summary>Why a flash did not start. Every value is a refusal; none of them is an error.</summary>
public enum ArrayFlashRefusal
{
    /// <summary>Nobody has authorised one. The ordinary state of every frame in the fleet.</summary>
    NotAuthorised,

    /// <summary>This exact authorisation has already been spent. Single-use means single-use.</summary>
    AlreadyConsumed,

    /// <summary>The authorisation names a digest that is not the pinned target image.</summary>
    NotThePinnedImage,

    /// <summary>The target image is absent from this frame, or does not hash to the pin.</summary>
    /// <remarks>
    /// <b>A sibling used to stand here and is named rather than left as a gap.</b>
    /// <c>RecoveryNotVerified</c> refused every write unless Seeed's 4 MiB all-<c>0xFF</c> erase
    /// image <i>and</i> a v2.0.6 fallback firmware were both on the card and hashed to their pins.
    /// It went with the recovery kit on 2026-08-24 —
    /// <see cref="XvfFirmwarePin"/> carries the whole account, and the short version is that a DFU
    /// download already erases the upgrade section before it writes, Seeed's own documented recovery
    /// has no erase step, and the failure the erase image exists for is fixed in firmware from
    /// v2.0.9 and is triggered by a command this repository sends nowhere. It was also the only
    /// reason a frame with no network could not flash, because the target is vendored and those two
    /// were fetched. Nothing replaces it, and nothing was left in its place: this project also
    /// dropped its support for Safe Mode the same day, so a unit that stops presenting itself over
    /// USB goes back to the maintainer. <c>reference/xvf3800-recovery-model.md</c> keeps the
    /// measured record of the route that is no longer offered.
    /// </remarks>
    ImageNotVerified,

    /// <summary><c>dfu-util</c> is not installed, so nothing could write the image anyway.</summary>
    DfuUtilMissing,

    /// <summary>No microphone unit is on the bus.</summary>
    NoArrayAttached,

    /// <summary>More than one is, and nothing here can say which one it would write.</summary>
    MoreThanOneArray,

    /// <summary>The array already runs the target firmware, so a write would change nothing.</summary>
    AlreadyAtTarget,

    /// <summary>A previous flash never finished. A person has to look before another one starts.</summary>
    PreviousFlashUnfinished,

    /// <summary>Somebody is on a call. Deferred, not spent.</summary>
    CallInProgress,

    /// <summary>
    /// This frame is about to go down: for an update, or because it was asked to. Deferred.
    /// </summary>
    AgentRestartPending,

    /// <summary>
    /// Nobody at the frame has agreed to it yet. Deferred, not spent.
    /// </summary>
    /// <remarks>
    /// The one refusal in this enum that is waiting on a person in the room rather than on a
    /// machine. It is a deferral for exactly that reason: the authorisation stays armed, because an
    /// operator's decision to flash this frame does not expire because the household was out.
    /// </remarks>
    AwaitingLocalApproval,

    /// <summary>
    /// The unit on the bus is not one this build has been told about (<see cref="ArrayHardwareGate"/>).
    /// </summary>
    ArrayNotRecognised,

    /// <summary>
    /// The frame has stopped on something else, or has not got as far as the question. Deferred.
    /// </summary>
    /// <remarks>
    /// A yes on a frame that has given up on another step would start nothing, because the pass stays
    /// stopped. So the frame names that step instead of asking a question whose answer it could not
    /// act on.
    /// </remarks>
    AnotherStepFirst,
}

/// <summary>
/// One authorisation, taken apart — <c>&lt;sha256&gt;</c>, optionally <c>:&lt;ticket&gt;</c>.
/// </summary>
/// <param name="Digest">The SHA-256 of the image the operator is authorising.</param>
/// <param name="Ticket">Whatever the operator wrote after the colon. May be empty.</param>
/// <param name="UnattendedDeviceId">
/// The device id named by an operator bypass inside the ticket, or null when there is none.
/// </param>
/// <remarks>
/// <para>
/// <b>The bypass rides inside the authorisation because that is what makes it single-use</b>, and
/// adding a second mechanism would have made it something else. Single-use here is not a flag that
/// is cleared: it is the <i>whole authorisation string</i> being written to
/// <see cref="ArrayFirmwareFlash.ConsumedFileName"/> with <c>WriteSecretAtomic</c> before
/// <c>dfu-util</c> starts, and an authorisation equal to the one already recorded being refused for
/// ever after. A bypass carried inside that string is therefore spent by the same write, at the same
/// instant, with no second file, no second flag and nothing that can be left switched on — and
/// re-authorising an unattended write means writing a <i>different</i> string, which is an act
/// somebody has to perform deliberately.
/// </para>
/// <para>
/// <b>It names the device, which is what scopes it to one frame.</b> §3.4's settings are fleet
/// defaults with per-device overrides, so a bypass that was merely a word would bypass on every
/// frame the moment somebody set it fleet-wide — which is precisely the "fleet default" the operator
/// ruled out. Requiring the frame's own device id inside the token means a fleet-wide push bypasses
/// on exactly one frame and every other frame reads it, finds a name that is not its own, and asks
/// its own household anyway. A frame that ignores a bypass for that reason says so in its journal
/// rather than silently.
/// </para>
/// <para>
/// <b>The token is long and reads as a sentence on purpose.</b>
/// <see cref="ArrayFirmwareFlash.UnattendedPrefix"/> is not a flag anyone types by accident, and it
/// states the thing being accepted — that no person will be at the frame while its microphone is
/// written, and that mains loss during that write is unguardable and destroys the unit.
/// </para>
/// </remarks>
public readonly record struct ArrayFlashAuthorisation(string Digest, string Ticket, string? UnattendedDeviceId)
{
    /// <summary>Takes an authorisation apart. Never throws; a malformed value simply matches nothing.</summary>
    public static ArrayFlashAuthorisation Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        var parts = value.Split(':', 2);
        var digest = parts[0].Trim();
        var ticket = parts.Length > 1 ? parts[1].Trim() : string.Empty;
        string? unattended = null;

        foreach (var word in ticket.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            // The token alone is not a bypass. A bare prefix with nothing after it is somebody who
            // stopped typing half way through the thing that scopes it to one frame, and reading
            // that as "bypass everywhere" is the fleet-wide switch this design exists to prevent.
            if (word.StartsWith(ArrayFirmwareFlash.UnattendedPrefix, StringComparison.Ordinal)
                && word[ArrayFirmwareFlash.UnattendedPrefix.Length..] is { Length: > 0 } named)
            {
                unattended = named;
            }
        }

        return new ArrayFlashAuthorisation(digest, ticket, unattended);
    }

    /// <summary>Whether this authorisation skips the local approval on <paramref name="deviceId"/>.</summary>
    public bool BypassesLocalApproval(string deviceId) =>
        UnattendedDeviceId is { Length: > 0 } named
        && string.Equals(named, deviceId, StringComparison.Ordinal);

    /// <summary>Whether it carries a bypass meant for some other frame.</summary>
    public bool BypassNamesAnotherDevice(string deviceId) =>
        UnattendedDeviceId is { Length: > 0 } named
        && !string.Equals(named, deviceId, StringComparison.Ordinal);
}

/// <summary>What one look at the authorisation concluded.</summary>
/// <param name="Refusal">Why nothing was written, or null when a flash was performed.</param>
/// <param name="Flashed">Whether <c>dfu-util</c> actually ran.</param>
/// <param name="Succeeded">Whether the array came back reporting the target firmware.</param>
/// <param name="Summary">One sentence an operator can read.</param>
public readonly record struct ArrayFlashOutcome(
    ArrayFlashRefusal? Refusal,
    bool Flashed,
    bool Succeeded,
    string Summary);

/// <summary>Everything <see cref="ArrayFirmwareFlash"/> needs to do its one job.</summary>
public sealed record ArrayFlashServices
{
    /// <summary>The control tool, for the second reading of the firmware version.</summary>
    public required XvfHost Tool { get; init; }

    /// <summary>The filesystem, for sysfs and for the images.</summary>
    public required ISystemFiles Files { get; init; }

    /// <summary>How <c>dfu-util</c> is started. The only writer in this product.</summary>
    public required IProcessRunner Processes { get; init; }

    /// <summary>The pinned images and their digests.</summary>
    public required XvfFirmwareInstaller Installer { get; init; }

    /// <summary>The window that holds updates, reboots and the bench power switch off.</summary>
    public required ArrayFlashWindow Window { get; init; }

    /// <summary>
    /// The person at the frame, and the screen that asks them — the one interlock software cannot be.
    /// </summary>
    public required ArrayFlashApproval Approval { get; init; }

    /// <summary>Where the event trail goes.</summary>
    public required IReconcileTelemetry Telemetry { get; init; }

    /// <summary>Where the spent authorisation is remembered, durably.</summary>
    public required IStateStore Store { get; init; }

    /// <summary>The clock, for timing the write and for the event.</summary>
    public required IAgentClock Clock { get; init; }

    /// <summary>Where refusals are logged.</summary>
    public required IAgentLog Log { get; init; }

    /// <summary>The Fleet Manager's settings, which is where an authorisation arrives.</summary>
    public required FleetValues Values { get; init; }

    /// <summary>The frame this is about.</summary>
    public required string DeviceId { get; init; }

    /// <summary>Whether somebody is on a call right now.</summary>
    public Func<bool>? CallActive { get; init; }

    /// <summary>Whether a new agent binary is staged and this process is about to restart.</summary>
    public Func<bool>? RestartPending { get; init; }

    /// <summary>Whether a new agent version is being fetched or put in place right now.</summary>
    /// <remarks>
    /// Its end is a restart, so a write that began under it would hold that restart up or be held up
    /// by it (decision 104).
    /// </remarks>
    public Func<bool>? Updating { get; init; }

    /// <summary>
    /// How far the reconcile pass has got towards the question, or null where there is no pass.
    /// </summary>
    /// <remarks>
    /// The question may only stand on a frame that is standing still for it: everything stops until
    /// somebody answers, and it is the consent step in the graph that does the stopping. Raised any
    /// earlier, the question would sit on top of a frame that was still changing and restarting
    /// itself underneath it.
    /// </remarks>
    public Func<ArrayFlashTurn>? Turn { get; init; }
}

/// <summary>
/// <b>The one code path in this product that can write firmware to the microphone array</b>, and
/// every interlock that stands in front of it (decision 91).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this is beside the loop and not a resource, when the operator asked for convergence.</b>
/// §2.3's contract is <i>Observe → Compare → Act (only on drift) → Verify</i>, and a resource's Act
/// must be able to succeed. A firmware-version resource's Act cannot: on a frame nobody has
/// authorised, it would drift, spend three attempts and three reboots, escalate, and by decision 68
/// stop the whole pass — so a frame carrying a factory array would never converge its screen, its
/// camera or its speaker over a number nobody had agreed to write. That is decision 90's reasoning
/// and it is still correct; what decision 91 changes is the conclusion drawn from it. The flash is
/// not made into a resource that lies. It is made into a deliberate, interlocked, single-use
/// operation that the fleet can *see* the need for — <see cref="ArrayFirmwareReporter"/> reports
/// every frame's running firmware against the pinned target — and that the images resource
/// <c>firmware.xvf3800.image</c> prepares every frame in the fleet for, unattended and with no risk.
/// Convergence is therefore: every frame carries the target image and knows whether it is running
/// it, and turning that into a write is one deliberate act per frame.
/// </para>
/// <para>
/// <b>The authorisation names a digest, not a version, and it is spent before anything starts.</b>
/// The same version string has been published twice with different bytes, so a version number
/// authorises nothing in particular — <see cref="XvfFirmwarePin"/> records the measurement. The
/// setting therefore carries the target image's SHA-256, optionally followed by <c>:</c> and any
/// ticket the operator likes; the whole string is written to
/// <see cref="ConsumedFileName"/> with <see cref="IStateStore.WriteSecretAtomic"/> <i>before</i>
/// <c>dfu-util</c> is started, and an authorisation equal to the one already recorded is refused.
/// Two properties follow that a persistent setting could not otherwise have. A crash between the
/// consume and the write cannot re-authorise, because the record is on the card and fsynced. And
/// re-authorising is an explicit act: the operator has to write a <i>different</i> string, which is
/// what the ticket is for. The old <c>audio.firmwareFlashAuthorised</c> was a plain version string
/// and re-authorised on every pass for ever.
/// </para>
/// <para>
/// <b>Up to <see cref="MaxAttempts"/> writes, and the difference between the two kinds of failure
/// is the whole of the design.</b> This paragraph used to say <i>one attempt, never a second</i>,
/// and that was structural: the authorisation was spent before <c>dfu-util</c> started, so a write
/// that did not take could not be retried by anything but a human. The operator has replaced that
/// with three attempts, for consistency with every other repair in this product. What the change
/// costs is real and is stated here rather than left for somebody to discover: a write that
/// completed and did not produce the pinned firmware is now followed by another write, with no
/// person in between, where before it stopped and asked for one.
/// <br/><br/>
/// <b>Two failures wear the same clothes and only one of them is retried.</b> A <i>refused</i> flash
/// wrote nothing — every pre-flight refusal returns before <see cref="FlashAsync"/> is entered, and
/// none of them spends anything, so the operator's intent stays armed and no attempt is used. A
/// <i>completed</i> write that did not persist is what the retry is for: <c>dfu-util</c> ran to
/// completion and returned, the marker was cleared because the write is over, and the array either
/// did not come back on the pinned firmware or came back on a different build of it. An
/// <i>interrupted</i> write is neither, and nothing here retries it: the process was killed
/// mid-write, <see cref="ArrayFlashWindow"/>'s durable marker outlived it, and the next process
/// refuses everything with <see cref="ArrayFlashRefusal.PreviousFlashUnfinished"/> until a person
/// has looked and removed the file. That latch is untouched and is not one of the three — how far a
/// half-written partition got is a state this frame cannot measure, and the right answer to a state
/// you cannot measure is still a person rather than another attempt.
/// <br/><br/>
/// <b>Two conditions end the loop early, and both exist to stop a retry doing harm.</b> The array is
/// re-read before every attempt after the first: a unit that has by then come back on the target
/// image and the pinned profile is a success and is not written again, and a unit that is not on the
/// USB bus at all is left alone, because <c>dfu-util -e</c> has nothing to detach and a board that
/// did not come back needs the Safe Mode gesture rather than another download.
/// <br/><br/>
/// <b>§2.5's attempt budget is not involved</b>, and this is deliberate rather than an oversight:
/// the flash is beside the loop, not in it, so the count below is its own and nothing about the
/// reconcile loop's budget, ordering or reboot model moves for it.
/// <br/><br/>
/// <b>One correction is kept because it outlives the decision that prompted it.</b> This paragraph
/// once said that "retrying a partial write is the documented route from a recoverable board to an
/// unrecoverable one". No such documentation exists — it was searched for — and XMOS documents the
/// opposite: <i>"Another download operation may be reattempted."</i> The narrow supported claim is
/// about the <c>all_ff</c> <i>erase</i>, not about a write. That the vendor permits a re-attempt is
/// what makes the operator's three attempts defensible rather than merely instructed.
/// </para>
/// <para>
/// <b>The verify is evidence, not a timer.</b> The Act does not sleep five seconds and declare
/// victory; it polls <c>/sys/bus/usb/devices/*/bcdDevice</c> until the array re-enumerates
/// reporting the target version, up to <see cref="ReEnumerationTimeout"/>, and asks the control tool
/// for its own answer as a second reading. An array that never comes back is reported as an array
/// that never came back.
/// </para>
/// <para>
/// <b>What no software can do, said plainly rather than implied.</b> Mains loss during the write is
/// unguardable at the device; the harness-side refusal named in decision 91 is a mitigation on the
/// workstation, not a guarantee. Board revision is not readable in software at all — not in the USB
/// descriptors and not in the control tool's command set — and upstream issue #32 reports the target
/// firmware not booting on a V1.1 board, so <i>no interlock in this file addresses the largest
/// single risk of the operation</i>. It used to be why a recovery pair shipped on the card and why
/// decision 91 made a rehearsed Safe Mode recovery a binding precondition of any first flash. Both
/// are gone on the operator's decision: <see cref="XvfFirmwarePin"/> records why the pair went, and
/// <see cref="ArrayFlashVoice"/> records why this project no longer supports Safe Mode at all and
/// what that costs — in one sentence, a board that stops presenting itself over USB now goes back to
/// the maintainer, because the software has no route back from that state and never could have had
/// one that did not begin with somebody's hands. <c>reference/xvf3800-recovery-model.md</c> keeps
/// the measured record of the route that was dropped.
/// </para>
/// </remarks>
public sealed class ArrayFirmwareFlash
{
    /// <summary>The fleet setting an authorisation arrives in (§3.4).</summary>
    /// <remarks>
    /// Per-device by construction: §3.4's settings are fleet defaults with per-device overrides, and
    /// nothing here has a catalog default — an absent value is <see cref="ArrayFlashRefusal.NotAuthorised"/>.
    /// Setting it fleet-wide would authorise one flash on every frame that has not already spent
    /// that exact string, which is a thing an operator can do and should have to mean.
    /// </remarks>
    public const string AuthorisationKey = "audio.arrayFirmwareFlash";

    /// <summary>Where the spent authorisation is remembered, durably.</summary>
    public const string ConsumedFileName = "array-flash.consumed";

    /// <summary>
    /// The operator's scoped bypass, written inside the authorisation's ticket as
    /// <c>&lt;prefix&gt;&lt;deviceId&gt;</c>.
    /// </summary>
    /// <remarks>
    /// <b>A frame may be somewhere nobody can stand</b>, so the local approval has to be skippable —
    /// and every property that makes it safe to skip comes from where the token lives rather than
    /// from the token itself. It is inside the single-use authorisation, so it is spent by the same
    /// atomic write and cannot be left on. It carries a device id, so it cannot become a fleet
    /// default. It is a sentence rather than a flag, so nobody sets it without reading it. See
    /// <see cref="ArrayFlashAuthorisation"/> for the whole of that reasoning, and
    /// <see cref="UnattendedWarning"/> for the words an operator has to have accepted.
    /// </remarks>
    public const string UnattendedPrefix = "unattended-nobody-at-this-frame-i-accept-mains-loss-destroys-it=";

    /// <summary>
    /// The warnings an operator is accepting by writing <see cref="UnattendedPrefix"/> into a ticket.
    /// </summary>
    /// <remarks>
    /// Carried on the frame and emitted verbatim into the <c>array-flash</c> event of every
    /// unattended write, so the trail records not only that a frame was flashed with nobody in front
    /// of it but exactly what was being accepted when it was. It is a constant here because the
    /// agent is the thing that acts on the bypass, and a warning that lives only in the surface an
    /// operator reads can drift away from the behaviour it describes.
    /// </remarks>
    public static IReadOnlyList<string> UnattendedWarning { get; } =
    [
        "Nobody will be standing at this frame while its microphone is written.",
        "Mains loss during the write is unguardable at the device: no interlock in this product can reach it, and a "
            + "write interrupted by loss of power can leave the microphone unusable until somebody recovers it by hand.",
        "This product has no recovery for a microphone that no longer starts: somebody has to go to the frame and "
            + "replace it or repair it by hand.",
        "This applies to one write on one named frame. It is spent the instant the write starts and authorises "
            + "nothing afterwards.",
    ];

    /// <summary>The program that performs the write. Named in this file and nowhere else.</summary>
    public const string DfuUtil = "dfu-util";

    /// <summary>Where <c>pkg.dfu-util</c> puts it.</summary>
    public const string DfuUtilPath = "/usr/bin/" + DfuUtil;

    /// <summary>How often the authorisation is looked for.</summary>
    /// <remarks>
    /// A tick with no authorisation reads one string and returns, so the interval is sized against
    /// how long an operator should wait after pressing the button rather than against any cost.
    /// </remarks>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(1);

    /// <summary>How often it looks while one of its own screens is up.</summary>
    /// <remarks>
    /// The screen is the reason, not the flash. While a firmware question is covering a household's
    /// photos, every condition that would take it away again — a call starting, an update landing,
    /// the operator changing their mind — has to be noticed in seconds rather than in a minute.
    /// </remarks>
    public static readonly TimeSpan PromptInterval = TimeSpan.FromSeconds(5);

    /// <summary>How long a report to the Fleet Manager may take before this class goes on without it.</summary>
    /// <remarks>
    /// A send on a dead connection has no deadline of its own. Nothing here may wait for one: not the
    /// write's outcome, and not the loop that takes the question off the panel when a call starts.
    /// The report itself carries on, and is kept on the card when it does not get through.
    /// </remarks>
    public static readonly TimeSpan ReportPatience = TimeSpan.FromSeconds(30);

    /// <summary>How long the array is given to come back after the write.</summary>
    /// <remarks>
    /// The write itself is reported upstream at about thirty seconds and has never been measured in
    /// this repository. Ninety seconds is three times that, and the cost of the bound being
    /// generous is a report that arrives late rather than a wrong one.
    /// </remarks>
    public static readonly TimeSpan ReEnumerationTimeout = TimeSpan.FromSeconds(90);

    /// <summary>How often the bus is re-read while waiting.</summary>
    public static readonly TimeSpan ReEnumerationPoll = TimeSpan.FromSeconds(2);

    /// <summary>How many times one authorisation may write, if the earlier writes do not persist.</summary>
    /// <remarks>
    /// <b>Three, because everything else in this product retries three times</b> — the operator's
    /// decision, replacing a design in which the authorisation was spent before the write precisely
    /// so that a failure could never be retried. It is a count of <i>completed</i> writes whose
    /// result did not stick, never of refusals and never of interruptions; see this class's remarks
    /// for the distinction, which is what keeps a half-written partition out of the retry path.
    /// The number is deliberately not read from §2.5's budget: that budget belongs to the reconcile
    /// loop and this operation is beside it.
    /// </remarks>
    public const int MaxAttempts = 3;

    private readonly ArrayFlashServices _services;
    private ArrayFlashRefusal? _reported;
    private string? _reportedWhy;

    /// <summary>Creates the flash for one frame.</summary>
    public ArrayFirmwareFlash(ArrayFlashServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
    }

    /// <summary>The argument vector the write uses, for <paramref name="path"/>.</summary>
    /// <remarks>
    /// Upstream's own documented flow, unchanged: <c>-e</c> detaches the device out of run-time
    /// mode into DFU mode, <c>-a 1</c> targets the <b>Upgrade</b> partition and never the Factory
    /// one Safe Mode lives in, <c>-D</c> downloads, and <c>-R</c> resets afterwards so the array
    /// re-enumerates as an audio device. It is a vector rather than a command line, so there is no
    /// shell and no place a fleet value could become a second command; the only value that varies is
    /// the path, and it is the path of a file this process has just re-hashed against the pin.
    /// </remarks>
    public static IReadOnlyList<string> Arguments(string path) => ["-R", "-e", "-a", "1", "-D", path];

    /// <summary>
    /// What one look concluded: a refusal, or the authorisation a write may now start for.
    /// </summary>
    /// <param name="Refusal">Why nothing may be written, or null when everything permits it.</param>
    /// <param name="Authorisation">The exact string a write would be bound to and would spend.</param>
    /// <param name="Parsed">That string taken apart, so the write does not parse it a second time.</param>
    /// <remarks>
    /// <b>The implicit conversion is what keeps the refusal sites unchanged</b>, and that matters more
    /// than it looks: this method's body is a ladder of a dozen guards, every one of which is exercised
    /// by a test asserting no process started, and rewriting each <c>return</c> to wrap itself would
    /// have been a dozen chances to change one of them by hand. A refusal carries no authorisation
    /// because a refusal is precisely the case where none may be spent.
    /// </remarks>
    private readonly record struct ArrayFlashConsideration(
        ArrayFlashOutcome? Refusal,
        string Authorisation,
        ArrayFlashAuthorisation Parsed)
    {
        public static implicit operator ArrayFlashConsideration(ArrayFlashOutcome refusal) =>
            new(refusal, string.Empty, default);
    }

    /// <summary>Looks once for an authorisation, and performs the flash if everything permits it.</summary>
    /// <remarks>
    /// <b>The whole operation, and it is what <c>firmware.xvf3800.written</c>'s Act calls.</b> The
    /// graph decides <i>whether</i> a write is called for and reports each rung of that decision; this
    /// decides whether it may start <i>in the second before <c>dfu-util</c> does</i>, and performs it.
    /// The two are deliberately not the same check — a resource says what was true at the last pass,
    /// and a unit can be unplugged between them.
    /// </remarks>
    public async Task<ArrayFlashOutcome> TickAsync(CancellationToken cancellationToken)
    {
        var considered = await ConsiderAsync(writing: true, cancellationToken).ConfigureAwait(false);

        return considered.Refusal
            ?? await FlashAsync(considered.Authorisation, considered.Parsed, cancellationToken)
                .ConfigureAwait(false);
    }

    /// <summary>
    /// Everything a tick decides and none of what it writes — the screen half, on its own.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is what the loop beside the reconciler runs now, and the split is the whole of the
    /// move into the graph.</b> Raising a firmware question on the panel, refreshing it, and taking it
    /// away when a call starts are all things that have to happen on a five-second cadence; the
    /// reconcile pass runs every five minutes and its Observe may have no side effects at all, so it
    /// can do neither. The write is the other half, and it belongs to
    /// <c>firmware.xvf3800.written</c>'s Act, where §2.4's reboot then proves across a boot that the
    /// array came back on the firmware it was given.
    /// </para>
    /// <para>
    /// It returns the refusal, or <see langword="null"/> when everything permits a write — which
    /// this method deliberately does not then perform. Nothing here starts a process.
    /// </para>
    /// </remarks>
    public async Task<ArrayFlashOutcome?> PrepareAsync(CancellationToken cancellationToken) =>
        (await ConsiderAsync(writing: false, cancellationToken).ConfigureAwait(false)).Refusal;

    /// <summary>
    /// Whether somebody at this frame has agreed to the write that is outstanding on it.
    /// </summary>
    /// <remarks>
    /// That yes lives in this process and nowhere else, so any restart before the write loses it and
    /// the frame would have to ask again. The pass therefore goes to the write first while it stands
    /// (decision 104). An unattended authorisation is not a yes in this sense: it is a setting, and it
    /// is still there after a restart.
    /// </remarks>
    public bool YesStands =>
        Outstanding(_services.Values, _services.Store) is { } authorisation
        && string.Equals(_services.Approval.ApprovedFor, authorisation, StringComparison.Ordinal)
        && !ArrayFlashAuthorisation.Parse(authorisation).BypassesLocalApproval(_services.DeviceId);

    /// <summary>
    /// One look at the authorisation and at everything in front of it, with no write.
    /// </summary>
    /// <param name="writing">
    /// Whether the pass asks this for the write itself. It would not be here if the frame had stopped
    /// on another step, and the rows that <see cref="ArrayFlashServices.Turn"/> reads are still those
    /// of the pass before.
    /// </param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <remarks>
    /// The screen is managed from here — every refusal takes this class's question off the panel and
    /// the local-approval path puts one up — because that is the one part of the decision that is a
    /// side effect, and §2.3 forbids a resource's Observe from having any.
    /// </remarks>
    private async Task<ArrayFlashConsideration> ConsiderAsync(bool writing, CancellationToken cancellationToken)
    {
        var pin = _services.Installer.Pin;
        var target = pin.Target;

        // First, and unconditionally. A marker left by a previous process means a write began and
        // nothing on this frame knows how far it got — and an unattended second write onto an
        // unknown state is a decision nobody made. Only a person deletes this.
        if (_services.Window.Interrupted)
        {
            // The same durable evidence, put on the screen the person is standing in front of. It
            // used to branch here on whether any unit was still on the bus, because a board that did
            // not come back got the Safe Mode gesture spelled out on the panel. That screen and this
            // project's whole support for Safe Mode went on 2026-08-24 — ArrayFlashVoice carries the
            // account and what it costs — so there is one screen and it says the true thing about
            // both cases: a write was interrupted and this frame cannot tell whether the microphone
            // is well.
            var attached = XvfArrayUsb.Attached(_services.Files);
            _services.Approval.Interrupted();

            // Not withdrawn, and that is the operator's decision rather than an omission. An
            // unfinished write is the one state on this frame that nothing can measure and nothing
            // will retry, so it stays on the panel until somebody acknowledges it. The marker stays
            // behind it, so every later start of the agent says it once more, which is what §1.2
            // principle 3 asks for.
            return await RefuseAsync(
                ArrayFlashRefusal.PreviousFlashUnfinished,
                "A previous firmware write on this frame never finished — "
                + (_services.Window.InterruptedDetail ?? "no detail was recorded")
                + (attached.Count > 0
                    ? ". A microphone unit is still on the bus, so it may be well — this frame cannot tell."
                    : ". No microphone unit is on the bus at all, so the unit did not come back from that write.")
                + " Nothing further will be written until somebody has looked at the microphone unit and removed "
                + _services.Store.PathOf(ArrayFlashWindow.MarkerFileName) + ".",
                cancellationToken).ConfigureAwait(false);
        }

        if (_services.Values.Find(AuthorisationKey) is not { } authorisation)
        {
            _services.Approval.Withdraw();
            return Quiet(ArrayFlashRefusal.NotAuthorised, "No firmware write is authorised on this frame.");
        }

        if (string.Equals(Consumed(), authorisation, StringComparison.Ordinal))
        {
            _services.Approval.Withdraw();
            return Quiet(
                ArrayFlashRefusal.AlreadyConsumed,
                "This firmware authorisation has already been used. Authorising another write means writing a different value.");
        }

        var parsed = ArrayFlashAuthorisation.Parse(authorisation);
        if (!string.Equals(parsed.Digest, target.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            _services.Approval.Withdraw();
            return await RefuseAsync(
                ArrayFlashRefusal.NotThePinnedImage,
                $"The firmware authorisation names sha256 {Short(parsed.Digest)}, and the only image this build may write is "
                + $"{target.Name} at sha256 {Short(target.Sha256)}. Nothing was written.",
                cancellationToken).ConfigureAwait(false);
        }

        // Deferrals, before anything is spent. Both of these are ordinary and both come back on the
        // next tick with the authorisation still armed. Both also take the screen back: a firmware
        // question must never be sitting on top of a call somebody has just started. It is put aside
        // rather than withdrawn, so it is back as soon as the call is over.
        if (Deferral() is { } deferred)
        {
            _services.Approval.StepAside();
            return Quiet(deferred.Kind, deferred.Why);
        }

        _services.Approval.Return();

        // An unattended write asks nobody anything, so on a frame that has stopped on another step
        // there is nothing to make ready. Without this every look read the unit and gave an approval
        // that StandDown took back again, once a minute for as long as the frame stood still
        // (decision 104).
        if (!writing
            && parsed.BypassesLocalApproval(_services.DeviceId)
            && _services.Turn?.Invoke() is { StoppedOn: { Length: > 0 } stoppedOn })
        {
            _services.Approval.Withdraw();
            return await RefuseAsync(
                ArrayFlashRefusal.AnotherStepFirst,
                $"An unattended firmware write is authorised on this frame, and the frame has stopped on '{stoppedOn}'. "
                + "The write follows once that step is in order. The authorisation is still armed.",
                cancellationToken).ConfigureAwait(false);
        }

        if (await PreflightAsync(cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            // AlreadyAtTarget spends the authorisation and every other pre-flight refusal does not.
            // A frame that is already running the target has done what was asked, so leaving the
            // authorisation armed would let a later array swap be flashed by nobody's decision; a
            // frame missing an image or a tool has done nothing, and the operator's intent still
            // stands once the missing thing arrives.
            if (refusal.Kind == ArrayFlashRefusal.AlreadyAtTarget)
            {
                Consume(authorisation);
            }

            // Every pre-flight refusal takes this class's screen off the panel and none of them
            // puts one up. An unrecognised unit is narrated by `firmware.xvf3800.recognised`, which
            // is a rung of the graph and escalates — so the full-screen message is the reconciler's
            // stopped-frame narration, composed from the same ruling this refusal carries. A second
            // screen of this class's own would be decision 83's two surfaces disagreeing.
            _services.Approval.Withdraw();

            return await RefuseAsync(refusal.Kind, refusal.Why, cancellationToken).ConfigureAwait(false);
        }

        // Last, and deliberately last. Everything above is a machine answering a machine, and none
        // of it needs a person; asking a household to stand by a frame that then refuses for a
        // missing image would teach them that the question means nothing. From here everything is
        // ready and the only thing left is whether somebody has said the write may start.
        if (await ApprovedAsync(authorisation, parsed, writing, cancellationToken).ConfigureAwait(false) is { } waiting)
        {
            return waiting;
        }

        return new ArrayFlashConsideration(null, authorisation, parsed);
    }

    /// <summary>
    /// <b>The interlock that is a person</b> — null when the write may start, a refusal when not.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Mains loss during a DFU write is unguardable at the device and destroys the unit; the only
    /// mitigation that exists is somebody in the room who has been told that and has agreed to it.
    /// So this is the last gate and it is the one that cannot be satisfied by the frame itself: it
    /// puts <see cref="ArrayFlashVoice.Asking"/> on the panel and waits, and the authorisation stays
    /// armed for as long as it waits.
    /// </para>
    /// <para>
    /// <b>The operator's bypass is checked first and is scoped to this device.</b> A bypass naming
    /// another frame is not a bypass here — it is ignored, said out loud in the journal, and the
    /// household is asked exactly as it would have been — which is what stops a fleet-wide setting
    /// from silently skipping the local step everywhere.
    /// </para>
    /// </remarks>
    private async Task<ArrayFlashOutcome?> ApprovedAsync(
        string authorisation,
        ArrayFlashAuthorisation parsed,
        bool writing,
        CancellationToken cancellationToken)
    {
        if (string.Equals(_services.Approval.ApprovedFor, authorisation, StringComparison.Ordinal))
        {
            return null;
        }

        if (parsed.BypassesLocalApproval(_services.DeviceId))
        {
            _services.Approval.Approve(
                authorisation,
                "the fleet operator authorised it unattended for this device, accepting that "
                + string.Join(" ", UnattendedWarning),
                fromAfar: true,
                wake: !writing && Reached());
            return null;
        }

        if (parsed.BypassNamesAnotherDevice(_services.DeviceId))
        {
            _services.Log.Warn(
                $"The firmware authorisation carries an unattended bypass for {parsed.UnattendedDeviceId}, which is "
                + $"not this frame ({_services.DeviceId}). The bypass is being ignored and somebody at this frame "
                + "will be asked, exactly as they would have been without it.");
        }

        if (_services.Turn?.Invoke() is { Reached: false } turn)
        {
            _services.Approval.Withdraw();

            return turn.StoppedOn is { Length: > 0 } other
                ? await RefuseAsync(
                    ArrayFlashRefusal.AnotherStepFirst,
                    $"A firmware write is authorised on this frame, and the frame has stopped on '{other}'. A yes "
                    + "could not start anything while it is stopped there, so the question comes up once that step "
                    + "is in order. The authorisation is still armed.",
                    cancellationToken).ConfigureAwait(false)
                : Quiet(
                    ArrayFlashRefusal.AnotherStepFirst,
                    "A firmware write is authorised on this frame, and the frame has not got as far as asking for it "
                    + "yet.");
        }

        _services.Approval.Ask(authorisation, Facts());

        return await RefuseAsync(
            ArrayFlashRefusal.AwaitingLocalApproval,
            _services.Approval.Answerable
                ? "A firmware write is authorised on this frame and is waiting for somebody standing at it to "
                    + "agree to it on the screen. Mains loss during the write is the one hazard nothing in this "
                    + "product can guard against, so the write does not start until a person has said they will "
                    + "not take the power away. The frame does nothing else until then."
                : "A firmware write is authorised on this frame, and this frame has no touchscreen, so nobody "
                    + "can agree to it here and nothing will be written. Either give the frame a working panel, "
                    + "or authorise the write unattended for this device by adding '"
                    + UnattendedPrefix + _services.DeviceId + "' to the authorisation's ticket, which accepts "
                    + "that " + string.Join(" ", UnattendedWarning),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Whether the pass has stopped for the question, or true where there is no pass.</summary>
    private bool Reached() => _services.Turn?.Invoke().Reached ?? true;

    /// <summary>What was found on this frame and what would be written, for the question.</summary>
    /// <remarks>
    /// The operator asked for exactly these three: what hardware is detected, what firmware is
    /// detected, and what the frame wants to do. The unit's name comes from the one entry of the
    /// allowlist it matched, so the screen can only name a unit the hardware gate has recognised, and
    /// the serial number is there because two of these units look the same.
    /// </remarks>
    private ArrayFlashFact[] Facts()
    {
        var unit = Identity ?? default;
        var known = ArrayHardwareGate.Allowlist.FirstOrDefault(profile => profile.Covers(unit));

        return
        [
            new ArrayFlashFact(
                "Found",
                (known?.Name ?? "a microphone unit") + ", serial number " + (unit.Serial ?? "unreadable")),
            new ArrayFlashFact("Runs now", "firmware " + Dotted(unit.DescriptorVersion ?? unit.ControlVersion)),
            new ArrayFlashFact("Will write", "firmware " + Dotted(_services.Installer.Pin.Target.Version)),
        ];

        static string Dotted(string? version) => version?.Replace(' ', '.') ?? "that cannot be read";
    }

    /// <summary>
    /// Takes this class's own screen off the panel when something else needs it, and nothing else.
    /// </summary>
    /// <remarks>
    /// <b>The cheap half of a tick, and the only half worth running quickly.</b> A firmware question
    /// covers whatever the panel was showing, and the one thing it may never cover is somebody's
    /// conversation — so between full ticks this runs on a short cadence and only looks at what other
    /// parts of the agent already know. A full tick would re-hash six megabytes of pinned images and
    /// start three control-tool processes against the device the reconciler is also reading, every
    /// few seconds, for as long as a household took to answer a question.
    /// </remarks>
    /// <returns>Whether a screen was taken away.</returns>
    public bool StandDown()
    {
        var showing = _services.Approval.Prompt is not null;

        if (Deferral() is not null)
        {
            _services.Approval.StepAside();
            return showing && _services.Approval.Prompt is null;
        }

        // Nothing needs the panel, so whatever was put aside comes back, and the screen is made to
        // describe the frame it is on: the touchscreen is found by a watch of its own and the
        // operator's contact details arrive over the link, so either can land after a screen has
        // gone up.
        _services.Approval.Return();

        if (_services.Turn?.Invoke() is { StoppedOn: { Length: > 0 } })
        {
            // The pass gave up on another step after the question went up, or after its yes. Neither
            // "choose" nor "it starts in a moment" is true any more.
            _services.Approval.Withdraw();
        }

        return showing && _services.Approval.Prompt is null;
    }

    /// <summary>
    /// Why a write authorised on this frame is being held back at this instant, or null.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Two reasons to wait, one definition, and the graph reads the same one this class does.</b>
    /// Somebody is on a call, or the frame is about to go down: for an update, or because it was asked
    /// to restart or to switch off. Both are ordinary, both come back on the next look with the
    /// authorisation still armed, and neither spends anything. They are a deferral rather than drift
    /// for a reason that only became visible
    /// once the write moved into the graph: §2.4 crosses a reboot after every Act, so a resource that
    /// reported a call in progress as <i>drift</i> would act, fail, and reboot the frame — in the
    /// middle of the call it was deferring for.
    /// </para>
    /// <para>
    /// It is deliberately not a refusal <i>list</i>. A third condition belongs here only if waiting
    /// is the right answer to it; anything a person has to resolve belongs on the ladder, where it
    /// reaches one.
    /// </para>
    /// </remarks>
    public (ArrayFlashRefusal Kind, string Why)? Deferral()
    {
        if (_services.CallActive?.Invoke() == true)
        {
            return (ArrayFlashRefusal.CallInProgress, "Somebody is on a call; the firmware write is waiting.");
        }

        if (_services.RestartPending?.Invoke() == true)
        {
            return (
                ArrayFlashRefusal.AgentRestartPending,
                "A new agent version is in place and this process is about to restart; the firmware write is waiting.");
        }

        if (_services.Updating?.Invoke() == true)
        {
            return (
                ArrayFlashRefusal.AgentRestartPending,
                "This frame is fetching new software for itself; the firmware write is waiting.");
        }

        return _services.Window.GoingDown is { } leaving
            ? (ArrayFlashRefusal.AgentRestartPending, leaving + "; the firmware write is waiting.")
            : null;
    }

    /// <summary>Ticks once, then on the interval, until asked to stop.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var looked = Outstanding(_services.Values, _services.Store);
            var reached = Reached();

            try
            {
                // Puts an outcome from before the restart back on the panel, ahead of a full look
                // that has the images to hash first.
                StandDown();

                // <b>Prepare, never write.</b> The write is `firmware.xvf3800.written`'s Act now, so
                // this loop exists for the screen: it raises the firmware question, refreshes it, and
                // takes it away. A tick here that also wrote would be a second writer racing the
                // graph's one, and the authorisation is single-use — the loser of that race would be
                // reporting a refusal for a write that had just happened.
                //
                // Not once the yes is in, either. There is nothing left to ask, the write's own Act
                // makes every one of these checks again, and a look that failed because the pass was
                // reading the same unit at that moment would throw the yes away.
                if (looked is null
                    || !string.Equals(_services.Approval.ApprovedFor, looked, StringComparison.Ordinal))
                {
                    await PrepareAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
            {
                // A failed tick costs one look at a setting. Taking the process down over it would
                // cost the frame its product, and the authorisation is still there next time.
                _services.Log.Warn($"An array firmware tick failed and was skipped: {exception.Message}");
            }

            // One long sleep on a frame with nothing to say — which is every frame, nearly always —
            // and a series of short ones while a write is waiting or a screen of this class's own is
            // up. What the short ones buy is not a faster flash: it is a question that comes off the
            // panel in seconds when a call starts or the Fleet Manager answers it, and that comes up
            // in seconds once the pass has stopped for it.
            var waited = TimeSpan.Zero;

            while (waited < DefaultInterval)
            {
                var slice = _services.Approval.Engaged || looked is not null
                    ? PromptInterval
                    : DefaultInterval - waited;

                try
                {
                    await _services.Clock.DelayAsync(slice, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                waited += slice;
                StandDown();

                if (!string.Equals(looked, Outstanding(_services.Values, _services.Store), StringComparison.Ordinal)
                    || (looked is not null && !reached && Reached()))
                {
                    break;
                }
            }
        }
    }

    /// <summary>Everything the last pre-flight could read about the attached unit, or null.</summary>
    public ArrayIdentity? Identity { get; private set; }

    /// <summary>What the hardware gate concluded on the last pre-flight that reached it.</summary>
    public ArrayGateVerdict? Verdict { get; private set; }

    /// <summary>The whole of that conclusion — both halves of the message it composed.</summary>
    public ArrayGateRuling? Ruling { get; private set; }

    /// <summary>The firmware version the array reports over USB, or null.</summary>
    /// <remarks>
    /// The descriptor reading, which needs no tool, no root and no process. It is the pre-flight's
    /// idempotency check and half of the post-flash verify.
    /// </remarks>
    public string? DescriptorVersion()
    {
        var attached = XvfArrayUsb.Attached(_services.Files);
        return attached.Count == 1 ? XvfArrayUsb.Version(attached[0].BcdDevice) : null;
    }

    private async Task<(ArrayFlashRefusal Kind, string Why)?> PreflightAsync(CancellationToken cancellationToken)
    {
        var installer = _services.Installer;
        var pin = installer.Pin;

        if (!_services.Files.FileExists(DfuUtilPath))
        {
            return (ArrayFlashRefusal.DfuUtilMissing,
                $"{DfuUtilPath} is not installed on this frame, so nothing could write the image.");
        }

        // Re-hashed here and not trusted from the resource that installed it. A record that the
        // image was verified once would outlive the bytes it describes, and the reader that matters
        // is the one about to hand the file to dfu-util.
        if (!await installer.VerifyAsync(pin.Target, cancellationToken).ConfigureAwait(false))
        {
            return (ArrayFlashRefusal.ImageNotVerified,
                $"{XvfFirmwareInstaller.PathOf(pin.Target)} is missing or does not match the pinned digest, "
                + "and an unverified image must never be written to an array.");
        }

        // A recovery-pair check stood here and its removal is recorded rather than silent. It
        // refused unless `4mb_all_ff.bin` and a v2.0.6 fallback were both on the card and hashed to
        // their pins — "the way back has to be on the card before the way forward is taken". What
        // was measured on 2026-08-24 is that neither file is part of any way back this product can
        // need: a DFU download erases the whole upgrade section before it writes, so the erase image
        // has nothing to do; Seeed's own documented recovery is enter Safe Mode and flash the
        // firmware, with no erase step; the corruption the erase image was published for is fixed in
        // firmware from v2.0.9 and is caused by SAVE_CONFIGURATION, which this repository sends
        // nowhere; and the fallback version was one commit's unexplained choice rather than anybody's
        // recommendation. Meanwhile the gate itself was doing harm: the target is vendored and those
        // two were fetched, so this check was the single reason a frame with no network could not
        // flash. XvfFirmwarePin holds the full account and reference/xvf3800-recovery-model.md holds
        // the evidence. What remains true is the part that never depended on the pair: the way back
        // from a bad write is the Safe Mode gesture plus one download of a good image, and the good
        // image is the one this pre-flight has just re-hashed two statements above.

        var attached = XvfArrayUsb.Attached(_services.Files);

        if (attached.Count == 0)
        {
            return (ArrayFlashRefusal.NoArrayAttached,
                $"No {XvfArrayUsb.VendorId}:{XvfArrayUsb.ProductId} device is on this frame's USB bus.");
        }

        if (attached.Count > 1)
        {
            // Named, not counted. "More than one is attached" is a fact nobody can act on; the bus
            // path and the serial of each say which cable to pull.
            return (ArrayFlashRefusal.MoreThanOneArray,
                $"{attached.Count} microphone units are attached, and nothing here can say which one would be "
                + $"written: {ArrayHardwareGate.DescribeAttached(attached)}. Unplug every one except the unit this "
                + "frame is meant to use.");
        }

        // Read before the idempotency check rather than after it, which is a change from the
        // ordering this method used to have and is a correctness fix rather than a tidy-up.
        //
        // <b>"Already at target" cannot be concluded from the version, because the version does not
        // identify the image.</b> Upstream publishes v2.1.0, v2.1.0_16k6ch and v2.1.0_48k2ch, and
        // all three answer VERSION 2 1 0 — the collision is measured, not theorised: issues #22 and
        // #24 read VERSION 2 0 8 off the six-channel build. A frame carrying the 48 kHz variant
        // therefore used to be told "already on the pinned target, nothing was written", spend its
        // authorisation, and report convergence, while its echo canceller silently never converged
        // (issue #31, measured: AEC_AECCONVERGED reads 0 at every system delay on the 48 kHz
        // builds). Nothing in ALSA, PipeWire or the mixer would have said so.
        //
        // So the claim now needs the build configuration as well, and a unit whose profile cannot
        // be read reaches the gate instead — where the refusal names the missing tool and does not
        // spend, which is the right answer to "I cannot tell whether this is converged".
        var scan = await ArrayHardwareGate
            .ReadAsync(_services.Files, _services.Tool, cancellationToken)
            .ConfigureAwait(false);

        var running = XvfArrayUsb.Version(attached[0].BcdDevice);

        if (string.Equals(running, pin.Target.Version, StringComparison.Ordinal)
            && scan.Identity is { BuildConfiguration: { } profile }
            && string.Equals(profile, XvfFirmwarePin.Profile, StringComparison.Ordinal))
        {
            Identity = scan.Identity;

            return (ArrayFlashRefusal.AlreadyAtTarget,
                $"The microphone unit already reports firmware {running} on build configuration {profile}, which is "
                + "the pinned target, so nothing was written.");
        }

        // Everything below is the hardware gate, and it is still last: an unrecognised unit that is
        // genuinely already on the target has had nothing written to it either way, and letting
        // that case reach the spend above is what keeps decision 91's "a later array swap cannot be
        // flashed by nobody's decision" true. A gate refusal does not spend, so a frame whose unit
        // is not the target's image keeps its operator's intent armed until somebody has looked.

        // A third argument used to go in here: whatever a person had typed into
        // `audio.arrayBoardRevision`, which rung 4 could veto on. Both the setting and the rung were
        // removed on 2026-08-24 — ArrayHardwareGate carries the account. What the ladder judges now
        // is only what the frame can read for itself.
        var ruling = ArrayHardwareGate.Judge(scan, pin);

        Identity = scan.Identity;
        Ruling = ruling;
        Verdict = ruling.Verdict;

        if (!ruling.MayWrite)
        {
            return (ArrayFlashRefusal.ArrayNotRecognised, ArrayHardwareGate.Explain(ruling));
        }

        return null;
    }

    private async Task<ArrayFlashOutcome> FlashAsync(
        string authorisation,
        ArrayFlashAuthorisation parsed,
        CancellationToken cancellationToken)
    {
        var pin = _services.Installer.Pin;
        var target = pin.Target;
        var path = XvfFirmwareInstaller.PathOf(target);
        var before = DescriptorVersion() ?? "unreadable";
        var started = _services.Clock.UtcNow;
        var unattended = parsed.BypassesLocalApproval(_services.DeviceId);

        // Taken before anything is spent, and for the whole operation. From here nothing takes the
        // frame down, and a frame that is already on its way down keeps the authorisation it has.
        using var operation = _services.Window.Begin(
            $"writing {target.Name} (sha256 {Short(target.Sha256)}) to the microphone unit");

        if (operation is null)
        {
            return Quiet(
                ArrayFlashRefusal.AgentRestartPending,
                (_services.Window.GoingDown ?? "This frame is about to restart") + "; the firmware write is waiting.");
        }

        // The last look at what a write waits for. The one that let it come this far was taken before the
        // images were read back and the unit was asked what it runs, which takes seconds, and a call can
        // begin in them (decision 107). Nothing is spent yet, so the write simply comes back later.
        if (Deferral() is { } deferred)
        {
            _services.Approval.StepAside();
            return Quiet(deferred.Kind, deferred.Why);
        }

        // Spent first, durably, and only then is anything started. Everything after this line may
        // die at any instant; nothing after this line may authorise a write this method did not
        // perform. The whole authorisation string goes in, which is what makes the operator's
        // unattended bypass single-use by the same act rather than by a mechanism of its own.
        //
        // <b>It is spent once for the whole operation, not once per attempt, and that is what bounds
        // the retry.</b> The operator's three attempts live inside this call: they share one
        // authorisation, one local approval and one event, so an operation that exhausts them leaves
        // exactly the state a single failed write used to leave — an authorisation that is spent,
        // and a frame that will do nothing further until somebody writes a different one.
        Consume(authorisation);

        var transcript = new StringBuilder();
        string? after = null;
        string? control = null;
        string? profile = null;
        ArrayFlashProgress? reading = null;
        var succeeded = false;
        var attempts = 0;
        string? gaveUp = null;

        while (attempts < MaxAttempts)
        {
            if (attempts > 0)
            {
                // <b>Between attempts, and only between attempts.</b> A unit that is not on the bus
                // at all did not come back from the write that just finished, and another
                // `dfu-util -e` has nothing to detach. This product has no software route back from
                // there — Safe Mode support was dropped deliberately, and
                // reference/xvf3800-recovery-model.md keeps the record of what that means — so
                // stopping here is what keeps the retry from turning one unit nobody can help into
                // three refusals nobody reads.
                if (XvfArrayUsb.Attached(_services.Files).Count == 0)
                {
                    gaveUp = " No microphone unit was on the bus after that attempt, so no further write was tried: "
                        + "a unit that does not enumerate cannot be detached into DFU mode, so another write has "
                        + "nothing to talk to. This product has no software route back from that state — see "
                        + "reference/xvf3800-recovery-model.md — and the unit needs a person.";
                    break;
                }
            }

            attempts++;

            var scope = _services.Window.Open(
                $"writing {target.Name} (sha256 {Short(target.Sha256)}) to the microphone unit"
                + (attempts > 1
                    ? string.Create(CultureInfo.InvariantCulture, $", attempt {attempts} of {MaxAttempts}")
                    : string.Empty));
            var returned = false;

            // On the panel for the whole of the write, however it came to be agreed to. An
            // unattended write means nobody was standing there when it started — not that nobody
            // will walk past while it runs, and the person who does needs the same sentence the
            // approver read.
            //
            // <b>Every word of it is drawn by a task of its own, and this thread draws none of
            // them.</b> A screen this thread painted would be composed and published between
            // dfu-util and the drain of its own pipe. AgentStatusHub no longer runs the console or
            // the browser on the thread that publishes, so such a publish would be short; it still
            // has no business there. Claiming the screen moves a number under a lock and returns, and
            // everything after it belongs to the pump.
            //
            // <b>A box and a pump per attempt, rather than one of each for the operation.</b> The
            // box is monotonic on purpose — a stage that stepped backwards would say the write had
            // restarted — so a second attempt needs a second box rather than a way round that rule.
            // The pump takes a new screen epoch with it, which is what makes the previous attempt's
            // last in-flight frame a no-op instead of a bar that jumps backwards.
            var progress = new ArrayFlashProgressBox(target.SizeBytes);
            using var pump = ArrayFlashProgressPump.Start(
                _services.Approval, progress, _services.Log, attempt: attempts);

            try
            {
                _services.Log.Info(
                    $"Writing {target.Name} to the microphone unit: {DfuUtil} {string.Join(' ', Arguments(path))}. "
                    + $"It reported firmware {DescriptorVersion() ?? "nothing"} before this"
                    + (attempts > 1
                        ? string.Create(CultureInfo.InvariantCulture, $", and this is attempt {attempts} of {MaxAttempts}.")
                        : "."));

                // <b>The sink is the box and nothing else, and that is the load-bearing line.</b> It
                // is called on the thread draining the child's pipes, where a block would fill the
                // pipe and stall the write; it does a scan of one short line and one reference
                // write, it cannot throw, and it waits on nothing. Everything that can hang — the
                // screen, the browser channel, the socket to the Fleet Manager — is downstream of it
                // on the pump's task, which this thread never awaits and shares no token, no clock
                // and no lock with.
                var write = await _services.Processes
                    .RunAsync(DfuUtil, Arguments(path), progress.Read, ProcessDeadline.Firmware, cancellationToken)
                    .ConfigureAwait(false);

                // The write is over, one way or the other, from this line on.
                returned = true;

                if (transcript.Length > 0)
                {
                    transcript.Append(Environment.NewLine);
                }

                if (attempts > 1)
                {
                    transcript.Append(
                        CultureInfo.InvariantCulture,
                        $"--- attempt {attempts} of {MaxAttempts} ---{Environment.NewLine}");
                }

                transcript.Append(write.Combined);

                // The stage nothing else could report. dfu-util has exited, so its output has
                // stopped, and what happens now is this frame watching the USB bus for up to ninety
                // seconds. A bar that reached 100% and then said nothing for that long is how a
                // person concludes a frame has hung, and what they reach for when they conclude it
                // is the plug.
                progress.Enter(ArrayFlashStages.ReEnumerating);

                after = await AwaitReEnumerationAsync(target.Version, cancellationToken).ConfigureAwait(false);

                progress.Enter(ArrayFlashStages.Verifying);
            }
            finally
            {
                // <b>Closed only if `dfu-util` actually returned, and that asymmetry is the whole
                // point of the marker.</b> A plain `using` would clear it on the one path it exists
                // for: the agent's token being cancelled mid-write leaves `HostProcessRunner`
                // abandoning — not killing — the child, and systemd is about to take the whole
                // cgroup down with it. A marker cleared there would let the next process start a
                // second write onto an array whose Upgrade partition is in an unknown state. Left
                // behind, it stops every later flash until a person has looked. The in-process
                // window stays open too, so this process also stops updating and stops rebooting for
                // whatever life it has left.
                //
                // <b>This is also the line that keeps a partial write out of the retry.</b> The
                // marker is written per attempt and cleared per attempt, so it is present exactly
                // while dfu-util is running: an interrupted write leaves it behind and the loop
                // never gets another iteration, because the process that would have run one is gone.
                if (returned)
                {
                    scope.Dispose();
                }
            }

            reading = progress.Current;
            control = await ControlVersionAsync(cancellationToken).ConfigureAwait(false);
            profile = await ControlProfileAsync(cancellationToken).ConfigureAwait(false);

            // <b>The version alone cannot say a write landed, so the profile is read as well.</b>
            // The three v2.1.0 images upstream publishes all answer VERSION 2 1 0, so a unit that
            // came back on some other build of the same version would report exactly what a success
            // reports. A profile that reads and disagrees is therefore a failure whatever the
            // version says; a profile that will not read is not, because a unit that has only just
            // re-enumerated may simply not be answering its control interface yet, and calling a
            // good write bad would send somebody to a frame that is well.
            succeeded = Landed(after, control, profile, target);

            if (succeeded)
            {
                break;
            }

            if (attempts < MaxAttempts)
            {
                _services.Log.Warn(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Attempt {attempts} of {MaxAttempts} did not leave the microphone unit on the pinned "
                        + $"firmware — it reports {after ?? "nothing"} over USB and {control ?? "nothing"} to the "
                        + $"control tool, and its build configuration reads {profile ?? "nothing"}. Writing again."));
            }
        }

        // The writing is over. What is left is telling people, and that may not hold up a restart.
        operation.Dispose();

        var elapsed = _services.Clock.UtcNow - started;

        var agreement = after is null || control is null
            ? string.Empty
            : string.Equals(after, control, StringComparison.Ordinal)
                ? " Both readings agree."
                : $" The two readings disagree: the USB descriptor says {after} and the control tool says {control}."
                    + " That has happened at this publisher before and is not by itself evidence that this unit is "
                    + "damaged: upstream issue #29 reports a file named v1.0.7 whose device answers 1.0.5, and it is "
                    + "still unanswered. Report it rather than assuming the board is broken.";

        var summary = string.Create(
            CultureInfo.InvariantCulture,
            $"{(succeeded ? "Wrote" : "Tried to write")} {target.Name} (sha256 {target.Sha256}) to the microphone unit "
            + $"in {elapsed.TotalSeconds:F0} s, in {attempts} of a possible {MaxAttempts} "
            + $"{(attempts == 1 ? "attempt" : "attempts")}. It reported firmware {before} before and "
            + $"{after ?? "nothing"} after, the control tool answers {control ?? "nothing"}, and its build "
            + $"configuration reads {profile ?? "nothing"} against the pinned {XvfFirmwarePin.Profile}.{agreement}");

        summary += gaveUp ?? string.Empty;

        // Who agreed to it is part of the trail, not a detail of how it was started. Six months
        // later "was anybody standing there?" is the first question anybody asks about a unit that
        // came back wrong, and an event that does not answer it makes the answer unknowable.
        summary += unattended
            ? " Nobody at the frame was asked: the fleet operator authorised this write unattended for this device, "
                + "accepting that " + string.Join(" ", UnattendedWarning)
            : " Somebody standing at the frame agreed to it on the screen before it started.";

        if (Identity is { } identity)
        {
            summary += " The unit this was written to reads as: " + identity.Describe() + ".";
        }

        // How far the tool got, in the trail rather than only on a screen nobody may still be
        // looking at. It matters most on the write that did not work: "it stopped at 62% of 933,888
        // bytes, at the download" is the difference between a unit whose Upgrade partition is half
        // written and one that took the whole image and would not come back, and those two need
        // different things doing to them.
        if (reading is { BytesWritten: > 0 } last)
        {
            summary += string.Create(
                CultureInfo.InvariantCulture,
                $" {DfuUtil} last reported {last.BytesWritten} of {target.SizeBytes} bytes sent, at the "
                + $"'{last.Stage}' stage.");
        }

        if (!succeeded)
        {
            summary += " The write did not produce the pinned firmware. Nothing further will be attempted on this "
                + "frame without a new authorisation, and somebody has to look at the unit.";
            _services.Log.Fail(summary);
        }
        else
        {
            _services.Log.Info(summary);
        }

        // The last attempt's pump was stopped by its own `using` as the loop's iteration ended, so
        // nothing is still drawing by the time the outcome goes up. The disposal is what guarantees
        // it happens at all; the placement inside the loop is what guarantees the last thing the
        // panel is asked to draw is the outcome rather than one more frame of a write that has
        // finished.

        // The screen the person who stood guard is owed: whether it worked, that they may unplug
        // the frame again, and something to press. It stays until somebody presses it, on both
        // outcomes and across the restart that follows — there is no timer behind it any more, which
        // is the operator's decision and is recorded where the linger used to be declared.
        //
        // <b>It goes up before the Fleet Manager is told.</b> The person who is standing guard is
        // waiting for this screen, and a report on a dead connection can take as long as it likes.
        //
        // <b>Guarded, because this is the one publish left on the writing thread.</b> The write is
        // over and its outcome is already in the journal by the time this runs, so a screen that
        // cannot be painted has nothing left to spoil. The hub keeps a subscriber's failure away from
        // whoever publishes, so what is left to catch is the screen's own composing and the card the
        // outcome is kept on. An exception out of either would leave the tick reporting a failure for
        // a write that worked, which is the same lie in the other direction. Reporting never decides
        // an outcome, at either end of the operation.
        try
        {
            _services.Approval.Finished(succeeded);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            _services.Log.Warn(
                "The firmware write finished and its outcome could not be put on the frame's screen: "
                + exception.Message
                + ". The outcome above is what happened; only the screen failed.");
        }

        await ReportAsync(
            new DeviceEvent
            {
                DeviceId = _services.DeviceId,
                Kind = DeviceEventKinds.ArrayFlash,
                OccurredUtc = _services.Clock.UtcNow,
                Summary = summary,

                // The tool's own output, verbatim and whole, for every attempt this operation
                // made, each one headed by which attempt it was. This is the one record of what the
                // device said while it was being written, and it is the first thing anybody
                // debugging a bad flash will want.
                Delta = transcript.ToString(),
                Attempts = attempts,
            },
            cancellationToken).ConfigureAwait(false);

        _reported = null;
        _reportedWhy = null;
        return new ArrayFlashOutcome(null, Flashed: true, succeeded, summary);
    }

    /// <summary>
    /// Tells the Fleet Manager, and lets nothing about the telling reach the caller.
    /// </summary>
    /// <remarks>
    /// <b>A report never decides what happened on this frame.</b> One that throws is journalled and
    /// dropped, and one that does not come back is left behind after <see cref="ReportPatience"/> to
    /// finish or fail by itself. Either of them used to end the Act that had just written the unit,
    /// and the pass would then have counted a write that worked as a step that failed. A shutdown
    /// that arrives meanwhile is the caller's to notice, from its own token.
    /// </remarks>
    private async Task ReportAsync(DeviceEvent moment, CancellationToken cancellationToken)
    {
        try
        {
            var telling = TellAsync();

            if (telling.IsCompleted)
            {
                return;
            }

            using var answered = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var patience = _services.Clock.DelayAsync(ReportPatience, answered.Token);
            var first = await Task.WhenAny(telling, patience).ConfigureAwait(false);

            await answered.CancelAsync().ConfigureAwait(false);

            if (first != telling)
            {
                _services.Log.Warn(
                    "The Fleet Manager has not taken the report about the microphone yet, so this frame goes on "
                    + "without waiting for it. What happened is in this journal.");
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            _services.Log.Warn($"Waiting for a report about the microphone failed: {exception.Message}");
        }

        async Task TellAsync()
        {
            try
            {
                await _services.Telemetry.EventAsync(moment, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The agent is stopping, and the report went the way of everything else in it.
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
            {
                _services.Log.Warn(
                    $"The Fleet Manager could not be told about the microphone: {exception.Message}. What happened "
                    + "is in this journal.");
            }
        }
    }

    /// <summary>Waits for the array to come back reporting <paramref name="version"/>.</summary>
    private async Task<string?> AwaitReEnumerationAsync(string version, CancellationToken cancellationToken)
    {
        var deadline = _services.Clock.UtcNow + ReEnumerationTimeout;
        string? seen = null;

        while (true)
        {
            seen = DescriptorVersion() ?? seen;

            if (string.Equals(seen, version, StringComparison.Ordinal) || _services.Clock.UtcNow >= deadline)
            {
                return seen;
            }

            await _services.Clock.DelayAsync(ReEnumerationPoll, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The build configuration the unit reports now, which is what says <i>which</i> image landed.
    /// </summary>
    /// <remarks>
    /// Static and taking the tool, because <c>firmware.xvf3800.verified</c> asks the same question of
    /// the same unit and there must be one answer to it. A frame with no control tool answers null,
    /// which both readers treat as <i>unknown</i> rather than as <i>wrong</i>.
    /// </remarks>
    public static async Task<string?> ControlProfileAsync(XvfHost tool, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tool);

        if (tool.Root() is not { } root)
        {
            return null;
        }

        var reply = await tool
            .RunAsync(root, [ArrayHardwareGate.BuildConfigurationCommand], cancellationToken)
            .ConfigureAwait(false);

        return ArrayHardwareGate.Field(reply.StandardOutput, ArrayHardwareGate.BuildConfigurationCommand)
            ?? ArrayHardwareGate.Field(reply.Combined, ArrayHardwareGate.BuildConfigurationCommand);
    }

    /// <summary>The control interface's own answer, when there is a tool to ask it with.</summary>
    public static async Task<string?> ControlVersionAsync(XvfHost tool, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tool);

        if (tool.Root() is not { } root)
        {
            return null;
        }

        var reply = await tool
            .RunAsync(root, [XvfHost.VersionCommand], cancellationToken)
            .ConfigureAwait(false);

        return XvfHost.Version(reply.StandardOutput) ?? XvfHost.Version(reply.Combined);
    }

    /// <summary>
    /// Whether the unit in front of us runs the image the pin names — <b>the one definition of it</b>.
    /// </summary>
    /// <param name="descriptorVersion">What <c>bcdDevice</c> decodes to, or null.</param>
    /// <param name="controlVersion">What <c>VERSION</c> answered, or null.</param>
    /// <param name="profile">What <c>BLD_MSG</c> answered, or null when it would not read.</param>
    /// <param name="target">The image the pin says this build may write.</param>
    /// <remarks>
    /// <para>
    /// <b>The version alone cannot say it, which is why the profile is in the conjunction.</b> Upstream
    /// publishes three <c>v2.1.0</c> images and all three answer <c>VERSION 2 1 0</c>, so a unit
    /// carrying the 48 kHz or the six-channel build reports exactly what a good write reports. A
    /// profile that reads and disagrees is a failure whatever the version says.
    /// </para>
    /// <para>
    /// <b>A profile that will not read is not a failure</b>, and the asymmetry is deliberate: a unit
    /// that has only just re-enumerated may not be answering its control interface yet, and calling a
    /// good write bad sends somebody to a frame that is well.
    /// </para>
    /// <para>
    /// Static and shared by this class's own post-write check and by
    /// <c>firmware.xvf3800.verified</c>'s Observe. Two spellings of <i>did it land</i> would
    /// eventually disagree, and the disagreement has one direction — a resource escalating over a
    /// write the operation itself had already called good.
    /// </para>
    /// </remarks>
    public static bool Landed(
        string? descriptorVersion,
        string? controlVersion,
        string? profile,
        XvfFirmwareImage target) =>
        (string.Equals(descriptorVersion, target.Version, StringComparison.Ordinal)
                || string.Equals(controlVersion, target.Version, StringComparison.Ordinal))
            && (profile is null || string.Equals(profile, XvfFirmwarePin.Profile, StringComparison.Ordinal));

    /// <summary>The authorisation this frame has durably recorded as spent, or null.</summary>
    /// <remarks>
    /// Read rather than remembered, and read by the graph as well as by this class. It is the record
    /// that outlives the process, which is what makes <i>has a write been carried out on this
    /// frame</i> answerable after a reboot, after a crash, and by a resource that never saw one
    /// happen.
    /// </remarks>
    public static string? Spent(IStateStore store)
    {
        ArgumentNullException.ThrowIfNull(store);

        return store.ReadText(ConsumedFileName)?.Trim() is { Length: > 0 } spent ? spent : null;
    }

    /// <summary>
    /// The authorisation armed on this frame and not yet spent, or null when nothing is outstanding.
    /// </summary>
    /// <remarks>
    /// <b>Null is the ordinary state of every frame in the fleet</b>, and it is what makes the
    /// firmware chain in the graph dormant rather than merely quiet: every step in that chain reads
    /// in sync when this is null, so a frame carrying a factory array converges its screen, its
    /// camera and its speaker exactly as it did before any of it existed. That was decision 90's
    /// objection to firmware in the graph, and answering it is what made the chain buildable.
    /// </remarks>
    public static string? Outstanding(FleetValues values, IStateStore store)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(store);

        if (values.Find(AuthorisationKey) is not { } authorisation)
        {
            return null;
        }

        return string.Equals(Spent(store), authorisation, StringComparison.Ordinal) ? null : authorisation;
    }

    private Task<string?> ControlProfileAsync(CancellationToken cancellationToken) =>
        ControlProfileAsync(_services.Tool, cancellationToken);

    private Task<string?> ControlVersionAsync(CancellationToken cancellationToken) =>
        ControlVersionAsync(_services.Tool, cancellationToken);

    private string? Consumed() => _services.Store.ReadText(ConsumedFileName)?.Trim();

    private void Consume(string authorisation) =>
        _services.Store.WriteSecretAtomic(ConsumedFileName, Encoding.UTF8.GetBytes(authorisation + "\n"));

    /// <summary>A refusal worth telling somebody about, reported once per change.</summary>
    private async Task<ArrayFlashOutcome> RefuseAsync(
        ArrayFlashRefusal refusal,
        string why,
        CancellationToken cancellationToken)
    {
        // The pair, not the kind. One refusal kind can carry materially different sentences — the
        // local approval is waiting on a person, or on a frame that has no touchscreen for one to
        // use — and gating on the kind alone would send whichever arrived first and silently drop
        // the one that told the operator what to do about it.
        if (_reported == refusal && string.Equals(_reportedWhy, why, StringComparison.Ordinal))
        {
            return new ArrayFlashOutcome(refusal, Flashed: false, Succeeded: false, why);
        }

        _reported = refusal;
        _reportedWhy = why;
        _services.Log.Warn(why);

        await ReportAsync(
            new DeviceEvent
            {
                DeviceId = _services.DeviceId,
                Kind = DeviceEventKinds.ArrayFlash,
                OccurredUtc = _services.Clock.UtcNow,
                Summary = why,
                Delta = "expected 'a firmware write', observed 'refused: " + refusal + "'",
            },
            cancellationToken).ConfigureAwait(false);

        return new ArrayFlashOutcome(refusal, Flashed: false, Succeeded: false, why);
    }

    /// <summary>A refusal nobody needs telling about, because it is the ordinary state.</summary>
    private ArrayFlashOutcome Quiet(ArrayFlashRefusal refusal, string why)
    {
        _reported = refusal;
        _reportedWhy = why;
        return new ArrayFlashOutcome(refusal, Flashed: false, Succeeded: false, why);
    }

    private static string Short(string digest) => digest.Length <= 12 ? digest : digest[..12];
}
