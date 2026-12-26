using FrameLink.Agent.Kiosk;

namespace FrameLink.Tests;

/// <summary>
/// <b>The slideshow gets fresh photos once a day, and shows the ones it has until those are there</b>
/// (decisions 104 and 106).
/// </summary>
/// <remarks>
/// What Kiosk does with its store is taken from the source of the pinned v0.42.0: asked for a stored
/// photo, it fills the store when there is no photo in it, and at the start of that it makes the file
/// <c>_expiration</c>. Nothing here starts Kiosk.
/// </remarks>
public sealed class AgentKioskPhotoRefreshTests : IDisposable
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10];

    private readonly TemporaryStore _card = new();
    private readonly ManualClock _clock = new();
    private readonly RecordingLog _log = new();
    private readonly Kiosk _kiosk;
    private readonly string _store;

    public AgentKioskPhotoRefreshTests()
    {
        _store = Path.Combine(_card.Root, KioskProcess.OfflineCacheName);
        Directory.CreateDirectory(_store);
        _kiosk = new Kiosk(_store, _clock);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _card.Dispose();

    [Fact]
    public async Task Photos_of_a_day_old_are_shown_until_the_new_ones_are_there()
    {
        Stored(photos: 200, age: TimeSpan.FromHours(24));
        File.WriteAllText(Path.Combine(_store, ".offline-123"), "a photo that a power cut broke off");
        _kiosk.Brings = 200;

        var refresh = Refresh();
        Assert.True(await refresh.RefreshOnceAsync(Token));

        // Asked over the route that fetches from Immich with this frame's own key and albums, and then
        // the way the page asks at every slide.
        Assert.Equal(["/asset/downloading", "/image", "/asset/offline"], _kiosk.Asked);
        Assert.Equal(1, _kiosk.Fillings);
        Assert.Equal(200, Shown(old: true));
        Assert.Equal(200, Shown(old: false));
        Assert.DoesNotContain(".offline-123", Files());

        _clock.UtcNow += KioskPhotoRefresh.Interval;
        Assert.False(await refresh.RefreshOnceAsync(Token));

        Assert.Equal(0, Shown(old: true));
        Assert.Equal(200, Shown(old: false));

        // And a day later the same again, with those as the old ones.
        _clock.UtcNow += KioskPhotoRefresh.MaximumAge;
        Assert.True(await refresh.RefreshOnceAsync(Token));
        Assert.Equal(200, Shown(old: true));
    }

    [Fact]
    public async Task Photos_younger_than_a_day_are_left_alone_and_nobody_is_asked()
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
    public async Task Nothing_is_touched_while_a_new_one_cannot_be_fetched(string how)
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
        Assert.Equal(200, Shown(old: false));
        Assert.Equal(0, _kiosk.Fillings);

        // And the day the photos can be had again, they are.
        _kiosk.Answer = () => new MemoryStream(Jpeg);
        Assert.True(await Refresh().RefreshOnceAsync(Token));
    }

    [Theory]
    [InlineData("nothing comes", 0)]
    [InlineData("the connection breaks after a few", 7)]
    [InlineData("it breaks just before half of them", 99)]
    [InlineData("Kiosk does not answer", 0)]
    [InlineData("Kiosk answers with an exception", 0)]
    public async Task A_filling_that_comes_to_little_costs_no_photo_and_is_done_again(string what, int came)
    {
        Stored(photos: 200, age: TimeSpan.FromHours(30));
        _kiosk.Brings = came;
        _kiosk.OnFill = what switch
        {
            "Kiosk does not answer" => () => false,
            "Kiosk answers with an exception" => () => throw new InvalidOperationException("nobody expected this"),
            _ => () => true,
        };

        var refresh = Refresh();
        await Look(refresh);
        Assert.Equal(200, Shown(old: true));
        Assert.Equal(came, Shown(old: false));

        // The next hour, not the next day: the few that came are no set of photos.
        _kiosk.OnFill = () => true;
        _kiosk.Brings = 200;
        await Look(refresh);
        Assert.Equal(200, Shown(old: true));
        Assert.Equal(200, Shown(old: false));

        await Look(refresh);
        Assert.Equal(0, Shown(old: true));
        Assert.Equal(200, Shown(old: false));
    }

    [Fact]
    public async Task However_often_it_breaks_off_there_are_never_more_than_two_sets()
    {
        Stored(photos: 200, age: TimeSpan.FromHours(30));
        var refresh = Refresh();

        for (var hour = 0; hour < 48; hour++)
        {
            // A different number each time, so that none of them passes for an album that shrank.
            _kiosk.Brings = 1 + (hour * 37 % 90);

            // The agent restarts now and then as well.
            await Look(hour % 5 == 4 ? refresh = Refresh() : refresh);

            Assert.Equal(200, Shown(old: true));
            Assert.InRange(Shown(old: false), 0, 90);
        }
    }

    [Fact]
    public async Task While_Kiosk_still_fetches_nothing_is_decided()
    {
        Stored(photos: 200, age: TimeSpan.FromHours(30));
        _kiosk.Brings = 20;

        var refresh = Refresh();
        await Look(refresh);
        _kiosk.Fetching = true;

        await Look(refresh);
        Assert.Equal(20, Shown(old: false));
        Assert.Equal(200, Shown(old: true));
        Assert.Equal(1, _kiosk.Fillings);
    }

    [Fact]
    public async Task An_album_that_became_small_is_believed_the_second_time()
    {
        // Somebody took all but five photos out of the album. What was taken out has to leave the wall.
        Stored(photos: 200, age: TimeSpan.FromHours(24));
        _kiosk.Brings = 5;

        var refresh = Refresh();
        await Look(refresh);
        await Look(refresh);
        Assert.Equal(2, _kiosk.Fillings);
        Assert.Equal(200, Shown(old: true));

        await Look(refresh);
        Assert.Equal(0, Shown(old: true));
        Assert.Equal(5, Shown(old: false));
        Assert.Equal(2, _kiosk.Fillings);
    }

    [Fact]
    public async Task Photos_that_a_power_cut_emptied_do_not_count()
    {
        Stored(photos: 10, age: TimeSpan.FromHours(24));
        _kiosk.Brings = 10;
        await Look(Refresh());

        foreach (var photo in Directory.EnumerateFiles(_store, "new-*").Order(StringComparer.Ordinal).Take(6))
        {
            File.WriteAllBytes(photo, []);
        }

        await Look(Refresh());
        Assert.Equal(10, Shown(old: true));
        Assert.Equal(2, _kiosk.Fillings);
    }

    [Theory]
    [InlineData("while the photos are being hidden, at the first")]
    [InlineData("while the photos are being hidden, halfway")]
    [InlineData("while the photos are being hidden, at the last")]
    [InlineData("while they are all hidden")]
    [InlineData("while they are being shown again")]
    [InlineData("while new ones come in")]
    [InlineData("while the few that came are thrown away")]
    [InlineData("while the old ones are thrown away")]
    public async Task A_power_cut_costs_no_photo_that_has_no_new_one_in_its_place(string when)
    {
        // The card as it stands at that moment. Names are changed one by one and in order, so a cut
        // leaves the first so many changed and the others not.
        Stored(photos: 200, age: TimeSpan.FromHours(24));
        var photos = Directory.GetFiles(_store).Where(path => Path.GetFileName(path)[0] != '_').ToList();

        switch (when)
        {
            case "while the photos are being hidden, at the first":
                Hide(photos, 1, halfway: true);
                break;
            case "while the photos are being hidden, halfway":
                Hide(photos, 100, halfway: true);
                break;
            case "while the photos are being hidden, at the last":
                Hide(photos, 200, halfway: true);
                break;
            case "while they are all hidden":
                Hide(photos, 200, halfway: false);
                break;
            case "while they are being shown again":
                Hide(photos, 200, halfway: false);
                Rename(photos.Take(80), KioskPhotoRefresh.HiddenPrefix, KioskPhotoRefresh.KeptPrefix);
                break;
            case "while new ones come in":
                Rename(photos, "", KioskPhotoRefresh.KeptPrefix);
                Kiosk.Bring(_store, 60);
                break;
            case "while the few that came are thrown away":
                Rename(photos, "", KioskPhotoRefresh.KeptPrefix);
                Kiosk.Bring(_store, 13);
                break;
            default:
                Rename(photos.Take(50), "", KioskPhotoRefresh.KeptPrefix);
                photos.Skip(50).ToList().ForEach(File.Delete);
                Kiosk.Bring(_store, 200);
                break;
        }

        // The start of the agent, which comes before the start of Kiosk: it has something to show.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        _clock.OnDelay = _ => stop.Cancel();
        var refresh = Refresh();
        await refresh.RunAsync(stop.Token).WaitAsync(Patience.Limit, Token);
        _clock.OnDelay = null;

        var shown = Shown(old: true) + Shown(old: false);
        Assert.True(shown >= 200, $"{shown} photos left");

        // As long as Immich cannot be reached that stays so.
        _kiosk.Answer = () => null;
        await Look(refresh);
        await Look(refresh);
        shown = Shown(old: true) + Shown(old: false);
        Assert.True(shown >= 200, $"{shown} photos left without a new one");

        // And when it can, the end is one whole new set and nothing beside it.
        _kiosk.Answer = () => new MemoryStream(Jpeg);
        _kiosk.Brings = 200;
        await Look(refresh);
        await Look(refresh);
        Assert.Equal(0, Shown(old: true));
        Assert.Equal(200, Shown(old: false));
        Assert.Equal(201, Files().Count);
    }

    [Fact]
    public async Task A_card_without_room_for_two_sets_keeps_the_one_it_has()
    {
        Stored(photos: 200, age: TimeSpan.FromHours(24));
        _kiosk.Brings = 200;

        Assert.False(await Refresh(room: KioskPhotoRefresh.RoomNeeded - 1).RefreshOnceAsync(Token));

        Assert.Equal(200, Shown(old: false));
        Assert.Equal(0, _kiosk.Fillings);
        Assert.Contains(_log.Lines, line => line.Contains("the card has 999 MB left", StringComparison.Ordinal));

        Assert.True(await Refresh(room: KioskPhotoRefresh.RoomNeeded).RefreshOnceAsync(Token));
    }

    [Fact]
    public void The_room_is_that_of_the_card_the_photos_are_on() =>
        Assert.True(new KioskPhotoRefresh(_store, () => 3000, _kiosk, _clock, _log).Room() > 0);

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
        _kiosk.Brings = 2;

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
            _log)
        {
            Room = () => long.MaxValue,
        };

        await refresh.RunAsync(stop.Token).WaitAsync(Patience.Limit, Token);

        Assert.All(_clock.Delays, delay => Assert.Equal(TimeSpan.FromHours(1), delay));
        Assert.Equal(1, _kiosk.Fillings);
        Assert.Equal(0, Shown(old: true));
        Assert.Equal(2, Shown(old: false));
    }

    private KioskPhotoRefresh Refresh(TimeSpan? patience = null, long room = long.MaxValue) =>
        new(_store, () => 3000, _kiosk, _clock, _log)
        {
            AnswerDeadline = patience ?? Patience.Limit,
            Room = () => room,
        };

    /// <summary>One look, an hour after the one before it, which may fail as it may on a frame.</summary>
    private async Task Look(KioskPhotoRefresh refresh)
    {
        _clock.UtcNow += KioskPhotoRefresh.Interval;

        try
        {
            await refresh.RefreshOnceAsync(Token);
        }
        catch (InvalidOperationException)
        {
            // Kiosk answered with one, and the loop around this goes on after it.
        }
    }

    /// <summary>Hides the first photos the way the refresh does, and leaves its mark when it is not done.</summary>
    private void Hide(List<string> photos, int count, bool halfway)
    {
        Rename(photos.Take(count), "", KioskPhotoRefresh.HiddenPrefix);

        if (halfway)
        {
            File.WriteAllText(Path.Combine(_store, KioskPhotoRefresh.HidingFileName), "");
        }
    }

    private void Rename(IEnumerable<string> photos, string from, string to)
    {
        foreach (var name in photos.Select(path => Path.GetFileName(path)).ToList())
        {
            File.Move(Path.Combine(_store, from + name), Path.Combine(_store, to + name));
        }
    }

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

    /// <summary>How many photos Kiosk would choose from.</summary>
    private int Shown(bool old) => Files().Count(name =>
        name[0] is not ('.' or '_') && name.StartsWith(KioskPhotoRefresh.KeptPrefix, StringComparison.Ordinal) == old);

    private List<string> Files() =>
        [.. Directory.EnumerateFiles(_store).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];

    /// <summary>What Kiosk v0.42.0 does with its store, and with the three questions it is asked.</summary>
    private sealed class Kiosk(string store, ManualClock clock) : IKioskRequests
    {
        private static int s_number;

        /// <summary>What it answers when it is asked for a photo out of Immich.</summary>
        public Func<Stream?> Answer { get; set; } = () => new MemoryStream(Jpeg);

        /// <summary>Whether it gets as far as filling its store, when it is asked for a stored photo.</summary>
        public Func<bool> OnFill { get; set; } = () => true;

        /// <summary>How many photos a filling brings.</summary>
        public int Brings { get; set; }

        /// <summary>Whether it is still at it.</summary>
        public bool Fetching { get; set; }

        /// <summary>How often it has started to fill its store.</summary>
        public int Fillings { get; private set; }

        public List<string> Asked { get; } = [];

        public static void Bring(string store, int photos)
        {
            for (var photo = 0; photo < photos; photo++)
            {
                File.WriteAllText(Path.Combine(store, $"new-{Interlocked.Increment(ref s_number):d60}"), "a photo");
            }
        }

        public Task<Stream?> OpenAsync(Uri url, CancellationToken cancellationToken)
        {
            Asked.Add(Route(url, "/image"));
            return Task.FromResult(Answer());
        }

        public Task<Stream?> PostAsync(Uri url, CancellationToken cancellationToken)
        {
            if (url.AbsolutePath == "/asset/downloading")
            {
                Asked.Add(Route(url, "/asset/downloading"));
                return Task.FromResult<Stream?>(new MemoryStream(Fetching ? [] : "<div></div>"u8.ToArray()));
            }

            Asked.Add(Route(url, "/asset/offline"));

            if (!OnFill())
            {
                return Task.FromResult<Stream?>(null);
            }

            // Any photo it can see is one it shows instead.
            if (!Directory.EnumerateFiles(store).Any(path => Path.GetFileName(path)[0] is not ('.' or '_')))
            {
                Fillings++;
                var started = Path.Combine(store, KioskPhotoRefresh.StartedFileName);
                File.WriteAllText(started, "0001-01-01T00:00:00Z");
                File.SetLastWriteTimeUtc(started, clock.UtcNow.UtcDateTime);
                Bring(store, Brings);
            }

            return Task.FromResult<Stream?>(new MemoryStream("<div></div>"u8.ToArray()));
        }

        private static string Route(Uri url, string expected)
        {
            Assert.Equal(new Uri("http://127.0.0.1:3000" + expected), url);
            return expected;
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
