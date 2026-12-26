using System.Globalization;
using FrameLink.Agent.Hosting;

namespace FrameLink.Agent.Reconcile;

/// <summary>What came of asking for one of this frame's remaining automatic restarts.</summary>
/// <param name="Granted">
/// Whether the frame may restart itself. <see langword="false"/> means it must not, whatever any
/// ledger, attempt counter or status says.
/// </param>
/// <param name="Remaining">How many are left afterwards, as best as could be established.</param>
/// <param name="Refusal">
/// A whole sentence saying why not, or null when it was granted. It becomes the observed half of
/// the delta on the frame's own screen and in the operator's notification, which is why it is a
/// sentence rather than a code.
/// </param>
public readonly record struct RebootAllowanceGrant(bool Granted, int Remaining, string? Refusal);

/// <summary>
/// <b>The backstop under the attempt ladder: how many times this frame may restart <i>itself</i>
/// before it has to ask a person.</b> Kept in a file that is counted rather than read, so nothing
/// that can go wrong with it can ever hand a frame more restarts.
/// </summary>
/// <remarks>
/// <para>
/// <b>The gap it closes.</b> §2.5's ladder of three is durable state, and every protection built on
/// it inherits the durable state's failure modes. An empty ledger makes the loop death that just
/// happened <i>attempt one of three</i>, so the frame restarts, reads an empty ledger again, and
/// nothing about that is a failure the ladder can see: from the ladder's point of view it is always
/// the first attempt. This project has already produced a 55-boot cascade from a single zero, and
/// that is the shape of it.
/// </para>
/// <para>
/// <b>Two ways a ledger comes back empty are left, and this is what covers them.</b>
/// <see cref="ReconcileJournal.Unreadable"/> now tells a lost record apart from an absent one, and
/// <see cref="RebootFloor"/> refuses while it is set — so a journal that is there and cannot be
/// parsed no longer buys anything. What that cannot cover is a journal that is <i>genuinely
/// absent</i>, which is deliberately read as a first boot and is what a wiped state directory, a
/// re-flashed card and a script that tidies <c>/var/lib</c> all look like; and a journal that reads
/// perfectly and cannot be <i>written</i>, where every counter stays honestly at its old value for
/// ever and no read ever fails. Neither is a fault any reader of that file can see.
/// </para>
/// <para>
/// <b>So this counts down rather than up, and absence means exhausted.</b> A counter of restarts
/// <i>taken</i> reads zero when its storage is gone, which is indistinguishable from a frame that
/// has taken none — the exact mistake that buys fresh restarts. A store of restarts <i>remaining</i>
/// reads zero in the same circumstance and refuses, so the failure of this mechanism costs the frame
/// its automatic recovery and never its bounds. What is lost when this misfires is one screen a
/// person has to look at; what is lost when the ladder misfires is the card.
/// </para>
/// <para>
/// <b>The file is never parsed, and that is the whole trick.</b> It holds one
/// <see cref="Token"/> byte per remaining restart and nothing else, and the count is the number of
/// those bytes — not a number written down, not a date, not JSON. Enumerate what can go wrong with
/// such a file: truncated by a power cut mid-write, fewer tokens; garbled by a bad block, fewer
/// tokens, because a byte that is no longer <see cref="Token"/> is not counted; hand-edited and left
/// with a trailing newline, unchanged; absent, none; unreadable, none. <b>Every corruption of this
/// file can only cost the frame restarts, never grant them</b>, so it needs no schema, no version
/// field and no upgrade seam — and it is correct whether or not the write that produced it was
/// atomic, which is why it does not wait on that work.
/// </para>
/// <para>
/// <b>Three things make it go up, and only the first of them never ends</b>, so a frame that gets
/// nowhere and that nobody looks at restarts itself no more than once in every hour it runs.
/// </para>
/// <list type="number">
/// <item><description>
/// <b>Time that was run.</b> One restart for each hour, <see cref="Size"/> at most
/// (<see cref="Earn"/>). The hour is made of minutes the agent was actually running, kept in a file
/// of their own across restarts, so a frame that dies every five minutes earns one an hour and not
/// none; and it is measured by <see cref="RunningTime"/> rather than by the clock on the wall, which
/// on this machine jumps when the network brings the time.
/// </description></item>
/// <item><description>
/// <b>Progress.</b> More checks in order in one pass than this frame ever had since a person last
/// intervened fills it up (<see cref="Proven"/>). It is a high-water mark, so a check that goes and
/// comes back counts once, and there are only so many checks: progress is finite and this can never
/// become a way to restart for ever.
/// </description></item>
/// <item><description>
/// <b>A person.</b> Pressing <b>Restart and try again</b> fills it up and starts the high-water mark
/// again (<see cref="PersonArrived"/>), for decision 67's reason.
/// </description></item>
/// </list>
/// <para>
/// It used to be filled by any process that had run for
/// <see cref="ReconcileOptions.ConflictHold"/>, so a loop that always died just after five minutes
/// restarted its frame about ten times an hour for as long as the frame had power.
/// </para>
/// <para>
/// <b>The two files beside it are built the same way and fail the same way.</b> Each is one byte
/// repeated, counted and never parsed. <see cref="EarnedFileName"/> holds a mark for each minute
/// towards the next restart, so a lost mark is a minute to run again. <see cref="UnprovenFileName"/>
/// holds a mark for each check that is <i>still to be proven</i>, which is the high-water mark
/// upside down, and upside down is the point: a mark that is lost says the frame once had more in
/// order than it did, which makes progress harder to claim. Absent, it says that everything was
/// proven once and that nothing can be claimed at all. Every reading is also capped at what this
/// class would have written.
/// </para>
/// <para>
/// <b>What it deliberately does not do is seed itself.</b> A frame that has not yet run for an hour,
/// has not been adopted and has never been restarted by hand has an empty allowance and stops on its
/// first loop death instead of restarting three times first. That is the cost of the property above
/// and it is the right way round: the alternative, seeding on first run, is a rule that says "no
/// file here means a fresh three", which is precisely the reading this class exists to make
/// impossible. The restarts a first installation takes to prove each of its changes are not these
/// and never touch this file.
/// </para>
/// <para>
/// <b>Not on <see cref="IRebootBoundary"/>, unlike decision 79's floor.</b> The floor bounds every
/// reboot on the frame, including the eighty a bare provision takes, so its number is 120 and its
/// window is six hours. This bounds one thing — a frame restarting itself because a piece of its own
/// software stopped — so its number is the ladder's own <see cref="ReconcileOptions.AttemptBudget"/>
/// and it needs no window at all. Putting it on the boundary would mean choosing between breaking a
/// provision and being useless, which is the choice decision 79 already made once.
/// </para>
/// </remarks>
public sealed class RebootAllowance
{
    /// <summary>The file inside the state store, beside the journal it does not trust.</summary>
    public const string FileName = "reboot-allowance";

