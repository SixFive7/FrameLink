using System.Text.Json;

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

    /// <summary>Creates the question over <paramref name="processes"/>.</summary>
    public ShutdownLock(IProcessRunner processes)
    {
        ArgumentNullException.ThrowIfNull(processes);
        _processes = processes;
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

        return answer.Succeeded ? ReasonIn(answer.StandardOutput) : null;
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

        string? somebody = null;

        try
        {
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

                if (string.Equals(who, Apt, StringComparison.Ordinal))
                {
                    return "software is being installed on this frame, and breaking that off would leave it "
                        + "half installed";
                }

                somebody ??= $"another program keeps this frame from going down ({who}: {why})";
            }
        }
        catch (Exception exception) when (exception is JsonException
            or KeyNotFoundException
            or InvalidOperationException
            or IndexOutOfRangeException)
        {
            // Not the answer that was asked for, which is no answer.
            return null;
        }

        return somebody;
    }
}
