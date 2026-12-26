using System.Net;
using System.Security.Cryptography;
using FrameLink.Control;
using FrameLink.Control.Updates;
using FrameLink.Protocol;
using Microsoft.Extensions.Logging.Abstractions;

namespace FrameLink.Tests;

/// <summary>
/// The versionless update feed of §2.8 and §4.2.
/// </summary>
/// <remarks>
/// This is §1.2 principle 4 made observable: the Fleet Manager <i>is</i> the feed, so agent
/// version is a function of server version and the wire protocol always matches.
/// </remarks>
public sealed class ControlReleaseFeedTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void The_metadata_describes_the_bytes_on_disk()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.WriteAgentBinary("linux-arm64", "the agent binary 1.2.3", version: "1.2.3");
        var catalog = NewCatalog(workspace);

        var release = catalog.TryGet("linux-arm64");

        Assert.NotNull(release);
        Assert.Equal("linux-arm64", release.RuntimeIdentifier);
        Assert.Equal(new FileInfo(path).Length, release.SizeBytes);
        Assert.Equal(
            Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))),
            release.Sha256);
        Assert.Equal("/agent/binary/linux-arm64", release.Url);
    }

    [Theory]
    [InlineData("0.3.1+a1b2c3d", "0.3.1+a1b2c3d", true)]
    [InlineData("1.2.3", "1.2.3", true)]
    [InlineData("1.2.3", "1.2.3\n", true)] // written by a person with an editor
    [InlineData("0.3.1+a1b2c3d", null, false)] // no version file
    [InlineData("0.3.1+a1b2c3d", " \n", false)] // an empty one
    [InlineData("0.3.1+a1b2c3d", "0.3.1+fffffff", false)] // the one of another build
    [InlineData("0.3.1+a1b2c3d.dirty", "0.3.1+a1b2c3d", false)] // the program reports more than that
    [InlineData("1.2.3+a1b2c3d", "1.2.3", false)]
    public void A_version_is_served_only_when_it_is_the_programs_own(string reported, string? declared, bool served)
    {
        // An agent fetches the served build when the served name is not its own. With a name that the
        // served build does not have it never gets there. An agent from before decision 104 goes by the
        // name alone, and 50 starts of it were 50 restarts.
        using var workspace = new TempWorkspace();
        workspace.WriteAgentBinary("linux-arm64", $"code \u001c{reported}\u0010 more code", declared);

        Assert.Equal(served ? reported : null, NewCatalog(workspace).TryGet("linux-arm64")?.Version);
    }

    [Fact]
    public void A_version_file_that_is_put_right_is_noticed_although_the_program_did_not_change()
    {
        // The build writes the program first and its version after it, so the first look can come
        // between the two.
        using var workspace = new TempWorkspace();
        var path = workspace.WriteAgentBinary("linux-arm64", "the agent binary 1.2.3");
        var catalog = NewCatalog(workspace);
        Assert.Null(catalog.TryGet("linux-arm64"));

        File.WriteAllText(path + ".version", "1.2.3");
        Assert.Equal("1.2.3", catalog.TryGet("linux-arm64")?.Version);

        // And the other way round: a build that is replaced takes its version with it.
        File.WriteAllText(path, "the next agent binary 1.2.4");
        Assert.Null(catalog.TryGet("linux-arm64"));
        File.WriteAllText(path + ".version", "1.2.4 ");
        Assert.Equal("1.2.4", catalog.TryGet("linux-arm64")?.Version);
    }

    [Fact]
    public void A_version_file_that_could_not_be_read_just_now_is_read_again()
    {
        // One refused read used to be remembered as "no agent" until the file changed or the server
        // was started again (decision 106).
        using var workspace = new TempWorkspace();
        var program = workspace.WriteAgentBinary("linux-arm64", "the agent binary 1.2.3");
        File.WriteAllText(program + ".version", "1.2.3");
        var catalog = NewCatalog(workspace);

        using (File.Open(program + ".version", FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Null(catalog.TryGetDefault());
        }

        Assert.Equal("1.2.3", catalog.TryGetDefault()?.Version);
    }

    [Fact]
    public void Nothing_is_served_for_a_runtime_identifier_with_no_build()
    {
        using var workspace = new TempWorkspace();
        workspace.WriteAgentBinary("linux-arm64", "the agent binary 1.2.3", version: "1.2.3");

        Assert.Null(NewCatalog(workspace).TryGet("linux-x64"));
    }

    [Theory]
    [InlineData("../../../etc/passwd")]
    [InlineData("..")]
    [InlineData("linux/arm64")]
    [InlineData("LINUX-ARM64")]
    [InlineData("")]
    public void A_runtime_identifier_can_never_escape_the_release_directory(string runtimeIdentifier)
    {
        using var workspace = new TempWorkspace();
        var catalog = NewCatalog(workspace);

        // The value arrives in a URL on an unauthenticated route and is concatenated into a
        // filesystem path, so this is the test that keeps it a 404 rather than a disclosure.
        Assert.Null(catalog.TryGet(runtimeIdentifier));
        Assert.Null(catalog.ResolveBinaryPath(runtimeIdentifier));
    }

    [Fact]
    public void A_flat_layout_is_served_as_readily_as_a_nested_one()
    {
        using var workspace = new TempWorkspace();
        File.WriteAllText(Path.Combine(workspace.ReleaseDirectory, "fl-agent-linux-x64"), "flat build 1.2.3");
        File.WriteAllText(Path.Combine(workspace.ReleaseDirectory, "fl-agent-linux-x64.version"), "1.2.3");

        Assert.NotNull(NewCatalog(workspace).TryGet("linux-x64"));
    }

    [Fact]
    public async Task The_feed_answers_without_any_authentication()
    {
        await using var server = await ControlServer.StartAsync("a-long-operator-passphrase-for-the-fleet");
        server.Workspace.WriteAgentBinary("linux-arm64", "the agent binary 0.3.1+a1b2c3d", version: "0.3.1+a1b2c3d");

        var metadata = await server.Client.GetAsync("/agent/release/linux-arm64", Token);
        var release = await metadata.ReadAsync(ProtocolJson.Default.AgentRelease);
        var binary = await server.Client.GetAsync(release.Url, Token);
        var bytes = await binary.Content.ReadAsByteArrayAsync(Token);

        // The one route an agent too old to speak the protocol must still be able to use to
        // repair itself, so it cannot depend on adoption, on a session, or on a version.
        Assert.Equal(HttpStatusCode.OK, metadata.StatusCode);
        Assert.Equal("0.3.1+a1b2c3d", release.Version);
        Assert.Equal(HttpStatusCode.OK, binary.StatusCode);
        Assert.Equal("the agent binary 0.3.1+a1b2c3d", System.Text.Encoding.UTF8.GetString(bytes));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), release.Sha256);
    }

    [Fact]
    public async Task An_unknown_runtime_identifier_is_a_readable_404()
    {
        await using var server = await ControlServer.StartAsync("a-long-operator-passphrase-for-the-fleet");

        var response = await server.Client.GetAsync("/agent/release/solaris-sparc", Token);
        var error = await response.ReadAsync(ControlJson.Default.ApiError);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("no-release", error.Error);
    }

    [Fact]
    public async Task An_unconfigured_server_still_serves_the_update_feed()
    {
        await using var server = await ControlServer.StartAsync(operatorPassword: null);
        server.Workspace.WriteAgentBinary("linux-arm64", "the agent binary 1.2.3", version: "1.2.3");

        var response = await server.Client.GetAsync("/agent/release/linux-arm64", Token);

        // Updates are capability only (§2.8) and the feed is out of band. An operator who has
        // not set a password yet must not also have a fleet that cannot update itself.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static AgentReleaseCatalog NewCatalog(TempWorkspace workspace) =>
        new(
            new ControlOptions { ReleaseDirectory = workspace.ReleaseDirectory },
            NullLogger<AgentReleaseCatalog>.Instance);
}
