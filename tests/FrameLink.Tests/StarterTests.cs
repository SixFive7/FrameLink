extern alias starter;

using System.Text.Json;
using FrameLink.Protocol;
using starter::FrameLink.Agent.Discovery;
using starter::FrameLink.Starter;

namespace FrameLink.Tests;

/// <summary>
/// The program on the card (§3.9): it gets a frame its agent, hands over, and stays out of the way.
/// </summary>
/// <remarks>
/// Everything below runs the real starter over a real folder and a real connection. What stands in is
/// the Fleet Manager, which has to be able to go wrong, and systemd, which this PC does not have.
/// </remarks>
public sealed class StarterTests
{
    private static readonly byte[] Good = FakeFleetManager.Program(filler: 1);
    private static readonly byte[] Repaired = FakeFleetManager.Program(filler: 2, length: 150_000);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // ── The ordinary first start ────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_new_frame_fetches_the_served_agent_and_hands_over()
    {
        using var frame = new StarterFrame();
        await using var server = new FakeFleetManager(Good);

        Assert.True(await frame.NewStarter(server.Address).RoundAsync(Token));

        Assert.Equal(Good, frame.AgentBytes);
        Assert.True(frame.AgentRuns);
        Assert.Equal(["/agent/release/linux-arm64", "/agent/binary/linux-arm64"], server.Requests);
        Assert.Equal(["--control-url", server.Address.AbsoluteUri], frame.InstalledWith);

        // In this order and no other: a file that gets the agent's name before all its bytes are on
        // the card is what a power cut turns into a frame that does not start.
        Assert.Equal(
            [
                "download started", "download on the card", "hand-over begun", "agent in place",
                "unit written", "agent started", "address written down", "hand-over finished",
            ],
            frame.Power.Finished);

        // One sentence on the screen, said before the wait it explains.
        Assert.Equal([StarterWords.Fetching(server.Address)], frame.Shown);
    }

    [Fact]
    public async Task Both_addresses_reach_the_agent_and_the_local_one_is_asked_when_the_first_is_silent()
    {
        using var frame = new StarterFrame();
        await using var local = new FakeFleetManager(Good);
        var silent = FakeFleetManager.Nobody();

        Assert.True(await frame.NewStarter(silent, local.Address).RoundAsync(Token));

        Assert.Equal(Good, frame.AgentBytes);
        Assert.Equal(
            ["--control-url", silent.AbsoluteUri, "--lan-url", local.Address.AbsoluteUri], frame.InstalledWith);
    }

    // ── A frame that has its agent ──────────────────────────────────────────────────────────

    [Fact]
    public async Task A_frame_that_has_its_agent_needs_no_server()
    {
        using var frame = new StarterFrame();
        await using var server = new FakeFleetManager(Repaired);
        frame.HasAgent(Good, server.Address);

        Assert.True(await frame.NewStarter(server.Address).RoundAsync(Token));

        // Not even asked, although it is there and serves something else. The version is the running
        // agent's business; a starter with an opinion about it would be a second updater.
        Assert.Empty(server.Requests);
        Assert.Equal(Good, frame.AgentBytes);
        Assert.Equal(["systemctl show fl-agent.service -p LoadState -p UnitFileState -p ActiveState -p Result"], frame.Commands);
        Assert.Empty(frame.Shown);
        Assert.Empty(frame.Journal);
    }

    [Theory]
    [InlineData("loaded", "enabled", "activating", "exit-code")] // between two starts, also after its own update
    [InlineData("loaded", "enabled", "deactivating", "success")]
    [InlineData("loaded", "enabled", "inactive", "success")] // a person stopped it
    [InlineData("loaded", "disabled", "inactive", "success")] // a person disabled it
    [InlineData("loaded", "disabled", "failed", "exit-code")] // a person disabled it, and then it failed
    [InlineData("masked", "masked", "inactive", "success")]
    [InlineData("masked", "masked", "failed", "exit-code")]
    [InlineData("loaded", "enabled", "failed", "timeout")] // a person stopped it and it was slow to go
    [InlineData("", "", "", "")] // systemd did not answer
    public async Task An_agent_systemd_has_not_given_up_on_is_left_alone(
        string load, string file, string active, string result)
    {
        using var frame = new StarterFrame();
        await using var server = new FakeFleetManager(Repaired);
        frame.HasAgent(Good, server.Address);
        (frame.LoadState, frame.UnitFileState, frame.ActiveState, frame.Result) = (load, file, active, result);

        Assert.True(await frame.NewStarter(server.Address).RoundAsync(Token));

        Assert.Single(frame.Commands);
        Assert.Empty(server.Requests);
        Assert.Equal(Good, frame.AgentBytes);
    }

