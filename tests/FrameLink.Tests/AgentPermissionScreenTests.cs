using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FrameLink.Agent;
using FrameLink.Agent.Firmware;
using FrameLink.Agent.Local;
using FrameLink.Agent.Reconcile;
using FrameLink.Agent.Resources;
using FrameLink.Agent.Stage;
using FrameLink.Agent.State;
using FrameLink.Agent.Telemetry;
using FrameLink.Protocol;

namespace FrameLink.Tests;

/// <summary>
/// <b>The screen that asks before the microphone's own software is replaced, and the one that says
/// how it went.</b>
/// </summary>
/// <remarks>
/// <para>
/// The operator's rule is one sentence: everything stops until somebody grants the update or presses
/// the shutdown button. So most of what is asserted here is an absence. No amount of time takes the
/// question away, no restart loses it, nothing else on the frame moves while it stands, and no press
/// that was meant for another screen can answer it. The other half is that an outcome waits for
/// somebody in the same way, across the restart that follows every write.
/// </para>
/// <para>
/// <b>Nothing here writes firmware.</b> The frame is <see cref="FlashFixture"/>'s: a synthetic bus,
/// a synthetic image and a process runner that records <c>dfu-util</c> instead of starting it.
/// </para>
/// </remarks>
public sealed partial class AgentPermissionScreenTests
{
    /// <summary>How long a bounded wait is given before it fails.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    /// <summary>The line at the foot of the box, which is there however short the console is.</summary>
    private const string Answers = "Waiting hold this screen 5 seconds for Yes, 10 seconds for Shut down";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // -------------------------------------------------------------------------------------------
    // The question stands
    // -------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_question_stands_until_somebody_answers_it_however_long_that_takes()
    {
        // The times are the old windows and then some. Thirty minutes used to hide the question, six
        // hours later it came back, and a household that was away for a month saw it come and go.
        using var fixture = await AskedAsync();
        var flash = fixture.Flash();
        await flash.TickAsync(Token);
        var question = Assert.IsType<ArrayFlashPrompt>(fixture.Screen);

        foreach (var wait in new[]
        {
            TimeSpan.FromMinutes(31),
            TimeSpan.FromHours(7),
            TimeSpan.FromDays(1),
            TimeSpan.FromDays(30),
        })
        {
            fixture.Clock.UtcNow += wait;
            flash.StandDown();

            Assert.Equal(ArrayFlashRefusal.AwaitingLocalApproval, (await flash.TickAsync(Token)).Refusal);
            Assert.Equal(question.Signature, fixture.Screen?.Signature);
        }

        Assert.Null(fixture.Consumed);
        Assert.DoesNotContain(fixture.Processes.Commands, Wrote);

        // A month of asking is still one question, so the Fleet Manager hears about it once.
        Assert.Single(fixture.Telemetry.Events);

        // And the answer still works after all that time.
        Assert.True(fixture.HoldTheScreen());
        Assert.True((await flash.TickAsync(Token)).Succeeded);
    }

    [Fact]
    public async Task The_question_comes_back_after_the_agent_restarts()
    {
        using var fixture = await AskedAsync();
        await fixture.Flash().TickAsync(Token);

        fixture.RestartApproval();
        Assert.Null(fixture.Screen);

        await fixture.Flash().TickAsync(Token);

        Assert.Equal(ArrayFlashPhase.Asking, fixture.Screen?.Phase);
        Assert.Null(fixture.Consumed);
    }

    [Fact]
    public async Task A_yes_the_agent_did_not_live_to_act_on_is_asked_for_again()
    {
        // The yes means that somebody is standing there now. After a restart nobody knows that.
        using var fixture = await AskedAsync();
        await fixture.Flash().TickAsync(Token);
        Assert.True(fixture.HoldTheScreen());

        fixture.RestartApproval();
        var after = await fixture.Flash().TickAsync(Token);

        Assert.Equal(ArrayFlashRefusal.AwaitingLocalApproval, after.Refusal);
        Assert.Equal(ArrayFlashPhase.Asking, fixture.Screen?.Phase);
        Assert.DoesNotContain(fixture.Processes.Commands, Wrote);
    }

