extern alias starter;

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FrameLink.Protocol;
using starter::FrameLink.Agent.Discovery;
using starter::FrameLink.Agent.Hosting;
using starter::FrameLink.Starter;

namespace FrameLink.Tests;

/// <summary>The plug was pulled. Nothing in the starter may catch this.</summary>
internal sealed class PowerCutException : Exception;

/// <summary>Counts every moment at which the power could go, and lets it go at one of them.</summary>
/// <param name="cutAt">The moment, counted from zero, or null for a round nothing interrupts.</param>
internal sealed class Power(int? cutAt = null)
{
    private int _moment = -1;

    /// <summary>The steps that were finished, in order.</summary>
    public List<string> Finished { get; } = [];

    /// <summary>A moment at which the plug may be pulled.</summary>
    public void Moment()
    {
        _moment++;
        if (_moment == cutAt)
        {
            throw new PowerCutException();
        }
    }

    /// <summary>One step that leaves something behind, with a moment before it and a moment after it.</summary>
    public void Step(string name, Action step)
    {
        Moment();
        step();
        Finished.Add(name);
        Moment();
    }
}

/// <summary>
/// A frame as the starter meets it: a card that is a real folder, a systemd, and an agent that
/// installs itself.
/// </summary>
/// <remarks>
/// The card and what systemd knows outlive a power cut and a restart of the starter, so one frame can
/// be handed to one starter after another. That is what a reboot is.
/// </remarks>
internal sealed class StarterFrame : IDisposable, ICommandRunner, IStarterScreen, IAgentLog
{
    public const string Runtime = "linux-arm64";

    private readonly TempWorkspace _workspace = new();
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    public StarterFrame()
    {
        Card = new FrameDisk(
            Path.Combine(_workspace.Root, "fl-agent"),
            Path.Combine(_workspace.Root, "fl-starter", "server.conf"));
    }

    public FrameDisk Card { get; }

    public Power Power { get; set; } = new();

    // What systemd knows about the agent.
    public string LoadState { get; set; } = "not-found";

    public string UnitFileState { get; set; } = string.Empty;

    public string ActiveState { get; set; } = "inactive";

    public string Result { get; set; } = "success";

    /// <summary>Whether a build can be started at all.</summary>
    public Func<byte[], bool> Starts { get; set; } = _ => true;

    /// <summary>Whether a build installs itself and then stops at every start, until systemd gives up.</summary>
    public Func<byte[], bool> KeepsStopping { get; set; } = _ => false;

    /// <summary>Whether systemd does as it is told when it has to forget a failure.</summary>
    public bool ForgetsFailures { get; set; } = true;

    /// <summary>How long a server may take to answer. Generous, because the PC that runs this is busy.</summary>
    public TimeSpan AnswerWithin { get; set; } = Patience.Limit;

    /// <summary>How long a download may stand still.</summary>
    public TimeSpan StandstillLimit { get; set; } = Patience.Limit;

    /// <summary>What those two run on.</summary>
    public TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>What the agent was told when it was installed, without the verb.</summary>
    public IReadOnlyList<string>? InstalledWith { get; private set; }

    public List<string> Commands { get; } = [];

    /// <summary>Every sentence that was painted, in order.</summary>
    public List<string> Shown { get; } = [];

    /// <summary>The ones the panel was switched to.</summary>
    public List<string> BroughtToTheFront { get; } = [];

    public List<string> Journal { get; } = [];

    public byte[]? AgentBytes => File.Exists(Card.AgentPath) ? File.ReadAllBytes(Card.AgentPath) : null;

    public bool AgentRuns => LoadState == "loaded" && ActiveState == "active";

    /// <summary>Puts an agent on the card that was handed over in an earlier life.</summary>
    public void HasAgent(byte[] agent, params Uri[] servers)
    {
        File.WriteAllBytes(Card.AgentPath, agent);
        Card.RememberServer(servers);
        (LoadState, UnitFileState, ActiveState, Result) = ("loaded", "enabled", "active", "success");
    }

    /// <summary>What systemd looks like after ten crashes in a row.</summary>
    public void AgentGaveUp() => (ActiveState, Result) = ("failed", "exit-code");

    /// <summary>A person stops the agent.</summary>
    public void AgentIsStopped() => (ActiveState, Result) = ("inactive", "success");

    /// <summary>The power comes back: systemd starts what is enabled, and nothing else.</summary>
    public void Reboot()
    {
        Power = new Power();
        ActiveState = LoadState == "loaded" && UnitFileState == "enabled" ? "active" : "inactive";
        Result = "success";
        Commands.Clear();
    }

    /// <summary>A starter that has just been started on this frame, with the sources of the real one.</summary>
    public AgentStarter NewStarter(params Uri[] servers) => NewStarter(null, servers);

    public AgentStarter NewStarter(IFrameDisk? disk, params Uri[] servers) =>
        NewStarter(disk, Task.Delay, servers);

