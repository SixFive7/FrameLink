using System.Security.Cryptography;
using System.Text;
using FrameLink.Agent.Hosting;
using FrameLink.Agent.Local;
using FrameLink.Agent.Reconcile;
using FrameLink.Agent.Resources;
using FrameLink.Agent.Stage;
using FrameLink.Agent.State;
using FrameLink.Agent.Update;
using FrameLink.Protocol;

namespace FrameLink.Tests;

/// <summary>
/// <b>The version gate</b> (decision 95): nothing on a frame runs until the version it runs and the
/// version its Fleet Manager serves are exactly the same.
/// </summary>
/// <remarks>
/// <para>
/// Every test here drives a frame through boots rather than a resource through a method. The frame
/// is <see cref="GatedFrame"/>: the shipping loop, update service, binary swap, journal and memory
/// over one directory, with a new process built on every reboot from the binary that is on the
/// card. So "it updates itself first" is asserted as a file that was replaced, a machine that went
/// down once and a different version that came back, in that order.
/// </para>
/// <para>
/// The two halves pull against each other, which is why both are here. A frame that has never been
/// cleared touches nothing, for however long that takes; and a frame that has been cleared once
/// keeps itself working through an outage in somebody else's house (§1.2.2).
/// </para>
/// </remarks>
public sealed class AgentVersionGateTests
{
    private const string Old = "1.0.0+aaaaaaa";
    private const string New = "1.1.0+bbbbbbb";

    [Fact]
    public async Task A_frame_that_was_never_cleared_touches_nothing_however_long_the_silence_lasts()
    {
        using var frame = new GatedFrame(Old);
        frame.Server.Served = null;

        await frame.LiveForAsync(TimeSpan.FromHours(6));

        // Not observed, not only not acted on. A frame that may be running the wrong software has
        // no business concluding anything about the machine it is on.
        Assert.Equal(0, frame.Setting.Observations);
        Assert.Equal(0, frame.Setting.Acts);
        Assert.Equal(0, frame.Reboots);

        Assert.Equal(ResourceStatusKind.Blocked, frame.RowOf(AgentVersionResource.ResourceName).Kind);
        Assert.Equal(ReconcileLoop.SilentAuthority, frame.RowOf(AgentVersionResource.ResourceName).BlockedBy);
        Assert.Equal(ResourceStatusKind.Blocked, frame.RowOf("setting").Kind);
        Assert.Equal(AgentVersionResource.ResourceName, frame.RowOf("setting").BlockedBy);

        // Waiting is not failing: no attempt spent, nothing given up, nothing for a person to clear.
        Assert.False(frame.Loop.HasStopped);
        Assert.Equal(0, frame.LedgerOf(AgentVersionResource.ResourceName).Attempts);
    }

    [Fact]
    public async Task The_first_answer_opens_the_gate_and_the_frame_sets_itself_up()
    {
        using var frame = new GatedFrame(Old);
        frame.Server.Served = null;
        await frame.LiveForAsync(TimeSpan.FromMinutes(30));

        frame.Server.Served = Old;
        await frame.RunUntilSettledAsync();

        Assert.Equal(PassResult.Converged, frame.Last.Result);
        Assert.Equal(1, frame.Setting.Acts);

        // One reboot, for the one setting. An agreement is an observation and costs none.
        Assert.Equal(1, frame.Reboots);
        Assert.Equal(0, frame.Server.Downloads);
    }

    [Fact]
    public async Task A_different_version_is_installed_before_anything_else_is_even_looked_at()
    {
        using var frame = new GatedFrame(Old);
        frame.Server.Served = New;

        var looked = new List<string>();
        frame.OnPass = () => looked.Add($"{frame.Running}: {frame.Setting.Observations}");

        await frame.RunUntilSettledAsync();

        // The old version never got as far as the setting; only the new one did.
        Assert.Equal($"{Old}: 0", looked[0]);
        Assert.All(looked.Where(line => line.StartsWith(Old, StringComparison.Ordinal)), line => Assert.EndsWith(": 0", line, StringComparison.Ordinal));

        Assert.Equal(New, frame.Running);
        Assert.Equal(PassResult.Converged, frame.Last.Result);

        // One download, and two reboots: one that starts the new version, one for the setting.
        Assert.Equal(1, frame.Server.Downloads);
        Assert.Equal(2, frame.Reboots);
    }

