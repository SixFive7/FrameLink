using System.Globalization;
using System.Text;
using FrameLink.Agent.Hosting;

namespace FrameLink.Agent.Firmware;

/// <summary>
/// <b>The window a DFU write is open for, and the durable mark it leaves while it is.</b>
/// </summary>
/// <remarks>
/// <para>
/// A firmware write is the one operation on this frame that nothing else may interrupt and that
/// nothing on this frame can undo. Three separate mechanisms need to know it is happening, and none
/// of them is in a position to ask the code doing it:
/// </para>
/// <list type="number">
/// <item><description>
/// <b>The agent's own self-update.</b> §2.8 swaps the binary hourly and asks the process to
/// restart; <c>fl-agent.service</c> deliberately leaves <c>KillMode</c> at systemd's default
/// <c>control-group</c>, so that restart <c>SIGKILL</c>s every child in the cgroup — and
/// <c>dfu-util</c> is a child in the cgroup. This is the single most likely way a real flash gets
/// killed, it is entirely internal to this product, and nothing guarded it before.
/// </description></item>
/// <item><description>
/// <b>The reconcile loop's reboot.</b> §2.4 crosses a reboot after every Act, with no per-resource
/// opt-out and no intention of ever having one. The flash is deliberately not a resource, so no Act
/// of its own can trigger that — but some <i>other</i> resource's Act, on a pass that happens to be
/// running, would take the machine down mid-write. <c>RebootHold</c> refuses on the boundary
/// instead, which is an outcome §2.4 already has a first-class answer for.
/// </description></item>
/// <item><description>
/// <b>The bench harness's power switch.</b> <c>fl.py power</c> can cut the frame's mains, and mains
/// loss mid-write is unguardable at the device. A harness-side refusal is the only mitigation
/// available, and it needs something on the frame to read — which is what the durable marker below
/// is for. That refusal is not in this repository's agent half; it is named in decision 91 as the
/// one interlock that lives on the workstation.
/// </description></item>
/// </list>
/// <para>
/// <b>The marker is durable and is deliberately not self-clearing.</b> It is written with
/// <see cref="IStateStore.WriteSecretAtomic"/> before the device is touched and removed in a
/// <c>finally</c> afterwards, so a marker still present when a <i>new</i> agent process starts means
/// exactly one thing: a flash began and the process that began it did not live to finish it. That
/// is the state nothing can diagnose after the fact — a cgroup kill, a power cut and a crash all
/// leave the same array behind — so <see cref="Interrupted"/> latches at construction, is reported
/// loudly, and is cleared only by a person deleting the file. An agent that cleared it itself would
/// be free to start a second flash onto an array whose Upgrade partition is in an unknown state —
/// which is a write nobody decided on, onto a board nobody has looked at.
/// </para>
/// <para>
/// <b>What this latch is not.</b> It used to be justified by "retrying a partial write turns a
/// recoverable board into an unrecoverable one". That is unsupported: the documentation was searched
/// for and does not exist, and XMOS states the opposite — <i>"Another download operation may be
/// reattempted."</i> The latch stands on the other reason, which is the honest one: an interrupted
/// write is a state this frame cannot measure, and the right response to a state you cannot measure
/// is a person, not another attempt.
/// </para>
/// <para>
/// <b>It decides which of the two goes first</b> (decision 104). A write and a restart may each begin
/// on a thread of its own, so two separate looks at the other would leave an instant in which both
/// find the way clear. Both ask here instead, under one lock: <see cref="Begin"/> takes the frame for
/// a write and <see cref="GoDown"/> takes it for a restart or a power-off, and whichever is second is
/// told no.
/// </para>
/// </remarks>
public sealed class ArrayFlashWindow
{
    /// <summary>The marker file, inside the agent's state directory.</summary>
    public const string MarkerFileName = "array-flash.inprogress";

    private readonly IStateStore _store;
    private readonly IAgentClock _clock;
    private readonly Lock _gate = new();

    private string? _detail;
    private string? _operation;
    private string? _goingDown;
    private int _leaving;

    /// <summary>Creates the window and latches whether a previous flash was left unfinished.</summary>
    public ArrayFlashWindow(IStateStore store, IAgentClock clock)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(clock);

        _store = store;
        _clock = clock;