    /// <summary>
    /// The byte that counts, one per remaining restart.
    /// </summary>
    /// <remarks>
    /// Printable, so <c>cat</c> and <c>wc -c</c> are the whole diagnostic, and counted by identity
    /// rather than by the file's length so that a byte a bad block has turned into something else
    /// stops counting. Length would have been simpler and wrong in the one direction that matters.
    /// </remarks>
    public const byte Token = (byte)'#';

    /// <summary>The minutes run towards the next restart, one <see cref="MinuteMark"/> each.</summary>
    public const string EarnedFileName = "reboot-allowance-earned";

    /// <summary>
    /// The checks that are still to be proven, one <see cref="UnprovenMark"/> each: a full measure of
    /// <see cref="MostChecks"/>, less the most that were ever in order at once.
    /// </summary>
    public const string UnprovenFileName = "reboot-allowance-unproven";

    /// <summary>The byte that counts in <see cref="EarnedFileName"/>.</summary>
    public const byte MinuteMark = (byte)'.';

    /// <summary>The byte that counts in <see cref="UnprovenFileName"/>.</summary>
    public const byte UnprovenMark = (byte)'+';

    /// <summary>How many minutes of running earn one restart.</summary>
    public const int MinutesPerRestart = 60;

    /// <summary>
    /// The most checks progress can be measured over. About three times what the catalog holds, and
    /// a frame with more than this in order has no further progress to claim.
    /// </summary>
    public const int MostChecks = 256;