    [Fact]
    public async Task An_older_version_is_installed_just_the_same()
    {
        using var frame = new GatedFrame(New);
        frame.Server.Served = Old;

        await frame.RunUntilSettledAsync();

        Assert.Equal(Old, frame.Running);
        Assert.Equal(PassResult.Converged, frame.Last.Result);
    }

    [Fact]
    public async Task A_frame_at_home_goes_on_repairing_itself_while_the_server_is_away()
    {
        // §1.2.2, and the question this gate had to answer. The frame was cleared once; then the
        // Fleet Manager disappears, the power is cut, and something on the frame drifts.
        using var frame = new GatedFrame(Old);
        frame.Server.Served = Old;
        await frame.RunUntilSettledAsync();

        frame.Server.Served = null;
        frame.PowerCut();
        frame.Setting.Drift("somebody changed it");

        await frame.RunUntilSettledAsync();

        Assert.Equal(PassResult.Converged, frame.Last.Result);
        Assert.Equal(ResourceStatusKind.InSync, frame.RowOf(AgentVersionResource.ResourceName).Kind);
        Assert.Equal("want", frame.Setting.Current);

        // And it is still so after a month of it, because the agreement does not expire.
        frame.Clock.UtcNow += TimeSpan.FromDays(31);
        frame.PowerCut();
        await frame.RunUntilSettledAsync();
        Assert.Equal(PassResult.Converged, frame.Last.Result);
        Assert.False(frame.Hub.Current.Drifted);
    }

    [Fact]
    public async Task An_agreement_is_about_one_version_and_does_not_carry_over_to_another()
    {
        using var frame = new GatedFrame(Old);
        frame.Server.Served = Old;
        await frame.RunUntilSettledAsync();

        // Somebody puts another binary on the card by hand. The Fleet Manager has never named it.
        frame.Server.Served = null;
        frame.PutOnTheCard(New);
        frame.PowerCut();
        var seen = frame.Setting.Observations;

        await frame.LiveForAsync(TimeSpan.FromHours(1));

        Assert.Equal(seen, frame.Setting.Observations);
        Assert.Equal(ResourceStatusKind.Blocked, frame.RowOf("setting").Kind);
    }

    [Fact]
    public async Task A_server_that_goes_away_right_after_an_update_does_not_leave_the_frame_waiting()
    {
        // The same agreement in the other order: it was named, then fetched, then started.
        using var frame = new GatedFrame(Old);
        frame.Server.Served = New;
        frame.OnReboot = () => frame.Server.Served = null;

        await frame.RunUntilSettledAsync();

        Assert.Equal(New, frame.Running);
        Assert.Equal(PassResult.Converged, frame.Last.Result);
    }

    [Fact]
    public async Task A_version_that_was_offered_and_then_withdrawn_by_an_outage_does_not_blank_the_frame()
    {
        using var frame = new GatedFrame(Old);
        frame.Server.Served = Old;
        await frame.RunUntilSettledAsync();

        // The operator deploys a new version, the frame hears of it, and the server goes down
        // before the download is through.
        frame.Server.Served = New;
        frame.Server.OnDownload = () => frame.Server.Served = null;
        await frame.RunUntilSettledAsync();

        Assert.Equal(Old, frame.Running);
        Assert.Equal(PassResult.Converged, frame.Last.Result);
        Assert.False(frame.Hub.Current.Drifted);

        // And when it is back, its answer wins at once.
        frame.Server.OnDownload = null;
        frame.Server.Served = New;
        frame.Setting.Drift("something to repair");
        var acts = frame.Setting.Acts;
        frame.OnReboot = () => Assert.True(frame.Running == New || frame.Setting.Acts == acts);

        await frame.RunUntilSettledAsync();

        Assert.Equal(New, frame.Running);
        Assert.Equal(PassResult.Converged, frame.Last.Result);
    }

    [Fact]
    public async Task While_the_server_is_silent_only_the_panel_is_prepared_so_the_waiting_can_be_seen()
    {
        using var frame = new GatedFrame(Old);
        frame.Panel.Drift("no picture");
        frame.Server.Served = null;

        await frame.LiveForAsync(TimeSpan.FromHours(1));

        Assert.Equal(1, frame.Panel.Acts);
        Assert.Equal(1, frame.Reboots);
        Assert.Equal(ResourceStatusKind.InSync, frame.RowOf("panel").Kind);
        Assert.Equal(0, frame.Setting.Observations);
    }

