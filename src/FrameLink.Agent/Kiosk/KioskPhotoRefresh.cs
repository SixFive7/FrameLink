using System.Globalization;
using FrameLink.Agent.Hosting;

namespace FrameLink.Agent.Kiosk;

/// <summary>
/// <b>Has the slideshow fetch its photos afresh once a day, and keeps every photo it has on the
/// screen until the new ones are there</b> (decisions 104 and 106).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why there has to be a refresh at all.</b> The page asks Kiosk for stored photos at every slide,
/// also while Immich can be reached, and v0.42.0 fills its store only when that store is empty. Left
/// alone a frame shows the first photos it ever downloaded for the rest of its life: a new photo never
/// appears, a change of album changes nothing, and a photo somebody deleted in Immich stays on the
/// wall. Kiosk has an expiry of its own, and <see cref="KioskProcessSettings.OfflineExpirationHours"/>
/// says what is wrong with it.
/// </para>
/// <para>
/// <b>How the photos stay.</b> Kiosk looks whether its store is empty when it is asked for a stored
/// photo, and once it fills the store it does not look again. It passes over every name that starts
/// with a dot. So the photos get such a name (<see cref="HiddenPrefix"/>), the agent asks Kiosk for a
/// stored photo, and the photos come back at once under a name that Kiosk does show
/// (<see cref="KeptPrefix"/>). From then on the old photos are shown while the new ones come in beside
/// them. They do not get their own names back, because Kiosk skips a photo that is there under its own
/// name and gives up after twenty of those, which in a small album is all of them.
/// </para>
/// <para>
/// <b>When the old ones go.</b> At a later look, when Kiosk is no longer fetching and at least half as
/// many new photos have come. A filling that broke off before that is thrown away and done again, so
/// there are never more than two sets on the card. An album that became much smaller brings the same
/// few photos twice, and the second time they are taken for what they are.
/// </para>
/// <para>
/// <b>A power cut</b> can come between any two of these steps. Photos it finds hidden are shown again
/// at the start of the agent, before Kiosk starts. When it came while they were being hidden, a file of
/// the agent's own (<see cref="HidingFileName"/>) says so, and the ones that still had their own name
/// are not taken for new.
/// </para>
/// <para>
/// The time comes from the file Kiosk makes when it starts to fill its store. Only the file's own date
/// is used and never what is in it, so a file that a power cut left empty or damaged is a file like
/// any other.
/// </para>
/// </remarks>
public sealed class KioskPhotoRefresh
{
    /// <summary>The file Kiosk makes in its store at the start of every download.</summary>
    public const string StartedFileName = "_expiration";

    /// <summary>How the name of an old photo starts while new ones come in. Kiosk shows it.</summary>
    public const string KeptPrefix = "old-";

    /// <summary>How it starts for the moment in which Kiosk has to find its store empty.</summary>
    public const string HiddenPrefix = "." + KeptPrefix;

    /// <summary>The file that is there while the photos are being hidden, and at no other moment.</summary>
    public const string HidingFileName = ".hiding";

    /// <summary>What Kiosk calls a photo it is still writing. After a power cut it stays there for good.</summary>
    private const string Unfinished = ".offline-*";

    /// <summary>How old the stored photos may get: <b>a day</b>.</summary>
    /// <remarks>
    /// Not a setting: a day is short enough for a family to see a new photo and long enough that 200
    /// photos written once a day are nothing to the card.
    /// </remarks>
    public static readonly TimeSpan MaximumAge = TimeSpan.FromHours(24);

    /// <summary>How often it looks.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    /// <summary>The room a card must have before a second set of photos comes on it: <b>1 GB</b>.</summary>
    /// <remarks>
    /// Kiosk is given no limit of its own, and a card that is full stops the whole frame and not only
    /// the slideshow.
    /// </remarks>
    public const long RoomNeeded = 1_000_000_000;

    /// <summary>How long Kiosk may take to answer while the photos are hidden.</summary>
    private static readonly TimeSpan HiddenAtMost = TimeSpan.FromSeconds(10);

    private readonly string _store;
    private readonly Func<int> _port;
    private readonly IKioskRequests _kiosk;
    private readonly IAgentClock _clock;
    private readonly IAgentLog _log;

    /// <summary>How many photos the filling before this one brought, when those were too few.</summary>
    private int _cameBefore;

