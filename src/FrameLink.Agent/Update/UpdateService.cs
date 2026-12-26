using FrameLink.Agent.Hosting;
using FrameLink.Agent.State;
using FrameLink.Protocol;

namespace FrameLink.Agent.Update;

/// <summary>What one convergence check concluded.</summary>
public enum UpdateOutcome
{
    /// <summary>The running version already matches the served one.</summary>
    AlreadyMatching,

    /// <summary>A different version was fetched, verified and put in place.</summary>
    Applied,

    /// <summary>The Fleet Manager could not be reached, or answered nothing usable.</summary>
    Unreachable,

    /// <summary>A different version was served but the download failed verification.</summary>
    VerificationFailed,

    /// <summary>No endpoint is configured yet.</summary>
    NoEndpoint,

    /// <summary>
    /// Something on this frame must not be interrupted, so the check stood down (decision 91).
    /// </summary>
    /// <remarks>
    /// <b>Deferred, never dropped.</b> The hourly tick is the mechanism and it converges the frame
    /// whatever happened last time, so standing down costs at most one interval. What it buys is
    /// the interlock this service had no way to express before: a restart tears down the cgroup,
    /// and <c>fl-agent.service</c> deliberately leaves <c>KillMode</c> at <c>control-group</c>, so
    /// a self-update landing during a firmware write <c>SIGKILL</c>s <c>dfu-util</c> mid-write.
    /// </remarks>
    StoodDown,
}

/// <summary>Asks the process to stand aside for a new binary.</summary>
public interface IRestartSignal
{
    /// <summary>Requests a restart, naming the reason for the journal.</summary>
    void Request(string reason);
}

/// <summary>
/// §2.8's convergence loop: <b>hourly, out of band, and matching — upgrade or downgrade, always</b>.
/// </summary>
/// <remarks>
/// <para>
/// The hourly tick is the mechanism; the handshake is only an optimisation. That ordering is
/// load-bearing rather than stylistic. Because this loop runs on its own timer against a plain,
/// versionless HTTPS route (§4.2) with no dependency on the socket, every failure mode resolves
/// itself: a protocol mismatch that makes the socket useless, a server that was restarted, a
/// frame that was offline for a week, an agent whose update failed last time. All of them are
/// repaired by the next tick, with nobody in the loop.
/// </para>
/// <para>
/// <b>It matches rather than compares.</b> There is no "is the served version newer" anywhere in
/// this file, and there must never be one: reverting the container tag has to revert the fleet
/// within the hour, so a downgrade is an ordinary convergence, not an error to be refused.
/// </para>
/// <para>
/// <b>It has two callers, and they take turns</b> (decision 95). The hourly loop is still the
/// mechanism that repairs a frame whatever else has gone wrong with it. <c>agent.version</c>, the
/// gate at the top of the graph, is the other: it asks before every pass and updates before
/// anything else in the graph may run. Both go through one semaphore, because two downloads into
/// one staging file would each spoil the other, and a version one of them has already put in place
/// is not fetched a second time.
/// </para>
/// <para>
/// <b>Whatever answers at the server's address, this service goes on</b> (decision 104). A hotel's
/// login page, a proxy in trouble or a half-built server can answer anything at all. What cannot be
/// used counts as no answer, every address of the server is asked before that is concluded, and no
/// answer ends the hourly loop or the pass that asked.
/// </para>
/// </remarks>
public sealed class UpdateService : IVersionAuthority, IDisposable
{
    /// <summary>§2.8's tick.</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromHours(1);

    /// <summary>How long one address of the Fleet Manager may take to answer: <b>10 seconds</b>.</summary>
    /// <remarks>
    /// The answer is a few hundred bytes from a server that has them in memory. Past this the
    /// question counts as unanswered there, and the next address is asked. When none answers, that
    /// is an ordinary outcome with rules of its own (§2.6) and not a failure. It bounds how long an
    /// outage can hold up a pass.
    /// </remarks>
    public static readonly TimeSpan DefaultAnswerDeadline = TimeSpan.FromSeconds(10);

