using FrameLink.Agent.Discovery;
using FrameLink.Agent.Hosting;

namespace FrameLink.Starter;

/// <summary>
/// Gets a frame its agent, hands over, and from then on stays out of the way.
/// </summary>
/// <remarks>
/// <para>
/// <b>Every round starts by looking at the card, never at what this process remembers.</b> A round is
/// therefore the same after a power cut, after a restart and after a failure, and there is no list of
/// steps to resume. What is on the card decides:
/// </para>
/// <list type="bullet">
/// <item><description>no agent: fetch one, put it in place, hand over;</description></item>
/// <item><description>an agent that was never handed over: hand over, without a download;</description></item>
/// <item><description>an agent that was handed over: leave it alone, unless systemd has given up on it.</description></item>
/// </list>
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
            failures = await RoundAsync(cancellationToken).ConfigureAwait(false) ? 0 : failures + 1;
            await Wait(failures == 0 ? LookAgainAfter : PauseAfter(failures), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Looks at the card once and does what it asks for.</summary>
    /// <returns>Whether the agent has the frame now.</returns>
    public async Task<bool> RoundAsync(CancellationToken cancellationToken)
    {
        var present = _disk.AgentIsThere;
        var gaveUp = false;

        if (present && _disk.AgentIsHandedOver)
        {
            var condition = await _agent.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (condition is AgentCondition.LooksAfterItself)
            {
                _shown = null;
                return true;
            }

            gaveUp = condition is AgentCondition.GaveUp;
            _log.Warn(gaveUp
                ? "The agent was started many times and stopped every time, so systemd has given up on it."
                : "The instruction that starts the agent is missing or unreadable, so it is written again.");
        }

        var servers = await FindServersAsync(cancellationToken).ConfigureAwait(false);

        // An agent that is whole and was never handed over needs no download and no server: this is
        // where a power cut between those two steps ends up.
        if (present && !gaveUp && await HandOverAsync(servers, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        if (servers.Count == 0)
        {
            return Say(
                present ? StarterWords.DoesNotStart : StarterWords.NoAddress,
                "no address on the card and no answer on this network");
        }

        var answer = await _fetch.AskAsync(servers, cancellationToken).ConfigureAwait(false);
        if (answer is not { Server: { } server, Release: { } release })
        {
            return Say(present ? StarterWords.DoesNotStart : answer.Trouble!.Sentence, answer.Trouble!.Detail);
        }

        if (present && string.Equals(_disk.AgentDigest(), release.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            return Say(
                StarterWords.DoesNotStart,
                $"{server} still serves version {release.Version}, which is the one that does not start");
        }

        Say(StarterWords.Fetching(server), $"version {release.Version}, {release.SizeBytes} bytes");

        if (await _fetch.FetchAsync(server, release, cancellationToken).ConfigureAwait(false) is { } trouble)
        {
            return Say(trouble.Sentence, trouble.Detail);
        }

        _log.Info($"Version {release.Version} arrived whole and is in place.");
        return await HandOverAsync(servers, cancellationToken).ConfigureAwait(false);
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

    private async Task<bool> HandOverAsync(IReadOnlyList<Uri> servers, CancellationToken cancellationToken)
    {
        var result = await _agent.HandOverAsync(servers, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return Say(StarterWords.DoesNotStart, $"the agent could not be installed: {result.Output}");
        }

        try
        {
            _disk.RememberServer(servers);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The agent runs, which is what counts. Without the file the next round hands over once
            // more, and handing over twice changes nothing.
            _log.Warn($"The address could not be written down: {exception.Message}");
        }

        _log.Info("The agent is installed and running. It looks after this frame from here.");
        _shown = null;
        return true;
    }

    /// <summary>Tells the journal every time, and the screen when the sentence is a new one.</summary>
    /// <returns>Always false: a round that has something to say has no working agent yet.</returns>
    private bool Say(string sentence, string detail)
    {
        _log.Warn($"{sentence} [{detail}]");

        if (!string.Equals(_shown, sentence, StringComparison.Ordinal))
        {
            _screen.Show(sentence);
            _shown = sentence;
        }

        return false;
    }
}
