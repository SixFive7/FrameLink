using FrameLink.Agent.Discovery;
using FrameLink.Agent.Hosting;

namespace FrameLink.Starter;

/// <summary>
/// Gets a frame its agent, hands over, and from then on stays out of the way.
/// </summary>
/// <remarks>
/// <para>
/// <b>Every round starts by looking at the card and asking systemd, never at what this process
/// remembers.</b> A round is therefore the same after a power cut, after a restart and after a failure,
/// and there is no list of steps to resume:
/// </para>
/// <list type="bullet">
/// <item><description>no agent: fetch one, put it in place, hand over;</description></item>
/// <item><description>an agent whose hand-over was begun and not finished: finish it, without a
/// download;</description></item>
/// <item><description>an agent systemd has given up on: fetch another one, put it in place, hand
/// over;</description></item>
/// <item><description>any other agent: leave it alone.</description></item>
/// </list>
/// <para>
/// <b>The order of a hand-over is what keeps those apart:</b> write down that it begins and which agent
/// has to go, let systemd forget that agent, put the new one in place, let it install itself, write down
/// that it is done. systemd has forgotten the old agent before the new one has its name, so an agent it
/// reports as failed is always the one on the card. That one is never started again from here.
/// </para>
/// <para>
/// <b>It never compares versions, and that is what keeps it from fighting the agent.</b> The agent
/// matches the served version itself, on every connection and every hour (§2.8), and a running agent
/// is never touched from here. The one case the agent cannot repair is an agent that does not start.
/// Then the starter asks the Fleet Manager again, and tries only a build that is not the one already
/// on the card: starting the same broken file again would undo the brake in the agent's own unit.
/// </para>
/// <para>
/// It does not know the graph, a setting, an identity or adoption, it never restarts the machine, and
/// it never replaces itself.
/// </para>
/// </remarks>
public sealed class AgentStarter
{
    /// <summary>How often an agent that was handed over is looked at.</summary>
    public static readonly TimeSpan LookAgainAfter = TimeSpan.FromMinutes(1);

    /// <summary>The longest wait between two tries.</summary>
    public static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan FirstPause = TimeSpan.FromSeconds(10);

    private readonly IFrameDisk _disk;
    private readonly IReadOnlyList<IEndpointSource> _sources;
    private readonly AgentFetch _fetch;
    private readonly AgentService _agent;
    private readonly IStarterScreen _screen;
    private readonly IAgentLog _log;

    private string? _shown;

    /// <summary>
    /// This process saw the agent get the frame. It counts for as long as the card will not say so.
    /// </summary>
    private bool _handedOver;

    /// <summary>Creates a starter that asks <paramref name="sources"/> for an address in order.</summary>
    public AgentStarter(
        IFrameDisk disk,
        IReadOnlyList<IEndpointSource> sources,
        AgentFetch fetch,
        AgentService agent,
        IStarterScreen screen,
        IAgentLog log)
    {
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(fetch);
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(screen);
        ArgumentNullException.ThrowIfNull(log);

        _disk = disk;
        _sources = sources;
        _fetch = fetch;
        _agent = agent;
        _screen = screen;
        _log = log;
    }

    /// <summary>How this waits. Replaced only by a test, which has no minutes to spend.</summary>
    public Func<TimeSpan, CancellationToken, Task> Wait { get; init; } = Task.Delay;

    /// <summary>The wait after so many rounds in a row that did not end with a working agent.</summary>
    public static TimeSpan PauseAfter(int failures)
    {
        var pause = FirstPause;
        for (var step = 1; step < failures && pause < LongestPause; step++)
        {
            pause *= 2;
        }

        return pause < LongestPause ? pause : LongestPause;
    }

    /// <summary>Does rounds until cancelled.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var failures = 0;