    public AgentStarter NewStarter(IFrameDisk? disk, Func<TimeSpan, CancellationToken, Task> wait, params Uri[] servers)
    {
        var used = disk ?? new PoweredCard(this);
        return new AgentStarter(
            used,
            [
                new BootFileEndpointSource(HostTextFileReader.Instance, [Card.ServerPath]),
                new FixedSource(servers),
            ],
            new AgentFetch(_http, used, Runtime)
            {
                AnswerWithin = AnswerWithin,
                StandstillLimit = StandstillLimit,
                Clock = Clock,
            },
            new AgentService(this, Card.AgentPath),
            this,
            this)
        {
            Wait = wait,
        };
    }

    Task<CommandResult> ICommandRunner.RunAsync(
        string program,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        Commands.Add($"{Path.GetFileName(program)} {string.Join(' ', arguments)}");

        return Task.FromResult((program, arguments[0]) switch
        {
            ("systemctl", "show") when ActiveState.Length == 0 =>
                new CommandResult(false, "Failed to get properties: Connection timed out"),
            ("systemctl", "show") => new CommandResult(
                true,
                $"LoadState={LoadState}\nUnitFileState={UnitFileState}\nActiveState={ActiveState}\nResult={Result}"),
            ("systemctl", "reset-failed") => ResetFailed(),
            (_, "install") when program == Card.AgentPath => Install([.. arguments.Skip(1)]),
            _ => throw new InvalidOperationException($"The starter ran '{Commands[^1]}'."),
        });
    }

    void IStarterScreen.Show(string sentence, bool toTheFront)
    {
        Shown.Add(sentence);
        if (toTheFront)
        {
            BroughtToTheFront.Add(sentence);
        }
    }

    void IAgentLog.Write(AgentLogLevel level, string message) => Journal.Add(message);

    public void Dispose()
    {
        _http.Dispose();
        _workspace.Dispose();
    }

    private CommandResult ResetFailed()
    {
        if (!ForgetsFailures)
        {
            return new CommandResult(false, "Connection timed out");
        }

        if (ActiveState == "failed")
        {
            Power.Step("failure forgotten", () => (ActiveState, Result) = ("inactive", "success"));
        }

        return new CommandResult(LoadState == "loaded", string.Empty);
    }

    private CommandResult Install(IReadOnlyList<string> arguments)
    {
        if (AgentBytes is not { } agent || !Starts(agent))
        {
            return new CommandResult(false, "Exec format error");
        }

        Power.Step("unit written", () =>
        {
            InstalledWith = arguments;
            LoadState = "loaded";
            UnitFileState = UnitFileState == "enabled" ? "enabled" : "disabled";
        });

        // systemd starts nothing it has given up on, however new the file behind it is.
        if (ActiveState == "failed")
        {
            return new CommandResult(false, "Start request repeated too quickly.");
        }

        Power.Step("agent started", () => (UnitFileState, ActiveState, Result) = ("enabled", "active", "success"));

        if (KeepsStopping(agent))
        {
            AgentGaveUp();
            return new CommandResult(false, "Job for fl-agent.service failed.");
        }

        return new CommandResult(true, string.Empty);
    }

    private sealed class FixedSource(IReadOnlyList<Uri> servers) : IEndpointSource
    {
        public string Name => "test";

        public Task<IReadOnlyList<Uri>> DiscoverAsync(CancellationToken cancellationToken) =>
            Task.FromResult(servers);
    }
}

/// <summary>
/// The frame's own card, with a moment for a power cut on both sides of every step and in the middle
/// of every write.
/// </summary>
internal sealed class PoweredCard(StarterFrame frame) : IFrameDisk
{
    public bool AgentIsThere => frame.Card.AgentIsThere;

    public string? UnfinishedHandOver => frame.Card.UnfinishedHandOver;

    public string? AgentDigest() => frame.Card.AgentDigest();

    public FileStream StartDownload()
    {
        frame.Power.Step("download started", () => frame.Card.StartDownload().Dispose());
        return new PoweredStream(frame.Card.DownloadPath, frame.Power);
    }

    public void FinishDownload(FileStream download) =>
        frame.Power.Step("download on the card", () => frame.Card.FinishDownload(download));

    public void DiscardDownload() => frame.Card.DiscardDownload();

    public void BeginHandOver() => frame.Power.Step("hand-over begun", frame.Card.BeginHandOver);

    public void PlaceAgent() => frame.Power.Step("agent in place", frame.Card.PlaceAgent);

    public void RememberServer(IReadOnlyList<Uri> servers) =>
        frame.Power.Step("address written down", () => frame.Card.RememberServer(servers));

    public void FinishHandOver() => frame.Power.Step("hand-over finished", frame.Card.FinishHandOver);

    private sealed class PoweredStream(string path, Power power)
        : FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read)
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await base.WriteAsync(buffer[..(buffer.Length / 2)], cancellationToken);
            power.Moment();
            await base.WriteAsync(buffer[(buffer.Length / 2)..], cancellationToken);
        }
    }
}

