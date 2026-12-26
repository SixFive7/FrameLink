namespace FrameLink.Agent.Hosting;

/// <summary>
/// A look that got no answer: the command it depends on was stopped for taking too long.
/// </summary>
/// <remarks>
/// <para>
/// <b>It exists so that silence is never read as an answer.</b> The loops beside the reconcile pass
/// ask programs what the state of the frame is: whether a compositor runs, whether the browser is up,
/// how much memory it holds, what is installed. An empty answer means something there, and a program
/// that did not come back in time has given none. Read as one it would cover photos that are on the
/// screen, or report a frame without a single package.
/// </para>
/// <para>
/// <b>What it ends is that one look, and never the loop</b> (decision 107). The tick is skipped, the
/// journal says which command it was, and the next tick asks again. It used to leave the loop, so
/// that the host would record it and restart the frame. An emulated frame showed what that costs:
/// one <c>pgrep</c> that took more than thirty seconds while <c>apt</c> was busy ended the loop
/// <c>screen-handover</c> and stopped a frame on which nothing was wrong. A program that has stopped
/// answering for good is found by the checks of the pass, which ask the same service manager, the
/// same package database and the same microphone unit, and which keep the count. Nothing in the pass
/// asks <c>ps</c>, so the supervision counts that one itself and tells somebody.
/// </para>
/// <para>
/// <b>Only a look throws it.</b> A command that changes something and does not answer in time is
/// reported by its caller like one that was refused, because it may well have been carried out. A
/// resource reads <see cref="ProcessResult.TimedOut"/> as ordinary failure data, and the two that
/// look through a loop's own eyes leave their row standing on what was last known.
/// </para>
/// </remarks>
public sealed class ProcessTimeoutException : Exception
{
    /// <summary>Creates the failure from <paramref name="result"/>.</summary>
    public ProcessTimeoutException(ProcessResult result)
        : base(Describe(result))
    {
        Deadline = result.Deadline ?? TimeSpan.Zero;
        Output = result.StandardOutput;
    }

    /// <summary>Creates the failure with <paramref name="message"/>.</summary>
    public ProcessTimeoutException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the failure with <paramref name="message"/> and <paramref name="innerException"/>.</summary>
    public ProcessTimeoutException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the failure with nothing said.</summary>
    public ProcessTimeoutException()
    {
    }

    /// <summary>The deadline that was exceeded.</summary>
    public TimeSpan Deadline { get; }

    /// <summary>Whatever the command had written before it was stopped.</summary>
    public string Output { get; } = string.Empty;

    /// <summary>
    /// Nothing, unless <paramref name="result"/> is a timeout, in which case the look ends here.
    /// </summary>
    /// <remarks>It returns the result so it can be used in place of the call it wraps.</remarks>
    public static ProcessResult ThrowIfTimedOut(ProcessResult result) =>
        result.TimedOut ? throw new ProcessTimeoutException(result) : result;

    /// <summary>What the journal says about it, on one line.</summary>
    /// <remarks>
    /// <see cref="ProcessResult.Combined"/> already holds the explanation the runner wrote plus
    /// whatever the command managed to say.
    /// </remarks>
    private static string Describe(ProcessResult result) =>
        result.Combined.ReplaceLineEndings(" ").Trim();
}