        while (true)
        {
            bool agentHasTheFrame;
            try
            {
                agentHasTheFrame = await RoundAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Nothing is known to get here. A frame whose starter ends over something nobody thought
                // of says nothing and never gets an agent, so the next round is always better.
                agentHasTheFrame = Say(StarterWords.Unexpected, $"{exception.GetType().Name}: {exception.Message}");
            }

            failures = agentHasTheFrame ? 0 : failures + 1;
            await Wait(failures == 0 ? LookAgainAfter : PauseAfter(failures), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Looks at the frame once and does what it asks for.</summary>
    /// <returns>Whether the agent has the frame now.</returns>
    public async Task<bool> RoundAsync(CancellationToken cancellationToken)
    {
        var agentHasTheFrame = await LookAsync(cancellationToken).ConfigureAwait(false);

        // Whether a download failed now or was cut off in an earlier life, nobody needs what is left.
        _disk.DiscardDownload();
        return agentHasTheFrame;
    }

    private async Task<bool> LookAsync(CancellationToken cancellationToken)
    {
        var present = _disk.AgentIsThere;
        var condition = AgentCondition.NotInstalled;
        var hasToGo = false;

        if (present)
        {
            var unfinished = _handedOver ? null : _disk.UnfinishedHandOver;
            condition = await _agent.ReadAsync(cancellationToken).ConfigureAwait(false);

            if (condition is AgentCondition.LeftAlone
                || (condition is AgentCondition.Runs or AgentCondition.Stopped && unfinished is null))
            {
                _shown = null;
                return true;
            }

            // systemd may have been told to forget it already. The card still knows.
            hasToGo = condition is AgentCondition.GaveUp
                || (condition is AgentCondition.Stopped && unfinished == _disk.AgentDigest());

            _log.Warn(condition switch
            {
                _ when hasToGo =>
                    "The agent was started many times and stopped every time, so systemd has given up on it.",
                AgentCondition.NotInstalled =>
                    "The instruction that starts the agent is missing or unreadable, so it is written now.",
                _ => "The agent was put in place earlier and that was not finished, so it is finished now.",
            });
        }

        var servers = await FindServersAsync(cancellationToken).ConfigureAwait(false);

        if (condition is AgentCondition.Runs)
        {
            return Finish(servers);
        }

        // An agent that is whole and has not been tried needs no download and no server: this is where
        // a power cut between those two steps ends up.
        if (present && !hasToGo)
        {
            await _agent.ForgetFailuresAsync(cancellationToken).ConfigureAwait(false);
            if (await HandOverAsync(servers, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        if (servers.Count == 0)
        {
            return Say(
                present ? StarterWords.DoesNotStart : StarterWords.NoAddress,
                "no address on the card and no answer on this network");
        }

        Trouble? first = null;
        foreach (var server in servers)
        {
            var (release, trouble) = await _fetch.AskAsync(server, cancellationToken).ConfigureAwait(false);

            if (release is not null
                && present
                && string.Equals(_disk.AgentDigest(), release.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                // And no other server is asked. Two that each serve another broken build would
                // otherwise take turns on this frame for ever.
                first ??= new Trouble(
                    StarterWords.DoesNotStart,
                    $"{server} still serves version {release.Version}, which is the one that does not start");
                break;
            }

            if (release is not null)
            {
                Say(StarterWords.Fetching(server), $"version {release.Version}, {release.SizeBytes} bytes");
                trouble = await _fetch.FetchAsync(server, release, cancellationToken).ConfigureAwait(false);
                if (trouble is null)
                {
                    _log.Info($"Version {release.Version} arrived whole.");
                    return await ReplaceAsync(servers, condition is AgentCondition.GaveUp, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            else if (present)
            {
                trouble = trouble! with { Sentence = StarterWords.DoesNotStart };
            }

            // The first server is the public one and the one a person knows, so its trouble is the one
            // worth telling. The journal has them all.
            if (first is not null)
            {
                _log.Warn($"The other address does not help either. [{trouble!.Detail}]");
            }

            first ??= trouble;
        }

        return Say(first!.Sentence, first.Detail);
    }

    private async Task<IReadOnlyList<Uri>> FindServersAsync(CancellationToken cancellationToken)
    {
        foreach (var source in _sources)
        {
            var found = await source.DiscoverAsync(cancellationToken).ConfigureAwait(false);
            if (found.Count > 0)
            {
                return found;
            }
        }

        return [];
    }

    /// <summary>Puts the finished download in the place of whatever is there, and hands over.</summary>
    /// <param name="servers">Where it came from.</param>
    /// <param name="gaveUp">Whether systemd starts no agent until it has forgotten the last one.</param>
    /// <param name="cancellationToken">Ends this.</param>
    private async Task<bool> ReplaceAsync(
        IReadOnlyList<Uri> servers,
        bool gaveUp,
        CancellationToken cancellationToken)
    {
        try
        {
            _disk.BeginHandOver();
            _handedOver = false;

            if (!await _agent.ForgetFailuresAsync(cancellationToken).ConfigureAwait(false) && gaveUp)
            {
                // The new agent would be refused, and look like one that was tried and failed.
                return Say(StarterWords.DoesNotStart, "systemd did not forget the agent that failed");
            }

            _disk.PlaceAgent();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Say(StarterWords.CannotSave, exception.Message);
        }

        return await HandOverAsync(servers, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> HandOverAsync(IReadOnlyList<Uri> servers, CancellationToken cancellationToken)
    {
        var result = await _agent.HandOverAsync(servers, cancellationToken).ConfigureAwait(false);
        return result.Succeeded
            ? Finish(servers)
            : Say(StarterWords.DoesNotStart, $"the agent could not be installed: {result.Output}");
    }

    /// <summary>Writes down that the agent has the frame, and where it came from.</summary>
    /// <returns>Always true: the agent runs, which is what counts, whatever the card does with it.</returns>
    private bool Finish(IReadOnlyList<Uri> servers)
    {
        try
        {
            if (servers.Count > 0)
            {
                _disk.RememberServer(servers);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The next time this frame needs a server it looks for one, as it did now.
            _log.Warn($"The address could not be written down: {exception.Message}");
        }

        try
        {
            _disk.FinishHandOver();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"The end of the hand-over could not be written down: {exception.Message}");
        }

        _log.Info("The agent is installed and running. It looks after this frame from here.");
        _handedOver = true;
        _shown = null;
        return true;
    }

    /// <summary>Tells the journal and the screen, every time.</summary>
    /// <remarks>
    /// The stock system's own first-boot dialog uses the same console and can wipe it, so a sentence is
    /// painted again in every round. Only a new one is brought to the front: somebody who went to
    /// another console to log in is not pulled back for what the frame said before.
    /// </remarks>
    /// <returns>Always false: a round that has something to say has no working agent yet.</returns>
    private bool Say(string sentence, string detail)
    {
        _log.Warn($"{sentence} [{detail}]");
        _screen.Show(sentence, toTheFront: !string.Equals(_shown, sentence, StringComparison.Ordinal));
        _shown = sentence;
        return false;
    }
}