    private readonly IStateStore _store;
    private readonly IAgentLog _log;
    private readonly int _size;

    // The reconcile loop reports what it has proven while the host may be spending a restart over a
    // loop that has just died. Every operation here is a read and a write of the same few bytes.
    private readonly Lock _gate = new();

    /// <summary>Creates the allowance over <paramref name="store"/>.</summary>
    /// <param name="store">Where the file lives — the same state directory as the journal.</param>
    /// <param name="log">Where a refusal and a failed write are recorded.</param>
    /// <param name="size">
    /// How many restarts a refill grants. <see cref="ReconcileOptions.AttemptBudget"/> on a frame:
    /// the ladder's own three, so that neither mechanism can promise a restart the other forbids.
    /// Zero or less means a frame never restarts itself, which is what the ladder does with the same
    /// number.
    /// </param>
    public RebootAllowance(IStateStore store, IAgentLog log, int size)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(log);

        _store = store;
        _log = log;
        _size = size;
    }

    /// <summary>What a refill grants.</summary>
    public int Size => Math.Max(_size, 0);

    /// <summary>Where the file is, for the log and for a person with an SSH session.</summary>
    public string Path => _store.PathOf(FileName);

    /// <summary>
    /// The tokens in <paramref name="content"/> — the entire reading of this file.
    /// </summary>
    /// <remarks>
    /// A scan for one byte value, with no encoding, no structure and nothing to throw on. It is
    /// static and pure so that the property the whole design rests on — that no content can produce
    /// a count above the number of <see cref="Token"/> bytes actually present — is assertable
    /// against arbitrary bytes rather than only against bytes this class wrote.
    /// </remarks>
    public static int Count(ReadOnlySpan<byte> content) => Count(content, Token);

    private static int Count(ReadOnlySpan<byte> content, byte mark)
    {
        var counted = 0;

        foreach (var value in content)
        {
            if (value == mark)
            {
                counted++;
            }
        }

        return counted;
    }

    /// <summary>
    /// How many automatic restarts are left, or zero when that cannot be established.
    /// </summary>
    /// <remarks>
    /// Read from the card every time rather than cached. The one process that matters here is the
    /// one about to take the frame down, and a cached count is a count from before whatever went
    /// wrong with the card.
    /// </remarks>
    public int Remaining()
    {
        lock (_gate)
        {
            return Read(FileName, Token, Size);
        }
    }

    /// <summary>
    /// Grants a full allowance again, which is what progress and a person's press both mean.
    /// </summary>
    /// <returns>Whether the new allowance reached the card.</returns>
    /// <remarks>
    /// A failure here is safe by construction: the allowance stays at whatever it was, which is
    /// never more than it should be. It is still reported, because a frame that cannot write this
    /// file cannot write the journal either, and that is worth knowing before the next fault rather
    /// than after it.
    /// </remarks>
    public bool Refill()
    {
        lock (_gate)
        {
            return Write(FileName, Token, Size, "refill its restart allowance");
        }
    }

    /// <summary>
    /// <b>Somebody has arrived</b>: the full allowance, and progress measured from nothing again.
    /// </summary>
    /// <returns>Whether the new allowance reached the card.</returns>
    /// <remarks>
    /// The high-water mark starts again because what a person did may well be why fewer checks are in
    /// order than before, and a frame that is working its way back up after that is progressing.
    /// </remarks>
    public bool PersonArrived()
    {
        lock (_gate)
        {
            Write(UnprovenFileName, UnprovenMark, MostChecks, "start measuring its progress");
            return Refill();
        }
    }

    /// <summary>
    /// Starts measuring progress on a frame that has never been measured, and grants nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For the moment an operator adopts the frame, which is the first thing a person does to it and
    /// on most frames the last. Without it a first installation could show no progress at all: with
    /// no file there is nothing to measure against, and "no file" may not be read as "nothing proven
    /// yet", because that is what a wiped card looks like as well.
    /// </para>
    /// <para>
    /// Only when there is no measure. A frame that hears "adopted" again, from the same Fleet Manager
    /// or from a second one that disagrees with it, keeps the mark it had.
    /// </para>
    /// </remarks>
    public void StartMeasuring()
    {
        lock (_gate)
        {
            try
            {
                if (_store.Exists(UnprovenFileName))
                {
                    return;
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
            {
                _log.Fail($"This frame could not look for {_store.PathOf(UnprovenFileName)}: {exception.Message}");
                return;
            }

            Write(UnprovenFileName, UnprovenMark, MostChecks, "start measuring its progress");
        }
    }

    /// <summary>
    /// <b>Counts time that was run towards the next restart</b>, and grants it when an hour is full.
    /// </summary>
    /// <param name="ran">
    /// Running time that has not been counted before, from <see cref="RunningTime.TakeMinutes"/>.
    /// Whole minutes count and the rest is dropped.
    /// </param>
    /// <remarks>
    /// <para>
    /// A full allowance earns nothing, so good years are not saved up against a bad day, and the
    /// first hour after a restart was spent is a whole one.
    /// </para>
    /// <para>
    /// <b>The minutes are taken off before the restart is added, and read back in between.</b> Power
    /// that fails between the two costs an hour. The other order, or minutes that would not come off
    /// the card, would let one hour be handed in again and again.
    /// </para>
    /// </remarks>
    public void Earn(TimeSpan ran)
    {
        lock (_gate)
        {
            var remaining = Read(FileName, Token, Size);
            var before = Read(EarnedFileName, MinuteMark, MinutesPerRestart - 1);

            if (remaining >= Size)
            {
                if (before > 0)
                {
                    Write(EarnedFileName, MinuteMark, 0, "clear the minutes it had run");
                }

                return;
            }

            var most = Size * MinutesPerRestart;
            var minutes = (int)Math.Clamp(Math.Floor(ran.TotalMinutes), 0, most);

            if (minutes == 0)
            {
                return;
            }

            var total = before + minutes;
            var earned = Math.Min(total / MinutesPerRestart, Size - remaining);
            var left = remaining + earned >= Size ? 0 : total % MinutesPerRestart;

            if (!Write(EarnedFileName, MinuteMark, left, "keep the minutes it had run") || earned == 0)
            {
                return;
            }

            if (Read(EarnedFileName, MinuteMark, int.MaxValue) != left)
            {
                _log.Fail(
                    $"This frame wrote the minutes it had run at {_store.PathOf(EarnedFileName)} and read back "
                    + "something else, so they have not earned it a restart.");
                return;
            }

            if (Write(FileName, Token, remaining + earned, "add to its restart allowance"))
            {
                _log.Info(string.Create(
                    CultureInfo.InvariantCulture,
                    $"This frame has run long enough to earn {earned} automatic restart(s) back; it has {remaining + earned} of {Size}."));
            }
        }
    }

    /// <summary>
    /// <b>Notes how many checks one pass found in order</b>, and fills the allowance when that is
    /// more than this frame has had since a person last intervened.
    /// </summary>
    /// <param name="inOrder">How many checks were in order at the same time, in one pass.</param>
    /// <returns>Whether this was progress.</returns>
    /// <remarks>
    /// The new mark is written and read back before anything is granted. A mark that will not stay on
    /// the card is progress that could be claimed again after every restart.
    /// </remarks>
    public bool Proven(int inOrder)
    {
        lock (_gate)
        {
            var unproven = Read(UnprovenFileName, UnprovenMark, MostChecks);
            var now = MostChecks - Math.Clamp(inOrder, 0, MostChecks);

            if (now >= unproven)
            {
                return false;
            }

            if (!Write(UnprovenFileName, UnprovenMark, now, "write down its progress"))
            {
                return false;
            }

            if (Read(UnprovenFileName, UnprovenMark, int.MaxValue) != now)
            {
                _log.Fail(
                    $"This frame wrote its progress at {_store.PathOf(UnprovenFileName)} and read back "
                    + "something else, so it does not count.");
                return false;
            }

            Refill();
            return true;
        }
    }

    /// <summary>
    /// <b>Takes one restart, or refuses.</b> Called immediately before the frame is asked to
    /// restart itself, never after.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Three ways this says no, and all three are the same answer: there is nothing left; the
    /// spend could not be written; or the spend was written and reading it back did not show it.
    /// The last one exists because this is the guard whose failure is invisible — a write that
    /// reports success and does not persist is exactly how a bounded counter becomes an unbounded
    /// one, and a frame with a full card or a filesystem remounted read-only under it is the case
    /// where that happens. Verifying costs one read of a file three bytes long.
    /// </para>
    /// <para>
    /// The order is the order the journal uses for the same reason: written before the machine is
    /// asked to go down, because on a frame the process does not come back and anything recorded
    /// after the request is recorded never.
    /// </para>
    /// </remarks>
    public RebootAllowanceGrant TrySpend()
    {
        lock (_gate)
        {
            var remaining = Remaining();

            if (remaining <= 0)
            {
                return new RebootAllowanceGrant(false, 0, Exhausted(_size));
            }

            if (!Write(FileName, Token, remaining - 1, "spend its restart allowance"))
            {
                return new RebootAllowanceGrant(false, remaining, NotRecorded);
            }

            var left = Remaining();

            if (left >= remaining)
            {
                _log.Fail(
                    $"This frame wrote its restart allowance down to {remaining - 1} at {Path} and read "
                    + $"back {left}, so the restart has not been taken.");
                return new RebootAllowanceGrant(false, left, NotRecorded);
            }

            return new RebootAllowanceGrant(true, left, null);
        }
    }

    /// <summary>Why a frame with no restarts of its own left is not taking another.</summary>
    /// <remarks>
    /// Written for the person in front of the frame, in the register §2.7 asks for. It says how many
    /// a frame may have and that none are left, and not that it has taken them: a frame that never
    /// ran for an hour never had one, and a screen that claimed three restarts nobody saw would not
    /// be believed about anything else.
    /// </remarks>
    public static string Exhausted(int size) => string.Create(
        CultureInfo.InvariantCulture,
        $"this frame has none of its {Math.Max(size, 0)} automatic restarts left, so it has stopped "
        + $"instead of restarting again");

    /// <summary>Why a frame that cannot count its own restarts is not taking another.</summary>
    /// <remarks>
    /// The honest sentence for the case that matters most. It does not name a cause, because the
    /// causes — a full card, a filesystem remounted read-only, a state directory that has been
    /// removed under a running agent — are indistinguishable from here and the answer is the same
    /// for all of them.
    /// </remarks>
    public const string NotRecorded =
        "this frame could not write down that it was about to restart itself, and it will not take a "
        + "restart it cannot count";

    /// <summary>The marks in a file, and none when that cannot be established.</summary>
    private int Read(string name, byte mark, int most)
    {
        try
        {
            var content = _store.ReadBytes(name);
            return content is null ? 0 : Math.Min(Count(content, mark), most);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            // Unreadable is none left, never "start again". This is the branch the whole class is
            // built around, so it is said loudly rather than swallowed.
            _log.Fail(
                $"This frame's restart allowance at {_store.PathOf(name)} could not be read ({exception.Message}), "
                + "so it is treated as spent.");
            return 0;
        }
    }

    private bool Write(string name, byte mark, int count, string what)
    {
        try
        {
            _store.WriteText(name, new string((char)mark, Math.Max(count, 0)));
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            _log.Fail($"This frame could not {what} at {_store.PathOf(name)}: {exception.Message}");
            return false;
        }
    }
}
