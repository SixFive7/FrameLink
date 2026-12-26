using System.Text.Json;
using FrameLink.Agent.Reconcile;

namespace FrameLink.Agent.Hosting;

/// <summary>
/// <b>Who keeps this machine from restarting or switching off right now</b>, as systemd has it.
/// </summary>
/// <remarks>
/// <para>
/// A program can ask <c>systemd-logind</c> to keep the machine up while it does something that must
/// not be broken off. <c>apt</c> does that for as long as <c>dpkg</c> runs
/// (<c>DPkg::Inhibit-Shutdown</c>), and so does the nightly upgrade, which goes the same way. Up to
/// systemd 256 such a lock did not hold for root. From 257 on, which is what Debian 13 has, it does:
/// <c>systemctl reboot</c> and <c>systemctl poweroff</c> are refused with nothing but the words
/// "Access denied".
/// </para>
/// <para>
/// <b>It is only asked for the words.</b> Whether the machine may go down is decided by systemd at
/// the moment it is asked, and the answer here can be out of date a second later. The agent never
/// goes past a lock, although root could with <c>systemctl --force</c>: that would cut <c>dpkg</c>
/// off halfway and leave a frame with half-installed software.
/// </para>
/// </remarks>
public sealed class ShutdownLock
{
    /// <summary>What asks logind.</summary>
    public const string Executable = "busctl";

    /// <summary>The name <c>apt</c> takes the lock under.</summary>
    private const string Apt = "APT";

    private readonly IProcessRunner _processes;
    private readonly IAgentClock _clock;
    private readonly Lock _gate = new();

    private string? _holder;
    private DateTimeOffset _since;

    /// <summary>Creates the question over <paramref name="processes"/>.</summary>
    /// <param name="processes">What runs <see cref="Executable"/>.</param>
    /// <param name="clock">What the age of a lock is measured with.</param>
    public ShutdownLock(IProcessRunner processes, IAgentClock clock)
    {
        ArgumentNullException.ThrowIfNull(processes);
        ArgumentNullException.ThrowIfNull(clock);

        _processes = processes;
        _clock = clock;
    }

    /// <summary>
    /// Whether the lock that the last look found has stood for longer than
    /// <see cref="RebootPatience.TellAfter"/>, as far as this agent has seen.
    /// </summary>
    /// <remarks>
    /// logind does not say since when a lock is held, so its age counts from the first look that found
    /// the same program under the same process number. It can be older than that and never younger.
    /// </remarks>
    public bool TooLong
    {
        get
        {
            lock (_gate)
            {
                return _holder is not null && _clock.UtcNow - _since >= RebootPatience.TellAfter;
            }
        }
    }

    /// <summary>The question itself, as arguments of <see cref="Executable"/>.</summary>
    public static IReadOnlyList<string> Question { get; } =
    [
        "--json=short",
        "call",
        "org.freedesktop.login1",
        "/org/freedesktop/login1",
        "org.freedesktop.login1.Manager",
        "ListInhibitors",
    ];

    /// <summary>
    /// Why the machine has to stay up, as a clause to put in a sentence, or null when nothing holds it.
    /// </summary>
    /// <remarks>
    /// Null as well when there is no answer. The machine is then simply asked to go down, and systemd
    /// says for itself whether it will.
    /// </remarks>
    public async Task<string?> ReasonAsync(CancellationToken cancellationToken)
    {
        var answer = await _processes
            .RunAsync(Executable, Question, ProcessDeadline.Local, cancellationToken)
            .ConfigureAwait(false);

        if (!answer.Succeeded)
        {
            return null;
        }

        HeldLock? held;

        try
        {
            held = HeldIn(answer.StandardOutput);
        }
        catch (Exception exception) when (IsNoAnswer(exception))
        {
            return null;
        }

        lock (_gate)
        {
            if (!string.Equals(held?.Holder, _holder, StringComparison.Ordinal))
            {
                _holder = held?.Holder;
                _since = _clock.UtcNow;
            }
        }

        return held?.Reason;
    }

    /// <summary>The same, read from what <c>busctl</c> printed.</summary>
    /// <remarks>
    /// <c>ListInhibitors</c> answers <c>a(ssssuu)</c>: what is held, who holds it, why, how, and the
    /// user and process. Only a lock on <c>shutdown</c> in the mode <c>block</c> stops a restart; a
    /// <c>delay</c> holds it up for a few seconds and <c>block-weak</c> does not hold for root.
    /// </remarks>
    public static string? ReasonIn(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        try
        {
            return HeldIn(json)?.Reason;
        }
        catch (Exception exception) when (IsNoAnswer(exception))
        {
            return null;
        }
    }

    /// <summary>The lock that stands in the way, or null when the answer names none.</summary>
    private static HeldLock? HeldIn(string json)
    {
        HeldLock? somebody = null;

        using var document = JsonDocument.Parse(json);

        foreach (var held in document.RootElement.GetProperty("data")[0].EnumerateArray())
        {
            var what = held[0].GetString() ?? string.Empty;

            if (!what.Split(':').Contains("shutdown", StringComparer.Ordinal)
                || !string.Equals(held[3].GetString(), "block", StringComparison.Ordinal))
            {
                continue;
            }

            var who = held[1].GetString();
            var why = held[2].GetString();
            var holder = $"{who} {held[5]}";

            if (string.Equals(who, Apt, StringComparison.Ordinal))
            {
                return new HeldLock(
                    holder,
                    "software is being installed on this frame, and breaking that off would leave it "
                        + "half installed");
            }

            somebody ??= new HeldLock(holder, $"another program keeps this frame from going down ({who}: {why})");
        }

        return somebody;
    }

    /// <summary>Not the answer that was asked for, which is no answer.</summary>
    private static bool IsNoAnswer(Exception exception) => exception is JsonException
        or KeyNotFoundException
        or InvalidOperationException
        or IndexOutOfRangeException;

    /// <summary>One lock on going down.</summary>
    /// <param name="Holder">The program that holds it and its process number.</param>
    /// <param name="Reason">Why, as a clause.</param>
    private sealed record HeldLock(string Holder, string Reason);
}
