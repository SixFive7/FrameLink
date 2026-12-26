extern alias starter;

using System.Diagnostics;
using System.Text.Json;
using FrameLink.Agent;
using FrameLink.Agent.Hosting;
using FrameLink.Agent.Link;
using FrameLink.Agent.Systemd;
using FrameLink.Agent.Update;
using FrameLink.Control.Imaging;
using FrameLink.Protocol;
using starter::FrameLink.Starter;
using AgentFlags = FrameLink.Agent.Discovery.InstallFlagEndpointSource;
using IMulticastQuery = starter::FrameLink.Agent.Discovery.IMulticastQuery;
using ITextFileReader = starter::FrameLink.Agent.Hosting.ITextFileReader;
using StarterProgram = starter::FrameLink.Starter.Program;

namespace FrameLink.Tests;

/// <summary>
/// What the starter and the agent it has never met expect of each other.
/// </summary>
/// <remarks>
/// <para>
/// <b>A card cannot be changed once it is in a frame.</b> Everything asserted here is therefore a
/// promise to starters that are already out there: the agent may change all it likes behind these
/// names, and a change to one of them leaves every new frame with an old card standing still. When a
/// test in this class turns red, the agent is what has to be put back.
/// </para>
/// </remarks>
public sealed class StarterContractTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // ── The agent it hands over to ──────────────────────────────────────────────────────────

    [Fact]
    public void The_agent_is_put_where_its_own_unit_starts_it()
    {
        Assert.Contains($"\nExecStart={FrameDisk.DefaultAgentPath} run\n", UnitInstaller.ReadUnit(), StringComparison.Ordinal);
        Assert.EndsWith("/" + AgentService.UnitName, UnitInstaller.DefaultUnitPath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_address_arrives_through_the_agents_own_flags()
    {
        using var frame = new StarterFrame();
        await using var server = new FakeFleetManager(FakeFleetManager.Program(filler: 1));
        var other = new Uri("http://192.168.1.50:8080/");

        Assert.True(await frame.NewStarter(server.Address, other).RoundAsync(Token));

        var read = await new AgentFlags(["install", .. frame.InstalledWith!], _ => null).DiscoverAsync(Token);
        Assert.Equal([server.Address, other], read);
    }

    [Fact]
    public async Task The_agent_knows_the_verb_install()
    {
        // The real agent, started as a program. Without an address it stops before it touches a unit,
        // which is as far as this may go on a computer that is not a frame.
        using var workspace = new TempWorkspace();
        var start = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "fl-agent.dll"), "install"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.Environment[AgentHost.StateDirectoryVariable] = Path.Combine(workspace.Root, "state");
        start.Environment.Remove(AgentFlags.ControlUrlVariable);
        start.Environment.Remove(AgentFlags.LanUrlVariable);

        using var agent = Process.Start(start)!;
        var output = agent.StandardOutput.ReadToEndAsync(Token);
        var errors = agent.StandardError.ReadToEndAsync(Token);
        await agent.WaitForExitAsync(Token);

        Assert.Contains($"Pass {AgentFlags.ControlUrlFlag} ", await output, StringComparison.Ordinal);
        Assert.Empty(await errors);
        Assert.NotEqual(0, agent.ExitCode);
        Assert.Equal(0, ExitCodes.Success);
    }

    [Fact]
    public void A_download_never_shares_a_name_with_the_agents_own_update()
    {
        Assert.NotEqual(FileBinarySwap.StagingSuffix, FrameDisk.DownloadSuffix);
    }

    // ── The Fleet Manager it asks ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData("https://framelink.example/")]
    [InlineData("https://framelink.example")]
    [InlineData("http://192.168.1.50:8080/")]
    [InlineData("https://example.org/framelink/")]
    [InlineData("https://example.org/framelink")]
    public void It_asks_at_the_address_the_agent_asks_at(string server)
    {
        Assert.Equal(
            ControlRoutes.ReleaseFor(new Uri(server), "linux-arm64"),
            AgentFetch.ReleaseAddress(new Uri(server), "linux-arm64"));
    }

    [Fact]
    public void It_reads_the_frozen_answer_and_ignores_what_a_later_server_adds()
    {
        var sent = FakeFleetManager.ReleaseOf([1, 2, 3], "1.2.3+abc");
        var json = JsonSerializer.Serialize(sent, ProtocolJson.Default.AgentRelease);

        Assert.Equal(sent, JsonSerializer.Deserialize(json, StarterJson.Default.AgentRelease));
        Assert.Equal(sent, JsonSerializer.Deserialize(
            json.Replace("{", "{\"signature\":{\"kind\":\"later\"},", StringComparison.Ordinal),
            StarterJson.Default.AgentRelease));
    }

    [Fact]
    public async Task A_real_Fleet_Manager_gives_a_new_frame_its_agent()
    {
        byte[] agent = [.. FakeFleetManager.Program(filler: 5), .. "0.4.0+deadbee"u8];
        using var frame = new StarterFrame();
        await using var server = await ControlServer.StartAsync("a-long-operator-passphrase-for-the-fleet");
        await File.WriteAllBytesAsync(
            server.Workspace.WriteAgentBinary("linux-arm64", string.Empty, version: "0.4.0+deadbee"), agent, Token);

        // No password, no adoption, no socket: the route a frame uses before anybody knows it.
        Assert.True(await frame.NewStarter(server.BaseAddress).RoundAsync(Token));

        Assert.Equal(agent, frame.AgentBytes);
        Assert.True(frame.AgentRuns);
    }

    [Fact]
    public async Task The_address_a_generated_image_carries_is_the_one_it_uses()
    {
        using var frame = new StarterFrame();
        Assert.True(ImageSeed.TryCreate("https://framelink.example/", "http://192.168.1.50:8080/", out var seed, out _));

        // The file the image builder writes and the file the starter writes have one form, so one
        // reader serves both.
        Directory.CreateDirectory(Path.GetDirectoryName(frame.Card.ServerPath)!);
        await File.WriteAllTextAsync(frame.Card.ServerPath, seed.RenderBootFile(), Token);
        await File.WriteAllBytesAsync(frame.Card.AgentPath, FakeFleetManager.Program(filler: 1), Token);

        Assert.True(await frame.NewStarter().RoundAsync(Token));
        Assert.Equal(
            ["--control-url", "https://framelink.example/", "--lan-url", "http://192.168.1.50:8080/"],
            frame.InstalledWith);
    }

    // ── Its own unit ────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Every_line_of_the_unit_sits_in_a_section_that_accepts_it()
    {
        // systemd ignores a key in the wrong section and starts the unit all the same, so nothing on
        // a frame would tell. Sections from systemd.unit(5), systemd.service(5) and systemd.exec(5).
        var accepts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Description"] = "Unit",
            ["Documentation"] = "Unit",
            ["After"] = "Unit",
            ["Type"] = "Service",
            ["ExecStart"] = "Service",
            ["User"] = "Service",
            ["Restart"] = "Service",
            ["RestartSec"] = "Service",
            ["TimeoutStopSec"] = "Service",
            ["StateDirectory"] = "Service",
            ["StateDirectoryMode"] = "Service",
            ["StandardOutput"] = "Service",
            ["StandardError"] = "Service",
            ["SyslogIdentifier"] = "Service",
            ["WantedBy"] = "Install",
        };

        var unit = Unit();
        Assert.Equal(accepts.Count, unit.Count);
        Assert.All(unit, line => Assert.Equal(accepts[line.Key], line.Value.Section));
    }

    [Fact]
    public void The_unit_brings_the_starter_back_for_ever_and_waits_for_no_network()
    {
        var unit = Unit();

        // Nothing else on a new card can bring it back. systemd's own limit is five starts in ten
        // seconds, so a pause of more than two seconds never runs into it.
        Assert.Equal("always", unit["Restart"].Value);
        Assert.Equal("30s", unit["RestartSec"].Value);
        Assert.Equal("network.target", unit["After"].Value);

        // The folder systemd makes is the folder the program writes to.
        Assert.Equal(
            Path.GetFileName(Path.GetDirectoryName(FrameDisk.DefaultServerPath)), unit["StateDirectory"].Value);
        Assert.Equal(ImagePlan.StarterBinaryPath, unit["ExecStart"].Value);
    }

    private static Dictionary<string, (string Section, string Value)> Unit()
    {
        var lines = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        var section = string.Empty;

        foreach (var line in StarterUnitText.Read().Split('\n').Where(line => line.Length > 0 && line[0] != '#'))
        {
            if (line[0] == '[')
            {
                section = line.Trim('[', ']');
                continue;
            }

            var split = line.IndexOf('=', StringComparison.Ordinal);
            lines.Add(line[..split], (section, line[(split + 1)..]));
        }

        return lines;
    }

    // ── What it says ────────────────────────────────────────────────────────────────────────

    public static TheoryData<string> Sentences
    {
        get
        {
            var server = new Uri("https://framelink.example/");
            return
            [
                StarterWords.NoAddress, StarterWords.DoesNotStart, StarterWords.CannotSave, StarterWords.Unexpected,
                StarterWords.Fetching(server), StarterWords.NoAnswer(server),
                StarterWords.NothingToFetch(server), StarterWords.ArrivedDamaged(server),
            ];
        }
    }

    [Theory]
    [MemberData(nameof(Sentences))]
    public void Every_sentence_is_one_a_household_can_read(string sentence)
    {
        // The text console of a stock card shows a box for most letters outside ASCII.
        Assert.All(sentence, letter => Assert.InRange(letter, ' ', '~'));
        Assert.EndsWith(".", sentence, StringComparison.Ordinal);
        Assert.StartsWith("Th", sentence, StringComparison.Ordinal);

        foreach (var word in new[] { "agent", "binary", "digest", "systemd", "404", "download", "error", "SHA", "https" })
        {
            Assert.DoesNotContain(word, sentence, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [MemberData(nameof(Sentences))]
    public void A_sentence_fits_a_narrow_console_and_comes_to_the_front(string sentence)
    {
        var painted = ConsoleScreen.Compose(sentence, toTheFront: true);

        // The kernel's own way to bring a terminal to the front, with the number of the terminal the
        // agent paints on. A terminal of its own would keep the agent off the panel.
        Assert.Equal("/dev/tty8", ConsoleScreen.DefaultPath);
        Assert.Equal(TtyTerminal.DefaultPath, ConsoleScreen.DefaultPath);
        Assert.StartsWith("\e[12;8]", painted, StringComparison.Ordinal);
        Assert.Equal("\e[12;8]" + ConsoleScreen.Compose(sentence, toTheFront: false), painted);

        var lines = painted[painted.IndexOf('\r', StringComparison.Ordinal)..].Split("\r\n");
        Assert.All(lines, line => Assert.True(line.Length <= 79, line));
        Assert.Equal(sentence, string.Join(' ', lines.Where(line => line.Length > 0).Select(line => line.Trim())));
    }

    [Fact]
    public void A_frame_without_a_screen_is_no_trouble()
    {
        using var workspace = new TempWorkspace();
        var console = Path.Combine(workspace.Root, "console");

        new ConsoleScreen(console).Show(StarterWords.NoAddress, toTheFront: true);
        Assert.False(File.Exists(console));

        File.WriteAllText(console, string.Empty);
        new ConsoleScreen(console).Show(StarterWords.NoAddress, toTheFront: true);
        Assert.Equal(ConsoleScreen.Compose(StarterWords.NoAddress, toTheFront: true), File.ReadAllText(console));
    }

    // ── The card ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Every_file_is_forced_onto_the_card_before_it_gets_its_name()
    {
        using var workspace = new TempWorkspace();
        var forced = new List<string>();
        var disk = new FrameDisk(
            Path.Combine(workspace.Root, "fl-agent"), Path.Combine(workspace.Root, "fl-starter", "server.conf"))
        {
            Create = path => new WatchedFile(path, forced),
        };

        await using (var download = disk.StartDownload())
        {
            await download.WriteAsync(new byte[5000], Token);
            disk.FinishDownload(download);
        }

        disk.BeginHandOver();
        disk.PlaceAgent();
        disk.RememberServer([new Uri("https://framelink.example/")]);

        // A rename is one step for whoever looks and says nothing about the bytes behind it. Without the
        // force a power cut leaves the right name on an empty file, and no test can pull a plug.
        Assert.Equal(5000, new FileInfo(disk.AgentPath).Length);
        Assert.Equal(
            [
                $"{disk.DownloadPath}: 5000 bytes",
                $"{disk.HandOverPath}{FrameDisk.DownloadSuffix}: {new FileInfo(disk.HandOverPath).Length} bytes",
                $"{disk.ServerPath}{FrameDisk.DownloadSuffix}: {new FileInfo(disk.ServerPath).Length} bytes",
            ],
            forced);
    }

    [Fact]
    public async Task The_agent_may_be_started_by_the_time_it_gets_its_name()
    {
        const UnixFileMode Expected =
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

        using var workspace = new TempWorkspace();
        var paths = (Path.Combine(workspace.Root, "fl-agent"), Path.Combine(workspace.Root, "fl-starter", "server.conf"));

        // Windows has no such permission, so here it is what was asked for.
        var asked = new List<(string Path, UnixFileMode Mode)>();
        var disk = new FrameDisk(paths.Item1, paths.Item2) { SetMode = (path, mode) => asked.Add((path, mode)) };
        disk.StartDownload().Dispose();
        Assert.Equal([(disk.DownloadPath, Expected)], asked);

        // And on a computer that has it, what the file got. A download that was there already, with
        // other permissions, is the harder case.
        if (!OperatingSystem.IsWindows())
        {
            await File.WriteAllTextAsync(disk.DownloadPath, "left over", Token);
            File.SetUnixFileMode(disk.DownloadPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            disk = new FrameDisk(paths.Item1, paths.Item2);
            disk.StartDownload().Dispose();
            disk.PlaceAgent();
            Assert.Equal(Expected, File.GetUnixFileMode(disk.AgentPath));
        }
    }

    /// <summary>Tells how much was in a file when it was forced onto the card.</summary>
    private sealed class WatchedFile(string path, List<string> forced)
        : FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read)
    {
        public override void Flush(bool flushToDisk)
        {
            base.Flush(flushToDisk);
            if (flushToDisk)
            {
                forced.Add($"{Name}: {Length} bytes");
            }
        }
    }

    // ── Where the address comes from ────────────────────────────────────────────────────────

    [Fact]
    public async Task The_address_it_was_told_before_comes_first_and_the_network_comes_last()
    {
        var files = new Files
        {
            ["/var/lib/fl-starter/server.conf"] = "control-url=https://remembered.example/",
            ["/boot/firmware/framelink.conf"] = "control-url=https://card.example/",
        };
        var network = new Network();
        var sources = StarterProgram.AddressSources(FrameDisk.DefaultServerPath, files, network);

        // One after the other, each taken away once it has answered. §4.3: a frame that was told where
        // it belongs never asks the network, where anything can answer.
        Assert.Equal("https://remembered.example/", await FirstAsync());
        files.Remove("/var/lib/fl-starter/server.conf");
        Assert.Equal("https://card.example/", await FirstAsync());
        Assert.Equal(0, network.Asked);
        files.Remove("/boot/firmware/framelink.conf");
        Assert.Null(await FirstAsync());
        Assert.Equal(1, network.Asked);

        async Task<string?> FirstAsync()
        {
            foreach (var source in sources)
            {
                if (await source.DiscoverAsync(Token) is [var found, ..])
                {
                    return found.AbsoluteUri;
                }
            }

            return null;
        }
    }

    private sealed class Files : Dictionary<string, string>, ITextFileReader
    {
        public string? ReadAllTextOrNull(string path) => this.GetValueOrDefault(path);
    }

    private sealed class Network : IMulticastQuery
    {
        public int Asked { get; private set; }

        public Task<IReadOnlyList<byte[]>> AskAsync(byte[] query, TimeSpan window, CancellationToken cancellationToken)
        {
            Asked++;
            return Task.FromResult<IReadOnlyList<byte[]>>([]);
        }
    }

    // ── What it does not know ───────────────────────────────────────────────────────────────

    [Fact]
    public void It_carries_the_agents_discovery_and_nothing_else_of_the_agent()
    {
        // Small is what keeps a card usable. Whatever is added here is on every card from then on, and
        // cannot be taken back from the ones already made.
        var assembly = typeof(AgentStarter).Assembly;

        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => reference.Name == "fl-agent");
        Assert.Equal(
            ["FrameLink.Agent.Discovery", "FrameLink.Agent.Hosting", "FrameLink.Starter"],
            assembly.GetTypes()
                .Select(type => type.Namespace)
                .Where(name => name?.StartsWith("FrameLink", StringComparison.Ordinal) == true)
                .Distinct()
                .Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("exit 0", true)]
    [InlineData("exit 3", false)]
    public async Task A_program_is_judged_by_how_it_ends(string line, bool succeeds)
    {
        var (shell, flag) = OperatingSystem.IsWindows() ? ("cmd.exe", "/c") : ("/bin/sh", "-c");

        var result = await new CommandRunner().RunAsync(shell, [flag, line], Token);

        Assert.Equal(succeeds, result.Succeeded);
    }

    [Fact]
    public async Task A_file_that_is_no_program_is_an_answer_and_not_a_crash()
    {
        using var workspace = new TempWorkspace();
        var path = Path.Combine(workspace.Root, "fl-agent");
        await File.WriteAllTextAsync(path, "not a program", Token);

        var result = await new CommandRunner().RunAsync(path, ["install"], Token);

        Assert.False(result.Succeeded);
        Assert.NotEmpty(result.Output);
    }
}
