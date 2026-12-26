using System.Text.RegularExpressions;

namespace FrameLink.Tests;

/// <summary>
/// <b>What the host connects, and what a frame silently loses when it does not.</b>
/// </summary>
/// <remarks>
/// <c>AgentHost.RunAsync</c> puts the agent together against real Linux surfaces and cannot be built
/// here, so every other test connects its own parts and stays green when the host forgets to. This
/// reads the file, as the firmware's own wiring test does, and each line stands beside what goes
/// wrong without it. Comments are left out first, so that a line which is only mentioned does not
/// count, and so is how the lines are broken.
/// </remarks>
public sealed partial class AgentHostWiringTests
{
    private static readonly string Host = WithoutComments(File.ReadAllText(Path.Combine(
        GuiFreshnessTests.RepositoryRoot(), "src", "FrameLink.Agent", "AgentHost.cs")));

    [Theory]
    [InlineData("Memory = memory,", "a frame forgets across a power cut which version it had agreed on")]
    [InlineData(
        "OnAgreement = () => journal.Settle(AgentVersionResource.ResourceName),",
        "a frame that stopped over failed updates stays stopped after one that worked")]
    [InlineData("updates.NoteArrival();", "the same, when the new version has just started and no server answers")]
    [InlineData("memory.Adopted += allowance.StartMeasuring;", "a first installation has nothing to measure its progress against")]
    [InlineData(
        "AgentLoopFailures.NoteProgress(journal, reconcileOptions, allowance, inOrder, _log);",
        "an installation that is getting on is counted as one that is not")]
    [InlineData("Page = () => browserStage,", "a page that shows nothing is never noticed")]

    // Decision 104, one line per repair.
    [InlineData("() => hub.Current.Endpoints, AgentBuild.Version,", "an update is only looked for at the server's first address")]
    [InlineData("RunningSha256 = AgentBuild.ExecutableSha256,", "the same program under another name is fetched for ever")]
    [InlineData(
        "TakeDown = () => apt.Changing ?? flashWindow.GoDown(\"This frame is about to restart into new software\"),",
        "an update can cut off a firmware write, or a package half installed")]
    [InlineData("Updating = () => hub.Current.UpdateProgress is not null,", "a write begins under an update that ends in a restart")]
    [InlineData(
        "new RebootHold( rebootFloor, () => flashWindow.GoDown(\"This frame is about to restart\"), patience, flashWindow.StayUp);",
        "a write begins while the loop is restarting the frame")]
    [InlineData(
        "GoDown = verb => flashWindow.GoDown($\"Somebody asked this frame to {PowerVerbs.Describe(verb)}\"),",
        "a write begins after somebody pressed restart or shut down")]
    [InlineData("StayUp = flashWindow.StayUp,", "a restart that systemd refused keeps every write away")]
    [InlineData(
        "First = () => arrayFlash?.YesStands == true ? ArrayFlashWriteResource.ResourceName : null,",
        "a yes is lost when another repair restarts the frame first")]
    [InlineData(
        "new KioskPhotoRefresh( kiosk.OfflineCachePath, () => kiosk.Port, new HttpKioskDownload(http, _log), _clock, _log);",
        "the slideshow keeps its first photos for ever")]
    [InlineData(
        "photos.RunAsync(shutdown.Token)), new(\"immich-kiosk\",",
        "the same, or Kiosk starts before the photos that a power cut left hidden are back")]

    // Decision 107, the same.
    [InlineData("Packages = apt,", "the restart into a new version cuts off the package the loop is installing")]
    [InlineData(
        "new SystemRebootBoundary(new SystemdControl(), _log, patience, shutdownLock.ReasonAsync),",
        "a restart that apt holds up is not asked for again, or nobody hears why")]
    [InlineData(
        "hub.Publish(status => status with { RestartWaits = wait?.Line });",
        "the screen of a frame that waits for its restart does not say so")]
    [InlineData("() => shutdownLock.TooLong);", "a second repair behind the same lock advises to leave the plug alone")]
    [InlineData(
        "TooLong = () => shutdownLock.TooLong || patience.TooLong,",
        "a press over a lock that never goes is answered with a few minutes, every time")]
    [InlineData(
        "_ = outbox.EventAsync(wait.ToEvent(identity.DeviceId, _clock.UtcNow), shutdown.Token).AsTask();",
        "a restart that never comes reaches nobody")]
    [InlineData("Locked = shutdownLock.ReasonAsync,", "a button does nothing while software is being installed")]
    [InlineData(
        "Standing = refusal => hub.Publish(status => status with { PressRefused = refusal?.Line }),",
        "the person at the frame is not told why the button did nothing")]
    [InlineData(
        "Drifted = ReconcileLoop.HasOpenRepairs(left, new ReconcileOptions().AttemptBudget),",
        "a frame that restarts halfway a repair says that everything is working")]
    [InlineData("why, _log, shutdown.Token)", "an agent whose restart has to wait cannot be stopped")]
    public void The_host_makes_this_connection(string line, string without) =>
        Assert.True(
            Host.Contains(line, StringComparison.Ordinal),
            $"AgentHost no longer has '{line}'. Without it {without}.");

    [Fact]
    public void A_connection_that_is_only_mentioned_is_not_one()
    {
        const string source = "    // Memory = memory,\n    StandDown = () =>\n        window.Reason,\n";

        Assert.Equal("StandDown = () => window.Reason,", WithoutComments(source).Trim());
    }

    private static string WithoutComments(string source) => Space().Replace(Comment().Replace(source, string.Empty), " ");

    [GeneratedRegex(@"^\s*//.*$", RegexOptions.Multiline)]
    private static partial Regex Comment();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();
}