    [Fact]
    public async Task Nothing_else_on_the_frame_moves_while_the_question_stands()
    {
        // The whole pass, with the shipping loop: a step before the firmware chain that needs a
        // repair, the six firmware steps, and a step after them that needs a repair too.
        using var fixture = await AskedAsync();
        var earlier = new ScriptedResource("a.step-before-it", "right", "wrong");
        var later = new ScriptedResource(
            "z.step-after-it", "right", "wrong", ArrayFlashVerifiedResource.ResourceName);

        var flash = fixture.Flash();
        using var harness = new ReconcileHarness(
        [
            earlier,
            new ScriptedResource(XvfHostToolResource.ResourceName, "there", "there"),
            new ScriptedResource("pkg." + ArrayFirmwareFlash.DfuUtil, "there", "there"),
            new XvfFirmwareImageResource(fixture.Files.Files, fixture.Images),
            fixture.Recognition(),
            fixture.Authorised(),
            fixture.Consent(),
            fixture.Written(flash),
            fixture.Verified(),
            later,
        ]);

        fixture.OnAgreed = _ => harness.Loop.ResetBudget(ArrayFlashConsentResource.ResourceName);

        // The frame puts itself in order first, and the question waits for that.
        fixture.Turn = ArrayFlashChain.Turn(harness.Hub.Current.Resources);
        await flash.PrepareAsync(Token);
        Assert.Null(fixture.Screen);

        await harness.ConvergeAsync();
        Assert.Equal(1, earlier.Acts);
        Assert.True(harness.Loop.HasStopped);

        fixture.Turn = ArrayFlashChain.Turn(harness.Hub.Current.Resources);
        Assert.True(fixture.Turn.Value.Reached);
        await flash.PrepareAsync(Token);
        Assert.Equal(ArrayFlashPhase.Asking, fixture.Screen?.Phase);

        var crossings = harness.Boundary.Crossings;
        earlier.Drift();

        for (var day = 0; day < 10; day++)
        {
            harness.Clock.UtcNow += TimeSpan.FromDays(1);
            Assert.Equal(PassResult.Escalated, (await harness.PassAsync()).Result);
        }

        Assert.Equal(1, earlier.Acts);
        Assert.Equal(0, later.Acts);
        Assert.Equal(crossings, harness.Boundary.Crossings);
        Assert.DoesNotContain(fixture.Processes.Commands, Wrote);

        // Yes, and the same loop carries on: the write, the check after it, and the rest.
        Assert.True(fixture.HoldTheScreen());
        await harness.ConvergeAsync();

        Assert.Single(fixture.Processes.Commands, Wrote);
        Assert.Equal(fixture.Authorisation, fixture.Consumed);
        Assert.Equal(2, earlier.Acts);
        Assert.Equal(1, later.Acts);
        Assert.False(harness.Loop.HasStopped);
        Assert.Equal(ArrayFlashPhase.Succeeded, fixture.Screen?.Phase);
    }

