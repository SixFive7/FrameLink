using FrameLink.Agent.Hosting;
using FrameLink.Protocol;

namespace FrameLink.Agent.Reconcile;

/// <summary>A restart that cannot happen yet and is asked for again until it can.</summary>
public sealed record RebootWait
{
    /// <summary>The restart that waits.</summary>
    public required RebootRequest Request { get; init; }

    /// <summary>What it waits for, as a clause.</summary>
    public required string Why { get; init; }

    /// <summary>
    /// Whether this is the moment at which it has lasted so long that somebody has to hear of it.
    /// True once in one wait.
    /// </summary>
    public required bool NeedsSomebody { get; init; }

    /// <summary>Whether what it waits for has taken more than <see cref="RebootPatience.TellAfter"/>.</summary>
    public bool TooLong { get; init; }

    /// <summary>
    /// Whether somebody may take the power off to end it. Never while a microphone unit is written.
    /// </summary>
    public bool UnplugHelps { get; init; } = true;

    /// <summary>What the frame says about it on its own screen.</summary>
    public string Line => (TooLong, UnplugHelps) switch
    {
        (false, _) =>
            $"This frame wants to restart and has to wait: {Why}. It restarts by itself as soon as it can.",
        (true, true) => $"This frame wants to restart and cannot: {Why}. {RebootPatience.Stuck}",
        (true, false) =>
            $"This frame wants to restart and has to wait: {Why}. That has taken more than an hour already. "
            + "Do not unplug the frame. It restarts by itself as soon as it can.",
    };

    /// <summary>What the Fleet Manager is told when it <see cref="NeedsSomebody"/>.</summary>
    /// <param name="deviceId">The frame this happens on.</param>
    /// <param name="occurredUtc">Now, by the frame's own clock.</param>
    public DeviceEvent ToEvent(string deviceId, DateTimeOffset occurredUtc) => new()
    {
        DeviceId = deviceId,
        Kind = DeviceEventKinds.Escalation,
        OccurredUtc = occurredUtc,
        Resource = Request.Resource,
        Summary = $"This frame has wanted to restart for {ProcessDeadline.Describe(RebootPatience.TellAfter)} and cannot: {Why}. "
            + (UnplugHelps ? RebootPatience.Stuck : "That has taken more than an hour already. Do not unplug the frame.")
            + (Request.NothingElseHelps
                ? " Until it has restarted it shows no photos, and it keeps asking."
                : " It now looks whether the repair works without the restart."),
        Delta = $"expected a restart to prove '{Request.Change}', observed: {Why}",
        Attempts = Request.Attempt,
    };
}

/// <summary>
/// <b>What a frame does while its restart is refused: wait, and ask again</b> (decision 107).
/// </summary>
/// <remarks>
/// <para>
/// <b>A restart that is refused says nothing about the repair before it.</b> Software is being
/// installed, or a microphone unit is being written, and either is over in a while. It used to cost
/// the repair one of its three attempts, and for a loop of the agent that had ended it was the end
/// at once: the frame stopped until a person came, over a lock that <c>apt</c> held for a minute.
/// So no attempt is spent here, and nothing is written in the ledger.
/// </para>
/// <para>
/// <b>For an hour, and then a repair goes on without its restart.</b> A lock that has stood for
/// <see cref="TellAfter"/> is probably never let go, and the photos of a frame whose repair has worked
/// must not stay away for it. So the restart is answered with <see cref="RebootCrossing.Refused"/>:
/// that costs the attempt, and half a minute later the pass looks again. A repair that took brings the
/// photos back and its attempts are forgotten; one that did not is tried again and is counted, so the
/// third hour is the last. A loop of the agent that has ended comes back with the restart and in no
/// other way, so that one goes on asking (<see cref="RebootRequest.NothingElseHelps"/>).
/// </para>
/// <para>
/// <b>It cannot become an endless row of restarts.</b> What waits is one restart, which
/// <see cref="RebootFloor"/> and <see cref="RebootAllowance"/> counted once before it was first asked
/// for. When those two say no, that is a decision about this frame and not something that passes, and
/// the frame stops for a person as before.
/// </para>
/// <para>
/// <b>And it does not wait in silence.</b> The screen says from the first refusal what the frame waits
/// for, and it says nothing of it any more once nothing waits. After an hour the Fleet Manager is told
/// as well, once in one wait, and every surface says that the plug helps.
/// </para>
/// </remarks>
public sealed class RebootPatience
{
    /// <summary>How long between two times of asking.</summary>
    public static readonly TimeSpan AskAgain = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long is too long: the longest that one package change of this frame's own may take.
    /// </summary>
    public static readonly TimeSpan TellAfter = ProcessDeadline.PackageChange;

    /// <summary>
    /// What to do about something that has kept this frame up for longer than <see cref="TellAfter"/>,
    /// in the words of the screen, the event and a refused press alike.
    /// </summary>
    /// <remarks>
    /// Taking the power off can leave a package half installed, which is why nothing says this in the
    /// first hour. Never for a firmware write: that would break the microphone unit for good.
    /// </remarks>
    public const string Stuck =
        "That has taken more than an hour, so it has probably got stuck. Unplug the frame and plug it in "
        + "again: that helps.";

