using System.Globalization;
using System.Runtime.ExceptionServices;
using FrameLink.Agent.Hosting;
using FrameLink.Agent.Link;
using FrameLink.Agent.State;

namespace FrameLink.Agent.Stage;

/// <summary>
/// Drives <see cref="StageRenderer"/> onto a terminal: §2.7's <b>console stage</b>.
/// </summary>
/// <remarks>
/// <para>
/// The first of §2.7's two rendering stages. It is the whole screen while a frame is being set up,
/// before any graphical stack exists, with no login session and no dependencies, and it is the
/// screen again whenever the product's own page cannot be shown.
/// </para>
/// <para>
/// Two things ask for a repaint: the animation tick, so a wait never looks like a hang, and a status
/// change, so an adoption pressed in the Fleet Manager appears on the frame in the same second
/// rather than up to a tick later.
/// </para>
/// <para>
/// <b>Asking is all either of them does. One thread draws, and it belongs to the screen.</b> A write
/// to a console can block for as long as the console likes, so every write happens on that thread,
/// from the first frame to the one that gives the cursor back. Whoever had the news goes on at once,
/// and one thread is also what keeps a half-written frame from being overwritten by another. Requests
/// do not queue: a request made while a frame is being drawn is answered by the next frame, and every
/// frame is composed from the state as it is when the drawing starts.
/// </para>
/// <para>
/// <b>Nothing this class does may stop the agent</b>, and that includes giving up. §1.2.2 has a frame
/// provisioning and self-healing with the server unreachable, and a dark panel is a strictly smaller
/// problem than that. So a console that refuses its bytes is reported once
/// (<see cref="Visibility"/>), left alone for a while and tried again, for as long as the agent runs:
/// the next thing this screen has to say may be the one somebody standing in front of it needs. This
/// is not defensive tidiness. The mule aborted with <c>status=6/ABRT</c> because a failing flush
/// inside <see cref="Dispose"/> was the one write nobody was catching, and with the restart limiter
/// now honoured the second such crash leaves the unit <c>failed</c> and the frame silently dead.
/// </para>
/// </remarks>
public sealed class ConsoleStage : IDisposable
{
    /// <summary>
    /// How many frames in a row a console has to take before an earlier refusal is forgotten: thirty
    /// seconds of them at the shipped tick.
    /// </summary>
    /// <remarks>
    /// A console that takes one frame and refuses the next would otherwise start again at the
    /// shortest wait every time, and write two journal lines a second for as long as it did so.
    /// </remarks>
    private const int SteadyFrames = 250;

    private readonly ITerminal _terminal;
    private readonly AgentStatusHub _hub;
    private readonly IAgentClock _clock;
    private readonly IAgentLog _log;
    private readonly IDisplayProbe _display;
    private readonly IDisposable _subscription;
    private readonly Thread _drawing;