    [Fact]
    public async Task A_missing_unit_is_written_again_without_a_download()
    {
        using var frame = new StarterFrame();
        frame.HasAgent(Good, new Uri("https://framelink.example/"));
        frame.LoadState = "not-found";

        Assert.True(await frame.NewStarter().RoundAsync(Token));

        Assert.True(frame.AgentRuns);
        Assert.Equal(["--control-url", "https://framelink.example/"], frame.InstalledWith);
    }

    // ── An agent that does not start ────────────────────────────────────────────────────────

    [Fact]
    public async Task A_broken_agent_is_not_started_again_while_the_server_still_serves_it()
    {
        using var frame = new StarterFrame();
        await using var server = new FakeFleetManager(Good);
        frame.HasAgent(Good, server.Address);
        frame.AgentGaveUp();

        Assert.False(await frame.NewStarter().RoundAsync(Token));

        // The agent's unit has a brake so that a crashing agent does not go round for ever. Starting
        // it again from here would take that brake off.
        Assert.Equal("failed", frame.ActiveState);
        Assert.DoesNotContain(frame.Commands, command => command.Contains("reset-failed", StringComparison.Ordinal));
        Assert.Equal(["/agent/release/linux-arm64"], server.Requests);
        Assert.Equal([StarterWords.DoesNotStart], frame.Shown);
    }

    [Fact]
    public async Task A_broken_agent_is_replaced_as_soon_as_the_server_serves_another_one()
    {
        using var frame = new StarterFrame();
        await using var server = new FakeFleetManager(Good);
        frame.HasAgent(Good, server.Address);
        frame.AgentGaveUp();
        var starter = frame.NewStarter();

        Assert.False(await starter.RoundAsync(Token));
        server.Serve(Repaired, "0.4.1+def5678");
        Assert.True(await starter.RoundAsync(Token));

        Assert.Equal(Repaired, frame.AgentBytes);
        Assert.True(frame.AgentRuns);
    }

    [Fact]
    public async Task A_first_agent_that_cannot_be_started_is_replaced_the_same_way()
    {
        using var frame = new StarterFrame { Starts = agent => !agent.AsSpan().SequenceEqual(Good) };
        await using var server = new FakeFleetManager(Good);
        var starter = frame.NewStarter(server.Address);

        Assert.False(await starter.RoundAsync(Token));
        Assert.NotNull(frame.Card.UnfinishedHandOver);
        Assert.Equal(StarterWords.DoesNotStart, frame.Shown[^1]);

        server.Serve(Repaired, "0.4.1+def5678");
        Assert.True(await starter.RoundAsync(Token));
        Assert.Equal(Repaired, frame.AgentBytes);
    }

    [Fact]
    public async Task A_repair_that_fails_too_is_not_the_last_one()
    {
        // The repaired build turns out to be no better: it cannot even install itself. systemd was
        // told to forget the first one by then, so all it says is that the agent does not run, which is
        // also what it says about an agent that a person stopped.
        using var frame = new StarterFrame { Starts = agent => !agent.AsSpan().SequenceEqual(Repaired) };
        await using var server = new FakeFleetManager(Repaired);
        frame.HasAgent(Good, server.Address);
        frame.AgentGaveUp();
        var starter = frame.NewStarter();

        Assert.False(await starter.RoundAsync(Token));
        Assert.Equal(Repaired, frame.AgentBytes);
        Assert.Equal("inactive", frame.ActiveState);

        // Neither this process nor one that systemd started in its place forgets what it was doing.
        Assert.False(await starter.RoundAsync(Token));
        Assert.False(await frame.NewStarter().RoundAsync(Token));
        Assert.Equal(StarterWords.DoesNotStart, frame.Shown[^1]);

        var third = FakeFleetManager.Program(filler: 3);
        server.Serve(third, "0.4.2+fed9876");
        Assert.True(await starter.RoundAsync(Token));
        Assert.Equal(third, frame.AgentBytes);
        Assert.True(frame.AgentRuns);
        Assert.Null(frame.Card.UnfinishedHandOver);
    }