    /// <summary>Creates the refresh of the photos in <paramref name="store"/>.</summary>
    /// <param name="store">The directory Kiosk keeps its photos in.</param>
    /// <param name="port">The port Kiosk serves on.</param>
    /// <param name="kiosk">How Kiosk is asked for something.</param>
    /// <param name="clock">Source of time and of waiting.</param>
    /// <param name="log">The journal.</param>
    public KioskPhotoRefresh(
        string store,
        Func<int> port,
        IKioskRequests kiosk,
        IAgentClock clock,
        IAgentLog log)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(store);
        ArgumentNullException.ThrowIfNull(port);
        ArgumentNullException.ThrowIfNull(kiosk);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(log);

        _store = store;
        _port = port;
        _kiosk = kiosk;
        _clock = clock;
        _log = log;
        Room = () => new DriveInfo(Path.GetFullPath(_store)).AvailableFreeSpace;
    }

    /// <summary>How long one photo may take to come.</summary>
    /// <remarks>Kiosk tries several photos before it gives up, each with a limit of its own.</remarks>
    public TimeSpan AnswerDeadline { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>How many bytes are free on the card.</summary>
    public Func<long> Room { get; init; }

    /// <summary>Looks every hour until asked to stop.</summary>
    /// <remarks>
    /// What a power cut left hidden is shown again before this waits for the first time, so a Kiosk that
    /// is started after this call finds its photos. The first look comes after an hour, because at the
    /// start of the agent Kiosk is not up yet.
    /// </remarks>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            ShowHidden();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"Stored photos of the slideshow are still hidden: {exception.Message}");
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _clock.DelayAsync(Interval, cancellationToken).ConfigureAwait(false);
                await RefreshOnceAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
            {
                // A card that refuses, mostly. What could not be thrown away is still shown.
                _log.Warn($"The slideshow's stored photos could not be replaced this time: {exception.Message}");
            }
        }
    }

    /// <summary>Looks once. Returns whether Kiosk was asked to fetch new photos.</summary>
    public async Task<bool> RefreshOnceAsync(CancellationToken cancellationToken)
    {
        ShowHidden();

        // An empty store is filled by Kiosk itself. Old photos in it mean that new ones were asked for,
        // whatever became of that.
        if (Photos() is var stored && (stored.Count == 0 || (!stored.Exists(IsOld) && !IsDue())))
        {
            return false;
        }

        if (await IsFetchingAsync(cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        // Listed again, because the last new ones may have come in while Kiosk was asked.
        var old = Photos().FindAll(IsOld);
        var fresh = Photos().FindAll(photo => !IsOld(photo));

        // One without a byte in it is what a power cut makes of a photo that had only just come.
        var came = fresh.Count(photo => new FileInfo(photo).Length > 0);

        if (old.Count > 0 && IsEnough(came, old.Count))
        {
            old.ForEach(File.Delete);
            _cameBefore = 0;
            _log.Info(string.Create(
                CultureInfo.InvariantCulture,
                $"The slideshow has {came} new photos, and the {old.Count} old ones are gone."));
            return false;
        }

        if (!await CanFetchAsync(cancellationToken).ConfigureAwait(false))
        {
            _log.Info(string.Create(
                CultureInfo.InvariantCulture,
                $"The slideshow keeps the {old.Count + fresh.Count} photos it has stored: no new one could be fetched from Immich."));
            return false;
        }

        if (Room() is var room && room < RoomNeeded)
        {
            _log.Warn(string.Create(
                CultureInfo.InvariantCulture,
                $"The slideshow keeps the {old.Count + fresh.Count} photos it has stored: the card has {room / 1_000_000} MB left, too little for new ones beside them."));
            return false;
        }

        if (old.Count > 0)
        {
            _cameBefore = came;
            fresh.ForEach(File.Delete);
        }

        Directory.GetFiles(_store, Unfinished).ToList().ForEach(File.Delete);
        await FetchAsync(cancellationToken).ConfigureAwait(false);

        _log.Info("The slideshow fetches its photos afresh and shows the ones it has until those are there.");
        return true;
    }

    /// <summary>Lets Kiosk find its store empty once, which is what makes it fill it.</summary>
    private async Task FetchAsync(CancellationToken cancellationToken)
    {
        try
        {
            File.WriteAllBytes(HidingFile, []);

            foreach (var photo in Photos())
            {
                Rename(photo, (IsOld(photo) ? "." : HiddenPrefix) + Path.GetFileName(photo));
            }

            File.Delete(HidingFile);

            using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            patience.CancelAfter(HiddenAtMost);

            // The question the page asks at every slide. Kiosk answers at once and fetches in the
            // background, whatever becomes of the page after that.
            var answer = await _kiosk
                .PostAsync(new Uri($"http://127.0.0.1:{_port()}/asset/offline"), patience.Token)
                .ConfigureAwait(false);

            if (answer is not null)
            {
                await answer.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            ShowHidden();
        }
    }

    /// <summary>Shows every hidden photo again, as an old one.</summary>
    private void ShowHidden()
    {
        if (!Directory.Exists(_store))
        {
            return;
        }

        foreach (var photo in Directory.GetFiles(_store, HiddenPrefix + "*"))
        {
            Rename(photo, Path.GetFileName(photo)[1..]);
        }

        if (File.Exists(HidingFile))
        {
            // Hiding them was not finished, so Kiosk was never asked and nothing here is new.
            foreach (var photo in Photos().Where(photo => !IsOld(photo)))
            {
                Rename(photo, KeptPrefix + Path.GetFileName(photo));
            }

            File.Delete(HidingFile);
        }
    }

    /// <summary>Whether what came is all there is to have, and not the start of a filling that broke off.</summary>
    private bool IsEnough(int came, int old) =>
        came > 0 && (came * 2 >= old || Math.Abs(came - _cameBefore) * 5 <= came);

    /// <summary>The files Kiosk itself counts as photos: none it hides with a dot or an underscore.</summary>
    private List<string> Photos() => Directory.Exists(_store)
        ? [.. Directory.EnumerateFiles(_store).Where(path => Path.GetFileName(path)[0] is not ('.' or '_'))]
        : [];

    private string HidingFile => Path.Combine(_store, HidingFileName);

    private static bool IsOld(string photo) =>
        Path.GetFileName(photo).StartsWith(KeptPrefix, StringComparison.Ordinal);

    private void Rename(string photo, string name) => File.Move(photo, Path.Combine(_store, name), overwrite: true);

    private bool IsDue()
    {
        var started = new FileInfo(Path.Combine(_store, StartedFileName));

        // No date, or one that is still to come because the clock was wrong when it was written, says
        // nothing about the photos. Fetching them again is what gives them a date that does.
        return !started.Exists
            || _clock.UtcNow - started.LastWriteTimeUtc is var age && (age >= MaximumAge || age < TimeSpan.Zero);
    }

    /// <summary>Whether Kiosk is still fetching. A Kiosk that does not answer counts as one that is.</summary>
    /// <remarks>It answers with nothing at all while it fetches, and with a piece of a page otherwise.</remarks>
    private async Task<bool> IsFetchingAsync(CancellationToken cancellationToken) =>
        await StartOfAnswerAsync(
            patience => _kiosk.PostAsync(new Uri($"http://127.0.0.1:{_port()}/asset/downloading"), patience),
            cancellationToken).ConfigureAwait(false) is null or [];

    /// <summary>Whether a photo comes out of Immich right now, with this frame's own key and albums.</summary>
    /// <remarks>
    /// The route <c>/image</c> takes the same address, key and albums as the store does, and answers only
    /// when it has the picture. Looked for are the two bytes every JPEG starts with.
    /// </remarks>
    private async Task<bool> CanFetchAsync(CancellationToken cancellationToken) =>
        await StartOfAnswerAsync(
            patience => _kiosk.OpenAsync(new Uri($"http://127.0.0.1:{_port()}/image"), patience),
            cancellationToken).ConfigureAwait(false) is [0xFF, 0xD8];

    /// <summary>The first two bytes of what Kiosk answers, fewer when there are no more, null without an answer.</summary>
    private async Task<byte[]?> StartOfAnswerAsync(
        Func<CancellationToken, Task<Stream?>> ask,
        CancellationToken cancellationToken)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        patience.CancelAfter(AnswerDeadline);

        try
        {
            var answer = await ask(patience.Token).ConfigureAwait(false);

            if (answer is null)
            {
                return null;
            }

            await using (answer.ConfigureAwait(false))
            {
                var start = new byte[2];
                var read = await answer
                    .ReadAtLeastAsync(start, start.Length, throwOnEndOfStream: false, patience.Token)
                    .ConfigureAwait(false);

                return start[..read];
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            cancellationToken.ThrowIfCancellationRequested();

            _log.Warn($"Immich Kiosk was asked for a new photo and did not finish: {exception.Message}");
            return null;
        }
    }
}
