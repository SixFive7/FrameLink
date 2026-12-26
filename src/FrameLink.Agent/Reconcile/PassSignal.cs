using FrameLink.Agent.Hosting;

namespace FrameLink.Agent.Reconcile;

/// <summary>
/// The wait between two passes, which somebody's press can end early.
/// </summary>
/// <remarks>
/// <para>
/// <b>A person who has pressed something is standing there now.</b> A stopped frame looks again every
/// <see cref="ReconcileOptions.PassInterval"/>, which is right for noticing that a frame has drifted
/// and wrong for a yes: the update would start up to five minutes after somebody had been told that
/// it was about to, with the power flex next to them the whole time.
/// </para>
/// <para>
/// <b>It shortens a wait and changes nothing else.</b> What the next pass does is decided by the
/// ledger, exactly as it is when the wait runs out by itself. A signal given while a pass is running
/// is kept for the wait that follows it, so a press that lands half way through a pass is acted on by
/// the next one instead of being lost.
/// </para>
/// </remarks>
public sealed class PassSignal
{
    private TaskCompletionSource _raised = New();

    /// <summary>Ends the wait that is running, or the next one if a pass is under way.</summary>
    public void Raise() => Volatile.Read(ref _raised).TrySetResult();

    /// <summary>Waits for <paramref name="wait"/>, or until <see cref="Raise"/> is called.</summary>
    /// <exception cref="OperationCanceledException">The agent is stopping.</exception>
    public async Task WaitAsync(IAgentClock clock, TimeSpan wait, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(clock);

        var raised = Volatile.Read(ref _raised);

        if (!raised.Task.IsCompleted)
        {
            using var over = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var waiting = clock.DelayAsync(wait, over.Token);
            var first = await Task.WhenAny(waiting, raised.Task).ConfigureAwait(false);

            await over.CancelAsync().ConfigureAwait(false);

            if (first == waiting)
            {
                await waiting.ConfigureAwait(false);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (raised.Task.IsCompleted)
        {
            Interlocked.CompareExchange(ref _raised, New(), raised);
        }
    }

    private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