    /// <summary>How long one whole update may take: <b>15 minutes</b>.</summary>
    /// <remarks>
    /// The client's own timeout ends when the headers arrive, so without this a server that stops
    /// sending half-way would hold the download open for ever, and since decision 95 the reconcile
    /// loop with it. Fifteen minutes is far beyond a binary of tens of megabytes on a slow line.
    /// </remarks>
    public static readonly TimeSpan DefaultUpdateDeadline = TimeSpan.FromMinutes(15);

    private readonly IReleaseSource _releases;
    private readonly IBinarySwap _swap;
    private readonly IAgentClock _clock;
    private readonly AgentStatusHub _hub;
    private readonly IRestartSignal _restart;
    private readonly IAgentLog _log;
    private readonly Func<IReadOnlyList<Uri>> _endpoints;
    private readonly string _currentVersion;
    private readonly string _runtimeIdentifier;
    private readonly SemaphoreSlim _turn = new(1, 1);

    private TaskCompletionSource _trigger = NewTrigger();

    /// <summary>The version this process has already put in place of itself, or null.</summary>
    private string? _inPlace;

    /// <summary>Whether the reconcile loop is about to restart the frame into <see cref="_inPlace"/>.</summary>
    private bool _restartIsTheLoops;

    /// <summary>Another name the Fleet Manager has for the very program this process is, or null.</summary>
    private string? _sameProgram;

    /// <summary>Creates the service.</summary>
    /// <remarks>
    /// <paramref name="endpoints"/> is the Fleet Manager's addresses in the order the live connection
    /// tries them (§4.3), read afresh at every question.
    /// </remarks>
    public UpdateService(
        IReleaseSource releases,
        IBinarySwap swap,
        IAgentClock clock,
        AgentStatusHub hub,
        IRestartSignal restart,
        IAgentLog log,
        Func<IReadOnlyList<Uri>> endpoints,
        string currentVersion,
        string runtimeIdentifier)
    {
        ArgumentNullException.ThrowIfNull(releases);
        ArgumentNullException.ThrowIfNull(swap);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentNullException.ThrowIfNull(restart);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(currentVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeIdentifier);

        _releases = releases;
        _swap = swap;
        _clock = clock;
        _hub = hub;
        _restart = restart;
        _log = log;
        _endpoints = endpoints;
        _currentVersion = currentVersion;
        _runtimeIdentifier = runtimeIdentifier;
    }

    /// <summary>How long between out-of-band checks.</summary>
    public TimeSpan Interval { get; init; } = DefaultInterval;

    /// <summary>Whether updates are enabled for this device (§2.8, operator-disableable).</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>How long one address gets to answer the question which version is served.</summary>
    public TimeSpan AnswerDeadline { get; init; } = DefaultAnswerDeadline;

    /// <summary>How long one update may take from the first byte to the last.</summary>
    public TimeSpan UpdateDeadline { get; init; } = DefaultUpdateDeadline;

    /// <summary>Where the Fleet Manager's answers are kept across a restart, if anywhere.</summary>
    public AgentMemory? Memory { get; init; }

    /// <summary>
    /// Told each time the Fleet Manager confirms that the running version is the one it serves.
    /// </summary>
    public Action? OnAgreement { get; init; }

    /// <summary>The SHA-256 of the program that is running, or null where it cannot be read.</summary>
    /// <remarks>
    /// <b>The same bytes are the same version, whatever the server calls them</b> (decision 104). The
    /// name comes out of the build that made the program, and a server can be told another one. A
    /// frame that went by the name alone would fetch the program it already runs, restart into it and
    /// find the same difference, three times over, and then stop.
    /// </remarks>
    public Func<string?>? RunningSha256 { get; init; }

    /// <inheritdoc/>
    public bool AgreementStands => Memory?.AgreementStandsFor(_currentVersion) ?? false;

