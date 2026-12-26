using FrameLink.Agent.Kiosk;

namespace FrameLink.Tests;

/// <summary>
/// <b>The slideshow gets fresh photos once a day, and never loses the ones it has for nothing</b>
/// (decision 104).
/// </summary>
/// <remarks>
/// What Kiosk does with its store is taken from the source of the pinned v0.42.0: it fills the store
/// at the next slide when there is no photo in it, and at the start of that it makes the file
/// <c>_expiration</c>. Nothing here starts Kiosk.
/// </remarks>
public sealed class AgentKioskPhotoRefreshTests : IDisposable
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10];

    private readonly TemporaryStore _card = new();
    private readonly ManualClock _clock = new();
    private readonly RecordingLog _log = new();
    private readonly Kiosk _kiosk = new();
    private readonly string _store;

    public AgentKioskPhotoRefreshTests()
    {
        _store = Path.Combine(_card.Root, KioskProcess.OfflineCacheName);
        Directory.CreateDirectory(_store);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _card.Dispose();

    [Fact]
    public async Task Photos_of_a_day_old_make_room_once_a_new_one_has_really_come()
    {
        Stored(photos: 200, age: TimeSpan.FromHours(24));
        File.WriteAllText(Path.Combine(_store, ".offline-123"), "a photo that is still coming in");

        Assert.True(await Refresh().RefreshOnceAsync(Token));

        // Kiosk fills its store when there is no photo in it, and starts with its own file.
        Assert.Equal([".offline-123", "_expiration"], Files());

        // Asked over the route that fetches from Immich with this frame's own key and albums.
        Assert.Equal([new Uri("http://127.0.0.1:3000/image")], _kiosk.Asked);
    }

    [Fact]
    public async Task Photos_younger_than_a_day_are_left_alone_and_Immich_is_not_asked()
    {
        Stored(photos: 200, age: TimeSpan.FromHours(23));

        Assert.False(await Refresh().RefreshOnceAsync(Token));

        Assert.Equal(201, Files().Count);
        Assert.Empty(_kiosk.Asked);
    }

    [Fact]
    public async Task An_empty_store_is_left_to_Kiosk()
    {
        Stored(photos: 0, age: TimeSpan.FromDays(3));

        Assert.False(await Refresh().RefreshOnceAsync(Token));
        Assert.Empty(_kiosk.Asked);

        Directory.Delete(_store, recursive: true);

        Assert.False(await Refresh().RefreshOnceAsync(Token));
    }

    public static TheoryData<string> WaysToHaveNoNewPhoto =>
        ["an error", "an empty answer", "a page", "half an answer", "no end", "an exception"];

    [Theory]
    [MemberData(nameof(WaysToHaveNoNewPhoto))]
    public async Task Every_photo_stays_while_a_new_one_cannot_be_fetched(string how)
    {
        // The ping Kiosk itself goes by is answered in all of these: a key that was taken back, an
        // album that is gone, an Immich this Kiosk cannot talk to, a server that swallows packets.
        Stored(photos: 200, age: TimeSpan.FromDays(9));

        _kiosk.Answer = how switch
        {
            "an error" => () => null,
            "an empty answer" => () => new MemoryStream(),
            "a page" => () => new MemoryStream("<html>no photo</html>"u8.ToArray()),
            "half an answer" => () => new MemoryStream([0xFF]),
            "no end" => () => new Endless(),
            _ => () => throw new InvalidOperationException("nobody expected this"),
        };

        // Short only where nothing ever comes. Everywhere else the answer decides and not the time.
        var refresh = Refresh(how == "no end" ? TimeSpan.FromMilliseconds(20) : null);

        Assert.False(await refresh.RefreshOnceAsync(Token).WaitAsync(Patience.Limit, Token));
        Assert.Equal(201, Files().Count);

        // And the day the photos can be had again, they are.
        _kiosk.Answer = () => new MemoryStream(Jpeg);
        Assert.True(await Refresh().RefreshOnceAsync(Token));
    }

    [Theory]
    [InlineData("")]
    [InlineData("\0\0\0\0")]
    [InlineData("not a time")]
    public async Task What_a_power_cut_left_in_Kiosk_s_file_makes_no_difference(string content)
    {
        Stored(photos: 3, age: TimeSpan.FromHours(1), content);
        Assert.False(await Refresh().RefreshOnceAsync(Token));

        Stored(photos: 3, age: TimeSpan.FromHours(25), content);
        Assert.True(await Refresh().RefreshOnceAsync(Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Photos_without_a_date_that_can_be_true_are_fetched_afresh(bool missing)
    {
        // The clock of a frame is wrong until the network has set it, so the date can lie ahead.
        Stored(photos: 3, age: TimeSpan.FromDays(-400));

        if (missing)
        {
            File.Delete(Path.Combine(_store, KioskPhotoRefresh.StartedFileName));
        }

        Assert.True(await Refresh().RefreshOnceAsync(Token));
    }

    [Fact]
    public async Task It_looks_every_hour_and_a_look_that_fails_does_not_end_it()
    {
        Stored(photos: 2, age: TimeSpan.FromHours(24));

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var looks = 0;
        _clock.OnDelay = _ =>
        {
            if (++looks == 4)
            {
                stop.Cancel();
            }
        };

        // The port is read at every look, and the first look finds the settings unreadable.
        var refresh = new KioskPhotoRefresh(
            _store,
            () => looks == 1 ? throw new IOException("the card did not answer") : 3000,
            _kiosk,
            _clock,
            _log);

        await refresh.RunAsync(stop.Token).WaitAsync(Patience.Limit, Token);

        Assert.All(_clock.Delays, delay => Assert.Equal(TimeSpan.FromHours(1), delay));
        Assert.Equal(["_expiration"], Files());
        Assert.Single(_kiosk.Asked);
    }

    private KioskPhotoRefresh Refresh(TimeSpan? patience = null) => new(_store, () => 3000, _kiosk, _clock, _log)
    {
        AnswerDeadline = patience ?? Patience.Limit,
    };

    private void Stored(int photos, TimeSpan age, string content = "2026-08-15T12:00:00Z")
    {
        for (var photo = 0; photo < photos; photo++)
        {
            File.WriteAllText(Path.Combine(_store, $"{photo:d64}"), "a photo");
        }

        var started = Path.Combine(_store, KioskPhotoRefresh.StartedFileName);
        File.WriteAllText(started, content);
        File.SetLastWriteTimeUtc(started, (_clock.UtcNow - age).UtcDateTime);
    }

    private List<string> Files() =>
        [.. Directory.EnumerateFiles(_store).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];

    private sealed class Kiosk : IKioskDownload
    {
        public Func<Stream?> Answer { get; set; } = () => new MemoryStream(Jpeg);

        public List<Uri> Asked { get; } = [];

        public Task<Stream?> OpenAsync(Uri url, CancellationToken cancellationToken)
        {
            Asked.Add(url);
            return Task.FromResult(Answer());
        }
    }

    private sealed class Endless : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
