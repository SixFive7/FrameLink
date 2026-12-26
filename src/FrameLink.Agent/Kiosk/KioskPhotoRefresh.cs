using System.Globalization;
using FrameLink.Agent.Hosting;

namespace FrameLink.Agent.Kiosk;

/// <summary>
/// <b>Has the slideshow fetch its photos afresh once a day, and never throws one away before a new
/// one has really arrived</b> (decision 104).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why there has to be a refresh at all.</b> The page asks Kiosk for stored photos at every slide,
/// also while Immich can be reached, and v0.42.0 fills its store only when that store is empty. Left
/// alone a frame shows the first photos it ever downloaded for the rest of its life: a new photo never
/// appears, a change of album changes nothing, and a photo somebody deleted in Immich stays on the
/// wall.
/// </para>
/// <para>
/// <b>Why the agent does it.</b> Kiosk has an expiry of its own and
/// <see cref="KioskProcessSettings.OfflineExpirationHours"/> says what is wrong with it. This does the
/// same thing in the other order. It first asks Kiosk for one photo straight from Immich, over the
/// route <c>/image</c>, which takes the same address, key and albums as the store does and answers
/// only when it has the picture. When that works the stored photos go, and Kiosk fills its empty store
/// at the next slide. When it does not, for whatever reason, nothing is touched and the next look tries
/// again.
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

    /// <summary>How old the stored photos may get: <b>a day</b>.</summary>
    /// <remarks>
    /// Not a setting: a day is short enough for a family to see a new photo and long enough that 200
    /// photos written once a day are nothing to the card.
    /// </remarks>
    public static readonly TimeSpan MaximumAge = TimeSpan.FromHours(24);

    /// <summary>How often it looks.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly string _store;
    private readonly Func<int> _port;
    private readonly IKioskDownload _download;
    private readonly IAgentClock _clock;
    private readonly IAgentLog _log;

    /// <summary>Creates the refresh of the photos in <paramref name="store"/>.</summary>
    /// <param name="store">The directory Kiosk keeps its photos in.</param>
    /// <param name="port">The port Kiosk serves on.</param>
    /// <param name="download">How Kiosk is asked for a photo.</param>
    /// <param name="clock">Source of time and of waiting.</param>
    /// <param name="log">The journal.</param>
    public KioskPhotoRefresh(
        string store,
        Func<int> port,
        IKioskDownload download,
        IAgentClock clock,
        IAgentLog log)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(store);
        ArgumentNullException.ThrowIfNull(port);
        ArgumentNullException.ThrowIfNull(download);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(log);

        _store = store;
        _port = port;
        _download = download;
        _clock = clock;
        _log = log;
    }

    /// <summary>How long one photo may take to come.</summary>
    /// <remarks>Kiosk tries several photos before it gives up, each with a limit of its own.</remarks>
    public TimeSpan AnswerDeadline { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Looks every hour until asked to stop.</summary>
    /// <remarks>It waits first, because at the start of the agent Kiosk is not up yet.</remarks>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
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

    /// <summary>Looks once. Returns whether the stored photos were thrown away for new ones.</summary>
    public async Task<bool> RefreshOnceAsync(CancellationToken cancellationToken)
    {
        var photos = Photos();

        if (photos.Count == 0 || !IsDue())
        {
            return false;
        }

        if (!await CanFetchAsync(cancellationToken).ConfigureAwait(false))
        {
            _log.Info(string.Create(
                CultureInfo.InvariantCulture,
                $"The slideshow keeps the {photos.Count} photos it has stored: no new one could be fetched from Immich."));
            return false;
        }

        foreach (var photo in photos)
        {
            File.Delete(photo);
        }

        _log.Info(string.Create(
            CultureInfo.InvariantCulture,
            $"The {photos.Count} stored photos are a day old and Immich answers, so the slideshow fetches them afresh."));
        return true;
    }

    /// <summary>The files Kiosk itself counts as photos: none it hides with a dot or an underscore.</summary>
    private List<string> Photos() => Directory.Exists(_store)
        ? [.. Directory.EnumerateFiles(_store).Where(path => Path.GetFileName(path)[0] is not ('.' or '_'))]
        : [];

    private bool IsDue()
    {
        var started = new FileInfo(Path.Combine(_store, StartedFileName));

        // No date, or one that is still to come because the clock was wrong when it was written, says
        // nothing about the photos. Fetching them again is what gives them a date that does.
        return !started.Exists
            || _clock.UtcNow - started.LastWriteTimeUtc is var age && (age >= MaximumAge || age < TimeSpan.Zero);
    }

    /// <summary>Whether a photo comes out of Immich right now, with this frame's own key and albums.</summary>
    private async Task<bool> CanFetchAsync(CancellationToken cancellationToken)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        patience.CancelAfter(AnswerDeadline);

        try
        {
            var answer = await _download
                .OpenAsync(new Uri($"http://127.0.0.1:{_port()}/image"), patience.Token)
                .ConfigureAwait(false);

            if (answer is null)
            {
                return false;
            }

            await using (answer.ConfigureAwait(false))
            {
                // The two bytes every JPEG starts with, which is what Kiosk answers here.
                var start = new byte[2];
                var read = await answer
                    .ReadAtLeastAsync(start, start.Length, throwOnEndOfStream: false, patience.Token)
                    .ConfigureAwait(false);

                return read == start.Length && start is [0xFF, 0xD8];
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            cancellationToken.ThrowIfCancellationRequested();

            _log.Warn($"Immich Kiosk was asked for a new photo and did not finish: {exception.Message}");
            return false;
        }
    }
}
