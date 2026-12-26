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

    /// <summary>What the frame says about it on its own screen.</summary>
    public string Line => $"This frame wants to restart and has to wait: {Why}. It restarts by itself as soon as it can.";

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
            + "It keeps asking and goes on by itself when it can.",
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
/// <b>It cannot become an endless row of restarts.</b> What waits is one restart, which
/// <see cref="RebootFloor"/> and <see cref="RebootAllowance"/> counted once before it was first asked
/// for. When those two say no, that is a decision about this frame and not something that passes, and
/// the frame stops for a person as before.
/// </para>
/// <para>
/// <b>And it does not wait in silence.</b> The screen says from the first refusal what the frame
/// waits for. After <see cref="TellAfter"/> the Fleet Manager is told as well, once, because by then
/// whatever holds the frame is probably not going to end by itself. The frame goes on asking all the
/// same, so that it needs nobody when it does end.
/// </para>
/// </remarks>
public sealed class RebootPatience
{
    /// <summary>How long between two times of asking.</summary>
    public static readonly TimeSpan AskAgain = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a frame waits before it tells somebody: the longest that one package change of its
    /// own may take.
    /// </summary>
    public static readonly TimeSpan TellAfter = ProcessDeadline.PackageChange;

    private readonly IAgentClock _clock;
    private readonly IAgentLog _log;
    private readonly Action<RebootWait>? _said;

    /// <summary>Creates the patience.</summary>
    /// <param name="clock">What the wait is measured with.</param>
    /// <param name="log">Where it is written down.</param>
    /// <param name="said">
    /// Handed the wait when it begins, when its reason changes, and once when it needs somebody.
    /// </param>
    public RebootPatience(IAgentClock clock, IAgentLog log, Action<RebootWait>? said = null)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(log);

        _clock = clock;
        _log = log;
        _said = said;
    }

    /// <summary>Begins to keep count for one restart.</summary>
    public Asking For(RebootRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new Asking(this, request);
    }

    /// <summary>One restart, for as long as it is refused.</summary>
    public sealed class Asking
    {
        private readonly RebootPatience _patience;
        private readonly RebootRequest _request;

        private DateTimeOffset? _since;
        private string? _why;
        private bool _told;

        internal Asking(RebootPatience patience, RebootRequest request)
        {
            _patience = patience;
            _request = request;
        }

        /// <summary>Says why, when that is news, and returns when it is time to ask again.</summary>
        public async Task WaitAsync(string why, CancellationToken cancellationToken)
        {
            var now = _patience._clock.UtcNow;
            _since ??= now;

            var tell = !_told && now - _since.Value >= TellAfter;

            if (tell || !string.Equals(_why, why, StringComparison.Ordinal))
            {
                _patience._log.Warn(
                    $"{_request.Resource}: the restart is refused for now: {why}. "
                    + $"Asking again every {ProcessDeadline.Describe(AskAgain)}; no attempt is spent on it.");
                _patience._said?.Invoke(new RebootWait { Request = _request, Why = why, NeedsSomebody = tell });
            }

            _why = why;
            _told |= tell;

            await _patience._clock.DelayAsync(AskAgain, cancellationToken).ConfigureAwait(false);
        }
    }
}
