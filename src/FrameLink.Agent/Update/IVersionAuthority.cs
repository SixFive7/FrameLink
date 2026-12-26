namespace FrameLink.Agent.Update;

/// <summary>
/// What came back when the Fleet Manager was asked which version it serves: a version, or silence.
/// </summary>
/// <remarks>
/// Two outcomes and no third, for §2.6's reason. A frame that treats "nobody answered" as an answer
/// diagnoses somebody else's outage as a fault of its own.
/// </remarks>
public sealed record ServedVersionAnswer
{
    /// <summary>The version the Fleet Manager serves, or null when it did not say.</summary>
    public string? Version { get; private init; }

    /// <summary>Why there is no version, in words for the log and the device row.</summary>
    public string? Why { get; private init; }

    /// <summary>The Fleet Manager named a version.</summary>
    public static ServedVersionAnswer Named(string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);

        return new ServedVersionAnswer { Version = version };
    }

    /// <summary>It did not.</summary>
    public static ServedVersionAnswer Silence(string why)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(why);

        return new ServedVersionAnswer { Why = why };
    }
}

/// <summary>How one attempt to bring this frame to the served version ended.</summary>
/// <param name="Outcome">The verdict, in §2.8's own vocabulary.</param>
/// <param name="Detail">The same in words, for a delta somebody has to act on.</param>
public sealed record SelfUpdate(UpdateOutcome Outcome, string Detail);

/// <summary>
/// <b>The version question</b>, as <c>agent.version</c> asks it (decision 95).
/// </summary>
/// <remarks>
/// <para>
/// The resource is the gate everything else in the graph waits for, so what it needs is narrow:
/// ask, remember what was agreed, and update. <see cref="UpdateService"/> is all three on a frame.
/// The interface exists because a catalog is also built where there is no Fleet Manager to ask.
/// </para>
/// </remarks>
public interface IVersionAuthority
{
    /// <summary>
    /// Asks the Fleet Manager which version it serves, now, and waits a bounded time for it.
    /// </summary>
    Task<ServedVersionAnswer> AskAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Whether the Fleet Manager has ever confirmed that the running version is the one it serves.
    /// </summary>
    /// <remarks>
    /// About the version that is running and no other. An agreement on an earlier version says
    /// nothing about this one.
    /// </remarks>
    bool AgreementStands { get; }

    /// <summary>
    /// Fetches the served version, checks it and puts it in place. The caller restarts the frame.
    /// </summary>
    Task<SelfUpdate> UpdateAsync(CancellationToken cancellationToken);
}

/// <summary>The honest default where there is nobody to ask: no answer, and nothing ever agreed.</summary>
public sealed class SilentVersionAuthority : IVersionAuthority
{
    private const string Why = "nothing here can ask a Fleet Manager which version it serves";

    private SilentVersionAuthority()
    {
    }

    /// <summary>The one instance.</summary>
    public static SilentVersionAuthority Instance { get; } = new();

    /// <inheritdoc/>
    public bool AgreementStands => false;

    /// <inheritdoc/>
    public Task<ServedVersionAnswer> AskAsync(CancellationToken cancellationToken) =>
        Task.FromResult(ServedVersionAnswer.Silence(Why));

    /// <inheritdoc/>
    public Task<SelfUpdate> UpdateAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new SelfUpdate(UpdateOutcome.NoEndpoint, Why));
}