    // -------------------------------------------------------------------------------------------
    // What it says
    // -------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_question_says_what_was_found_what_runs_on_it_and_what_would_be_written()
    {
        // The operator's own three: what hardware is detected, what firmware is detected, and what
        // the frame wants to do.
        using var fixture = await AskedAsync();
        await fixture.Flash().TickAsync(Token);

        var facts = Assert.IsType<ArrayFlashPrompt>(fixture.Screen).Facts;

        Assert.Equal(["Found", "Runs now", "Will write"], facts.Select(fact => fact.Label));
        Assert.Contains(ArrayHardwareGate.Allowlist[0].Name, facts[0].Value, StringComparison.Ordinal);
        Assert.Contains(FlashFixture.SpareSerial, facts[0].Value, StringComparison.Ordinal);
        Assert.Equal("firmware 2.0.6", facts[1].Value);
        Assert.Equal("firmware 2.1.0", facts[2].Value);

        // Both surfaces carry them, and both carry the two answers and the warning.
        var page = BrowserStage.Compose(fixture.Hub.Current, fixture.Clock.UtcNow);
        Assert.Equal(facts, page.FlashFacts);
        Assert.Equal("Yes", page.FlashAffordance);
        Assert.Equal("Shut down", page.FlashShutdown);
        Assert.Contains(page.FlashLines!, line => line.Contains("Do not unplug", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(160, 50)]
    [InlineData(100, 80)]
    [InlineData(100, 40)]
    public async Task The_whole_question_fits_on_the_text_console_of_a_frame_with_a_full_catalog(int columns, int rows)
    {
        // The step list is drawn at the foot and laid out first. With the hundred and more rows a
        // real pass leaves, it took every line of the box and the question had none.
        using var fixture = await AskedAsync();
        await fixture.Flash().TickAsync(Token);

        fixture.Hub.Publish(status => status with
        {
            Resources =
            [
                .. Enumerable.Range(1, 140).Select(index => new ResourceStatus
                {
                    Name = $"some.step.number-{index}",
                    Kind = ResourceStatusKind.InSync,
                }),
            ],
        });

        var console = Flat(StageRenderer.Render(
            fixture.Hub.Current, fixture.Clock.UtcNow, tick: 0, columns, rows, colour: false));
        var question = Assert.IsType<ArrayFlashPrompt>(fixture.Screen);

        Assert.Contains(question.Headline, console, StringComparison.Ordinal);

        foreach (var line in question.Lines.Concat(ArrayFlashVoice.HoldLines(question)))
        {
            Assert.Contains(line, console, StringComparison.Ordinal);
        }

        foreach (var fact in question.Facts)
        {
            Assert.Contains(fact.Label + " " + fact.Value, console, StringComparison.Ordinal);
        }

        Assert.Contains(Answers, console, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_console_too_short_for_the_whole_question_still_shows_the_two_answers()
    {
        // The box drops sentences from the bottom, and the ones that say how to answer are there.
        using var fixture = await AskedAsync();
        await fixture.Flash().TickAsync(Token);

        var console = Flat(StageRenderer.Render(
            fixture.Hub.Current, fixture.Clock.UtcNow, tick: 0, 80, 24, colour: false));

        Assert.Contains(fixture.Screen!.Headline, console, StringComparison.Ordinal);
        Assert.Contains("Will write firmware 2.1.0", console, StringComparison.Ordinal);
        Assert.Contains("Do not unplug the frame", console, StringComparison.Ordinal);
        Assert.Contains(Answers, console, StringComparison.Ordinal);
    }

    [Fact]
    public void The_last_line_of_the_console_is_about_the_firmware_screen_above_it()
    {
        // It used to be the healthy frame's own line, so a write that had gone wrong stood above the
        // words "photos are showing".
        Assert.EndsWith("please do not unplug", LastLine(ArrayFlashVoice.Agreed(fromAfar: false)));
        Assert.EndsWith("please do not unplug", LastLine(ArrayFlashVoice.Writing()));
        Assert.EndsWith(
            "Waiting hold this screen 3 seconds to put this away",
            LastLine(ArrayFlashVoice.Finished(succeeded: false, answerable: true, contact: null)));
        Assert.EndsWith(
            "Waiting for a retry from the Fleet Manager",
            LastLine(ArrayFlashVoice.Finished(succeeded: false, answerable: false, contact: null)));
        Assert.EndsWith(
            "Waiting for an answer from the Fleet Manager",
            LastLine(ArrayFlashVoice.Asking(answerable: false, contact: null)));

        static string LastLine(ArrayFlashPrompt screen) => Flat(StageRenderer.Render(
            AgentStatusFactory.Green() with { ArrayFlash = screen },
            DateTimeOffset.UnixEpoch,
            tick: 0,
            160,
            50,
            colour: false)).Trim();
    }

    [Fact]
    public async Task A_frame_nobody_can_touch_says_who_can_answer_and_offers_no_button()
    {
        using var fixture = await AskedAsync();
        fixture.DetachPanel();
        await fixture.Flash().TickAsync(Token);

        var question = Assert.IsType<ArrayFlashPrompt>(fixture.Screen);

        Assert.Equal(ArrayFlashPhase.Asking, question.Phase);
        Assert.Null(question.Affordance);
        Assert.Null(question.ShutdownLabel);
        Assert.Empty(ArrayFlashVoice.HoldLines(question));
        Assert.Contains("answer from the Fleet Manager", fixture.ScreenText, StringComparison.Ordinal);
        Assert.False(fixture.HoldTheScreen());
    }

    // -------------------------------------------------------------------------------------------
    // Who can answer it, and with what
    // -------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("succeeded")]
    [InlineData("failed")]
    [InlineData("unfinished")]
    [InlineData(null)]
    public async Task A_press_made_on_another_screen_never_agrees_to_a_write(string? seen)
    {
        // The page a person is looking at can be a moment behind the frame. An "OK" that arrives
        // after the question has replaced the outcome it was meant for is not a yes, and a page too
        // old to say what it was showing cannot give one either.
        using var fixture = await AskedAsync();
        await fixture.Flash().TickAsync(Token);

        Assert.False(fixture.Approval.Answer("the browser stage", seen));

        Assert.Null(fixture.Approval.ApprovedFor);
        Assert.Equal(ArrayFlashPhase.Asking, fixture.Screen?.Phase);
        Assert.Equal(0, fixture.Agreements);
    }

    [Fact]
    public void The_page_s_press_reaches_the_frame_with_the_name_of_its_screen()
    {
        var channel = new LocalChannel();
        var presses = new List<string?>();
        channel.ArrayFlashAnswered += presses.Add;

        foreach (var sent in new[] { """{"kind":"array-flash","screen":"asking"}""", """{"kind":"array-flash"}""" })
        {
            channel.Receive(
                JsonSerializer.Deserialize(sent, AgentJson.Default.PageMessage)!, DateTimeOffset.UnixEpoch);
        }

        Assert.Equal(["asking", null], presses);
    }

    [Fact]
    public async Task A_yes_says_thank_you_and_starts_the_pass_at_once()
    {
        // The pass waits up to five minutes between looks. Somebody who has just been told not to
        // touch the plug is standing there for all of it.
        using var fixture = await AskedAsync();
        await fixture.Flash().TickAsync(Token);

        Assert.True(fixture.HoldTheScreen());

        Assert.Equal(1, fixture.Agreements);
        Assert.Equal(ArrayFlashPhase.Agreed, fixture.Screen?.Phase);
        Assert.Contains("Thank you", fixture.ScreenText, StringComparison.Ordinal);
        Assert.Contains("plugged in", fixture.ScreenText, StringComparison.Ordinal);

        // Nothing is on offer any more, so a second press cannot do anything.
        Assert.Null(fixture.Screen?.Affordance);
        Assert.False(fixture.HoldTheScreen());
        Assert.Equal(1, fixture.Agreements);
    }

    [Fact]
    public async Task The_Fleet_Manager_answers_the_question_that_is_already_standing()
    {
        using var fixture = await AskedAsync();
        var flash = fixture.Flash();
        await flash.TickAsync(Token);
        Assert.Equal(ArrayFlashPhase.Asking, fixture.Screen?.Phase);

        fixture.AuthoriseUnattended("TEST-DEVICE");

        Assert.Null(await flash.PrepareAsync(Token));
        Assert.Equal(1, fixture.Agreements);
        Assert.Equal(ArrayFlashPhase.Agreed, fixture.Screen?.Phase);
        Assert.Contains("from the Fleet Manager", fixture.ScreenText, StringComparison.Ordinal);
        Assert.DoesNotContain("Thank you", fixture.ScreenText, StringComparison.Ordinal);

        // Looking again does not agree again: every agreement starts a pass.
        Assert.Null(await flash.PrepareAsync(Token));
        Assert.Equal(1, fixture.Agreements);
    }

    [Fact]
    public async Task Taking_the_authorisation_back_takes_the_question_away()
    {
        using var fixture = await AskedAsync();
        var flash = fixture.Flash();
        await flash.TickAsync(Token);

        fixture.Settings.Remove(ArrayFirmwareFlash.AuthorisationKey);
        await flash.PrepareAsync(Token);

        Assert.Null(fixture.Screen);
        Assert.True((await fixture.Consent().ObserveAsync(Token)).InSync);
    }

    // -------------------------------------------------------------------------------------------
    // When it is asked
    // -------------------------------------------------------------------------------------------

    [Fact]
    public void It_is_the_question_s_turn_only_when_the_frame_has_stopped_for_it_alone()
    {
        var consent = Row(ArrayFlashConsentResource.ResourceName, ResourceStatusKind.Escalated);
        var fine = Row("package.something", ResourceStatusKind.InSync);
        var broken = Row("audio.mixer", ResourceStatusKind.Degraded);

        Assert.Equal(new ArrayFlashTurn(false, null), ArrayFlashChain.Turn([]));
        Assert.Equal(new ArrayFlashTurn(false, null), ArrayFlashChain.Turn([fine]));
        Assert.Equal(new ArrayFlashTurn(true, null), ArrayFlashChain.Turn([fine, consent]));
        Assert.Equal(new ArrayFlashTurn(false, "audio.mixer"), ArrayFlashChain.Turn([consent, broken]));
        Assert.Equal(new ArrayFlashTurn(false, "audio.mixer"), ArrayFlashChain.Turn([broken, consent]));
    }

    [Fact]
    public async Task A_frame_that_is_still_working_is_not_asked_yet()
    {
        using var fixture = await AskedAsync();
        fixture.Turn = new ArrayFlashTurn(false, null);
        var flash = fixture.Flash();

        Assert.Equal(ArrayFlashRefusal.AnotherStepFirst, (await flash.TickAsync(Token)).Refusal);
        Assert.Null(fixture.Screen);

        // Nothing is wrong and nobody has to do anything, so nobody is told.
        Assert.Empty(fixture.Telemetry.Events);

        fixture.Turn = new ArrayFlashTurn(true, null);
        await flash.TickAsync(Token);
        Assert.Equal(ArrayFlashPhase.Asking, fixture.Screen?.Phase);
    }

    [Fact]
    public async Task A_frame_that_has_stopped_on_something_else_names_that_instead_of_asking()
    {
        using var fixture = await AskedAsync();
        fixture.Turn = new ArrayFlashTurn(false, "audio.mixer");

        var outcome = await fixture.Flash().TickAsync(Token);

        Assert.Equal(ArrayFlashRefusal.AnotherStepFirst, outcome.Refusal);
        Assert.Contains("audio.mixer", outcome.Summary, StringComparison.Ordinal);
        Assert.Null(fixture.Screen);
        Assert.Null(fixture.Consumed);
        Assert.Single(fixture.Telemetry.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_question_or_its_yes_gives_way_when_the_frame_stops_on_something_else(bool answered)
    {
        // Neither "choose" nor "it starts in a moment" is true on such a frame.
        using var fixture = await AskedAsync();
        var flash = fixture.Flash();
        await flash.TickAsync(Token);

        if (answered)
        {
            Assert.True(fixture.HoldTheScreen());
        }

        fixture.Turn = new ArrayFlashTurn(false, "audio.mixer");

        Assert.True(flash.StandDown());
        Assert.Null(fixture.Screen);
        Assert.Null(fixture.Approval.ApprovedFor);
    }

    [Fact]
    public async Task A_call_puts_the_question_aside_and_it_is_back_when_the_call_is_over()
    {
        using var fixture = await AskedAsync();
        var flash = fixture.Flash();
        await flash.TickAsync(Token);
        var question = fixture.Screen?.Signature;

        fixture.CallActive = true;

        Assert.True(flash.StandDown());
        Assert.Null(fixture.Screen);

        // The step in the graph waits as well. A frame that stopped now would do it around the
        // people who are talking, for a question they cannot see.
        Assert.True((await fixture.Consent().ObserveAsync(Token)).InSync);
        Assert.False(fixture.Approval.Answer("the browser stage", "asking"));

        fixture.CallActive = false;
        flash.StandDown();

        Assert.Equal(question, fixture.Screen?.Signature);
        Assert.False((await fixture.Consent().ObserveAsync(Token)).InSync);
    }

    [Fact]
    public async Task A_yes_given_just_before_a_call_is_acted_on_after_it()
    {
        using var fixture = await AskedAsync();
        var flash = fixture.Flash();
        await flash.TickAsync(Token);
        Assert.True(fixture.HoldTheScreen());

        fixture.CallActive = true;
        flash.StandDown();
        Assert.Null(fixture.Screen);

        fixture.CallActive = false;
        flash.StandDown();

        Assert.Equal(ArrayFlashPhase.Agreed, fixture.Screen?.Phase);

        // The pass that ran during the call left the write alone, so it is started once more.
        Assert.Equal(2, fixture.Agreements);
        Assert.True((await flash.TickAsync(Token)).Succeeded);
    }

    // -------------------------------------------------------------------------------------------
    // How it went
    // -------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_outcome_waits_for_somebody_across_the_restart_that_follows_every_write(bool worked)
    {
        using var fixture = await AskedAsync();
        fixture.ReEnumerate = worked;
        var expected = worked ? ArrayFlashPhase.Succeeded : ArrayFlashPhase.Failed;

        var flash = fixture.Flash();
        await flash.TickAsync(Token);
        Assert.True(fixture.HoldTheScreen());
        Assert.Equal(worked, (await flash.TickAsync(Token)).Succeeded);

        Assert.Equal(expected, fixture.Screen?.Phase);
        Assert.Contains("restarts by itself in a moment", fixture.ScreenText, StringComparison.Ordinal);

        // The restart, and then a week in which nobody comes past.
        fixture.RestartApproval();
        var restarted = fixture.Flash();
        restarted.StandDown();

        for (var day = 0; day < 7; day++)
        {
            fixture.Clock.UtcNow += TimeSpan.FromDays(1);
            await restarted.PrepareAsync(Token);
            restarted.StandDown();

            Assert.Equal(expected, fixture.Screen?.Phase);
        }

        Assert.DoesNotContain("restarts by itself", fixture.ScreenText, StringComparison.Ordinal);
        Assert.Contains("safe to unplug", fixture.ScreenText, StringComparison.Ordinal);

        // Acknowledged, and gone for good.
        Assert.True(fixture.HoldTheScreen());
        Assert.Null(fixture.Screen);

        fixture.RestartApproval();
        fixture.Flash().StandDown();
        Assert.Null(fixture.Screen);
    }

    [Theory]
    [InlineData(true, ResourceStatusKind.Escalated, ArrayFlashPhase.Failed)]
    [InlineData(false, ResourceStatusKind.InSync, ArrayFlashPhase.Succeeded)]
    [InlineData(true, ResourceStatusKind.InSync, ArrayFlashPhase.Succeeded)]
    [InlineData(true, ResourceStatusKind.Blocked, ArrayFlashPhase.Succeeded)]
    public void The_look_after_the_restart_corrects_the_outcome_on_the_screen(
        bool worked,
        ResourceStatusKind verified,
        ArrayFlashPhase expected)
    {
        using var fixture = new FlashFixture();
        fixture.AttachPanel();
        fixture.Approval.Finished(worked);

        // Not before the restart: until then the rows on the hub are from the pass that did the
        // writing, and they describe the unit as it was.
        fixture.Hub.Publish(status => status with
        {
            Resources = [Row(ArrayFlashVerifiedResource.ResourceName, verified)],
        });
        fixture.Approval.Refresh();
        Assert.Equal(worked ? ArrayFlashPhase.Succeeded : ArrayFlashPhase.Failed, fixture.Screen?.Phase);

        fixture.RestartApproval();
        fixture.Approval.Refresh();

        Assert.Equal(expected, fixture.Screen?.Phase);
    }

    [Fact]
    public async Task A_new_question_takes_over_from_an_outcome_nobody_acknowledged()
    {
        using var fixture = new FlashFixture();
        await fixture.ReadyToFlashAsync();
        fixture.Approval.Finished(succeeded: false);
        fixture.Authorise(approved: false);

        await fixture.Flash().TickAsync(Token);
        Assert.Equal(ArrayFlashPhase.Asking, fixture.Screen?.Phase);

        // The old outcome does not come back once the question has gone.
        fixture.Settings.Clear();
        await fixture.Flash().PrepareAsync(Token);
        Assert.Null(fixture.Screen);

        fixture.RestartApproval();
        fixture.Approval.Refresh();
        Assert.Null(fixture.Screen);
    }

    [Fact]
    public void A_retry_from_the_Fleet_Manager_puts_an_outcome_away_only_where_nobody_can_touch_it()
    {
        using var fixture = new FlashFixture();
        fixture.AttachPanel();
        fixture.Approval.Finished(succeeded: true);

        Assert.False(fixture.Approval.AcknowledgeFromAfar());
        Assert.Equal(ArrayFlashPhase.Succeeded, fixture.Screen?.Phase);

        fixture.DetachPanel();
        fixture.Approval.Refresh();
        Assert.Contains("try again from the Fleet Manager", fixture.ScreenText, StringComparison.Ordinal);

        Assert.True(fixture.Approval.AcknowledgeFromAfar());
        Assert.Null(fixture.Screen);
    }

    // -------------------------------------------------------------------------------------------
    // Telling the Fleet Manager
    // -------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_report_that_fails_or_never_returns_changes_nothing_about_the_write(bool throws)
    {
        // Through the graph's own step, because that is where it did damage: an Act that throws is a
        // step that failed, so a report that could not be sent turned a write that had worked into
        // one the frame counted against itself.
        using var fixture = new FlashFixture();
        await fixture.ReadyToFlashAsync();
        fixture.Authorise();
        fixture.Reports = new Telemetry(_ => throws
            ? throw new IOException("the link is gone")
            : new ValueTask<bool>(new TaskCompletionSource<bool>().Task));

        var flash = fixture.Flash();
        var action = await fixture.Written(flash).ActAsync(Token).AsTask().WaitAsync(Patience, Token);

        Assert.StartsWith("Wrote ", action.Change, StringComparison.Ordinal);
        Assert.Equal(fixture.Authorisation, fixture.Consumed);
        Assert.Equal(ArrayFlashPhase.Succeeded, fixture.Screen?.Phase);
        Assert.Single(fixture.Processes.Commands, Wrote);
    }

    [Fact]
    public async Task The_outcome_is_on_the_screen_before_the_Fleet_Manager_is_told()
    {
        using var fixture = new FlashFixture();
        await fixture.ReadyToFlashAsync();
        fixture.Authorise();

        ArrayFlashPhase? showing = null;
        fixture.Reports = new Telemetry(_ =>
        {
            showing = fixture.Screen?.Phase;
            return ValueTask.FromResult(true);
        });

        await fixture.Flash().TickAsync(Token);

        Assert.Equal(ArrayFlashPhase.Succeeded, showing);
    }

    [Fact]
    public async Task A_report_that_never_returns_does_not_keep_the_question_off_the_screen()
    {
        using var fixture = await AskedAsync();
        fixture.Reports = new Telemetry(_ => new ValueTask<bool>(new TaskCompletionSource<bool>().Task));

        var outcome = await fixture.Flash().TickAsync(Token).WaitAsync(Patience, Token);

        Assert.Equal(ArrayFlashRefusal.AwaitingLocalApproval, outcome.Refusal);
        Assert.Equal(ArrayFlashPhase.Asking, fixture.Screen?.Phase);
    }

    // -------------------------------------------------------------------------------------------
    // The wait between two passes
    // -------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_answer_ends_the_wait_between_two_passes()
    {
        using var harness = new ReconcileHarness(new ScriptedResource("a.step", "right", "right"));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        harness.Clock.Hold = true;

        var running = harness.Loop.RunAsync(stop.Token);
        await UntilAsync(() => harness.Loop.Passes == 1 && harness.Clock.HeldCount == 1);

        harness.Loop.Nudge();

        // Up to the wait after the second pass, because a loop that is stopped in the middle of a pass
        // ends with a cancellation and one that is stopped in its wait simply returns.
        await UntilAsync(() => harness.Loop.Passes == 2 && harness.Clock.HeldCount == 2);

        await stop.CancelAsync();
        await running;
    }

    [Fact]
    public async Task An_answer_given_during_a_pass_is_kept_for_the_wait_after_it_and_used_once()
    {
        var signal = new PassSignal();
        var clock = new ManualClock { Hold = true };

        signal.Raise();
        await signal.WaitAsync(clock, TimeSpan.FromMinutes(5), Token).WaitAsync(Patience, Token);
        Assert.Empty(clock.Delays);

        var next = signal.WaitAsync(clock, TimeSpan.FromMinutes(5), Token);
        Assert.False(next.IsCompleted);
        Assert.Equal([TimeSpan.FromMinutes(5)], clock.Delays);

        Assert.True(clock.ReleaseOne());
        await next.WaitAsync(Patience, Token);
    }

    [Fact]
    public async Task A_wait_that_is_cancelled_says_so_even_when_somebody_answered()
    {
        var signal = new PassSignal();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await stop.CancelAsync();
        signal.Raise();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => signal.WaitAsync(new ManualClock(), TimeSpan.FromMinutes(5), stop.Token));
    }

    // -------------------------------------------------------------------------------------------

    /// <summary>A frame with an authorised write that nobody has agreed to yet.</summary>
    private static async Task<FlashFixture> AskedAsync()
    {
        var fixture = new FlashFixture();
        await fixture.ReadyToFlashAsync();
        fixture.Authorise(approved: false);
        return fixture;
    }

    private static ResourceStatus Row(string name, ResourceStatusKind kind) => new() { Name = name, Kind = kind };

    private static bool Wrote(string command) =>
        command.StartsWith(ArrayFirmwareFlash.DfuUtil + " ", StringComparison.Ordinal);

    /// <summary>What the box says, with the box and the line breaks taken out.</summary>
    private static string Flat(string frame)
    {
        var plain = new StringBuilder();

        foreach (var letter in AnsiText.Strip(frame))
        {
            plain.Append(letter is >= '\u2500' and <= '\u259F' ? ' ' : letter);
        }

        return Blanks().Replace(plain.ToString(), " ");
    }

    private static async Task UntilAsync(Func<bool> reached)
    {
        var deadline = DateTimeOffset.UtcNow + Patience;

        while (!reached())
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "the frame did not get there in time");
            await Task.Delay(10, Token);
        }
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Blanks();

    /// <summary>An event trail that behaves the way one test needs it to.</summary>
    private sealed class Telemetry(Func<DeviceEvent, ValueTask<bool>> told) : IReconcileTelemetry
    {
        public ValueTask ReportAsync(ReconcileReport report, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask<bool> EventAsync(DeviceEvent deviceEvent, CancellationToken cancellationToken) =>
            told(deviceEvent);
    }
}
