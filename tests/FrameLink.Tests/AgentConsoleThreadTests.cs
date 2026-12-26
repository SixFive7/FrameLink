using FrameLink.Agent.Hosting;
using FrameLink.Agent.Stage;
using FrameLink.Agent.State;

namespace FrameLink.Tests;

/// <summary>
/// The text screen draws on a thread of its own, so a screen that does not take its bytes holds up
/// the drawing and nothing else.
/// </summary>
/// <remarks>
/// The terminal in these tests stops inside a write until the test lets it go, and says so when it
/// gets there. Nothing here sleeps: the time limits are what ends a test that has already failed,
/// and the two short ones are waits that can only run out, because what they wait for is held by the
/// test itself.
/// </remarks>
public sealed class AgentConsoleThreadTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void A_screen_that_does_not_take_a_frame_holds_up_nobody_who_has_news()
    {
        using var terminal = new StuckTerminal();
        var hub = new AgentStatusHub(AgentStatusFactory.Starting());
        using var stage = new ConsoleStage(terminal, hub, new ManualClock()) { CloseWait = Patience.Limit };

        stage.Paint();
        Assert.True(terminal.Entered.Wait(Patience.Limit, Token), "the screen should have been given a frame");
        Assert.Equal(0, terminal.Taken);

        for (var attempt = 1; attempt <= 100; attempt++)
        {
            hub.Publish(status => status with { Attempt = attempt });
            stage.Paint();
        }

        Assert.Equal(0, terminal.Taken);
        Assert.Equal(100, hub.Current.Attempt);

        terminal.LetGo.Set();
    }

    [Fact]
    public async Task Every_write_and_the_close_happen_on_the_screens_own_thread()
    {
        var terminal = new ThreadRecordingTerminal();
        var stage = new ConsoleStage(terminal, new AgentStatusHub(AgentStatusFactory.Starting()), new ManualClock())
        {
            CloseWait = Patience.Limit,
        };

        await stage.PaintAsync();
        await stage.PaintAsync();
        stage.Dispose();

        // Two frames, the cursor, and the close.
        Assert.Equal(4, terminal.Threads.Count);
        var (_, borrowed) = Assert.Single(terminal.Threads.Distinct());
        Assert.False(borrowed, "a write that never returns must not hold a thread of the pool");
    }

    [Fact]
    public async Task A_frame_that_does_not_come_back_is_reported_while_it_is_still_out()
    {
        // A refusal announces itself. This one does not, so the loop has to notice that nothing has
        // happened, and the Fleet Manager is the only surface left to say it on.
        using var terminal = new StuckTerminal();
        var log = new RecordingLog();
        var hub = new AgentStatusHub(AgentStatusFactory.Starting());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);

        using var stage = new ConsoleStage(terminal, hub, new SystemAgentClock(), StaticDisplayProbe.Visible, log)
        {
            StuckAfter = TimeSpan.FromMilliseconds(50),
            CloseWait = Patience.Limit,
        };

        var dark = Signal();
        var seenAgain = Signal();

        using var subscription = hub.Subscribe(status =>
        {
            if (status.ConsoleVisibility is { Visible: false })
            {
                dark.TrySetResult();
            }
            else if (dark.Task.IsCompleted)
            {
                seenAgain.TrySetResult();
            }
        });

        var running = stage.RunAsync(stop.Token);

        await dark.Task.WaitAsync(Patience.Limit, Token);

        Assert.Equal(0, terminal.Taken);
        Assert.False(stage.CanWrite);
        Assert.Contains("one frame has not been taken", hub.Current.ConsoleVisibility!.Value.Reason, StringComparison.Ordinal);
        Assert.False(running.IsCompleted, "a stuck screen must not end the loop");

        terminal.LetGo.Set();
        await seenAgain.Task.WaitAsync(Patience.Limit, Token);

        await stop.CancelAsync();
        await running.WaitAsync(Patience.Limit, Token);

        Assert.Contains("takes output again", log.Transcript, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Letting_go_of_a_stuck_screen_does_not_hold_up_a_restart()
    {
        using var terminal = new StuckTerminal();
        var log = new RecordingLog();
        var stage = new ConsoleStage(
            terminal,
            new AgentStatusHub(AgentStatusFactory.Starting()),
            new ManualClock(),
            StaticDisplayProbe.Visible,
            log)
        {
            CloseWait = TimeSpan.FromMilliseconds(50),
        };

        stage.Paint();
        Assert.True(terminal.Entered.Wait(Patience.Limit, Token), "the screen should have been given a frame");

        stage.Dispose();

        Assert.Equal(0, terminal.Taken);
        Assert.False(terminal.Closed.Task.IsCompleted);
        Assert.Contains("did not let go", log.Transcript, StringComparison.Ordinal);

        // And the thread that was left behind still closes the screen if it ever gets out.
        terminal.LetGo.Set();
        await terminal.Closed.Task.WaitAsync(Patience.Limit, Token);
    }

    [Fact]
    public void What_was_published_last_is_on_the_screen_before_the_screen_is_let_go()
    {
        // The news travels to the screen beside the thread that published it, so a stop that follows
        // at once can overtake it. A frame that stops says why in its last state.
        var terminal = new MemoryTerminal();
        var hub = new AgentStatusHub(AgentStatusFactory.Starting());
        var stage = new ConsoleStage(terminal, hub, new ManualClock()) { CloseWait = Patience.Limit };

        hub.Publish(status => status with { Attempt = 77 });
        stage.Dispose();

        Assert.Contains("Attempt 77", AnsiText.Strip(terminal.Frames[^2]), StringComparison.Ordinal);
        Assert.Contains(Ansi.ShowCursor, terminal.Frames[^1], StringComparison.Ordinal);
        Assert.True(terminal.IsDisposed);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A console whose writes do not return until the test says so.</summary>
    private sealed class StuckTerminal : ITerminal
    {
        private int _taken;

        public ManualResetEventSlim Entered { get; } = new(false);

        public ManualResetEventSlim LetGo { get; } = new(false);

        public TaskCompletionSource Closed { get; } = Signal();

        /// <summary>How many writes have returned.</summary>
        public int Taken => Volatile.Read(ref _taken);

        public int Columns => 80;

        public int Rows => 25;

        public bool SizeIsKnown => true;

        public bool SupportsColour => false;

        public void Write(string text)
        {
            Entered.Set();
            LetGo.Wait(Patience.Limit);
            Interlocked.Increment(ref _taken);
        }

        // The stage and the test both close it. The signals are not taken down, because a thread
        // that was left behind may still be on its way through them.
        public void Dispose() => Closed.TrySetResult();
    }

    /// <summary>A console that remembers which thread did what to it.</summary>
    private sealed class ThreadRecordingTerminal : ITerminal
    {
        public List<(int Id, bool FromThePool)> Threads { get; } = [];

        public int Columns => 80;

        public int Rows => 25;

        public bool SizeIsKnown => true;

        public bool SupportsColour => false;

        public void Write(string text) => Note();

        public void Dispose() => Note();

        private void Note() => Threads.Add((Environment.CurrentManagedThreadId, Thread.CurrentThread.IsThreadPoolThread));
    }
}