    private readonly IAgentClock _clock;
    private readonly IAgentLog _log;
    private readonly Action<RebootWait?>? _said;
    private readonly Func<bool>? _lockedTooLong;
    private readonly Lock _gate = new();

    /// <summary>What waits now, the one with the newest thing to say last.</summary>
    private readonly List<(Asking Asking, RebootWait Wait)> _waiting = [];

    /// <summary>Creates the patience.</summary>
    /// <param name="clock">What the wait is measured with.</param>
    /// <param name="log">Where it is written down.</param>
    /// <param name="said">
    /// Handed what the screen has to say: a wait when it begins, when its reason or its words change,
    /// and once when it needs somebody; what else still waits when one is over; and null when nothing
    /// waits any more. A repair and a loop that has ended can wait side by side.
    /// </param>
    /// <param name="lockedTooLong">
    /// Whether the lock that was last looked at has stood too long already, from
    /// <see cref="ShutdownLock.TooLong"/>. A second repair behind the same lock then says so at once.
    /// </param>
    public RebootPatience(
        IAgentClock clock,
        IAgentLog log,
        Action<RebootWait?>? said = null,
        Func<bool>? lockedTooLong = null)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(log);

        _clock = clock;
        _log = log;
        _said = said;
        _lockedTooLong = lockedTooLong;
    }

    /// <summary>Whether something waits that has waited too long and that the plug would end.</summary>
    public bool TooLong
    {
        get
        {
            lock (_gate)
            {
                return _waiting.Exists(entry => entry.Wait is { TooLong: true, UnplugHelps: true });
            }
        }
    }

    /// <summary>Begins to keep count for one restart.</summary>
    /// <param name="request">The restart.</param>
    /// <param name="unplugHelps">Whether the power may be taken off to end what it waits for.</param>
    public Asking For(RebootRequest request, bool unplugHelps = true)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new Asking(this, request, unplugHelps);
    }

    /// <summary>Says <paramref name="wait"/> for <paramref name="asking"/>, or that it is over.</summary>
    /// <remarks>
    /// Told inside the lock, so that the end of one wait can never be told after the beginning of the
    /// next and wipe it off the screen.
    /// </remarks>
    private void Say(Asking asking, RebootWait? wait)
    {
        lock (_gate)
        {
            var waited = _waiting.RemoveAll(entry => ReferenceEquals(entry.Asking, asking)) > 0;

            if (wait is not null)
            {
                _waiting.Add((asking, wait));
            }
            else if (!waited)
            {
                return;
            }

            _said?.Invoke(wait ?? (_waiting.Count > 0 ? _waiting[^1].Wait with { NeedsSomebody = false } : null));
        }
    }

    /// <summary>One restart, for as long as it is refused.</summary>
    public sealed class Asking
    {
        private readonly RebootPatience _patience;
        private readonly RebootRequest _request;
        private readonly bool _unplugHelps;

        private DateTimeOffset? _since;
        private string? _why;
        private bool _tooLong;
        private bool _told;

        internal Asking(RebootPatience patience, RebootRequest request, bool unplugHelps)
        {
            _patience = patience;
            _request = request;
            _unplugHelps = unplugHelps;
        }

        /// <summary>Says why, when that is news, and returns when it is time to ask again.</summary>
        /// <returns>
        /// Whether to ask again. False when a repair has waited for <see cref="TellAfter"/>: its restart
        /// is not coming, and the caller answers <see cref="RebootCrossing.Refused"/> with
        /// <see cref="GaveUp"/>.
        /// </returns>
        public async Task<bool> WaitAsync(string why, CancellationToken cancellationToken)
        {
            var now = _patience._clock.UtcNow;
            _since ??= now;

            var lasted = now - _since.Value >= TellAfter;
            var tooLong = lasted || (_unplugHelps && _patience._lockedTooLong?.Invoke() == true);
            var tell = lasted && !_told;
            var again = !lasted || _request.NothingElseHelps;

            if (tell || tooLong != _tooLong || !string.Equals(_why, why, StringComparison.Ordinal))
            {
                _patience._log.Warn(
                    $"{_request.Resource}: the restart is refused for now: {why}. "
                    + (again
                        ? $"Asking again every {ProcessDeadline.Describe(AskAgain)}; no attempt is spent on it."
                        : $"It has been for {ProcessDeadline.Describe(TellAfter)}, so the repair goes on without it."));

                _patience.Say(this, new RebootWait
                {
                    Request = _request,
                    Why = why,
                    NeedsSomebody = tell,
                    TooLong = tooLong,
                    UnplugHelps = _unplugHelps,
                });
            }

            _why = why;
            _tooLong = tooLong;
            _told |= tell;

            if (again)
            {
                await _patience._clock.DelayAsync(AskAgain, cancellationToken).ConfigureAwait(false);
            }

            return again;
        }

        /// <summary>
        /// Takes the wait off the screen, when this frame stays up. Not when the restart comes: the
        /// machine then has some seconds left, and what it said until then is still the best there is.
        /// </summary>
        public void Over() => _patience.Say(this, null);

        /// <summary>The answer to a restart that has waited too long, as a clause.</summary>
        public RebootOutcome GaveUp() => new(
            RebootCrossing.Refused,
            $"the restart has been refused for {ProcessDeadline.Describe(TellAfter)}: {_why}");
    }
}
