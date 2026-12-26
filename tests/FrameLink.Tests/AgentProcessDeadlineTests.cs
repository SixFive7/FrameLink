using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using FrameLink.Agent.Hosting;
using FrameLink.Agent.Resources;
using FrameLink.Agent.Local;
using FrameLink.Agent.Stage;
using FrameLink.Agent.State;
using FrameLink.Agent.Supervise;

namespace FrameLink.Tests;

/// <summary>
/// <b>No external command may run for ever, and stopping one has to reach what it started.</b>
/// </summary>
/// <remarks>
/// <para>
/// The defect these pin. <c>IProcessRunner.RunAsync</c> drained both pipes and awaited
/// <c>WaitForExitAsync</c> with only the agent's shutdown token, so a hung <c>apt</c>,
/// <c>amixer</c>, <c>systemctl</c>, <c>pgrep</c>, <c>ps</c> or <c>xvf_host</c> waited for ever with
/// nothing on the screen changing to say so. The file already contained the sentence that condemns
/// it — <i>"a hung pass is worse than a failed one, because nothing on the screen ever changes to
/// say so"</i> — and guarded only the pipe-buffer half of the hazard, never the slow-child half.
/// It reached seven of the fifteen loops: a hung <c>systemctl</c> froze §2.7's browser stage, whose
/// entire purpose is to stop the panel going blank, and a hung <c>ps</c> froze all five of §2.10's
/// supervised behaviours at once because they share one tick.
/// </para>
/// <para>
/// <b>The half that a naive timeout does not fix, and the reason these tests spawn real
/// processes.</b> The commands the agent runs are wrappers — <c>apt</c> is
/// <c>env … apt-get …</c>, every user-scope command is <c>runuser … -- env … systemctl --user …</c>
/// — so the process the agent holds a handle to is not the process that hangs. Worse, a wrapper
/// that starts a child and then <i>exits</i> leaves that child holding the write end of the pipe:
/// the drain never sees end-of-file, the wrapper's own exit is not the end of anything, and a
/// timeout built on cancelling the read fires on paper while the call hangs in practice. That shape
/// has already cost this project a night. It cannot be asserted against a fake, because the whole
/// of it is behaviour of real pipes and real process trees, so these tests start real ones and are
/// the only tests in the suite that do.
/// </para>
/// <para>
/// <b>The processes are real and the clock is not.</b> The deadline passes when a test says so, and it
/// says so once the process it is about is there to be stopped. On real time a busy machine could let
/// the deadline go by before the shell had started anything, and then a test that is about killing a
/// grandchild had none.
/// </para>
/// </remarks>
public sealed class AgentProcessDeadlineTests
{
    /// <summary>The deadline these tests run a hanging command with. None of them waits for it.</summary>
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task A_command_that_answers_inside_its_deadline_is_untouched()
    {
        var (executable, arguments) = Echo("hello");

        var result = await HostProcessRunner.Instance
            .RunAsync(executable, arguments, ProcessDeadline.Local, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Combined);
        Assert.False(result.TimedOut);
        Assert.Null(result.Deadline);
        Assert.Contains("hello", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_command_that_runs_past_its_deadline_is_stopped_and_fails()
    {
        using var sleeper = new Sleeper();
        var clock = new SteppedClock();
        var (executable, arguments) = sleeper.Hang();

        var run = new HostProcessRunner(clock)
            .RunAsync(executable, arguments, Short, TestContext.Current.CancellationToken);

        var hanging = await sleeper.StartedAsync();
        await clock.WaitForTimerAsync(Short);
        clock.Advance(Short);

        // That it comes back at all is the point: the command would have taken five minutes, and
        // nobody waits that long for it here.
        var result = await AnswerOf(run);

        Assert.True(result.TimedOut, $"exit {result.ExitCode}: {result.Combined}");
        Assert.False(result.Succeeded);
        Assert.Equal(Short, result.Deadline);
        Assert.True(await GoneAsync(hanging), "the command outlived its deadline");
    }

    [Fact]
    public async Task The_failure_names_the_command_the_deadline_and_what_it_had_said()
    {
        using var sleeper = new Sleeper();
        var clock = new SteppedClock();
        var said = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (executable, arguments) = sleeper.SaysThenHangs("starting");

        var run = new HostProcessRunner(clock).RunAsync(
            executable,
            arguments,
            line =>
            {
                if (line.Contains("starting", StringComparison.Ordinal))
                {
                    said.TrySetResult();
                }
            },
            Short,
            TestContext.Current.CancellationToken);

        await said.Task.WaitAsync(Patience.Limit, TestContext.Current.CancellationToken);
        await sleeper.StartedAsync();
        await clock.WaitForTimerAsync(Short);
        clock.Advance(Short);

        var result = await AnswerOf(run);
        Assert.True(result.TimedOut, $"exit {result.ExitCode}: {result.Combined}");

        // All three facts land in the stream every reporting path in the agent already reads,
        // which is why a timeout needed no reporting site to learn about it.
        Assert.Contains(Path.GetFileName(executable), result.Combined, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(ProcessDeadline.Describe(Short), result.Combined, StringComparison.Ordinal);
        Assert.Contains("did not answer within", result.Combined, StringComparison.Ordinal);

        // <b>Whatever arrived before the kill survives it.</b> A report that said only "it did not
        // answer" would throw away the one piece of evidence about how far a command got, which for a
        // firmware write or an apt run is the difference between "it never started" and "it stopped
        // half way". This used to be asserted only when the runner had seen the pipes close in time,
        // because on a busy machine the word could still have been under way; now it has arrived
        // before the deadline passes.
        Assert.Contains("starting", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_kill_reaches_a_grandchild()
    {
        using var sleeper = new Sleeper();
        var clock = new SteppedClock();
        var (executable, arguments) = sleeper.LiveGrandchild();

        var run = new HostProcessRunner(clock)
            .RunAsync(executable, arguments, Short, TestContext.Current.CancellationToken);

        // Proving the kill reaches a grandchild needs a grandchild to exist first, so the deadline
        // does not pass until there is one.
        var grandchild = await sleeper.StartedAsync();
        await clock.WaitForTimerAsync(Short);
        clock.Advance(Short);

        var result = await AnswerOf(run);
        Assert.True(result.TimedOut, $"the command answered on its own, exit {result.ExitCode}: {result.Combined}");
        Assert.True(await GoneAsync(grandchild), $"process {grandchild} outlived the kill of its parent");

        // Said as well as done: the runner does not assume the tree died, it waits to see the
        // pipes close, which only happens once nothing is holding them.
        Assert.Contains(
            "every process it had started were stopped",
            result.Combined,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_grandchild_left_holding_the_pipe_cannot_hang_the_call()
    {
        // The shape that cost a night: the child starts a process and exits immediately, so the
        // handle the agent holds goes to Exited within milliseconds while the grandchild keeps
        // the write end of stdout open. End-of-file never arrives. Nothing about the child is
        // wrong, and nothing about waiting for it is enough.
        using var sleeper = new Sleeper();
        var clock = new SteppedClock();
        var (executable, arguments) = sleeper.OrphanedGrandchild();

        var run = new HostProcessRunner(clock)
            .RunAsync(executable, arguments, Short, TestContext.Current.CancellationToken);

        var grandchild = await sleeper.StartedAsync();
        Assert.True(await OrphanedAsync(grandchild), "the child never left its own child behind");
        Assert.False(run.IsCompleted, "the call was over with the pipe still held");

        await clock.WaitForTimerAsync(Short);
        clock.Advance(Short);

        // The kill does not find the orphan, so the pipe stays open and the moment the runner gives it
        // has to run out as well. On a platform where the kill does find it, the call is over by then.
        var grace = clock.WaitForTimerAsync(ProcessDeadline.KillGrace);
        if (await Task.WhenAny(run, grace) == grace)
        {
            clock.Advance(ProcessDeadline.KillGrace);
        }

        var result = await AnswerOf(run);
        Assert.True(result.TimedOut, $"exit {result.ExitCode}: {result.Combined}");
    }

    [Fact]
    public async Task Being_cancelled_is_still_cancellation_and_not_a_timeout()
    {
        using var sleeper = new Sleeper();
        var (executable, arguments) = sleeper.Hang();
        using var caller = new CancellationTokenSource();

        var run = HostProcessRunner.Instance
            .RunAsync(executable, arguments, ProcessDeadline.PackageChange, caller.Token);

        await caller.CancelAsync();

        // <b>The deadline is not a shutdown, and the two must not be confused in either
        // direction.</b> A cancelled agent is standing down and owes its caller the exception it
        // always did; reporting a timeout instead would put "apt did not answer" on the screen
        // of a frame that was simply switched off, and, worse, would kill an apt mid-dpkg on
        // every restart. So cancellation deliberately does not kill the tree either.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task There_is_no_way_to_ask_for_an_unbounded_wait()
    {
        var (executable, arguments) = Echo("hello");

        // Timeout.InfiniteTimeSpan is the spelling somebody reaches for to restore the old
        // behaviour, and it is -1 milliseconds, so the same guard catches it as catches zero.
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => HostProcessRunner.Instance
            .RunAsync(executable, arguments, Timeout.InfiniteTimeSpan, TestContext.Current.CancellationToken));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => HostProcessRunner.Instance
            .RunAsync(executable, arguments, TimeSpan.Zero, TestContext.Current.CancellationToken));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => HostProcessRunner.Instance
            .RunAsync(executable, arguments, TimeSpan.FromSeconds(-5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void A_stray_that_survived_the_kill_is_reported_rather_than_assumed_away()
    {
        var reached = ProcessResult.DeadlineExceeded(
            "pgrep",
            ["-x", "labwc"],
            TimeSpan.FromSeconds(30),
            standardOutput: string.Empty,
            standardError: string.Empty,
            treeKilled: true);

        var missed = ProcessResult.DeadlineExceeded(
            "pgrep",
            ["-x", "labwc"],
            TimeSpan.FromSeconds(30),
            standardOutput: string.Empty,
            standardError: string.Empty,
            treeKilled: false);

        Assert.Contains("pgrep -x labwc", reached.StandardError, StringComparison.Ordinal);
        Assert.Contains("30 seconds", reached.StandardError, StringComparison.Ordinal);
        Assert.Contains("every process it had started were stopped", reached.StandardError, StringComparison.Ordinal);

        // On Linux the kernel reparents an orphan to init, so a grandchild whose parent has already
        // exited cannot be found by following recorded parents. The agent is answered on time
        // either way; what it must not do is claim a clean kill it did not get, because a stray
        // holding a USB device is the next person's mystery.
        Assert.Contains("may have survived it", missed.StandardError, StringComparison.Ordinal);
        Assert.True(missed.TimedOut);
        Assert.False(missed.Succeeded);
    }

    [Fact]
    public void What_the_command_had_already_said_is_kept_beside_the_explanation()
    {
        var result = ProcessResult.DeadlineExceeded(
            "dfu-util",
            ["-D", "image.bin"],
            ProcessDeadline.Firmware,
            standardOutput: "Downloading to address = 0x00000000",
            standardError: "  dfu-util: warning",
            treeKilled: true);

        Assert.Equal("Downloading to address = 0x00000000", result.StandardOutput);
        Assert.StartsWith("dfu-util: warning", result.StandardError, StringComparison.Ordinal);
        Assert.Contains("5 minutes", result.StandardError, StringComparison.Ordinal);
        Assert.Contains("Downloading to address", result.Combined, StringComparison.Ordinal);
    }

    [Fact]
    public void A_very_long_command_is_cut_rather_than_allowed_onto_the_panel_whole()
    {
        // The worst case is real: every user-scope command reaches its target through runuser and
        // four environment assignments, so the line is long before the interesting words start.
        var result = ProcessResult.DeadlineExceeded(
            "runuser",
            ["-u", "framelink", "--", "env", new string('x', 400), "systemctl", "--user", "is-active", "x.service"],
            ProcessDeadline.Service,
            standardOutput: string.Empty,
            standardError: string.Empty,
            treeKilled: true);

        Assert.Contains("…", result.StandardError, StringComparison.Ordinal);
        Assert.True(
            result.StandardError.Length < 400,
            $"the explanation was {result.StandardError.Length} characters long");
    }

    [Fact]
    public void A_timeout_leaves_a_loop_and_an_ordinary_failure_does_not()
    {
        var answered = new ProcessResult(1, string.Empty, "chromium-kiosk.service is inactive");
        Assert.Equal(answered, ProcessTimeoutException.ThrowIfTimedOut(answered));

        var timedOut = ProcessResult.DeadlineExceeded(
            "systemctl",
            ["--user", "is-active", "chromium-kiosk.service"],
            ProcessDeadline.Service,
            standardOutput: string.Empty,
            standardError: string.Empty,
            treeKilled: true);

        var thrown = Assert.Throws<ProcessTimeoutException>(() => ProcessTimeoutException.ThrowIfTimedOut(timedOut));

        // This message is the observed half of the delta the frame's own screen renders when the
        // loop's supervisor records agent.loop.<name>, so it has to read as a sentence about a
        // command and not as a type name.
        Assert.Contains("systemctl --user is-active chromium-kiosk.service", thrown.Message, StringComparison.Ordinal);
        Assert.Contains("2 minutes", thrown.Message, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', thrown.Message);
        Assert.Equal(ProcessDeadline.Service, thrown.Deadline);
    }

    [Fact]
    public void Every_deadline_is_generous_enough_that_nothing_healthy_reaches_it()
    {
        // Not an assertion about the exact numbers — those are judgements and the remarks argue
        // them. This is the ordering between them, which is the part a later edit could quietly
        // break: a command that talks to systemd cannot be bounded more tightly than one that reads
        // /proc, and apt cannot be bounded more tightly than a firmware write.
        Assert.True(ProcessDeadline.Local < ProcessDeadline.Resolver);
        Assert.True(ProcessDeadline.Resolver < ProcessDeadline.Array);
        Assert.True(ProcessDeadline.Array < ProcessDeadline.Service);
        Assert.True(ProcessDeadline.Service < ProcessDeadline.Firmware);
        Assert.True(ProcessDeadline.Firmware < ProcessDeadline.Storage);
        Assert.True(ProcessDeadline.Storage < ProcessDeadline.PackageChange);

        // Every one of them is finite and none is a placeholder.
        foreach (var deadline in new[]
        {
            ProcessDeadline.Local,
            ProcessDeadline.Resolver,
            ProcessDeadline.Array,
            ProcessDeadline.Service,
            ProcessDeadline.Firmware,
            ProcessDeadline.Storage,
            ProcessDeadline.PackageChange,
            ProcessDeadline.KillGrace,
        })
        {
            Assert.True(deadline > TimeSpan.Zero);
            Assert.True(deadline <= TimeSpan.FromHours(1));
        }

        // systemd's own DefaultTimeoutStartSec on Debian is 90 seconds. A deadline at or below it
        // would fire on jobs systemd was itself seconds from failing honestly, which is the false
        // timeout §2.7's browser stage can least afford.
        Assert.True(ProcessDeadline.Service > TimeSpan.FromSeconds(90));
    }

    [Fact]
    public void The_gate_in_front_of_the_microphone_array_can_be_bounded_now_and_is()
    {
        // <b>The in-code justification for waiting forever here was that the tool could wait
        // forever anyway</b> — "a hung tool wedges the caller today, with or without this gate" —
        // so bounding the gate bought a second way to report a working array as absent and nothing
        // else. That was true, and the premise is gone.
        Assert.NotEqual(Timeout.InfiniteTimeSpan, XvfHost.ConversationWait);
        Assert.True(XvfHost.ConversationWait > TimeSpan.Zero);

        // Strictly longer than one holder's whole deadline, which is the property that keeps a
        // legitimate queue from ever failing: three things in the process hold this gate, so at most
        // two can be ahead of any waiter, and each may spend its whole deadline.
        Assert.True(XvfHost.ConversationWait > ProcessDeadline.Array * 2);
        Assert.Equal(ProcessDeadline.Array * 3, XvfHost.ConversationWait);
    }

    [Fact]
    public async Task A_caller_that_cannot_get_the_array_gate_is_told_so_rather_than_left_waiting()
    {
        using var held = new SemaphoreSlim(0, 1);
        var tool = new XvfHost(new MemorySystemFiles(), new BlockingRunner(held), new FakeUserSession());

        // One conversation in flight, holding the process-wide gate for as long as this test likes.
        var first = tool.RunAsync("/opt/framelink", [XvfHost.VersionCommand], TestContext.Current.CancellationToken);

        try
        {
            var second = await tool.RunAsync(
                "/opt/framelink",
                [XvfHost.GpoReadCommand],
                TimeSpan.FromMilliseconds(50),
                TestContext.Current.CancellationToken);

            // It comes back as an ordinary timeout, so the pass reads it as the drift it is and the
            // loops beside the pass convert it exactly as they convert every other one.
            Assert.True(second.TimedOut);
            Assert.False(second.Succeeded);
            Assert.Contains(XvfHost.Binary, second.Combined, StringComparison.Ordinal);
            Assert.Contains("held the tool for longer than", second.Combined, StringComparison.Ordinal);
        }
        finally
        {
            held.Release();
            await first;
        }
    }

    [Fact]
    public void Durations_are_written_in_the_register_the_rest_of_the_agent_uses()
    {
        Assert.Equal("30 seconds", ProcessDeadline.Describe(TimeSpan.FromSeconds(30)));
        Assert.Equal("1 minute", ProcessDeadline.Describe(TimeSpan.FromMinutes(1)));
        Assert.Equal("2 minutes", ProcessDeadline.Describe(TimeSpan.FromMinutes(2)));
        Assert.Equal("60 minutes", ProcessDeadline.Describe(TimeSpan.FromMinutes(60)));
        Assert.Equal("90 seconds", ProcessDeadline.Describe(TimeSpan.FromSeconds(90)));
        Assert.Equal("1.5 seconds", ProcessDeadline.Describe(TimeSpan.FromSeconds(1.5)));
    }

    [Fact]
    public async Task A_double_that_cannot_time_anything_still_answers_a_call_with_a_deadline()
    {
        // The seam has to stay cheap to fake. Five doubles in this suite answer from a dictionary in
        // microseconds, and making the deadline abstract would have made every one of them
        // implement a clock for nothing.
        IProcessRunner deaf = new DeadlineBlindRunner();

        var result = await deaf.RunAsync("amixer", ["sget", "Master"], ProcessDeadline.Local, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        Assert.False(result.TimedOut);
    }

    [Fact]
    public async Task A_double_that_wants_to_can_assert_which_deadline_the_call_site_chose()
    {
        var runner = new DeadlineRecordingRunner();

        await runner.RunAsync("apt-get", ["full-upgrade"], ProcessDeadline.PackageChange, TestContext.Current.CancellationToken);
        await runner.RunAsync("amixer", ["sget", "Master"], ProcessDeadline.Local, TestContext.Current.CancellationToken);

        Assert.Equal([ProcessDeadline.PackageChange, ProcessDeadline.Local], runner.Deadlines);
    }

    [Fact]
    public async Task Every_systemctl_call_is_bounded_by_systemds_own_job_timeout()
    {
        var runner = new DeadlineRecordingRunner();
        var systemd = new SystemdControl(runner);

        await systemd.RunAsync(["restart", "chromium-kiosk.service"], TestContext.Current.CancellationToken);

        // One deadline for the whole adapter rather than one per caller: everything through here is
        // systemctl, so the cost profile is the adapter's and not the call site's.
        Assert.Equal([ProcessDeadline.Service], runner.Deadlines);
    }

    [Fact]
    public async Task A_user_scope_command_is_bounded_and_so_is_the_lookup_in_front_of_it()
    {
        var runner = new DeadlineRecordingRunner();
        runner.Answers["id -u framelink"] = new ProcessResult(0, "1000", string.Empty);
        var session = new LoginUserSession(runner, () => "framelink");

        await session.RunAsync(
            "systemctl",
            ["--user", "is-active", "chromium-kiosk.service"],
            TestContext.Current.CancellationToken);

        // Two commands, two different questions, two different bounds. `id` reads a local file and
        // is measured in milliseconds; the runuser wrapper reaches a session bus and a systemd job.
        // The old code gave both of them for ever.
        Assert.Equal(
            [(ProcessDeadline.Local, "id"), (ProcessDeadline.Service, "runuser")],
            runner.Calls.ConvertAll(call => (call.Deadline, call.Executable)));
    }

    [Fact]
    public async Task Handing_a_file_to_the_login_user_is_bounded()
    {
        var runner = new DeadlineRecordingRunner();
        var session = new LoginUserSession(runner, () => "framelink");

        await session.GiveToUserAsync("/home/framelink/.config/labwc/autostart", TestContext.Current.CancellationToken);

        Assert.NotEmpty(runner.Calls);
        Assert.All(runner.Calls, call => Assert.Equal(ProcessDeadline.Local, call.Deadline));
        Assert.All(runner.Calls, call => Assert.Equal("chown", call.Executable));
    }

    [Fact]
    public async Task Talking_to_the_microphone_array_is_bounded_by_the_bus_and_not_by_the_transaction()
    {
        var runner = new DeadlineRecordingRunner();
        var tool = new XvfHost(new MemorySystemFiles(), runner, new FakeUserSession());

        await tool.RunAsync("/opt/framelink", [XvfHost.VersionCommand], TestContext.Current.CancellationToken);

        // The transaction is a sub-second control transfer. What the deadline allows for is an array
        // that has just been reset and is re-enumerating on the bus.
        Assert.Equal([ProcessDeadline.Array], runner.Deadlines);
    }

    [Fact]
    public async Task Reading_what_is_installed_is_bounded_tightly_and_changing_it_is_not()
    {
        var runner = new DeadlineRecordingRunner();
        var apt = new AptPackages(runner);

        await apt.ListInstalledAsync(TestContext.Current.CancellationToken);
        Assert.Equal([ProcessDeadline.Local], runner.Deadlines);

        runner.Calls.Clear();
        await apt.InstallAsync("chromium", TestContext.Current.CancellationToken);

        // <b>The asymmetry the operator asked for, in one test.</b> Querying the package database is
        // a local read and gets thirty seconds; changing it downloads over the household's
        // connection and gets an hour, because a false timeout here would kill an apt mid-dpkg and
        // leave a state the agent cannot repair from.
        Assert.Contains(ProcessDeadline.PackageChange, runner.Deadlines);
        Assert.DoesNotContain(ProcessDeadline.Local, runner.Deadlines);
    }

    /// <summary>A runner with no notion of time, which is every double in the suite.</summary>
    private sealed class DeadlineBlindRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken) =>
            Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
    }

    [Fact]
    public async Task A_command_that_never_answered_leaves_the_screen_handover_loop()
    {
        using var caller = new CancellationTokenSource();
        var clock = new ManualClock();

        // <b>The loop is given a way out, so a regression fails rather than spins.</b> This clock
        // does not really wait, so a filter that swallowed the timeout would leave RunAsync turning
        // over as fast as the machine allows and the test would hang instead of failing. Stopping it
        // after a few ticks means a swallowed timeout comes back as "RunAsync returned" -- which is
        // the assertion below, failing in milliseconds and saying what it means.
        clock.OnDelay = _ =>
        {
            if (clock.Delays.Count >= 3)
            {
                caller.Cancel();
            }
        };

        var handover = new ScreenHandover(
            new RecordingVirtualTerminals(TtyTerminal.ProductTerminal),
            new TimingOutRunner(),
            clock,
            new RecordingLog());

        // <b>Both halves of the mechanism in one assertion.</b> The call site has to convert the
        // flag into something that leaves, and the loop's broad catch has to let it past — either
        // one alone and this loop goes on forking a pgrep every two seconds against a system that
        // has stopped answering, for the life of the frame, with nothing counting it.
        var thrown = await Assert.ThrowsAsync<ProcessTimeoutException>(() => handover.RunAsync(caller.Token));

        Assert.Contains("pgrep", thrown.Message, StringComparison.Ordinal);
        Assert.Contains("did not answer within", thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_command_that_never_answered_leaves_the_browser_stage()
    {
        var session = new FakeUserSession
        {
            Default = ProcessResult.DeadlineExceeded(
                "runuser",
                ["-u", "framelink", "--", "env", "systemctl", "--user", "is-active", "chromium-kiosk.service"],
                ProcessDeadline.Service,
                standardOutput: string.Empty,
                standardError: string.Empty,
                treeKilled: true),
        };

        var stage = new BrowserStage(new BrowserStageServices
        {
            Channel = new LocalChannel(),
            Session = session,
            SystemControl = new RecordingSystemControl(),
            Hub = new AgentStatusHub(AgentStatusFactory.Green()),
            Telemetry = new RecordingTelemetry(),
            Clock = new ManualClock(),
            Log = new RecordingLog(),
        });

        // <b>The loop the whole defect is worst in.</b> §2.7's browser stage exists to make sure the
        // panel is never blank, and it is made almost entirely of systemctl calls — so a service
        // manager that has stopped answering used to freeze the one mechanism that would have
        // noticed a broken desktop, producing exactly the state that section forbids: no teardown,
        // no console fallback, no escalation, and a tick that tried again in five seconds for ever.
        var thrown = await Assert.ThrowsAsync<ProcessTimeoutException>(async () =>
            await stage.TickAsync(TestContext.Current.CancellationToken));

        Assert.Contains("systemctl --user is-active", thrown.Message, StringComparison.Ordinal);
        Assert.Contains(ProcessDeadline.Describe(ProcessDeadline.Service), thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_memory_watchdogs_only_measurement_is_bounded()
    {
        var probe = new ProcMemoryProbe(new MemorySystemFiles(), new TimingOutRunner());

        // §2.10's five behaviours share one tick, so this is the call whose hang froze all of them
        // at once — and it is the frame's last defence against an OOM kill.
        var thrown = await Assert.ThrowsAsync<ProcessTimeoutException>(async () =>
            await probe.SampleAsync(TestContext.Current.CancellationToken));

        Assert.Contains("ps -eo rss=,comm=", thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_timeout_ends_the_reporting_loop_and_fails_the_resource_from_the_same_class()
    {
        var apt = new AptPackages(new TimingOutRunner());

        // <b>The same class, two opposite answers, and both are right.</b> Listing installed
        // packages is only ever called by a supervised loop with no ledger, so a dpkg database that
        // has stopped answering has to leave the loop rather than be reported as an empty inventory
        // once an hour for ever.
        await Assert.ThrowsAsync<ProcessTimeoutException>(async () =>
            await apt.ListInstalledAsync(TestContext.Current.CancellationToken));

        // Installing is a resource's Act. It fails the resource, spends one of the three attempts
        // and lets the ladder render it — which is the operator's decision, and a throw here would
        // instead take the whole reconcile pass down over one package.
        var outcome = await apt.InstallAsync("chromium", TestContext.Current.CancellationToken);

        Assert.False(outcome.Succeeded);
        Assert.Contains("did not answer within", outcome.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_narrower_result_systemctl_hands_back_can_still_say_it_never_answered()
    {
        var systemd = new SystemdControl(new TimingOutRunner());

        var result = await systemd.RunAsync(["stop", "getty@tty1.service"], TestContext.Current.CancellationToken);

        // §2.7's browser stage stops and starts the getty through this type, not through
        // ProcessResult. A result that could not carry the flag would leave those two calls unable
        // to tell "systemd said no" from "systemd never answered".
        Assert.True(result.TimedOut);
        Assert.False(result.Succeeded);

        var thrown = Assert.Throws<ProcessTimeoutException>(() => ProcessTimeoutException.ThrowIfTimedOut(result));
        Assert.Contains("systemctl stop getty@tty1.service", thrown.Message, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', thrown.Message);

        // And an answer that arrived is passed straight through, so nothing that works changes.
        var answered = new SystemControlResult(true, "done");
        Assert.Equal(answered, ProcessTimeoutException.ThrowIfTimedOut(answered));
    }

    /// <summary>
    /// A runner on which every command is stopped for running past its deadline.
    /// </summary>
    /// <remarks>
    /// It builds a real <see cref="ProcessResult.DeadlineExceeded"/>, so what the tests read is the
    /// same sentence a frame would put on its own screen rather than a stand-in for it.
    /// </remarks>
    private sealed class TimingOutRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken) =>
            RunAsync(executable, arguments, ProcessDeadline.Local, cancellationToken);

        public Task<ProcessResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            TimeSpan deadline,
            CancellationToken cancellationToken) =>
            Task.FromResult(ProcessResult.DeadlineExceeded(
                executable,
                arguments,
                deadline,
                standardOutput: string.Empty,
                standardError: string.Empty,
                treeKilled: true));
    }

    /// <summary>A runner that does not answer until it is let go.</summary>
    private sealed class BlockingRunner(SemaphoreSlim release) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken) =>
            RunAsync(executable, arguments, ProcessDeadline.Array, cancellationToken);

        public async Task<ProcessResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            TimeSpan deadline,
            CancellationToken cancellationToken)
        {
            await release.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new ProcessResult(0, string.Empty, string.Empty);
        }
    }

    /// <summary>What one call site asked for.</summary>
    private readonly record struct RecordedCall(string Executable, string Line, TimeSpan Deadline);

    /// <summary>
    /// A runner that records what each call site asked for.
    /// </summary>
    /// <remarks>
    /// <b>It overrides the deadline-bearing overload</b>, which is the arrangement that makes "did
    /// this call site choose the right bound?" an assertion rather than a code review. A double that
    /// only implemented the older overload would see the deadline discarded by the interface's
    /// default and could never tell a right choice from no choice at all.
    /// </remarks>
    private sealed class DeadlineRecordingRunner : IProcessRunner
    {
        /// <summary>
        /// What a call site that has not chosen a deadline records as.
        /// </summary>
        /// <remarks>
        /// A value no real call site uses, so a test asserting a deadline fails loudly rather than
        /// quietly matching whatever a transitional overload happens to pass.
        /// </remarks>
        private static readonly TimeSpan Unchosen = TimeSpan.FromTicks(1);

        public List<RecordedCall> Calls { get; } = [];

        public Dictionary<string, ProcessResult> Answers { get; } = new(StringComparer.Ordinal);

        public List<TimeSpan> Deadlines => Calls.ConvertAll(call => call.Deadline);

        public Task<ProcessResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken) =>
            RunAsync(executable, arguments, Unchosen, cancellationToken);

        public Task<ProcessResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            TimeSpan deadline,
            CancellationToken cancellationToken)
        {
            var line = ProcessResultLine(executable, arguments);
            Calls.Add(new RecordedCall(executable, line, deadline));

            return Task.FromResult(Answers.TryGetValue(line, out var scripted)
                ? scripted
                : new ProcessResult(0, string.Empty, string.Empty));
        }

        private static string ProcessResultLine(string executable, IReadOnlyList<string> arguments) =>
            arguments.Count == 0 ? executable : executable + " " + string.Join(' ', arguments);
    }

    // ---- the process shapes, per platform -------------------------------------------------
    //
    // The suite's gate runs on the workstation, which is Windows; the agent runs on a frame, which
    // is Linux. Both branches are written because the shapes are the same idea in two dialects, and
    // only the workstation half has been executed — the frame half is unverified and says so here
    // rather than in a commit message somebody has to go and find.

    private static string Shell => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe")
        : "/bin/sh";

    /// <summary>A command that answers at once.</summary>
    private static (string Executable, string[] Arguments) Echo(string what) =>
        OperatingSystem.IsWindows()
            ? (Shell, ["/c", "echo " + what])
            : (Shell, ["-c", "echo " + what]);

    /// <summary>What the call answers, or a failure that says it never came back.</summary>
    private static Task<ProcessResult> AnswerOf(Task<ProcessResult> run) =>
        run.WaitAsync(Patience.Limit, TestContext.Current.CancellationToken);

    /// <summary>Waits for <paramref name="pid"/> to stop existing.</summary>
    private static Task<bool> GoneAsync(int pid) => Patience.UntilAsync(() => NameOf(pid) is null);

    /// <summary>Waits until the shell that started <paramref name="pid"/> has gone.</summary>
    /// <remarks>
    /// Windows goes on naming a parent that has exited; Linux hands the orphan to another process. In
    /// both, what is recorded as its parent is then no longer a running shell.
    /// </remarks>
    private static Task<bool> OrphanedAsync(int pid) => Patience.UntilAsync(() =>
        !string.Equals(
            NameOf(ParentOf(pid)),
            Path.GetFileNameWithoutExtension(Shell),
            StringComparison.OrdinalIgnoreCase));

    /// <summary>What a running process is called, or null when there is none by that number.</summary>
    private static string? NameOf(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited ? null : process.ProcessName;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static int ParentOf(int pid)
    {
        if (!OperatingSystem.IsWindows())
        {
            // The fourth field, counted from after the name, which is in brackets and may hold spaces.
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            return int.Parse(stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[1], CultureInfo.InvariantCulture);
        }

        // PROCESS_BASIC_INFORMATION: six fields the size of a pointer, of which the last is the parent.
        using var process = Process.GetProcessById(pid);
        var information = new IntPtr[6];
        Assert.Equal(0, NtQueryInformationProcess(
            process.Handle,
            processInformationClass: 0,
            information,
            information.Length * IntPtr.Size,
            out _));

        return (int)information[5];
    }

    [DllImport("ntdll.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        [Out] IntPtr[] processInformation,
        int processInformationLength,
        out int returnLength);

    /// <summary>
    /// A command that hangs and cannot fail on its way there, under a name nothing else on this
    /// machine has.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Not <c>ping</c>, and the reason is measured rather than stylistic.</b> <c>ping -n 300</c>
    /// is the usual Windows sleeper, but it needs the IP helper driver and a socket, and under a
    /// loaded parallel test run it occasionally fails to get one and exits in under a second. That
    /// reads to these tests as "the deadline never fired", which is the opposite of what happened,
    /// and it flaked two of them. <c>waitfor</c> waits on a named signal that is never sent: no
    /// socket, no console, no driver, nothing to fail at.
    /// </para>
    /// <para>
    /// <b>A copy of it under a name of its own, and a signal of its own.</b> These tests find the
    /// process they started by its name. Under the name everybody has, the suite running in a second
    /// checkout at the same moment was found as well: its processes were waited for here, and swept
    /// here while it still needed them. And <c>waitfor</c> refuses a signal that somebody on the
    /// machine is already waiting for, so the second suite's sleeper did not sleep at all.
    /// </para>
    /// </remarks>
    private sealed class Sleeper : IDisposable
    {
        private readonly TempWorkspace _workspace = new();
        private readonly string _name = $"flsleep{Guid.NewGuid():n}"[..15];
        private readonly string _path;

        public Sleeper()
        {
            var original = OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "waitfor.exe")
                : "/bin/sleep";

            _path = Path.Combine(_workspace.Root, OperatingSystem.IsWindows() ? _name + ".exe" : _name);
            File.Copy(original, _path);
        }

        private string Line => OperatingSystem.IsWindows() ? $"{_path} /t 300 {_name}" : $"{_path} 300";

        /// <summary>A command that hangs, with no children of its own.</summary>
        public (string Executable, string[] Arguments) Hang() =>
            (_path, OperatingSystem.IsWindows() ? ["/t", "300", _name] : ["300"]);

        /// <summary>A command that says something and then hangs.</summary>
        public (string Executable, string[] Arguments) SaysThenHangs(string what) =>
            OperatingSystem.IsWindows()
                ? (Shell, ["/c", $"echo {what}&" + Line])
                : (Shell, ["-c", $"echo {what}; {Line}"]);

        /// <summary>A command that hangs while a child of its own also runs.</summary>
        public (string Executable, string[] Arguments) LiveGrandchild() =>
            OperatingSystem.IsWindows()
                ? (Shell, ["/c", Line])
                : (Shell, ["-c", $"{Line} & wait"]);

        /// <summary>A command that exits at once, leaving a process holding the pipe.</summary>
        /// <remarks>
        /// One generation further away on Windows. There the kill still finds the children of a
        /// process that has exited, and with the orphan killed the pipe closes by itself: nothing
        /// would be left of what the test is about. Behind a second shell that has exited as well it
        /// is out of reach.
        /// </remarks>
        public (string Executable, string[] Arguments) OrphanedGrandchild() =>
            OperatingSystem.IsWindows()
                ? (Shell, ["/c", "start /b cmd /c start /b " + Line])
                : (Shell, ["-c", $"{Line} &"]);

        /// <summary>Waits for the sleeper to be running, and says which process it is.</summary>
        public async Task<int> StartedAsync()
        {
            int[] running = [];
            Assert.True(
                await Patience.UntilAsync(() => (running = Running()).Length > 0),
                "the command never started the process this test is about");
            return Assert.Single(running);
        }

        /// <summary>Ends whatever of it is still running, and takes the copy away.</summary>
        /// <remarks>
        /// The cancellation test leaves one behind <i>by design</i>: the runner deliberately does not
        /// kill a tree it was cancelled out of, because doing so would kill an <c>apt</c>
        /// mid-transaction on every agent shutdown.
        /// </remarks>
        public void Dispose()
        {
            foreach (var pid in Running())
            {
                try
                {
                    using var process = Process.GetProcessById(pid);
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(Patience.Limit);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
                {
                    // Already gone.
                }
            }

            _workspace.Dispose();
        }

        private int[] Running()
        {
            var processes = Process.GetProcessesByName(_name);
            try
            {
                return [.. processes.Select(process => process.Id)];
            }
            finally
            {
                Array.ForEach(processes, process => process.Dispose());
            }
        }
    }
}