    /// <summary>
    /// Why this frame must not be restarted right now, or null. Deferral, not disablement.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The interlock that was missing</b> (decision 91). <c>ProcessRestartSignal</c> cancels the
    /// one shutdown token the reconcile loop also holds, systemd restarts the unit, and because
    /// <c>fl-agent.service</c> deliberately leaves <c>KillMode</c> at the default
    /// <c>control-group</c>, every child in the cgroup is <c>SIGKILL</c>ed with it. A firmware write
    /// to the microphone array is a thirty-second child in that cgroup, and this hourly tick was the
    /// single most likely thing to kill one.
    /// </para>
    /// <para>
    /// <b>Asked twice, and <see cref="TakeDown"/> once more.</b> At the top of a check, so an ordinary
    /// tick during a write costs nothing at all, and after the request for the new binary, which can
    /// take minutes on a slow link. What it cannot see is a write that begins while the bytes
    /// themselves come in, and that is the third look's.
    /// </para>
    /// <para>
    /// Deliberately a delegate over a reason rather than a boolean or a typed interlock: §2.8's
    /// convergence must not learn what a firmware image is, and the reason travels into the log so
    /// a deferred update is never a silent one.
    /// </para>
    /// </remarks>
    public Func<string?>? StandDown { get; init; }

    /// <summary>
    /// Asked in the instant before the restart, and a null answer takes the frame for it: from then on
    /// nothing begins that must not be interrupted. Where there is none, <see cref="StandDown"/> is
    /// asked once more.
    /// </summary>
    /// <remarks>
    /// When it answers with a reason, the new binary stays in place on the card and this process goes
    /// on. The next check finds it there and restarts into it, without a second download.
    /// </remarks>
    public Func<string?>? TakeDown { get; init; }

    /// <summary>How many checks have run.</summary>
    public int CompletedChecks { get; private set; }

    /// <summary>The verdict of the most recent check.</summary>
    public UpdateOutcome LastOutcome { get; private set; } = UpdateOutcome.NoEndpoint;

    /// <summary>
    /// Brings the next check forward. Purely an optimisation (§2.8).
    /// </summary>
    /// <remarks>
    /// Deliberately returns nothing and reports nothing. If this call is lost, dropped or never
    /// made, the hourly tick still converges the frame — which is the property that lets the
    /// handshake be an optimisation rather than a dependency.
    /// </remarks>
    public void TriggerNow() => _trigger.TrySetResult();

    /// <summary>Runs the out-of-band loop until cancelled.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await CheckOnceAsync(cancellationToken).ConfigureAwait(false);