    [Fact]
    public async Task A_known_difference_holds_back_even_the_panel()
    {
        using var frame = new GatedFrame(Old);
        frame.Panel.Drift("no picture");
        frame.Server.Served = New;
        frame.Server.Corrupt = true;

        await frame.LiveForAsync(TimeSpan.FromHours(6));

        // Three tries at the update, none of which worked, and not one look at anything else.
        Assert.Equal(0, frame.Panel.Observations);
        Assert.Equal(0, frame.Setting.Observations);
        Assert.Equal(3, frame.Reboots);
        Assert.True(frame.Loop.HasStopped);
        Assert.Contains("checksum", frame.RowOf(AgentVersionResource.ResourceName).Action!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pass_that_the_gate_stops_never_counts_as_progress()
    {
        // The restart allowance fills up when a pass finds more checks in order than ever before. A
        // pass that looked at one check has nothing to say about the others, and must not.
        using var card = new TemporaryStore();
        using var frame = new GatedFrame(Old);
        var allowance = new RebootAllowance(card.Store, frame.Log, 3);
        allowance.PersonArrived();

        var told = new List<int>();
        frame.InOrder = told.Add;

        // Nobody has answered yet: the panel is in order, and that is all that is known.
        frame.Server.Served = null;
        await frame.LiveForAsync(TimeSpan.FromHours(1));
        Assert.NotEmpty(told);
        Assert.All(told, inOrder => Assert.Equal(1, inOrder));

        // The gate opens, and the count climbs to everything there is.
        frame.Server.Served = Old;
        await frame.RunUntilSettledAsync();
        Assert.Equal(3, told[^1]);
        Assert.True(allowance.Proven(told[^1]));

        // Another version that will not install. Nothing is in order, the panel included, although
        // the panel is as it was: nobody looked.
        told.Clear();
        frame.Server.Served = New;
        frame.Server.Corrupt = true;
        await frame.LiveForAsync(TimeSpan.FromHours(1));
        Assert.NotEmpty(told);
        Assert.All(told, inOrder => Assert.Equal(0, inOrder));
        Assert.All(told, inOrder => Assert.False(allowance.Proven(inOrder)));
    }

    [Fact]
    public async Task A_frame_that_gave_up_on_an_update_starts_again_when_the_hourly_check_gets_it()
    {
        // §2.8's hourly loop is the mechanism that repairs a frame when the graph has stopped. It
        // is only that if a frame it repaired is then allowed to go on.
        using var frame = new GatedFrame(Old);
        frame.Server.Served = New;
        frame.Server.Corrupt = true;
        await frame.LiveForAsync(TimeSpan.FromHours(1));
        Assert.True(frame.Loop.HasStopped);

        frame.Server.Corrupt = false;
        Assert.Equal(
            UpdateOutcome.Applied,
            await frame.Updates.CheckOnceAsync(TestContext.Current.CancellationToken));
        frame.ProcessRestart();

        Assert.Equal(New, frame.Running);
        Assert.False(frame.Loop.HasStopped);

        await frame.RunUntilSettledAsync();
        Assert.Equal(PassResult.Converged, frame.Last.Result);
    }

    [Fact]
    public async Task A_frame_that_gave_up_on_an_update_stays_stopped_when_only_the_server_disappears()
    {
        using var frame = new GatedFrame(Old);
        frame.Server.Served = Old;
        await frame.RunUntilSettledAsync();

        frame.Server.Served = New;
        frame.Server.Corrupt = true;
        await frame.LiveForAsync(TimeSpan.FromHours(1));
        Assert.True(frame.Loop.HasStopped);
        var reboots = frame.Reboots;

        // Silence says nothing about whether the update would work now, so it clears nothing. The
        // operator's rule is that after the third try the frame waits for a person.
        frame.Server.Served = null;
        frame.ProcessRestart();
        await frame.LiveForAsync(TimeSpan.FromHours(6));

        Assert.True(frame.Loop.HasStopped);
        Assert.Equal(reboots, frame.Reboots);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_update_that_fails_on_a_slow_network_still_ends_after_three_tries(bool wasCleared)
    {
        // Every boot begins before the network is up, so the check after each reboot meets silence
        // and the answer comes a pass later. The old agreement still stands in that first pass, and
        // reading it as proof would wipe the attempt every time: one, one, one, for ever.
        using var frame = new GatedFrame(Old);

        if (wasCleared)
        {
            frame.Server.Served = Old;
            await frame.RunUntilSettledAsync();
        }

        var before = frame.Reboots;
        frame.Server.Corrupt = true;
        frame.Server.Served = New;
        frame.OnReboot = () => frame.Server.Served = null;
        frame.AfterPass = () => frame.Server.Served = New;

        await frame.LiveForAsync(TimeSpan.FromMinutes(90));

        Assert.True(frame.Loop.HasStopped);
        Assert.Equal(before + 3, frame.Reboots);
        Assert.Equal(3, frame.LedgerOf(AgentVersionResource.ResourceName).Attempts);
    }

    [Fact]
    public async Task The_hourly_check_and_the_gate_never_fetch_the_same_version_twice()
    {
        using var frame = new GatedFrame(Old);
        frame.Server.Served = New;
        var token = TestContext.Current.CancellationToken;

        var gate = await frame.Updates.UpdateAsync(token);

        // The gate's own update asks for no restart: the reboot every change is followed by is what
        // starts the new version. So the check that comes right behind it leaves that alone too.
        Assert.Equal(UpdateOutcome.Applied, gate.Outcome);
        Assert.Equal(UpdateOutcome.Applied, await frame.Updates.CheckOnceAsync(token));
        Assert.Empty(frame.Restart.Requests);
        Assert.False(frame.Hub.Current.RestartPending);

        // If this process is still here at the check after that, the reboot never came, and the
        // hourly loop does what it has always done.
        Assert.Equal(UpdateOutcome.Applied, await frame.Updates.CheckOnceAsync(token));
        Assert.Single(frame.Restart.Requests);
        Assert.Equal(1, frame.Server.Downloads);
    }

    [Fact]
    public async Task Two_updates_at_once_take_turns_at_the_one_file_they_both_write()
    {
        using var frame = new GatedFrame(Old);
        frame.Server.Served = New;
        frame.Server.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var token = TestContext.Current.CancellationToken;

        var first = frame.Updates.CheckOnceAsync(token);
        var second = frame.Updates.UpdateAsync(token);
        frame.Server.Hold.SetResult();

        Assert.Equal(UpdateOutcome.Applied, await first);
        Assert.Equal(UpdateOutcome.Applied, (await second).Outcome);
        Assert.Equal(1, frame.Server.Downloads);
        Assert.Equal(1, frame.Server.MostAtOnce);
    }

    [Fact]
    public async Task A_server_that_never_finishes_answering_counts_as_silent_and_holds_nothing_up()
    {
        using var frame = new GatedFrame(Old) { AnswerDeadline = TimeSpan.FromMilliseconds(50) };
        frame.Server.Served = Old;
        frame.Server.NeverAnswers = true;
        frame.PowerCut();

        var answer = await frame.Updates.AskAsync(TestContext.Current.CancellationToken);

        Assert.Null(answer.Version);
        Assert.Contains("has not said which version", answer.Why!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_the_server_said_on_the_live_connection_is_an_answer_too()
    {
        using var frame = new GatedFrame(Old);
        frame.Server.Served = null;
        var token = TestContext.Current.CancellationToken;

        frame.Hub.Publish(status => status with { Connected = true, ServedAgentVersion = New });
        Assert.Equal(New, (await frame.Updates.AskAsync(token)).Version);

        // And once the connection is gone it is history, which is what the agreement is for.
        frame.Hub.Publish(status => status with { Connected = false });
        Assert.Null((await frame.Updates.AskAsync(token)).Version);
    }

    [Fact]
    public async Task The_waiting_screen_says_what_the_frame_waits_for_on_both_surfaces()
    {
        // The shipped catalog, on a frame whose panel already works: the two that may run while the
        // server is silent are in sync, so what is on the screen is the wait and nothing else.
        using var files = new TemporaryFiles();
        var catalog = DeviceCatalog.Build(AgentResourceGraphTests.Context(files))
            .Select(resource => DeviceCatalog.WhileVersionIsUnanswered.Contains(resource.Name)
                ? new ScriptedResource(resource.Name, "x", "x")
                : resource);

        using var harness = new ReconcileHarness(
            new ReconcileOptions { Countdown = TimeSpan.Zero },
            new ResourceGraph(catalog, AgentVersionResource.ResourceName, DeviceCatalog.WhileVersionIsUnanswered));

        var outcome = await harness.PassAsync();
        Assert.Equal(PassResult.Pending, outcome.Result);

        // The whole catalog on the panel the frame has: 160 columns and 50 rows. Ninety rows of
        // "waiting for agent.version" used to push the sentence that explains them off the top.
        var screen = StageRenderer.Render(harness.Hub.Current, harness.Clock.UtcNow, 0, 160, 50, colour: false);

        Assert.Contains(ReconcileVoice.WaitingForVersionHeadline, screen, StringComparison.Ordinal);
        Assert.Contains("the same software version as its Fleet Manager", screen, StringComparison.Ordinal);
        Assert.Contains("Check that the Fleet Manager is on", screen, StringComparison.Ordinal);
        Assert.Contains("wait until the versions are the same", screen, StringComparison.Ordinal);

        var page = BrowserStage.Compose(harness.Hub.Current, harness.Clock.UtcNow);
        Assert.Equal(ReconcileVoice.WaitingForVersionHeadline, page.Headline);
        Assert.Equal(ReconcileVoice.WaitingForVersionDetail, page.Detail);

        // Grey is this palette's silence. Green would say all is well and amber that it is busy.
        Assert.Equal(StagePalette.Grey, StagePalette.For(harness.Hub.Current));
    }

    [Fact]
    public void An_update_is_announced_as_one_whatever_else_the_frame_is_waiting_for()
    {
        // The operator: "During this the agent shows on the screen what it is doing." A frame that
        // is not adopted yet and runs the wrong version cannot be adopted into working order first,
        // so the update is the sentence and the adoption comes after it.
        var status = AgentStatusFactory.Starting() with
        {
            Condition = DeviceStateLadder.FromHandshake(AgentServerScript.Pending()),
            Drifted = true,
            Reconcile = new ReconcileNarration
            {
                LoopState = LoopStateNames.Reconciling,
                Resource = AgentVersionResource.ResourceName,
                Phase = "act",
                Attempt = 1,
                AttemptBudget = 3,
            },
        };

        Assert.Equal(ReconcileVoice.UpdatingHeadline, ReconcileVoice.Headline(status));
        Assert.Equal(StagePalette.Amber, StagePalette.For(status));

        // The loop has moved on to something else, so the gate is behind it.
        var past = status with { Reconcile = status.Reconcile with { Resource = "device.hostname" } };
        Assert.Contains("adopt it", ReconcileVoice.Headline(past), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(24)]
    [InlineData(50)]
    public void A_long_list_of_checks_never_pushes_the_headline_off_the_screen(int rows)
    {
        // Not only while the gate is shut. The same ninety rows stand under every headline this
        // frame has, and what is left out is counted.
        var checks = Enumerable.Range(1, 90)
            .Select(index => new ResourceStatus
            {
                Name = $"check.{index}",
                Kind = index == 70 ? ResourceStatusKind.Progressing : ResourceStatusKind.InSync,
                Delta = index == 70 ? "expected 'a', observed 'b'" : null,
                Attempts = index == 70 ? 1 : 0,
                AttemptBudget = 3,
            })
            .ToList();

        var status = AgentStatusFactory.Green() with { Drifted = true, Resources = checks };
        var screen = StageRenderer.Render(status, status.BackoffEndsAt ?? DateTimeOffset.UnixEpoch, 0, 160, rows, colour: false);

        Assert.Contains(ReconcileVoice.RepairingHeadline, screen, StringComparison.Ordinal);
        Assert.Contains("expected 'a', observed 'b'", screen, StringComparison.Ordinal);
        Assert.Contains("89 checks", screen, StringComparison.Ordinal);
        Assert.Contains("Device", screen, StringComparison.Ordinal);
        Assert.Equal(rows, screen.Split('\n').Length);
    }

    /// <summary>A Fleet Manager that serves one version, or says nothing.</summary>
    private sealed class FakeFleetManager : IReleaseSource
    {
        private int _atOnce;

        /// <summary>The version it serves, or null for a server that is away.</summary>
        public string? Served { get; set; }

        /// <summary>Whether what it sends is not what it promised.</summary>
        public bool Corrupt { get; set; }

        /// <summary>Whether it accepts the question and never answers it.</summary>
        public bool NeverAnswers { get; set; }

        /// <summary>Runs as a download starts, so a test can take the server away in the middle.</summary>
        public Action? OnDownload { get; set; }

        /// <summary>Holds every download until it is completed.</summary>
        public TaskCompletionSource? Hold { get; set; }

        public int Downloads { get; private set; }

        public int MostAtOnce { get; private set; }

        public async Task<AgentRelease?> GetReleaseAsync(
            Uri endpoint,
            string runtimeIdentifier,
            CancellationToken cancellationToken)
        {
            if (NeverAnswers)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            if (Served is not { } version)
            {
                return null;
            }

            var payload = Encoding.UTF8.GetBytes(version);

            return new AgentRelease
            {
                Version = version,
                RuntimeIdentifier = runtimeIdentifier,
                Sha256 = Corrupt ? new string('a', 64) : Convert.ToHexStringLower(SHA256.HashData(payload)),
                SizeBytes = payload.Length,
                Url = "/agent/binary",
            };
        }

        public async Task<Stream?> DownloadAsync(
            Uri endpoint,
            AgentRelease release,
            CancellationToken cancellationToken)
        {
            Downloads++;
            MostAtOnce = Math.Max(MostAtOnce, Interlocked.Increment(ref _atOnce));

            try
            {
                if (Hold is { } hold)
                {
                    await hold.Task.WaitAsync(cancellationToken);
                }

                OnDownload?.Invoke();

                return Served is null
                    ? null
                    : new MemoryStream(Encoding.UTF8.GetBytes(release.Version), writable: false);
            }
            finally
            {
                Interlocked.Decrement(ref _atOnce);
            }
        }
    }

    /// <summary>
    /// One frame over many boots: the machine, the card and whatever process is running on them.
    /// </summary>
    /// <remarks>
    /// The binary on the card is a text file holding its own version, so the process that comes back
    /// from a reboot is whichever one the update left there, exactly as on a frame.
    /// </remarks>
    private sealed class GatedFrame : IDisposable
    {
        private static readonly Uri Endpoint = new("https://framelink.example.org/");

        private readonly TemporaryStore _card = new();
        private readonly GoingDown _power;
        private readonly string _binary;
        private int _boots;

        public GatedFrame(string running)
        {
            _binary = Path.Combine(_card.Root, "fl-agent");
            _power = new GoingDown(this);

            Directory.CreateDirectory(_card.Root);
            PutOnTheCard(running);
            Start(machineBooted: true);
        }

        public FakeFleetManager Server { get; } = new();

        public ManualClock Clock { get; } = new();

        public RecordingLog Log { get; } = new();

        /// <summary>One of the two that may run while the server is silent. In order from the start.</summary>
        public SettableResource Panel { get; } = new("panel", "picture", "picture");

        /// <summary>Everything else: one setting that a new frame does not have yet.</summary>
        public SettableResource Setting { get; } = new("setting", "want", "have-not");

        public MutableBootIdentity Boot { get; private set; } = new();

        public RecordingRestart Restart { get; private set; } = null!;

        public AgentStatusHub Hub { get; private set; } = null!;

        public UpdateService Updates { get; private set; } = null!;

        public ReconcileLoop Loop { get; private set; } = null!;

        public ReconcileJournal Journal { get; private set; } = null!;

        public PassOutcome Last { get; private set; } = null!;

        public string Running { get; private set; } = string.Empty;

        public int Reboots { get; private set; }

        public Action? OnPass { get; set; }

        public Action? OnReboot { get; set; }

        /// <summary>Runs after every pass that left the machine up.</summary>
        public Action? AfterPass { get; set; }

        /// <summary>Told how many checks a pass found in order, as the host is.</summary>
        public Action<int>? InOrder { get; set; }

        public TimeSpan AnswerDeadline { get; init; } = UpdateService.DefaultAnswerDeadline;

        public ResourceStatus RowOf(string name) => ReconcileHarness.StatusOf(Last, name);

        public ResourceLedgerEntry LedgerOf(string name) => ReconcileJournal.EntryFor(Journal.Read(), name);

        public void PutOnTheCard(string version) => File.WriteAllText(_binary, version);

        public void PowerCut() => Start(machineBooted: true);

        public void ProcessRestart() => Start(machineBooted: false);

        /// <summary>Runs until everything is in sync, going through as many boots as that takes.</summary>
        public async Task RunUntilSettledAsync()
        {
            for (var pass = 0; pass < 40; pass++)
            {
                await PassAsync();

                if (Last.Result is PassResult.Converged)
                {
                    return;
                }

                if (Last.Result is PassResult.Pending && Last.NextAttemptUtc is { } next)
                {
                    Clock.UtcNow = next;
                }
            }

            Assert.Fail($"The frame never settled. Last: {Last.Result}, {Last.Detail}\n{Log.Transcript}");
        }

        /// <summary>Runs every pass the loop would have run in <paramref name="duration"/>.</summary>
        public async Task LiveForAsync(TimeSpan duration)
        {
            var until = Clock.UtcNow + duration;

            while (Clock.UtcNow < until)
            {
                await PassAsync();

                if (Last.Result is not PassResult.Restarting)
                {
                    Clock.UtcNow = Last.NextAttemptUtc is { } next && next > Clock.UtcNow
                        ? next
                        : Clock.UtcNow + TimeSpan.FromMinutes(5);
                }
            }

            // One more, so what a test reads is the frame as it is now.
            await PassAsync();
        }

        public void Dispose()
        {
            Updates.Dispose();
            _card.Dispose();
        }

        private async Task PassAsync()
        {
            var loop = Loop;
            OnPass?.Invoke();
            Last = await loop.RunPassAsync(TestContext.Current.CancellationToken);

            if (Last.Result is PassResult.Restarting)
            {
                Reboots++;

                // Going down and coming back takes time, so a frame that reboots for ever runs into
                // the end of the test instead of hanging it.
                Clock.UtcNow += TimeSpan.FromMinutes(1);
                Start(machineBooted: true);
                OnReboot?.Invoke();
                return;
            }

            AfterPass?.Invoke();
        }

        private void Start(bool machineBooted)
        {
            Updates?.Dispose();

            if (machineBooted)
            {
                Boot = new MutableBootIdentity($"boot-{++_boots}");
            }

            Running = File.ReadAllText(_binary);
            Restart = new RecordingRestart();
            Hub = new AgentStatusHub(AgentStatusFactory.Starting());
            Journal = new ReconcileJournal(_card.Store, Log);

            Updates = new UpdateService(
                Server,
                new FileBinarySwap(_binary, new RecordingPermissions(), Log),
                Clock,
                Hub,
                Restart,
                Log,
                () => [Endpoint],
                Running,
                "linux-arm64")
            {
                AnswerDeadline = AnswerDeadline,
                Memory = new AgentMemory(_card.Store, Log, Clock),
                OnAgreement = () => Journal.Settle(AgentVersionResource.ResourceName),
            };

            Updates.NoteArrival();

            Loop = new ReconcileLoop(new ReconcileServices
            {
                Graph = new ResourceGraph(
                    [new AgentVersionResource(Running, Updates), Panel, Setting],
                    AgentVersionResource.ResourceName,
                    ["panel"]),
                Journal = Journal,
                Boot = Boot,
                Reboots = _power,
                Countdown = new RebootCountdown(Clock),
                Telemetry = new RecordingTelemetry(),
                Hub = Hub,
                Clock = Clock,
                Log = Log,
                Options = new ReconcileOptions { Countdown = TimeSpan.Zero, AttemptBudget = 3 },
                InOrder = inOrder => InOrder?.Invoke(inOrder),
            });
        }

        /// <summary>A reboot that really ends the process, which is what every frame does.</summary>
        private sealed class GoingDown(GatedFrame frame) : IRebootBoundary
        {
            public Task<RebootOutcome> CrossAsync(RebootRequest request, CancellationToken cancellationToken)
            {
                frame.Log.Write(AgentLogLevel.Info, $"going down for {request.Resource}");
                return Task.FromResult(new RebootOutcome(RebootCrossing.Restarting));
            }
        }
    }

    /// <summary>A setting that holds what it was given until somebody changes it.</summary>
    private sealed class SettableResource(string name, string desired, string observed) : IResource
    {
        public string Name => name;

        public string Current { get; private set; } = observed;

        public int Observations { get; private set; }

        public int Acts { get; private set; }

        public string Detected => $"The {name} is wrong.";

        public string WhyItMatters => "Because this is a test.";

        public void Drift(string value) => Current = value;

        public ValueTask<ResourceObservation> ObserveAsync(CancellationToken cancellationToken)
        {
            Observations++;
            return ValueTask.FromResult(new ResourceObservation(
                string.Equals(Current, desired, StringComparison.Ordinal),
                desired,
                Current));
        }

        public ValueTask<ResourceAction> ActAsync(CancellationToken cancellationToken)
        {
            Acts++;
            Current = desired;
            return ValueTask.FromResult(new ResourceAction($"set {name}", "Setting it."));
        }
    }
}
