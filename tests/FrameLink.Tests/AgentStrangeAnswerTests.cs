using System.Net;
using System.Security.Cryptography;
using FrameLink.Agent;
using FrameLink.Agent.Kiosk;
using FrameLink.Agent.Reconcile;
using FrameLink.Agent.Resources;
using FrameLink.Agent.State;
using FrameLink.Agent.Update;
using FrameLink.Protocol;

namespace FrameLink.Tests;

/// <summary>
/// <b>Whatever answers at the server's address, or does not, the agent goes on</b> (decision 104).
/// </summary>
/// <remarks>
/// A loop of the agent that ends restarts the frame, and three of those restarts stop it for good. So
/// an answer nobody expected may cost one look and never a loop.
/// </remarks>
public sealed class AgentStrangeAnswerTests
{
    private const string Running = "1.0";

    private static readonly Uri Public = new("https://framelink.example.org/");
    private static readonly Uri AtHome = new("http://10.0.0.2:8080/");
    private static readonly byte[] Program = [1, 2, 3];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // -------------------------------------------------------------------------------------------
    // Strange answers
    // -------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("text/html; charset=windows-1252")]
    [InlineData("text/html; charset=iso-8859-15")]
    [InlineData("text/html; charset=utf8")]
    [InlineData("text/html; charset=utf-8")]
    [InlineData("application/json")]
    public async Task A_page_of_something_else_at_the_address_ends_neither_the_pass_nor_the_hourly_check(string type)
    {
        // .NET knows no code page by the first three names and throws on them, where a page in utf-8
        // is merely not JSON.
        using var client = new HttpClient(new Answering(() =>
        {
            var page = new ByteArrayContent("<html>welcome to the hotel</html>"u8.ToArray());
            page.Headers.TryAddWithoutValidation("Content-Type", type);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = page };
        }));

        using var card = new TemporaryStore();
        var memory = new AgentMemory(card.Store, new RecordingLog(), new ManualClock());
        memory.RememberServedVersion(Running, Running);

        using var updates = Updates(new HttpReleaseSource(client, new RecordingLog()), memory: memory);
        using var frame = new ReconcileHarness(new AgentVersionResource(Running, updates));

        Assert.Equal(PassResult.Converged, (await frame.PassAsync()).Result);
        Assert.Equal(UpdateOutcome.Unreachable, await updates.CheckOnceAsync(Token));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_release_without_a_name_is_no_answer(string version)
    {
        var server = new Serving { [Public] = () => Release(version) };
        using var updates = Updates(server);

        Assert.Null((await updates.AskAsync(Token)).Version);
        Assert.Equal(UpdateOutcome.Unreachable, await updates.CheckOnceAsync(Token));
    }

    [Fact]
    public async Task A_download_that_ends_in_something_unexpected_costs_one_check()
    {
        var server = new Serving
        {
            [Public] = () => Release("2.0"),
            Body = () => throw new InvalidOperationException("nobody expected this"),
        };

        var hub = new AgentStatusHub(AgentStatusFactory.Green());
        using var updates = Updates(server, hub: hub);

        Assert.Equal(UpdateOutcome.Unreachable, await updates.CheckOnceAsync(Token));
        Assert.Null(hub.Current.UpdateProgress);
    }

    [Fact]
    public async Task A_strange_answer_to_a_download_inside_a_repair_is_a_download_that_did_not_come()
    {
        using var client = new HttpClient(new Answering(
            () => throw new InvalidOperationException("nobody expected this")));

        Assert.Null(await new HttpKioskDownload(client, new RecordingLog()).OpenAsync(Public, Token));
        Assert.Null(await new HttpXvfHostDownload(client, new RecordingLog()).OpenAsync(Public, Token));
    }