            if (!await WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    /// <summary>Runs one convergence check, and restarts the agent if it put a new binary in place.</summary>
    public async Task<UpdateOutcome> CheckOnceAsync(CancellationToken cancellationToken)
    {
        CompletedChecks++;

        return (await TakeTurnAsync(restartHere: true, cancellationToken).ConfigureAwait(false)).Outcome;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// <b>The feed is asked first, and the live connection second.</b> The feed is the versionless
    /// route §4.2 promises will never change shape, so it answers an agent too old or too new to
    /// hold a conversation. Where it does not answer and a connection is up all the same, what the
    /// Fleet Manager said on that connection is an answer too, and calling it silence would let a
    /// frame carry on under a version it has just been told is the wrong one.
    /// </para>
    /// </remarks>
    public async Task<ServedVersionAnswer> AskAsync(CancellationToken cancellationToken)
    {
        var addresses = _endpoints();
        if (addresses.Count == 0)
        {
            return ServedVersionAnswer.Silence("this frame has no Fleet Manager address yet");
        }

        var feed = await ReadFeedAsync(addresses, cancellationToken).ConfigureAwait(false);
        var served = feed?.Release.Version;

        if (served is null
            && _hub.Current is { Connected: true, ServedAgentVersion: { } told }
            && !string.IsNullOrWhiteSpace(told))
        {
            served = string.Equals(told, _sameProgram, StringComparison.Ordinal) ? _currentVersion : told;
        }

        if (served is null)
        {
            return ServedVersionAnswer.Silence(
                $"the Fleet Manager at {Named(addresses)} has not said which version it serves");
        }

        Heard(served);
        return ServedVersionAnswer.Named(served);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// It asks for no restart. The caller is the reconcile loop, and every change that loop makes
    /// is followed by a reboot (§2.4), which starts the new binary and proves it in one go.
    /// </remarks>
    public Task<SelfUpdate> UpdateAsync(CancellationToken cancellationToken) =>
        TakeTurnAsync(restartHere: false, cancellationToken);

    /// <summary>
    /// Says so, once at start-up, when this process <i>is</i> the version the Fleet Manager last
    /// named.
    /// </summary>
    /// <remarks>
    /// The update a stopped frame was waiting for arrives as a new process, and that process must
    /// not have to reach the Fleet Manager before the frame may move again. Asked of what it last
    /// <i>named</i> and not of <see cref="AgreementStands"/>: an agreement from before a failed
    /// update is about the version that failed to be replaced, and would set a stopped frame going
    /// again on every restart of the agent.
    /// </remarks>
    public void NoteArrival()
    {
        if (string.Equals(Memory?.Read().ServedAgentVersion, _currentVersion, StringComparison.Ordinal))
        {
            OnAgreement?.Invoke();
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _turn.Dispose();

    /// <summary>Notes what the Fleet Manager serves, and whether that is what is running.</summary>
    private void Heard(string served)
    {
        _hub.Publish(status => status with { ServedAgentVersion = served });
        Memory?.RememberServedVersion(served, _currentVersion);

        if (string.Equals(served, _currentVersion, StringComparison.Ordinal))
        {
            OnAgreement?.Invoke();
        }
    }

    /// <summary>
    /// Asks which release is served, at one address after the other, until one gives an answer that
    /// can be used.
    /// </summary>
    /// <remarks>
    /// In the order the live connection tries them: a frame in the same house as its server often
    /// cannot reach the public address, and a frame the live connection serves while the version
    /// check finds nobody would be held by the gate with its server in plain sight.
    /// </remarks>
    private async Task<(Uri Address, AgentRelease Release)?> ReadFeedAsync(
        IReadOnlyList<Uri> addresses,
        CancellationToken cancellationToken)
    {
        foreach (var address in addresses)
        {
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            patience.CancelAfter(AnswerDeadline);

            try
            {
                var release = await _releases
                    .GetReleaseAsync(address, _runtimeIdentifier, patience.Token)
                    .ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(release?.Version))
                {
                    return (address, Recognise(release));
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
            {
                // Too late, or something no reader expected. Either way this address said nothing.
                _log.Warn($"The Fleet Manager at {address} gave no usable answer: {exception.Message}");
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        return null;
    }

    /// <summary>Gives a release that is the running program the name the running program has.</summary>
    private AgentRelease Recognise(AgentRelease release)
    {
        if (string.Equals(release.Version, _currentVersion, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(release.Sha256)
            || !string.Equals(release.Sha256, RunningSha256?.Invoke(), StringComparison.OrdinalIgnoreCase))
        {
            return release;
        }

        if (!string.Equals(_sameProgram, release.Version, StringComparison.Ordinal))
        {
            _sameProgram = release.Version;
            _log.Info(
                $"The Fleet Manager calls its software {release.Version}, and it is byte for byte the program that "
                + $"runs here as {_currentVersion}. There is nothing to update.");
        }

        return release with { Version = _currentVersion };
    }

    private static string Named(IReadOnlyList<Uri> addresses) => string.Join(" or ", addresses);

    private async Task<SelfUpdate> TakeTurnAsync(bool restartHere, CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(UpdateDeadline);

            try
            {
                return Record(await ConvergeAsync(restartHere, deadline.Token).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _hub.Publish(status => status with { UpdateProgress = null });
                _log.Warn($"The update was abandoned after {UpdateDeadline.TotalMinutes:0} minutes.");

                return Record(new SelfUpdate(
                    UpdateOutcome.Unreachable,
                    $"the update did not finish within {UpdateDeadline.TotalMinutes:0} minutes"));
            }
            catch (Exception exception) when (exception is not OperationCanceledException
                and not OutOfMemoryException
                and not StackOverflowException)
            {
                _hub.Publish(status => status with { UpdateProgress = null });
                _log.Warn($"The update came to nothing: {exception.Message}");

                return Record(new SelfUpdate(
                    UpdateOutcome.Unreachable,
                    $"the update came to nothing: {exception.Message}"));
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    private async Task<SelfUpdate> ConvergeAsync(bool restartHere, CancellationToken cancellationToken)
    {
        if (!Enabled)
        {
            return new SelfUpdate(UpdateOutcome.AlreadyMatching, "updates are switched off on this frame");
        }

        if (StandDown?.Invoke() is { Length: > 0 } holding)
        {
            _log.Info($"The update check stood down: {holding}. It will run again on the next tick.");
            return new SelfUpdate(UpdateOutcome.StoodDown, holding);
        }

        var addresses = _endpoints();
        if (addresses.Count == 0)
        {
            return new SelfUpdate(UpdateOutcome.NoEndpoint, "this frame has no Fleet Manager address yet");
        }

        if (await ReadFeedAsync(addresses, cancellationToken).ConfigureAwait(false) is not var (address, release))
        {
            return new SelfUpdate(
                UpdateOutcome.Unreachable,
                $"the Fleet Manager at {Named(addresses)} did not answer the request for its software");
        }

        Heard(release.Version);

        if (string.Equals(release.Version, _currentVersion, StringComparison.Ordinal))
        {
            return new SelfUpdate(UpdateOutcome.AlreadyMatching, $"the Fleet Manager serves {release.Version}, which is running");
        }

        if (string.Equals(release.Version, _inPlace, StringComparison.Ordinal))
        {
            return AlreadyInPlace(release.Version, restartHere);
        }

        _log.Info($"Converging from {_currentVersion} to the served version {release.Version}.");
        _hub.Publish(status => status with
        {
            UpdateProgress = 0,
            Narration = new Narration
            {
                Detected = $"This frame runs version {_currentVersion}; the Fleet Manager serves {release.Version}.",
                WhyItMatters = "The frame and the server have to run the same version to understand each other.",
                Action = $"Downloading and verifying {release.Version}",
                ActionGloss = "Fetching the new software and checking it arrived intact.",
            },
        });

        var payload = await _releases.DownloadAsync(address, release, cancellationToken).ConfigureAwait(false);
        if (payload is null)
        {
            _hub.Publish(status => status with { UpdateProgress = null });
            return new SelfUpdate(UpdateOutcome.Unreachable, $"version {release.Version} could not be downloaded");
        }

        // Asked again, on the far side of a request that can take minutes. The bytes themselves are
        // still to come, so a write can yet begin before the restart, which is why that asks as well.
        if (StandDown?.Invoke() is { Length: > 0 } stillHolding)
        {
            _log.Info($"The update was downloaded but stood down before applying: {stillHolding}.");
            await payload.DisposeAsync().ConfigureAwait(false);
            _hub.Publish(status => status with { UpdateProgress = null });
            return new SelfUpdate(UpdateOutcome.StoodDown, stillHolding);
        }

        SwapResult swap;
        await using (payload.ConfigureAwait(false))
        {
            swap = await _swap.ApplyAsync(payload, release, cancellationToken).ConfigureAwait(false);
        }

        if (swap != SwapResult.Applied)
        {
            _hub.Publish(status => status with { UpdateProgress = null });
            return new SelfUpdate(UpdateOutcome.VerificationFailed, Describe(swap, release.Version));
        }

        _inPlace = release.Version;
        _restartIsTheLoops = !restartHere;

        if (restartHere)
        {
            return RestartInto(release.Version);
        }

        // Not RestartPending. That flag ends the live connection for good, which is right when
        // this process is about to exit and wrong here: the reboot can still be refused, and
        // the frame would then sit there disconnected with nobody able to see why.
        _hub.Publish(status => status with { UpdateProgress = 1 });

        return new SelfUpdate(UpdateOutcome.Applied, $"version {release.Version} is in place");
    }

    /// <summary>Ends this process so the version on the card starts, unless something forbids it.</summary>
    /// <remarks>
    /// The one place that asks for the restart, so there is no way to it that skips the question. It
    /// is the restart that kills a child process; the swap before it only renamed a file.
    /// </remarks>
    private SelfUpdate RestartInto(string version)
    {
        if ((TakeDown ?? StandDown)?.Invoke() is { Length: > 0 } holding)
        {
            _log.Info($"Version {version} is in place, and the restart into it waits for the next tick: {holding}.");
            _hub.Publish(status => status with { UpdateProgress = null });
            return new SelfUpdate(UpdateOutcome.StoodDown, holding);
        }

        _hub.Publish(status => status with { UpdateProgress = 1, RestartPending = true });
        _restart.Request($"version {version} is in place");

        return new SelfUpdate(UpdateOutcome.Applied, $"version {version} is in place");
    }

    /// <summary>
    /// The served version is already on the card and this process is still the old one.
    /// </summary>
    /// <remarks>
    /// When the reconcile loop put it there, the reboot that starts it is on its way, so the first
    /// check that finds this leaves it alone. A second one finds it only when that reboot never
    /// came, a refused reboot being the case, and then the process restarts itself: the hourly
    /// tick keeps being what repairs a frame when something else did not.
    /// </remarks>
    private SelfUpdate AlreadyInPlace(string version, bool restartHere)
    {
        if (restartHere && !_restartIsTheLoops)
        {
            return RestartInto(version);
        }

        if (restartHere)
        {
            _restartIsTheLoops = false;
        }

        return new SelfUpdate(UpdateOutcome.Applied, $"version {version} is in place");
    }

    private static string Describe(SwapResult swap, string version) => swap switch
    {
        SwapResult.SizeMismatch => $"the download of {version} was not the size the Fleet Manager promised",
        SwapResult.ChecksumMismatch => $"the download of {version} did not match its published checksum",
        _ => $"version {version} could not be written to the card",
    };

    private SelfUpdate Record(SelfUpdate update)
    {
        LastOutcome = update.Outcome;
        return update;
    }

    private async Task<bool> WaitForNextTickAsync(CancellationToken cancellationToken)
    {
        var trigger = Volatile.Read(ref _trigger);

        using var tick = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var sleeping = _clock.DelayAsync(Interval, tick.Token);

        try
        {
            await Task.WhenAny(sleeping, trigger.Task).ConfigureAwait(false);
        }
        finally
        {
            // Cancel the loser so its registration on the caller's token is released. A
            // Task.WhenAny that abandons the losing task is how a loop that runs for months
            // accumulates timers — the same leak class §4.1 warns about, on a different path.
            await tick.CancelAsync().ConfigureAwait(false);
        }

        try
        {
            await sleeping.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Either the trigger won the race, or the agent is shutting down.
        }

        if (trigger.Task.IsCompleted)
        {
            Interlocked.CompareExchange(ref _trigger, NewTrigger(), trigger);
        }

        return !cancellationToken.IsCancellationRequested;
    }

    private static TaskCompletionSource NewTrigger() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>Turns a restart request into a cancellation of the agent's own run.</summary>
public sealed class ProcessRestartSignal : IRestartSignal
{
    private readonly CancellationTokenSource _shutdown;
    private readonly IAgentLog _log;

    /// <summary>Creates a signal that cancels <paramref name="shutdown"/>.</summary>
    public ProcessRestartSignal(CancellationTokenSource shutdown, IAgentLog log)
    {
        ArgumentNullException.ThrowIfNull(shutdown);
        ArgumentNullException.ThrowIfNull(log);

        _shutdown = shutdown;
        _log = log;
    }

    /// <summary>Whether a restart has been asked for.</summary>
    public bool Requested { get; private set; }

    /// <inheritdoc/>
    public void Request(string reason)
    {
        Requested = true;
        _log.Info($"Restarting: {reason}.");

        try
        {
            _shutdown.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already on the way down.
        }
    }
}