    [Fact]
    public async Task A_build_systemd_gave_up_on_is_tried_once()
    {
        // This one installs itself and then stops at every start. Trying it again each time the starter
        // looks would be ten starts every few minutes, for as long as the frame has power.
        using var frame = new StarterFrame { KeepsStopping = agent => agent.AsSpan().SequenceEqual(Repaired) };
        await using var server = new FakeFleetManager(Repaired);
        frame.HasAgent(Good, server.Address);
        frame.AgentGaveUp();
        var starter = frame.NewStarter();

        for (var round = 0; round < 5; round++)
        {
            Assert.False(await starter.RoundAsync(Token));
            Assert.False(await frame.NewStarter().RoundAsync(Token));
        }

        Assert.Equal("failed", frame.ActiveState);
        Assert.Single(frame.Commands, command => command.StartsWith("fl-agent install", StringComparison.Ordinal));
        Assert.Single(frame.Commands, command => command.Contains("reset-failed", StringComparison.Ordinal));

        server.Serve(FakeFleetManager.Program(filler: 3), "0.4.2+fed9876");
        Assert.True(await starter.RoundAsync(Token));
        Assert.True(frame.AgentRuns);
    }

    [Fact]
    public async Task Two_servers_with_two_broken_builds_do_not_take_turns_on_a_frame()
    {
        using var frame = new StarterFrame();
        await using var first = new FakeFleetManager(Good);
        await using var second = new FakeFleetManager(Repaired);
        frame.HasAgent(Good, first.Address, second.Address);
        frame.AgentGaveUp();

        Assert.False(await frame.NewStarter().RoundAsync(Token));

        // The first server that answers is the one that says which build this frame runs. Its build is
        // the one that does not start, and the wait is for that server to serve another.
        Assert.Equal(Good, frame.AgentBytes);
        Assert.Empty(second.Requests);
    }

    [Fact]
    public async Task A_rescue_goes_to_the_server_the_frame_belongs_to()
    {
        using var frame = new StarterFrame();
        await using var home = new FakeFleetManager(Repaired);
        await using var stranger = new FakeFleetManager(FakeFleetManager.Program(filler: 9));
        frame.HasAgent(Good, home.Address);
        frame.AgentGaveUp();

        // Somebody else on this network answers too. §4.3: a frame that was told where it belongs
        // never asks around again.
        Assert.True(await frame.NewStarter(stranger.Address).RoundAsync(Token));

        Assert.Equal(Repaired, frame.AgentBytes);
        Assert.Empty(stranger.Requests);
    }

    // ── A download that goes wrong ──────────────────────────────────────────────────────────

    public static TheoryData<string> BrokenDownloads =>
        ["cut off", "cut off inside the header", "stands still", "too long", "too short", "wrong digest", "wrong processor", "not a program"];

    [Theory]
    [MemberData(nameof(BrokenDownloads))]
    public async Task A_broken_download_never_gets_the_agents_name(string kind)
    {
        using var frame = new StarterFrame();
        await using var server = new FakeFleetManager(Good);
        Break(server, kind, frame);

        Assert.False(await frame.NewStarter(server.Address).RoundAsync(Token));

        Assert.Null(frame.AgentBytes);
        Assert.False(File.Exists(frame.Card.DownloadPath));
        Assert.Empty(frame.Commands);
        Assert.Equal(
            kind is "wrong processor" or "not a program"
                ? StarterWords.NothingToFetch(server.Address)
                : StarterWords.ArrivedDamaged(server.Address),
            frame.Shown[^1]);

        // And the next try starts clean.
        (server.BreakAfter, server.StandStill) = (null, false);
        frame.StandstillLimit = Patience.Limit;
        server.Serve(Good);
        Assert.True(await frame.NewStarter(server.Address).RoundAsync(Token));
        Assert.Equal(Good, frame.AgentBytes);
    }