    [Fact]
    public async Task A_kiosk_download_that_stops_half_way_does_not_hold_the_pass_for_ever()
    {
        // The client's own time limit ends when the headers are in, so nothing else stops this.
        using var card = new TemporaryStore();
        Directory.CreateDirectory(card.Root);

        var installer = new KioskInstaller(
            Path.Combine(card.Root, "kiosk", KioskProcess.BinaryName),
            new Stalled(),
            new RecordingPermissions(),
            new RecordingLog())
        {
            FetchDeadline = TimeSpan.FromMilliseconds(20),
        };

        Assert.Equal(
            KioskInstallResult.Unreachable,
            await installer.InstallAsync(Token).WaitAsync(Patience.Limit, Token));
        Assert.Empty(Directory.EnumerateFiles(card.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_control_tool_download_that_stops_half_way_does_not_hold_the_pass_for_ever()
    {
        using var files = new TemporaryFiles();
        files.Seed("/opt/fl/something-else", "here already");

        var fetched = await VerifiedFetch.IntoAsync(
            files.Files,
            new Stalled(),
            new RecordingLog(),
            Public,
            "/opt/fl/xvf_host",
            new string('a', 64),
            1000,
            UnixFileMode.UserRead,
            Token,
            deadline: TimeSpan.FromMilliseconds(20)).WaitAsync(Patience.Limit, Token);

        Assert.Equal(VerifiedFetchResult.Unreachable, fetched);
        Assert.False(files.Files.FileExists("/opt/fl/xvf_host"));
        Assert.False(files.Files.FileExists("/opt/fl/xvf_host" + VerifiedFetch.StagingSuffix));
    }

    // -------------------------------------------------------------------------------------------
    // Every address of the server
    // -------------------------------------------------------------------------------------------

    public static TheoryData<string> WaysToSayNothing => ["nothing", "throws", "never answers", "a strange page"];

    [Theory]
    [MemberData(nameof(WaysToSayNothing))]
    public async Task The_next_address_is_asked_when_one_gives_nothing_that_can_be_used(string how)
    {
        // A frame in the house of its own server often cannot reach the public address, while the live
        // connection is up over the other one.
        var server = new Serving
        {
            [Public] = () => how switch
            {
                "throws" => throw new InvalidOperationException("nobody expected this"),
                "a strange page" => Release(string.Empty),
                _ => null,
            },
            [AtHome] = () => Release("2.0"),
            Silent = how == "never answers" ? Public : null,
        };

        var restart = new RecordingRestart();
        using var updates = Updates(server, restart: restart, addresses: [Public, AtHome]);

        Assert.Equal("2.0", (await updates.AskAsync(Token)).Version);
        Assert.Equal([Public, AtHome], server.Asked);

        // The program comes from the address that answered.
        Assert.Equal(UpdateOutcome.Applied, await updates.CheckOnceAsync(Token));
        Assert.Equal([AtHome], server.Downloaded);
        Assert.Single(restart.Requests);
    }

    [Fact]
    public async Task The_first_address_that_answers_is_the_only_one_asked()
    {
        var server = new Serving
        {
            [Public] = () => Release(Running),
            [AtHome] = () => Release("2.0"),
        };

        using var updates = Updates(server, addresses: [Public, AtHome]);

        Assert.Equal(Running, (await updates.AskAsync(Token)).Version);
        Assert.Equal([Public], server.Asked);
    }

    // -------------------------------------------------------------------------------------------
    // The same program under another name
    // -------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_program_that_is_running_is_agreed_upon_whatever_the_server_calls_it()
    {
        // A server whose image was built without its version file serves a name its own program does
        // not report. By the name alone the frame fetched the program it already ran, restarted into
        // it and found the same difference again.
        using var card = new TemporaryStore();
        var memory = new AgentMemory(card.Store, new RecordingLog(), new ManualClock());
        var server = new Serving { [Public] = () => Release("0.0.0+039058c6f2c0") };
        var hub = new AgentStatusHub(AgentStatusFactory.Green());
        var restart = new RecordingRestart();
        var agreed = 0;

        using var updates = Updates(
            server,
            hub: hub,
            restart: restart,
            memory: memory,
            running: () => Sha256Of(Program),
            onAgreement: () => agreed++);

        using var frame = new ReconcileHarness(new AgentVersionResource(Running, updates));

        Assert.Equal(PassResult.Converged, (await frame.PassAsync()).Result);
        Assert.Equal(UpdateOutcome.AlreadyMatching, await updates.CheckOnceAsync(Token));

        Assert.Empty(server.Downloaded);
        Assert.Empty(restart.Requests);
        Assert.True(updates.AgreementStands);
        Assert.Equal(2, agreed);

        // The live connection hands over the server's own name for it, which is the same agreement.
        server[Public] = () => null;
        hub.Publish(status => status with { Connected = true, ServedAgentVersion = "0.0.0+039058c6f2c0" });

        Assert.Equal(Running, (await updates.AskAsync(Token)).Version);
    }

    [Fact]
    public async Task Another_program_under_another_name_is_still_an_update()
    {
        var server = new Serving { [Public] = () => Release("2.0") };
        var restart = new RecordingRestart();
        using var updates = Updates(server, restart: restart, running: () => new string('a', 64));

        Assert.Equal(UpdateOutcome.Applied, await updates.CheckOnceAsync(Token));
        Assert.Single(restart.Requests);
    }

    [Fact]
    public void The_agent_knows_the_digest_of_the_program_it_is()
    {
        // On a frame this goes through the kernel's own link to the running program, because the path
        // names the next one as soon as an update is in place. Here it is the program under test.
        var program = OperatingSystem.IsLinux() ? "/proc/self/exe" : Environment.ProcessPath!;

        Assert.Equal(Sha256Of(File.ReadAllBytes(program)), AgentBuild.ExecutableSha256());
    }

    private static string Sha256Of(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static AgentRelease Release(string version) => new()
    {
        Version = version,
        RuntimeIdentifier = "linux-arm64",
        Sha256 = Sha256Of(Program),
        SizeBytes = Program.Length,
        Url = "/agent/binary",
    };

    private static UpdateService Updates(
        IReleaseSource server,
        AgentStatusHub? hub = null,
        RecordingRestart? restart = null,
        AgentMemory? memory = null,
        Func<string?>? running = null,
        Action? onAgreement = null,
        IReadOnlyList<Uri>? addresses = null) => new(
            server,
            new RecordingBinarySwap(),
            new ManualClock(),
            hub ?? new AgentStatusHub(AgentStatusFactory.Green()),
            restart ?? new RecordingRestart(),
            new RecordingLog(),
            () => addresses ?? [Public],
            Running,
            "linux-arm64")
        {
            Memory = memory,
            RunningSha256 = running,
            OnAgreement = onAgreement,
            AnswerDeadline = TimeSpan.FromMilliseconds(20),
        };

    /// <summary>One answer per address, asked afresh every time.</summary>
    private sealed class Serving : Dictionary<Uri, Func<AgentRelease?>>, IReleaseSource
    {
        public Func<Stream?> Body { get; init; } = () => new MemoryStream(Program, writable: false);

        /// <summary>The address that takes the question and never says anything.</summary>
        public Uri? Silent { get; init; }

        public List<Uri> Asked { get; } = [];

        public List<Uri> Downloaded { get; } = [];

        public async Task<AgentRelease?> GetReleaseAsync(
            Uri endpoint,
            string runtimeIdentifier,
            CancellationToken cancellationToken)
        {
            Asked.Add(endpoint);

            if (endpoint == Silent)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return this[endpoint]();
        }

        public Task<Stream?> DownloadAsync(Uri endpoint, AgentRelease release, CancellationToken cancellationToken)
        {
            Downloaded.Add(endpoint);
            return Task.FromResult(Body());
        }
    }

    private sealed class Answering(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(answer());
    }

    /// <summary>A server that sends its headers and then nothing.</summary>
    private sealed class Stalled : IKioskDownload, IXvfHostDownload
    {
        public Task<Stream?> OpenAsync(Uri url, CancellationToken cancellationToken) =>
            Task.FromResult<Stream?>(new Nothing());

        private sealed class Nothing : MemoryStream
        {
            public override async ValueTask<int> ReadAsync(
                Memory<byte> buffer,
                CancellationToken cancellationToken = default)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }
        }
    }
}