    // One second, doubling to half a minute. The wait after a refusal is the longest a person can
    // stand in front of a screen that works again and still shows nothing, so it stays short; and a
    // console that is really gone costs one attempt in half a minute.
    private readonly Backoff _retry = new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));

    // Guards everything below it. Held to look and to note, never while composing or writing.
    private readonly object _gate = new();
    private TaskCompletionSource? _asked;
    private AgentStatus _drawn;
    private DisplayVisibility _visibility;
    private ExceptionDispatchInfo? _fault;
    private string? _lastFrame;
    private int _paintedFrames;
    private int _steady;
    private int _refusals;
    private int _tick;
    private bool _writable = true;
    private bool _tryAgain;
    private bool _stopping;

    /// <summary>Attaches the stage to <paramref name="terminal"/>.</summary>
    /// <param name="terminal">Where frames are written.</param>
    /// <param name="hub">The shared status holder.</param>
    /// <param name="clock">Source of the animation tick.</param>
    /// <param name="display">
    /// Asked whether anything can actually show a picture: once here, and again when a console that
    /// refused takes a frame after all.
    /// </param>
    /// <param name="log">Where the honest answer is recorded.</param>
    public ConsoleStage(
        ITerminal terminal,
        AgentStatusHub hub,
        IAgentClock clock,
        IDisplayProbe? display = null,
        IAgentLog? log = null)
    {
        ArgumentNullException.ThrowIfNull(terminal);
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentNullException.ThrowIfNull(clock);

        _terminal = terminal;
        _hub = hub;
        _clock = clock;
        _log = log ?? NullLog.Instance;
        _display = display ?? StaticDisplayProbe.Visible;

        // Asked before the first paint, because the answer changes what a successful paint
        // means. A write to /dev/tty8 on a frame with no framebuffer at all may return success
        // and may fail with EIO, and neither outcome is evidence about the picture, so
        // PaintedFrames counts frames written, never frames seen.
        var visibility = _display.Probe();
        _visibility = visibility;
        _drawn = hub.Publish(status => status with { ConsoleVisibility = visibility });

        if (visibility.Visible)
        {
            _log.Info($"Console stage can be seen: {visibility.Reason} [{visibility.Evidence}]");
        }
        else
        {
            _log.Warn(
                "Console stage attached, no display output detected — narration is not visible. "
                + $"{visibility.Reason} [{visibility.Evidence}]");
        }

        if (!terminal.SizeIsKnown)
        {
            _log.Warn(
                $"The console did not report its size, so the layout is being composed against "
                + $"{terminal.Columns}x{terminal.Rows} rather than a measured one.");
        }

        // A background thread, so that a write that never returns cannot keep the process alive.
        _drawing = new Thread(Draw) { IsBackground = true, Name = "fl-screen" };
        _drawing.Start();

        _subscription = hub.Subscribe(_ => Paint());
    }

    /// <summary>
    /// Whether the frames this stage writes can be seen.
    /// </summary>
    /// <remarks>
    /// Mostly not derivable from anything this class does. §2.7 bans blank screens and the stage
    /// is the mechanism, but on a stock image the panel overlay has not been applied and there is
    /// no framebuffer (measured on the mule, 2026-08-15), so a write lands nowhere, and whether it
    /// returns success or <c>EIO</c> is up to the device. The probe answers the question at
    /// construction; a write that fails or never returns is the one piece of first-hand evidence the
    /// stage does get, and it replaces the probe's answer here until a frame is taken again. Either
    /// way the honest position is the same: the stage reports its own blindness rather than assuming
    /// it away.
    /// </remarks>
    public DisplayVisibility Visibility
    {
        get
        {
            lock (_gate)
            {
                return _visibility;
            }
        }
    }

    /// <summary>Whether the terminal took the last frame it was given.</summary>
    /// <remarks>
    /// False from a write that failed, or that did not return within <see cref="StuckAfter"/>, until
    /// one that succeeds. It used to be false for the life of the process, on the reasoning that a
    /// console which answers <c>EIO</c> does not come back without a reboot. That holds for a missing
    /// panel overlay and for nothing else, and the price was that one bad moment left every later
    /// message on this screen unseen.
    /// </remarks>
    public bool CanWrite
    {
        get
        {
            lock (_gate)
            {
                return _writable;
            }
        }
    }

    /// <summary>How often the animation advances.</summary>
    public TimeSpan TickInterval { get; init; } = TimeSpan.FromMilliseconds(120);

    /// <summary>How long one frame may take before the screen is reported as stuck.</summary>
    /// <remarks>
    /// Real time and not <see cref="IAgentClock"/>'s, because what is being timed is a call into the
    /// kernel. A frame is a few kilobytes, so half a minute is a screen that has stopped rather than
    /// one that is slow.
    /// </remarks>
    public TimeSpan StuckAfter { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long <see cref="Dispose"/> waits for the drawing thread to let the screen go.</summary>
    public TimeSpan CloseWait { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How many frames have been painted.</summary>
    public int PaintedFrames
    {
        get
        {
            lock (_gate)
            {
                return _paintedFrames;
            }
        }
    }

    /// <summary>The most recent frame, as it was written.</summary>
    public string? LastFrame
    {
        get
        {
            lock (_gate)
            {
                return _lastFrame;
            }
        }
    }

    /// <summary>Asks for a frame and returns at once.</summary>
    public void Paint() => _ = PaintAsync();

    /// <summary>
    /// Asks for a frame, and completes when the drawing thread has dealt with a request made at or
    /// after this call.
    /// </summary>
    /// <remarks>
    /// Never fails on account of the terminal. Dealt with is not the same as drawn: while the console
    /// is refusing, only <see cref="RunAsync"/> decides when it is tried again, so a burst of status
    /// changes cannot turn into a burst of attempts.
    /// </remarks>
    public Task PaintAsync()
    {
        lock (_gate)
        {
            if (_stopping)
            {
                return Task.CompletedTask;
            }

            if (_asked is null)
            {
                // Continuations elsewhere, because the thread that completes this one is the thread
                // the screen depends on.
                _asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Monitor.Pulse(_gate);
            }

            return _asked.Task;
        }
    }

    /// <summary>
    /// Repaints on the animation tick until cancelled, and tries a console that refused again.
    /// </summary>
    /// <remarks>
    /// It returns when it is cancelled and at no other moment. It used to return after a refused
    /// write as well, and the host reads a loop that returns while the agent runs as a loop that
    /// died, so a console that failed once also cost the frame a restart.
    /// </remarks>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await FrameAsync(cancellationToken).ConfigureAwait(false);
                await _clock.DelayAsync(UntilNextFrame(), cancellationToken).ConfigureAwait(false);
                Advance();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Asked to stop.
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The drawing thread shows what was published last, gives the cursor back and closes the
    /// terminal. This waits for it no longer than <see cref="CloseWait"/>: a screen that has stopped
    /// answering must not be able to keep a frame from restarting.
    /// </remarks>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_stopping)
            {
                return;
            }

            _stopping = true;
            Monitor.Pulse(_gate);
        }

        _subscription.Dispose();

        if (!_drawing.Join(CloseWait))
        {
            _log.Warn(string.Create(
                CultureInfo.InvariantCulture,
                $"The console did not let go within {CloseWait.TotalSeconds:0.#} s; the agent is stopping anyway."));
        }
    }

    /// <summary>One frame of the animation, and the report when it does not come back.</summary>
    private async Task FrameAsync(CancellationToken cancellationToken)
    {
        var frame = PaintAsync();

        try
        {
            await frame.WaitAsync(StuckAfter, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Said while the write is still out there, because it may never return and this is the
            // only part of the stage that can still speak. A frame that is taken after all is
            // reported by the drawing thread, exactly as it is after a refusal.
            Refused(string.Create(
                CultureInfo.InvariantCulture,
                $"one frame has not been taken for {StuckAfter.TotalSeconds:0.#} s"));

            await frame.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        // A fault that is not the console's is a bug, and it ends this loop so that the host reports
        // it like the end of any other. It is carried here because the thread it happened on has
        // nobody above it to tell.
        ExceptionDispatchInfo? fault;

        lock (_gate)
        {
            fault = _fault;
        }

        fault?.Throw();
    }

    private TimeSpan UntilNextFrame()
    {
        lock (_gate)
        {
            return _writable ? TickInterval : _retry.Delay(_refusals);
        }
    }

    /// <summary>Moves the animation on, and allows one attempt at a console that refused.</summary>
    private void Advance()
    {
        lock (_gate)
        {
            _tick++;
            _tryAgain = true;
        }
    }

    /// <summary>The drawing thread, from the first frame to the closed terminal.</summary>
    private void Draw()
    {
        while (NextRequest() is { } request)
        {
            Guarded(() => DrawFrame(request.TryAgain));
            request.Asked.SetResult();
        }

        // What was published last is on the panel before the panel is let go, also when the news of
        // it has not come round yet. Nothing draws after this.
        Guarded(() =>
        {
            if (!ReferenceEquals(_drawn, _hub.Current))
            {
                DrawFrame(tryAgain: false);
            }
        });

        Close();
    }

    /// <summary>Waits for a request, or returns null once the stage is stopping and none is left.</summary>
    private (TaskCompletionSource Asked, bool TryAgain)? NextRequest()
    {
        lock (_gate)
        {
            while (_asked is null && !_stopping)
            {
                Monitor.Wait(_gate);
            }

            if (_asked is not { } asked)
            {
                return null;
            }

            var tryAgain = _tryAgain;
            _asked = null;
            _tryAgain = false;

            return (asked, tryAgain);
        }
    }

    private void DrawFrame(bool tryAgain)
    {
        int tick;

        lock (_gate)
        {
            if (!_writable && !tryAgain)
            {
                return;
            }

            tick = _tick;
        }

        var status = _hub.Current;
        var frame = StageRenderer.Render(
            status,
            _clock.UtcNow,
            tick,
            _terminal.Columns,
            _terminal.Rows,
            _terminal.SupportsColour);

        try
        {
            _terminal.Write(frame);
        }
        catch (Exception exception) when (TerminalFailure.IsDeviceFailure(exception))
        {
            Refused(exception.Message);
            return;
        }

        bool takenAgain;

        lock (_gate)
        {
            _drawn = status;
            _lastFrame = frame;
            _paintedFrames++;
            takenAgain = !_writable;
            _writable = true;

            if (++_steady >= SteadyFrames)
            {
                _refusals = 0;
            }
        }

        if (takenAgain)
        {
            ReportTakenAgain();
        }
    }

    /// <summary>
    /// Notes that the console did not take a frame, and reports it when that is news.
    /// </summary>
    /// <remarks>
    /// Reported through the channel the no-display warning already uses, a journal line plus
    /// <see cref="AgentStatus.ConsoleVisibility"/>, so the condition reaches the Fleet Manager,
    /// which on a frame whose screen is the broken thing is the only surface left (§1.2.3).
    /// Once per outage, because a line for every attempt would fill the journal with one fact.
    /// </remarks>
    private void Refused(string detail)
    {
        DisplayVisibility visibility;

        lock (_gate)
        {
            _refusals++;
            _steady = 0;

            if (!_writable)
            {
                return;
            }

            _writable = false;
            _visibility = new DisplayVisibility(
                false,
                "The console stopped accepting output, so nothing is being narrated on this frame: "
                + detail,
                $"{_visibility.Evidence}; write=failed ({detail})");
            visibility = _visibility;
        }

        _log.Warn(
            "Console stage can no longer write to the console, so narration has stopped: "
            + $"{detail}. It is tried again at least every {_retry.Cap.TotalSeconds:0} s and this is said once "
            + $"rather than once per attempt; the agent keeps reconciling. [{visibility.Evidence}]");

        _hub.Publish(status => status with { ConsoleVisibility = visibility });
    }

    /// <summary>Records that the console takes frames again, and what the display looks like now.</summary>
    private void ReportTakenAgain()
    {
        // Asked afresh rather than restored. The console that came back may have a panel behind it
        // that the one at start-up did not, and the reverse.
        var visibility = _display.Probe();

        lock (_gate)
        {
            _visibility = visibility;
        }

        _log.Info(
            $"The console takes output again, so this frame is narrating. {visibility.Reason} [{visibility.Evidence}]");

        _hub.Publish(status => status with { ConsoleVisibility = visibility });
    }

    /// <summary>
    /// Runs one step of the drawing thread and keeps what it throws for <see cref="RunAsync"/>.
    /// </summary>
    /// <remarks>
    /// An exception that leaves a thread of its own ends the process, with no loop named and nothing
    /// reported. The first one is kept, because a second is usually its consequence.
    /// </remarks>
    private void Guarded(Action step)
    {
        try
        {
            step();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            lock (_gate)
            {
                _fault ??= ExceptionDispatchInfo.Capture(exception);
            }
        }
    }

    private void Close()
    {
        try
        {
            if (CanWrite)
            {
                _terminal.Write(Ansi.ShowCursor + Ansi.Reset + "\n");
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            // The panel going away during shutdown is not worth failing over.
        }

        try
        {
            _terminal.Dispose();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            // The mule's SIGABRT, verbatim: TtyTerminal.Dispose -> buffered flush -> EIO, thrown
            // out of a `using` in AgentHost where no catch existed. TtyTerminal no longer buffers
            // and no longer rethrows, so this guard is for every other ITerminal: closing a
            // console is cleanup, and cleanup is never worth a process.
            _log.Warn($"The console failed while being closed ({exception.Message}); the agent is stopping anyway.");
        }
    }
}