    [Theory]
    [MemberData(nameof(BrokenDownloads))]
    public async Task A_broken_download_leaves_the_agent_that_is_there_as_it_is(string kind)
    {
        using var frame = new StarterFrame();
        await using var server = new FakeFleetManager(Good);
        Break(server, kind, frame);
        frame.HasAgent(Repaired, server.Address);
        frame.AgentGaveUp();

        Assert.False(await frame.NewStarter().RoundAsync(Token));

        // Nor is it started again. Only a build that is whole takes the brake off.
        Assert.Equal(Repaired, frame.AgentBytes);
        Assert.Equal("failed", frame.ActiveState);
    }

    [Fact]
    public async Task A_download_that_fails_at_the_first_address_is_fetched_from_the_other()
    {
        // A public address behind something that cuts off large files, and the same Fleet Manager in
        // the same house.
        using var frame = new StarterFrame();
        await using var outside = new FakeFleetManager(Good) { BreakAfter = 120_000 };
        await using var inside = new FakeFleetManager(Good);

        Assert.True(await frame.NewStarter(outside.Address, inside.Address).RoundAsync(Token));

        Assert.Equal(Good, frame.AgentBytes);
        Assert.Equal(
            ["--control-url", outside.Address.AbsoluteUri, "--lan-url", inside.Address.AbsoluteUri],
            frame.InstalledWith);
    }

    [Fact]
    public async Task What_an_earlier_life_left_of_a_download_is_taken_away()
    {
        using var frame = new StarterFrame();
        frame.HasAgent(Good, FakeFleetManager.Nobody());
        await File.WriteAllBytesAsync(frame.Card.DownloadPath, Repaired, Token);

        Assert.True(await frame.NewStarter().RoundAsync(Token));

        Assert.False(File.Exists(frame.Card.DownloadPath));
        Assert.Equal(Good, frame.AgentBytes);
    }

    [Fact]
    public async Task A_slow_download_is_not_cut_off_while_it_keeps_coming()
    {
        // The limit on an answer must not become a limit on the whole file. A house with a slow line
        // would otherwise fetch the first half of its software for ever.
        var clock = new SteppedClock();
        using var frame = new StarterFrame
        {
            AnswerWithin = TimeSpan.FromSeconds(30),
            StandstillLimit = TimeSpan.FromMinutes(1),
            Clock = clock,
        };

        // Once the frame is reading the file, more time passes than an answer may take, and then the
        // second half comes. Only this moves the clock, so a busy PC is not a slow line.
        await using var server = new FakeFleetManager(Good)
        {
            Halfway = async () =>
            {
                await clock.WaitForTimerAsync(frame.StandstillLimit);
                clock.Advance(frame.AnswerWithin + TimeSpan.FromSeconds(10));
            },
        };

        Assert.True(await frame.NewStarter(server.Address).RoundAsync(Token));

        Assert.Equal(Good, frame.AgentBytes);
    }