/// <summary>
/// A Fleet Manager that can go wrong in the ways a real one, or the line to it, does.
/// </summary>
internal sealed class FakeFleetManager : IAsyncDisposable
{
    // Bound and never listening, for as long as the tests run. A port that was let go again is one
    // that another test, or the suite in another checkout, can be listening on a moment later.
    private static readonly Socket Taken = Take();

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _serving;

    public FakeFleetManager(byte[] agent)
    {
        Serve(agent);
        _listener.Start();
        Address = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
        _serving = Task.Run(AcceptAsync);
    }

    public Uri Address { get; }

    /// <summary>What <c>/agent/release</c> answers. Null is a 404.</summary>
    public AgentRelease? Release { get; set; }

    /// <summary>The bytes behind the download address, whatever the release says about them.</summary>
    public byte[] Body { get; set; } = [];

    /// <summary>Sent in place of the release, for a server that is no Fleet Manager.</summary>
    public string? OtherAnswer { get; set; }

    /// <summary>What the answer about the release says it is.</summary>
    public string ContentType { get; set; } = "application/json";

    /// <summary>Answers every request with this status.</summary>
    public int? AlwaysStatus { get; set; }

    /// <summary>The line goes dead after this many bytes of the download.</summary>
    public int? BreakAfter { get; set; }

    /// <summary>The download stops after <see cref="BreakAfter"/> and the line stays open.</summary>
    public bool StandStill { get; set; }

    /// <summary>What happens halfway through the download, after which it goes on.</summary>
    public Func<Task> Halfway { get; set; } = () => Task.CompletedTask;

    /// <summary>Paths asked for, in order.</summary>
    public ConcurrentQueue<string> Requests { get; } = new();

    /// <summary>Publishes a build with a release that fits it.</summary>
    public void Serve(byte[] agent, string version = "0.4.0+abc1234")
    {
        Body = agent;
        Release = ReleaseOf(agent, version);
    }

    public static AgentRelease ReleaseOf(byte[] agent, string version) => new()
    {
        Version = version,
        RuntimeIdentifier = StarterFrame.Runtime,
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(agent)),
        SizeBytes = agent.Length,
        Url = "/agent/binary/" + StarterFrame.Runtime,
    };

    /// <summary>The start of a real Linux program for a 64-bit Arm processor, and then filler.</summary>
    public static byte[] Program(byte filler, int length = 200_000, ushort processor = 183)
    {
        var program = new byte[length];
        Array.Fill(program, filler);
        "\u007fELF\u0002\u0001\u0001"u8.CopyTo(program);
        BinaryPrimitives.WriteUInt16LittleEndian(program.AsSpan(18), processor);
        return program;
    }

    /// <summary>An address on this machine where nobody answers.</summary>
    public static Uri Nobody() => new($"http://127.0.0.1:{((IPEndPoint)Taken.LocalEndPoint!).Port}/");

    private static Socket Take()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _serving;
        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        var answering = new List<Task>();

        try
        {
            while (true)
            {
                answering.Add(AnswerAsync(await _listener.AcceptTcpClientAsync(_stop.Token)));
            }
        }
        catch (Exception) when (_stop.IsCancellationRequested)
        {
            // The test is over. What a closed listener throws depends on how far this had come.
        }

        await Task.WhenAll(answering);
    }

    private async Task AnswerAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var path = (await reader.ReadLineAsync(_stop.Token))?.Split(' ')[1] ?? string.Empty;
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(_stop.Token)))
                {
                    // The headers say nothing a test asks about.
                }

                Requests.Enqueue(path);

                var download = path.StartsWith("/agent/binary/", StringComparison.Ordinal);
                var body = download ? Body : Encoding.UTF8.GetBytes(OtherAnswer ?? Describe());
                var status = AlwaysStatus ?? (download || OtherAnswer is not null || Release is not null ? 200 : 404);

                await stream.WriteAsync(
                    Encoding.ASCII.GetBytes(string.Create(
                        CultureInfo.InvariantCulture,
                        $"HTTP/1.1 {status} X\r\nContent-Type: {ContentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n")),
                    _stop.Token);

                var sent = download ? BreakAfter ?? body.Length : body.Length;
                await stream.WriteAsync(body.AsMemory(0, sent / 2), _stop.Token);
                if (download)
                {
                    await Halfway();
                }

                await stream.WriteAsync(body.AsMemory(sent / 2, sent - (sent / 2)), _stop.Token);

                if (download && StandStill)
                {
                    await Task.Delay(Timeout.Infinite, _stop.Token);
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException)
            {
                // The starter hung up, or the test is over.
            }
        }
    }

    private string Describe() =>
        Release is null ? string.Empty : JsonSerializer.Serialize(Release, ProtocolJson.Default.AgentRelease);
}