        // Read once, here, and never re-read. The whole value of this flag is that it describes a
        // *previous* process: recomputing it later would clear itself the moment this process
        // opened and closed a window of its own.
        Interrupted = store.Exists(MarkerFileName);
        InterruptedDetail = Interrupted ? store.ReadText(MarkerFileName)?.Trim() : null;
    }

    /// <summary>A flash was in progress when the previous agent process ended.</summary>
    public bool Interrupted { get; }

    /// <summary>What that unfinished flash was doing, as it recorded itself.</summary>
    public string? InterruptedDetail { get; }

    /// <summary>Whether a flash is being performed right now, by this process.</summary>
    public bool IsOpen
    {
        get
        {
            lock (_gate)
            {
                return _detail is not null;
            }
        }
    }

    /// <summary>
    /// Why nothing may restart, reboot or cut power right now, or null when the window is shut.
    /// </summary>
    /// <remarks>
    /// A whole sentence, because it becomes a refused-reboot detail on the frame's own screen and
    /// in the operator's notification — the same requirement decision 79 puts on the reboot floor's
    /// refusal string.
    /// </remarks>
    public string? Reason
    {
        get
        {
            lock (_gate)
            {
                return Held();
            }
        }
    }

    /// <summary>
    /// Why no write may begin, or null: somebody or something has already asked this frame to restart
    /// or to switch off.
    /// </summary>
    public string? GoingDown
    {
        get
        {
            lock (_gate)
            {
                return _goingDown;
            }
        }
    }

    /// <summary>
    /// Takes the frame for a restart or a power-off, or says what must not be interrupted.
    /// </summary>
    /// <param name="why">What is about to happen, as a sentence without its full stop.</param>
    /// <returns>
    /// Null when the frame may go down, and from then on no write begins until <see cref="StayUp"/>.
    /// Otherwise <see cref="Reason"/>, and nothing has been taken.
    /// </returns>
    public string? GoDown(string why)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(why);

        lock (_gate)
        {
            if (Held() is { } held)
            {
                return held;
            }

            _leaving++;
            _goingDown = why;
            return null;
        }
    }

    /// <summary>Gives back one <see cref="GoDown"/> that came to nothing.</summary>
    /// <remarks>
    /// Counted, because two callers may be on their way down at once, and the one that was refused
    /// says nothing about the other.
    /// </remarks>
    public void StayUp()
    {
        lock (_gate)
        {
            if (_leaving > 0 && --_leaving == 0)
            {
                _goingDown = null;
            }
        }
    }

    /// <summary>
    /// Takes the frame for one whole write, retries included, or null when it is already going down.
    /// </summary>
    /// <remarks>
    /// In memory and without the marker, which belongs to one run of <c>dfu-util</c> and is
    /// <see cref="Open"/>'s. Between two tries there is no such run, and a restart there would still
    /// cost the frame the tries it had left.
    /// </remarks>
    public IDisposable? Begin(string detail)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(detail);

        lock (_gate)
        {
            if (_goingDown is not null)
            {
                return null;
            }

            _operation = detail;
        }

        return new Scope(() =>
        {
            lock (_gate)
            {
                _operation = null;
            }
        });
    }

    /// <summary>Opens the window and writes the marker. Disposing it closes both.</summary>
    /// <exception cref="InvalidOperationException">One is already open in this process.</exception>
    public IDisposable Open(string detail)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(detail);

        lock (_gate)
        {
            if (_detail is not null)
            {
                throw new InvalidOperationException("A firmware flash window is already open.");
            }

            _detail = detail;
        }

        var text = string.Create(
            CultureInfo.InvariantCulture,
            $"{_clock.UtcNow:O} {detail}\n");

        // Atomic and fsynced, because the reader that matters is the next process on a machine that
        // lost power in the middle of this.
        try
        {
            _store.WriteSecretAtomic(MarkerFileName, Encoding.UTF8.GetBytes(text));
        }
        catch
        {
            // Without the mark no write begins, so nothing is being written. A window left open here
            // would refuse every restart until somebody pulled the plug (decision 106).
            lock (_gate)
            {
                _detail = null;
            }

            throw;
        }

        return new Scope(Close);
    }

    private string? Held() => (_detail ?? _operation) is { } writing
        ? "the microphone unit's firmware is being written right now, and interrupting "
            + "that is the one thing on this frame that cannot be undone (" + writing + ")"
        : null;

    private void Close()
    {
        lock (_gate)
        {
            _detail = null;
        }

        _store.Delete(MarkerFileName);
    }

    private sealed class Scope : IDisposable
    {
        private Action? _close;

        public Scope(Action close) => _close = close;

        public void Dispose()
        {
            Interlocked.Exchange(ref _close, null)?.Invoke();
        }
    }
}