    private static void Break(FakeFleetManager server, string kind, StarterFrame frame)
    {
        switch (kind)
        {
            case "cut off":
                server.BreakAfter = 120_000;
                break;
            case "cut off inside the header":
                server.BreakAfter = 7;
                break;
            case "stands still":
                (server.BreakAfter, server.StandStill) = (120_000, true);
                frame.StandstillLimit = TimeSpan.FromSeconds(2);
                break;
            case "too long":
                server.Body = [.. Good, 0];
                break;
            case "too short":
                server.Body = Good[..^1];
                break;
            case "wrong digest":
                server.Body = FakeFleetManager.Program(filler: 3);
                break;

            // The two a digest cannot catch: the server describes exactly the file it has, and it has
            // the wrong one.
            case "wrong processor":
                server.Serve(FakeFleetManager.Program(filler: 1, processor: 62));
                break;
            case "not a program":
                server.Serve(new byte[5000]);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    // ── A server with nothing to give ───────────────────────────────────────────────────────

    [Theory]
    [InlineData("other computer")]
    [InlineData("no size")]
    [InlineData("absurd size")]
    [InlineData("no digest")]
    [InlineData("nothing served")]
    public async Task An_answer_that_cannot_be_right_is_not_downloaded(string kind)
    {
        using var frame = new StarterFrame();
        await using var server = new FakeFleetManager(Good);
        server.Release = kind switch
        {
            "other computer" => server.Release! with { RuntimeIdentifier = "linux-x64" },
            "no size" => server.Release! with { SizeBytes = 0 },
            "absurd size" => server.Release! with { SizeBytes = AgentFetch.LargestAgent + 1 },
            "no digest" => server.Release! with { Sha256 = "abc" },
            _ => null,
        };

        Assert.False(await frame.NewStarter(server.Address).RoundAsync(Token));

        Assert.Equal(["/agent/release/linux-arm64"], server.Requests);
        Assert.Equal([StarterWords.NothingToFetch(server.Address)], frame.Shown);
        Assert.Null(frame.AgentBytes);
    }

    [Theory]
    [InlineData(500, null)]
    [InlineData(200, "<html>Please log in to this network</html>")]
    [InlineData(200, "{}")]
    public async Task Something_that_answers_and_is_no_Fleet_Manager_counts_as_no_answer(int status, string? answer)
    {
        using var frame = new StarterFrame();
        await using var server = new FakeFleetManager(Good) { OtherAnswer = answer, AlwaysStatus = status };

        Assert.False(await frame.NewStarter(server.Address).RoundAsync(Token));

        Assert.Equal([StarterWords.NoAnswer(server.Address)], frame.Shown);
    }

    [Theory]
    [InlineData("text/html; charset=windows-1252")]
    [InlineData("text/html; charset=iso-8859-15")]
    [InlineData("text/html; charset=utf8")]
    [InlineData("text/html; charset=nonsense")]
    [InlineData("text/html; charset=utf-8")]
    [InlineData("nonsense")]
    public async Task A_strange_page_is_no_answer_whatever_it_is_written_in(string contentType)
    {
        // A house where the address of the Fleet Manager now belongs to a printer.
        using var frame = new StarterFrame();
        await using var printer = new FakeFleetManager(Good)
        {
            OtherAnswer = "<html>Ready to print</html>",
            ContentType = contentType,
        };

        Assert.False(await frame.NewStarter(printer.Address).RoundAsync(Token));

        Assert.Equal([StarterWords.NoAnswer(printer.Address)], frame.Shown);
    }

    [Fact]
    public async Task A_page_without_an_end_is_not_read_to_the_end()
    {
        using var frame = new StarterFrame();
        await using var server = new FakeFleetManager(Good);

        // It would be a good answer if anybody read all of it.
        server.OtherAnswer = new string(' ', (int)AgentFetch.LargestAnswer)
            + JsonSerializer.Serialize(server.Release, ProtocolJson.Default.AgentRelease);

        Assert.False(await frame.NewStarter(server.Address).RoundAsync(Token));

        Assert.Equal([StarterWords.NoAnswer(server.Address)], frame.Shown);
    }

    [Theory]
    [InlineData("ftp://127.0.0.1/fl-agent")]
    [InlineData("file:///etc/passwd")]
    [InlineData("mailto:somebody@example.org")]
    [InlineData("http://")]
    public async Task A_download_address_that_leads_nowhere_is_nothing_to_fetch(string address)
    {
        using var frame = new StarterFrame();
        await using var server = new FakeFleetManager(Good);
        server.Release = server.Release! with { Url = address };

        Assert.False(await frame.NewStarter(server.Address).RoundAsync(Token));

        Assert.Equal(StarterWords.NothingToFetch(server.Address), frame.Shown[^1]);
        Assert.Null(frame.AgentBytes);
    }

    [Fact]
    public async Task What_nobody_thought_of_is_one_sentence_and_not_the_end()
    {
        using var frame = new StarterFrame();
        using var enough = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var waits = new List<double>();
        var starter = new AgentStarter(
            frame.Card,
            [new BrokenSource()],
            new AgentFetch(new HttpClient(), frame.Card, StarterFrame.Runtime),
            new AgentService(frame, frame.Card.AgentPath),
            frame,
            frame)
        {
            Wait = (pause, _) =>
            {
                waits.Add(pause.TotalSeconds);
                return waits.Count == 3 ? enough.CancelAsync() : Task.CompletedTask;
            },
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => starter.RunAsync(enough.Token));

        Assert.Equal([10, 20, 40], waits);
        Assert.Equal([StarterWords.Unexpected], frame.BroughtToTheFront);
        Assert.Contains("NotSupportedException", frame.Journal[0], StringComparison.Ordinal);
    }

    private sealed class BrokenSource : IEndpointSource
    {
        public string Name => "broken";

        public Task<IReadOnlyList<Uri>> DiscoverAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new NotSupportedException("Nobody thought of this.");
        }
    }

    [Fact]
    public async Task Without_a_server_the_frame_says_so_once_and_keeps_trying()
    {
        using var frame = new StarterFrame();
        var silent = FakeFleetManager.Nobody();
        var starter = frame.NewStarter(silent);

        Assert.False(await starter.RoundAsync(Token));
        Assert.False(await starter.RoundAsync(Token));

        // Painted at every try, because the first-boot dialog of the stock system can wipe it, and
        // brought to the front once, so a person who switched to another terminal to log in is not
        // pulled away.
        Assert.Equal([StarterWords.NoAnswer(silent), StarterWords.NoAnswer(silent)], frame.Shown);
        Assert.Equal([StarterWords.NoAnswer(silent)], frame.BroughtToTheFront);
        Assert.Equal(2, frame.Journal.Count);
    }

    [Fact]
    public async Task Without_an_address_the_frame_says_that_instead()
    {
        using var frame = new StarterFrame();

        Assert.False(await frame.NewStarter().RoundAsync(Token));

        Assert.Equal([StarterWords.NoAddress], frame.Shown);
    }

    // ── The plug is pulled ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_power_cut_at_any_moment_leaves_a_frame_that_goes_on_by_itself()
    {
        await using var server = new FakeFleetManager(Good);
        var moments = 0;

        while (true)
        {
            using var frame = new StarterFrame { Power = new Power(cutAt: moments) };

            var cut = await Record.ExceptionAsync(() => frame.NewStarter(server.Address).RoundAsync(Token));
            if (cut is null)
            {
                break;
            }

            Assert.IsType<PowerCutException>(cut);
            moments++;

            // Whatever has the agent's name is the whole agent. There is no third possibility.
            Assert.True(frame.AgentBytes is null || frame.AgentBytes.AsSpan().SequenceEqual(Good));

            frame.Reboot();

            // Once the file is in place the server is no longer needed, whatever step came next.
            var agentWasThere = frame.AgentBytes is not null;
            var address = agentWasThere ? FakeFleetManager.Nobody() : server.Address;

            Assert.True(await frame.NewStarter(address).RoundAsync(Token));
            Assert.Equal(Good, frame.AgentBytes);
            Assert.True(frame.AgentRuns);
            Assert.Null(frame.Card.UnfinishedHandOver);
        }

        // Two moments around each of the eight steps and at least one inside the download. Fewer would
        // mean a step this test does not see.
        Assert.True(moments >= 17, $"Only {moments} moments were tried.");
    }

    [Fact]
    public async Task A_power_cut_while_a_broken_agent_is_replaced_leaves_one_of_the_two()
    {
        await using var server = new FakeFleetManager(Good);
        var moments = 0;

        while (true)
        {
            using var frame = new StarterFrame();
            frame.HasAgent(Repaired, server.Address);
            frame.AgentGaveUp();
            frame.Power = new Power(cutAt: moments);

            if (await Record.ExceptionAsync(() => frame.NewStarter().RoundAsync(Token)) is not { } cut)
            {
                break;
            }

            Assert.IsType<PowerCutException>(cut);
            moments++;

            var left = frame.AgentBytes;
            Assert.True(left is not null && (left.AsSpan().SequenceEqual(Good) || left.AsSpan().SequenceEqual(Repaired)));

            // A boot starts whichever it is. The broken one runs into its brake again, and the next
            // round finishes what the cut interrupted.
            frame.Reboot();
            if (left.AsSpan().SequenceEqual(Repaired))
            {
                frame.AgentGaveUp();
            }

            Assert.True(await frame.NewStarter().RoundAsync(Token));
            Assert.Equal(Good, frame.AgentBytes);
            Assert.True(frame.AgentRuns);
        }

        Assert.True(moments >= 19, $"Only {moments} moments were tried.");
    }

    [Fact]
    public async Task A_starter_that_ends_while_a_broken_agent_is_replaced_finishes_it_the_next_time()
    {
        // No reboot, and that is the difference with the test above: systemd brings the starter back
        // after half a minute, and starts no agent that is standing still.
        await using var server = new FakeFleetManager(Good);
        var moments = 0;

        while (true)
        {
            using var frame = new StarterFrame();
            frame.HasAgent(Repaired, server.Address);
            frame.AgentGaveUp();
            frame.Power = new Power(cutAt: moments);

            if (await Record.ExceptionAsync(() => frame.NewStarter().RoundAsync(Token)) is not { } end)
            {
                break;
            }

            Assert.IsType<PowerCutException>(end);
            moments++;
            frame.Power = new Power();

            Assert.True(await frame.NewStarter().RoundAsync(Token));
            Assert.Equal(Good, frame.AgentBytes);
            Assert.True(frame.AgentRuns);
            Assert.Null(frame.Card.UnfinishedHandOver);
        }

        Assert.True(moments >= 19, $"Only {moments} moments were tried.");
    }

    // ── A card that will not take it ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("start")]
    [InlineData("finish")]
    [InlineData("begin")]
    [InlineData("place")]
    public async Task A_card_that_refuses_the_file_is_named_as_the_trouble(string refuses)
    {
        using var frame = new StarterFrame();
        await using var server = new FakeFleetManager(Good);

        Assert.False(await frame
            .NewStarter(new RefusingCard(frame.Card, refuses), server.Address)
            .RoundAsync(Token));

        Assert.Equal(StarterWords.CannotSave, frame.Shown[^1]);
        Assert.Null(frame.AgentBytes);
    }

    [Fact]
    public async Task A_card_that_refuses_the_new_agent_does_not_get_the_broken_one_started_again()
    {
        // By the time the card refuses, systemd has forgotten that it gave up on the old one.
        using var frame = new StarterFrame();
        await using var server = new FakeFleetManager(Repaired);
        frame.HasAgent(Good, server.Address);
        frame.AgentGaveUp();

        for (var round = 0; round < 3; round++)
        {
            Assert.False(await frame.NewStarter(new RefusingCard(frame.Card, "place")).RoundAsync(Token));
            Assert.Equal(StarterWords.CannotSave, frame.Shown[^1]);
            Assert.False(frame.AgentRuns);
        }

        Assert.True(await frame.NewStarter().RoundAsync(Token));
        Assert.Equal(Repaired, frame.AgentBytes);
    }

    [Theory]
    [InlineData("remember")]
    [InlineData("end")]
    public async Task A_card_that_takes_no_notes_neither_stops_the_agent_nor_installs_it_again(string refuses)
    {
        using var frame = new StarterFrame();
        await using var server = new FakeFleetManager(Good);
        var starter = frame.NewStarter(new RefusingCard(frame.Card, refuses), server.Address);

        Assert.True(await starter.RoundAsync(Token));
        Assert.True(frame.AgentRuns);

        // Neither while it runs, nor when a person has stopped it.
        frame.Commands.Clear();
        Assert.True(await starter.RoundAsync(Token));
        frame.AgentIsStopped();
        Assert.True(await starter.RoundAsync(Token));

        Assert.Equal("inactive", frame.ActiveState);
        Assert.All(frame.Commands, command => Assert.StartsWith("systemctl show", command, StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_agent_that_was_started_is_not_installed_again_to_write_that_down()
    {
        // The starter ended between the start and the note about it, and the agent has the frame since.
        using var frame = new StarterFrame();
        await using var server = new FakeFleetManager(Good);
        frame.HasAgent(Good);
        File.Delete(frame.Card.ServerPath);
        frame.Card.BeginHandOver();

        Assert.True(await frame.NewStarter(server.Address).RoundAsync(Token));

        Assert.Single(frame.Commands);
        Assert.Null(frame.Card.UnfinishedHandOver);
        Assert.Contains(server.Address.AbsoluteUri, await File.ReadAllTextAsync(frame.Card.ServerPath, Token), StringComparison.Ordinal);

        // So a person who stops it now is not overruled.
        frame.AgentIsStopped();
        Assert.True(await frame.NewStarter(server.Address).RoundAsync(Token));
        Assert.Equal("inactive", frame.ActiveState);
    }

    [Fact]
    public async Task A_systemd_that_does_not_forget_the_failure_does_not_get_the_new_agent_yet()
    {
        // It would refuse to start the new one, and that would look like a new one that failed.
        using var frame = new StarterFrame();
        await using var server = new FakeFleetManager(Repaired);
        frame.HasAgent(Good, server.Address);
        frame.AgentGaveUp();
        frame.ForgetsFailures = false;
        var starter = frame.NewStarter();

        Assert.False(await starter.RoundAsync(Token));
        Assert.Equal(Good, frame.AgentBytes);

        frame.ForgetsFailures = true;
        Assert.True(await starter.RoundAsync(Token));
        Assert.Equal(Repaired, frame.AgentBytes);
    }

    private sealed class RefusingCard(FrameDisk card, string refuses) : IFrameDisk
    {
        public bool AgentIsThere => card.AgentIsThere;

        public string? UnfinishedHandOver => card.UnfinishedHandOver;

        public string? AgentDigest() => card.AgentDigest();

        public FileStream StartDownload()
        {
            Refuse("start");
            return card.StartDownload();
        }

        public void FinishDownload(FileStream download)
        {
            Refuse("finish");
            card.FinishDownload(download);
        }

        public void DiscardDownload() => card.DiscardDownload();

        public void BeginHandOver()
        {
            Refuse("begin");
            card.BeginHandOver();
        }

        public void PlaceAgent()
        {
            Refuse("place");
            card.PlaceAgent();
        }

        public void RememberServer(IReadOnlyList<Uri> servers)
        {
            Refuse("remember");
            card.RememberServer(servers);
        }

        public void FinishHandOver()
        {
            Refuse("end");
            card.FinishHandOver();
        }

        private void Refuse(string step)
        {
            if (step == refuses)
            {
                throw new IOException("No space left on device");
            }
        }
    }

    // ── How often it tries ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task It_tries_soon_at_first_then_less_often_and_never_stops()
    {
        using var frame = new StarterFrame();
        await using var server = new FakeFleetManager(Good) { Release = null };
        using var enough = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var waits = new List<double>();

        var starter = frame.NewStarter(null, Wait, server.Address);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => starter.RunAsync(enough.Token));

        // The eighth try succeeds, and from then on it only looks, once a minute.
        Assert.Equal([10, 20, 40, 80, 160, 300, 300, 60, 60], waits);

        Task Wait(TimeSpan pause, CancellationToken cancellationToken)
        {
            waits.Add(pause.TotalSeconds);

            if (waits.Count == 7)
            {
                server.Serve(Good);
            }

            if (waits.Count == 9)
            {
                enough.Cancel();
            }

            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }
}
