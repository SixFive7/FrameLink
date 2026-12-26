using System.Diagnostics;

namespace FrameLink.Agent.Reconcile;

/// <summary>
/// How long this process has been running, and how much of that has been counted already.
/// </summary>
/// <remarks>
/// <para>
/// <b>Not the clock on the wall.</b> A Raspberry Pi has no battery behind its clock, so it starts
/// somewhere in the past and jumps forward when the network brings the time. Two readings of that
/// clock around such a jump say that a process which has just started has been running for days, and
/// that reading used to forgive a dying loop everything that came before it.
/// </para>
/// <para>
/// One object for the life of the process, because time that is handed out twice is a restart that
/// was never earned: the reconcile loop hands in what it has at every pass, and the host the rest
/// when the process ends.
/// </para>
/// </remarks>
public sealed class RunningTime
{
    private readonly Func<TimeSpan> _elapsed;
    private readonly Lock _gate = new();
    private TimeSpan _taken;

    /// <summary>Starts counting now.</summary>
    public RunningTime()
    {
        var started = Stopwatch.GetTimestamp();
        _elapsed = () => Stopwatch.GetElapsedTime(started);
    }

    /// <summary>Counts what <paramref name="elapsed"/> says, for a test that has no hours to spend.</summary>
    public RunningTime(Func<TimeSpan> elapsed)
    {
        ArgumentNullException.ThrowIfNull(elapsed);
        _elapsed = elapsed;
    }

    /// <summary>How long this process has been running.</summary>
    public TimeSpan Total => _elapsed();

    /// <summary>
    /// The whole minutes that have not been taken yet. What is left of a minute stays for next time.
    /// </summary>
    public TimeSpan TakeMinutes()
    {
        lock (_gate)
        {
            var minutes = TimeSpan.FromMinutes(Math.Max(0, Math.Floor((Total - _taken).TotalMinutes)));
            _taken += minutes;

            return minutes;
        }
    }
}
