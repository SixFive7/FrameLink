using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using FrameLink.Control;
using FrameLink.Control.Agent;
using FrameLink.Control.Alerting;
using FrameLink.Control.Authentication;
using FrameLink.Control.LiveKit;
using FrameLink.Control.Storage;
using FrameLink.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace FrameLink.Tests;

/// <summary>
/// A clock the tests move by hand.
/// </summary>
/// <remarks>
/// The Fleet Manager's abuse controls are all time-shaped — a rate limit window, a pending
/// TTL, a pong deadline, a session lifetime — and every one of them is worthless if it is
/// only ever asserted by sleeping. Advancing an injected clock is what turns "the sweep
/// deletes rows older than the TTL" into something a test can prove in a millisecond.
/// </remarks>
public sealed class TestClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    /// <summary>Starts at a fixed, arbitrary instant so nothing depends on the wall clock.</summary>
    public TestClock()
        : this(new DateTimeOffset(2026, 8, 15, 12, 0, 0, TimeSpan.Zero))
    {
    }

    /// <inheritdoc/>
    public override DateTimeOffset GetUtcNow() => _now;

    /// <summary>Moves the clock forward.</summary>
    public void Advance(TimeSpan delta) => _now += delta;
}

/// <summary>
/// A clock whose timers go off when a test says so, and at no other moment.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="TestClock"/> answers "what time is it" and drives nothing. This one also carries the
/// timers, which is what a mechanism that <i>acts</i> on time needs: the server's ping loop is a
/// <c>PeriodicTimer</c>, and with real time underneath it every test of it is also a test of how
/// quickly this machine got round to running it. Shrinking the intervals to milliseconds made that
/// worse rather than better, because the slack between "a healthy frame" and "a dead one" shrank
/// with them while the delays of a busy machine stayed as long as they were.
/// </para>
/// <para>
/// The two ways to move it differ on purpose. <see cref="Advance"/> is time passing on a machine
/// that is running: every timer goes off at its own moment. <see cref="Sleep"/> is time passing on
/// one that is not, a host that was suspended or a container that was paused: nothing runs, and
/// afterwards whatever is overdue goes off once, however often it was missed, and a repeating timer
/// then once more straight away. That is what .NET's own timers do.
/// </para>
/// </remarks>
public sealed class SteppedClock : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<SteppedTimer> _timers = [];
    private readonly List<(TimeSpan Interval, TaskCompletionSource Armed)> _waiting = [];
    private DateTimeOffset _wallClock = new(2026, 8, 15, 12, 0, 0, TimeSpan.Zero);
    private long _elapsed;

    /// <inheritdoc/>
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <inheritdoc/>
    public override long GetTimestamp() => Interlocked.Read(ref _elapsed);

    /// <inheritdoc/>
    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _wallClock;
        }
    }

    /// <inheritdoc/>
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);

        var timer = new SteppedTimer(this, () => callback(state));
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Lets time pass on a machine that is running.</summary>
    public void Advance(TimeSpan delta)
    {
        var until = GetTimestamp() + delta.Ticks;

        while (NextDue(until) is { } due)
        {
            MoveTo(Math.Max(due.At, GetTimestamp()));
            due.Fire();
        }

        MoveTo(until);
    }

    /// <summary>Lets time pass on a machine that is not running anything at all.</summary>
    public void Sleep(TimeSpan delta)
    {
        MoveTo(GetTimestamp() + delta.Ticks);

        SteppedTimer[] overdue;
        lock (_gate)
        {
            overdue = [.. _timers.Where(timer => timer.At <= _elapsed)];
        }

        foreach (var timer in overdue)
        {
            timer.Fire();
        }
    }

    /// <summary>Sets the time of day of the machine, without any time passing.</summary>
    public void SetWallClock(TimeSpan by)
    {
        lock (_gate)
        {
            _wallClock += by;
        }
    }

    /// <summary>
    /// Waits until something has set a timer that goes off after <paramref name="interval"/>, once or
    /// again and again.
    /// </summary>
    /// <remarks>
    /// What is under test runs on a task of its own, so time that a test lets pass before that task
    /// has got as far as its timer is time it never sees. This is the signal for it.
    /// </remarks>
    public Task WaitForTimerAsync(TimeSpan interval)
    {
        TaskCompletionSource armed;
        lock (_gate)
        {
            if (_timers.Any(timer => timer.Interval == interval))
            {
                return Task.CompletedTask;
            }

            armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiting.Add((interval, armed));
        }

        return armed.Task.WaitAsync(Patience.Limit, TestContext.Current.CancellationToken);
    }

    private void MoveTo(long timestamp)
    {
        lock (_gate)
        {
            _wallClock += TimeSpan.FromTicks(timestamp - _elapsed);
            Interlocked.Exchange(ref _elapsed, timestamp);
        }
    }

    private SteppedTimer? NextDue(long until)
    {
        lock (_gate)
        {
            return _timers.Where(timer => timer.At <= until).MinBy(timer => timer.At);
        }
    }

    /// <summary>One timer on this clock.</summary>
    private sealed class SteppedTimer(SteppedClock clock, Action callback) : ITimer
    {
        /// <summary>The moment this goes off next, while it is armed.</summary>
        public long At { get; private set; }

        /// <summary>What it was set to: how often it goes off, or after how long if it does so once.</summary>
        public TimeSpan Interval { get; private set; }

        /// <summary>How often it repeats, or an infinite time span for one that does not.</summary>
        private TimeSpan Period { get; set; } = Timeout.InfiniteTimeSpan;

        /// <inheritdoc/>
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            List<TaskCompletionSource> armed = [];

            lock (clock._gate)
            {
                clock._timers.Remove(this);
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    return true;
                }

                At = clock._elapsed + dueTime.Ticks;
                Period = period == TimeSpan.Zero ? Timeout.InfiniteTimeSpan : period;
                Interval = Period == Timeout.InfiniteTimeSpan ? dueTime : Period;
                clock._timers.Add(this);

                foreach (var waiting in clock._waiting.Where(waiting => waiting.Interval == Interval).ToArray())
                {
                    clock._waiting.Remove(waiting);
                    armed.Add(waiting.Armed);
                }
            }

            armed.ForEach(static waiting => waiting.TrySetResult());
            return true;
        }

        /// <summary>Goes off, and sets the next moment if this one repeats.</summary>
        public void Fire()
        {
            lock (clock._gate)
            {
                // Taken away by an earlier callback in the same step.
                if (!clock._timers.Contains(this))
                {
                    return;
                }

                if (Period == Timeout.InfiniteTimeSpan)
                {
                    clock._timers.Remove(this);
                }
                else
                {
                    At = Math.Max(At + Period.Ticks, clock._elapsed + TimeSpan.TicksPerMillisecond);
                }
            }

            // Outside the lock: a callback is free to read this clock and to arm another timer.
            callback();
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            lock (clock._gate)
            {
                clock._timers.Remove(this);
            }
        }

        /// <inheritdoc/>
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// How long a test waits before it concludes that something is never going to happen.
/// </summary>
/// <remarks>
/// A guard against hanging forever and nothing else: no test that uses it is meant to pass or fail on
/// how long something took. It is therefore far longer than anything here needs, and one value rather
/// than one per call. Budgets of two to ten seconds, each reasonable by itself, were what this
/// suite failed on whenever the machine was busy, and a failure that says the machine was busy is
/// one that everybody learns to run again.
/// </remarks>
public static class Patience
{
    /// <summary>The guard.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromMinutes(2);

    /// <summary>Waits for a condition nothing signals, and says whether it came.</summary>
    /// <remarks>For what a test can only look at. Where there is something to await, await that.</remarks>
    public static async Task<bool> UntilAsync(Func<bool> condition)
    {
        ArgumentNullException.ThrowIfNull(condition);

        var started = TimeProvider.System.GetTimestamp();
        while (!condition())
        {
            if (TimeProvider.System.GetElapsedTime(started) >= Limit)
            {
                return false;
            }

            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        return true;
    }
}

/// <summary>A throwaway directory that takes its database and release files with it.</summary>
/// <remarks>
/// Deleting the directory needs whoever opened a database inside it to have released the file
/// first, which <see cref="SqliteDatabase.Dispose"/> now does for its own connection string.
/// This class must not reach for <c>SqliteConnection.ClearAllPools()</c> to force the issue:
/// that call is process-global, and calling it from one test's teardown disposes connections
/// belonging to every other test running in parallel.
/// </remarks>
public sealed class TempWorkspace : IDisposable
{
    /// <summary>Creates an empty workspace under the system temp directory.</summary>
    public TempWorkspace()
    {
        Root = Path.Combine(Path.GetTempPath(), "framelink-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(ReleaseDirectory);
    }

    /// <summary>Root of the workspace.</summary>
    public string Root { get; }

    /// <summary>Where a database file goes.</summary>
    public string DatabasePath => Path.Combine(Root, "framelink.db");

    /// <summary>Where served agent binaries go.</summary>
    public string ReleaseDirectory => Path.Combine(Root, "release");

    /// <summary>Writes a fake agent binary for a runtime identifier and returns its path.</summary>
    /// <remarks>It is served only when <paramref name="content"/> has the version in it, as a real one has.</remarks>
    public string WriteAgentBinary(string runtimeIdentifier, string content, string? version = null) =>
        WriteBinary("fl-agent", runtimeIdentifier, content, version);

    /// <summary>Writes a fake starter beside it, for the image generator to find.</summary>
    public string WriteStarterBinary(string runtimeIdentifier, string content, string? version = null) =>
        WriteBinary("fl-starter", runtimeIdentifier, content, version);

    private string WriteBinary(string name, string runtimeIdentifier, string content, string? version)
    {
        var directory = Path.Combine(ReleaseDirectory, runtimeIdentifier);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, content);

        if (version is not null)
        {
            File.WriteAllText(path + ".version", version);
        }
        else
        {
            File.Delete(path + ".version");
        }

        return path;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp directory is not worth failing a test over.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// The storage layer wired up over a real SQLite file.
/// </summary>
/// <remarks>
/// A real file rather than an in-memory database or a fake: the behaviours under test —
/// cascade deletes, the adopted-only guard on settings, the eviction ordering — are
/// expressed in SQL, and a fake repository would assert the test double instead of the code
/// that ships.
/// </remarks>
public sealed class StorageFixture : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    /// <summary>Creates the schema against a fresh database file.</summary>
    public StorageFixture(TestClock? clock = null)
    {
        Clock = clock ?? new TestClock();
        Database = new SqliteDatabase(_workspace.DatabasePath);
        Devices = new SqliteDeviceStore(Database, Clock);
        Settings = new SqliteSettingsStore(Database, Clock);
        Telemetry = new SqliteFleetTelemetryStore(Database);
        Packages = new SqlitePackageStore(Database, NullLogger<SqlitePackageStore>.Instance);
    }

    /// <summary>The test clock the stores stamp rows with.</summary>
    public TestClock Clock { get; }

    /// <summary>The open database.</summary>
    public SqliteDatabase Database { get; }

    /// <summary>Device repository under test.</summary>
    public IDeviceStore Devices { get; }

    /// <summary>Settings repository under test.</summary>
    public ISettingsStore Settings { get; }

    /// <summary>Reconciliation reports and device events (§3.5).</summary>
    public IFleetTelemetryStore Telemetry { get; }

    /// <summary>Per-device package inventories, content-addressed.</summary>
    public IPackageStore Packages { get; }

    /// <summary>Registers a device by proven contact and returns its row.</summary>
    public Task<DeviceRecord> SeeDeviceAsync(string deviceId, string publicKey = "key", int cap = 100) =>
        Devices.RecordContactAsync(
            new DeviceContact
            {
                DeviceId = deviceId,
                PublicKey = publicKey,
                ProtocolVersion = ProtocolConstants.Version,
                AgentVersion = "1.0.0",
            },
            cap,
            TestContext.Current.CancellationToken);

    /// <inheritdoc/>
    public void Dispose()
    {
        Database.Dispose();
        _workspace.Dispose();
    }
}

/// <summary>
/// The whole Fleet Manager, running on an ephemeral port.
/// </summary>
/// <remarks>
/// §7.2 asks for tests that assert outcomes. The outcome that matters most in M1 — what a
/// device is actually told and actually receives — only exists once a real socket has been
/// through the real pipeline, so these tests drive Kestrel rather than calling a method.
/// </remarks>
public sealed class ControlServer : IAsyncDisposable
{
    private readonly TempWorkspace _workspace;
    private readonly WebApplication _app;

    private ControlServer(TempWorkspace workspace, WebApplication app, Uri baseAddress)
    {
        _workspace = workspace;
        _app = app;
        BaseAddress = baseAddress;
        Client = new HttpClient { BaseAddress = baseAddress };
    }

    /// <summary>The HTTP origin the server bound to.</summary>
    public Uri BaseAddress { get; }

    /// <summary>An HTTP client already pointed at it.</summary>
    public HttpClient Client { get; }

    /// <summary>Where the workspace lives, for writing agent binaries mid-test.</summary>
    public TempWorkspace Workspace => _workspace;

    /// <summary>The composed server's own services, for a test that has to reach one of them directly.</summary>
    public IServiceProvider Services => _app.Services;

    /// <summary>The connection the server holds for a device right now, or null.</summary>
    /// <remarks>
    /// What tells one connection from the next. A device that was dropped and came straight back
    /// reads as online either way, so "still online" cannot say whether its socket survived.
    /// </remarks>
    public AgentConnection? ConnectionOf(string deviceId) =>
        _app.Services.GetRequiredService<AgentConnectionRegistry>().Find(deviceId);

    /// <summary>Starts a server. A null password leaves it unconfigured (§3.2).</summary>
    /// <remarks>
    /// The system clock unless a test brings its own. A <see cref="TestClock"/> is no use here: the
    /// ping loop is a <c>PeriodicTimer</c> on the injected <c>TimeProvider</c>, and a clock without
    /// timers would mean the liveness mechanism never runs. A test about that mechanism passes a
    /// <see cref="SteppedClock"/>, which has them. Time-shaped behaviours with no timer (expiry,
    /// rate limit windows, sessions) use <see cref="TestClock"/> against their own components.
    /// </remarks>
    /// <param name="operatorPassword">The operator password, or null to leave it unconfigured.</param>
    /// <param name="configure">Adjusts the options the server is built with.</param>
    /// <param name="webRoot">
    /// Directory to serve static files from, standing in for the built GUI. Omitted, the server
    /// runs with no <c>wwwroot</c> at all, which is the shape of an image built before the
    /// Svelte output existed — and the shape every other test in the suite wants.
    /// </param>
    /// <param name="livekit">
    /// Adjusts §3.7's call-server options. The default is a bundled deployment with a public URL
    /// and an upstream that never answers, so every test gets working token minting and nothing
    /// in the suite ever downloads fifty megabytes or starts a child process.
    /// </param>
    /// <param name="alerts">
    /// Adjusts §3.5's alerting. The default is the shipped thresholds with no webhook, so the
    /// suite never POSTs anywhere — and, like <paramref name="livekit"/>, it is never read from
    /// the environment, which would make the suite's behaviour depend on whose machine it ran on.
    /// </param>
    /// <param name="clock">The time the whole server runs on. The system clock when omitted.</param>
    public static async Task<ControlServer> StartAsync(
        string? operatorPassword,
        Func<ControlOptions, ControlOptions>? configure = null,
        string? webRoot = null,
        Func<LiveKitOptions, LiveKitOptions>? livekit = null,
        Func<AlertOptions, AlertOptions>? alerts = null,
        TimeProvider? clock = null)
    {
        var workspace = new TempWorkspace();

        var options = new ControlOptions
        {
            DataDirectory = workspace.Root,
            ReleaseDirectory = workspace.ReleaseDirectory,

            // Probes often, and does not hang up. The interval stays in milliseconds because
            // several tests wait to watch a probe arrive. The deadline does not: almost no test in
            // this suite answers a ping, so a short one made every one of those a socket the server
            // was entitled to abort in the middle of an assertion about something else entirely
            // ("is this device online", "did my report arrive"), and gave each of them a hidden
            // budget to finish in. The tests the deadline belongs to name their own, on a clock of
            // their own; see ControlPresenceTests.
            PingInterval = TimeSpan.FromMilliseconds(80),
            PongDeadline = TimeSpan.FromHours(1),
            HandshakeTimeout = Patience.Limit,
            ReaperInterval = TimeSpan.FromHours(1),
        };

        if (configure is not null)
        {
            options = configure(options);
        }

        // Never LiveKitOptions.FromEnvironment here: that would read the developer's own
        // environment, so the suite's behaviour would depend on whose machine it ran on.
        var callOptions = new LiveKitOptions
        {
            Directory = Path.Combine(workspace.Root, "livekit"),
            Mode = LiveKitMode.Bundled,
            PublicUrl = "ws://livekit.invalid:7880",
        };

        if (livekit is not null)
        {
            callOptions = livekit(callOptions);
        }

        var alertOptions = new AlertOptions();
        if (alerts is not null)
        {
            alertOptions = alerts(alertOptions);
        }

        string[] args =
        [
            "--urls",
            "http://127.0.0.1:0",

            // The slim builder reads command-line configuration, so this is the whole of
            // the test logging setup. Kestrel's per-request Information logging would
            // otherwise bury a failure message under a few hundred lines of transcript.
            "--Logging:LogLevel:Default=Warning",
            "--Logging:LogLevel:Microsoft=Warning",

            // Same mechanism: `webroot` is a host configuration key, so passing it here is
            // how a test gives the server a GUI without one existing beside the test binary.
            .. webRoot is null ? (string[])[] : ["--webroot", webRoot],
        ];

        var app = ControlApp.Build(
            args,
            options,
            OperatorCredential.FromValue(operatorPassword),
            clock ?? TimeProvider.System,
            callOptions,
            UnreachableLiveKitDownload.Instance,
            alertOptions,
            LogOnlyAlertSink.Instance);

        await app.StartAsync(TestContext.Current.CancellationToken);

        var address = new Uri(app.Urls.First());
        return new ControlServer(workspace, app, address);
    }

    /// <summary>Reads the device list, signing in first if the caller has not.</summary>
    public async Task<DeviceListResponse> ListDevicesAsync(bool includeBlocked = false)
    {
        var response = await Client.GetAsync(
            $"/api/devices?includeBlocked={(includeBlocked ? "true" : "false")}",
            TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();
        return await response.ReadAsync(ControlJson.Default.DeviceListResponse);
    }

    /// <summary>Waits for a device row to satisfy a condition, or gives up.</summary>
    /// <remarks>
    /// Presence is the socket (§3.5), and a socket closes asynchronously. Polling a real
    /// server for a state change is honest; asserting immediately would be a flake generator.
    /// </remarks>
    public async Task<bool> WaitForDeviceAsync(string deviceId, Func<DeviceView, bool> condition)
    {
        ArgumentNullException.ThrowIfNull(condition);

        var latest = await PollAsync(
            () => ListDevicesAsync(includeBlocked: true),
            list => list.Devices.Any(device => device.DeviceId == deviceId && condition(device)));

        return latest.Devices.Any(device => device.DeviceId == deviceId && condition(device));
    }

    /// <summary>Waits until the server has read this connection's answer to a ping.</summary>
    /// <returns>False when the connection went away without it.</returns>
    /// <remarks>
    /// The agent having sent its answer says nothing about whether the server has seen it, and a
    /// test that lets the next interval pass in between has the server counting silence that was
    /// never there.
    /// </remarks>
    public async Task<bool> WaitForAnswerAsync(AgentConnection connection, long sequence)
    {
        ArgumentNullException.ThrowIfNull(connection);

        await PollAsync(
            () => Task.FromResult(ConnectionOf(connection.DeviceId)),
            current => !ReferenceEquals(current, connection) || connection.AnsweredPing >= sequence);

        return connection.AnsweredPing >= sequence;
    }

    /// <summary>Reads until a condition holds, or gives up and returns the last reading.</summary>
    /// <remarks>The last reading rather than a failure, so the caller's assertion shows what was there.</remarks>
    private static async Task<TValue> PollAsync<TValue>(Func<Task<TValue>> read, Func<TValue, bool> condition)
    {
        var started = TimeProvider.System.GetTimestamp();

        while (true)
        {
            var latest = await read();
            if (condition(latest) || TimeProvider.System.GetElapsedTime(started) >= Patience.Limit)
            {
                return latest;
            }

            await Task.Delay(25, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Signs in and attaches the session token to <see cref="Client"/>.</summary>
    public async Task SignInAsync(string password)
    {
        var response = await Client.PostAsJsonAsync(
            "/api/session",
            new LoginRequest { Password = password },
            ControlJson.Default.LoginRequest,
            TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();

        var login = await response.Content.ReadFromJsonAsync(
            ControlJson.Default.LoginResponse,
            TestContext.Current.CancellationToken);

        Client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", login!.Token);
    }

    /// <summary>Adopts a device through the operator route.</summary>
    public async Task AdoptAsync(string deviceId, string? name = null)
    {
        var query = name is null ? string.Empty : "?name=" + Uri.EscapeDataString(name);
        var response = await Client.PostAsync(
            $"/api/devices/{deviceId}/adopt{query}",
            content: null,
            TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();
    }

    /// <summary>Reads a device's live reconciliation state (§3.5).</summary>
    public async Task<DeviceReconcileResponse> GetReconcileAsync(string deviceId)
    {
        var response = await Client.GetAsync(
            $"/api/devices/{deviceId}/reconcile",
            TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();
        return await response.ReadAsync(ControlJson.Default.DeviceReconcileResponse);
    }

    /// <summary>
    /// Runs a device through the whole enrollment dance and returns its id.
    /// </summary>
    /// <remarks>
    /// Pending handshake, sign in, adopt. Four lines that appear at the top of nearly every test
    /// that needs an adopted frame, and that say nothing about what the test is for.
    /// </remarks>
    /// <param name="key">The device keypair.</param>
    /// <param name="password">The operator password, or null when this client is already signed in.</param>
    public async Task<string> EnrolAsync(ECDsa key, string? password = null)
    {
        ArgumentNullException.ThrowIfNull(key);

        await using (var pending = await ConnectAgentAsync(key))
        {
            if (pending.Result.Status != HandshakeStatus.Pending)
            {
                throw new InvalidOperationException(
                    $"A first connect should be answered '{HandshakeStatus.Pending}', not '{pending.Result.Status}'.");
            }
        }

        if (password is not null)
        {
            await SignInAsync(password);
        }

        var deviceId = DeviceIdentity.FingerprintOf(key.ExportSubjectPublicKeyInfo());
        await AdoptAsync(deviceId);
        return deviceId;
    }

    /// <summary>Reads a device's package inventory view.</summary>
    public async Task<DevicePackagesResponse> GetPackagesAsync(string deviceId)
    {
        var response = await Client.GetAsync(
            $"/api/devices/{deviceId}/packages",
            TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();
        return await response.ReadAsync(ControlJson.Default.DevicePackagesResponse);
    }

    /// <summary>Reads the fleet-wide package comparison.</summary>
    public async Task<FleetPackagesResponse> GetFleetPackagesAsync()
    {
        var response = await Client.GetAsync("/api/packages", TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.ReadAsync(ControlJson.Default.FleetPackagesResponse);
    }

    /// <summary>Polls the device package route until it satisfies a condition, or gives up.</summary>
    public Task<DevicePackagesResponse> WaitForPackagesAsync(
        string deviceId,
        Func<DevicePackagesResponse, bool> condition) =>
        PollAsync(() => GetPackagesAsync(deviceId), condition);

    /// <summary>Polls the fleet package route until it satisfies a condition, or gives up.</summary>
    public Task<FleetPackagesResponse> WaitForFleetPackagesAsync(Func<FleetPackagesResponse, bool> condition) =>
        PollAsync(GetFleetPackagesAsync, condition);

    /// <summary>Reads the call server's standing (§3.7).</summary>
    public async Task<LiveKitStatusResponse> GetLiveKitAsync()
    {
        var response = await Client.GetAsync("/api/livekit", TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.ReadAsync(ControlJson.Default.LiveKitStatusResponse);
    }

    /// <summary>Reads a device's fleet defaults, overrides and effective values side by side.</summary>
    public async Task<DeviceSettingsResponse> GetDeviceSettingsAsync(string deviceId)
    {
        var response = await Client.GetAsync(
            $"/api/devices/{deviceId}/settings",
            TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();
        return await response.ReadAsync(ControlJson.Default.DeviceSettingsResponse);
    }

    /// <summary>The effective value of one setting for one device, or null.</summary>
    public async Task<string?> EffectiveAsync(string deviceId, string key)
    {
        var settings = await GetDeviceSettingsAsync(deviceId);
        return settings.Effective.GetValueOrDefault(key);
    }

    /// <summary>Writes a fleet default over the operator route.</summary>
    public async Task<HttpResponseMessage> SetFleetSettingAsync(string key, string value) =>
        await Client.PutAsJsonAsync(
            $"/api/settings/{key}",
            new SettingValueRequest { Value = value },
            ControlJson.Default.SettingValueRequest,
            TestContext.Current.CancellationToken);

    /// <summary>Writes a per-device override over the operator route.</summary>
    public async Task<HttpResponseMessage> SetDeviceSettingAsync(string deviceId, string key, string value) =>
        await Client.PutAsJsonAsync(
            $"/api/devices/{deviceId}/settings/{key}",
            new SettingValueRequest { Value = value },
            ControlJson.Default.SettingValueRequest,
            TestContext.Current.CancellationToken);

    /// <summary>Reads a device's recent events.</summary>
    public async Task<DeviceEventsResponse> GetEventsAsync(string deviceId, int limit = 50)
    {
        var response = await Client.GetAsync(
            $"/api/devices/{deviceId}/events?limit={limit}",
            TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();
        return await response.ReadAsync(ControlJson.Default.DeviceEventsResponse);
    }

    /// <summary>Polls the reconcile route until it satisfies a condition, or gives up.</summary>
    /// <remarks>
    /// The agent's message crosses a real socket and is stored on the server's own task, so the
    /// route is eventually consistent with the send by a few milliseconds. Polling is the honest
    /// way to wait for that; asserting immediately would be a flake generator.
    /// </remarks>
    public Task<DeviceReconcileResponse> WaitForReconcileAsync(
        string deviceId,
        Func<ReconcileReport?, bool> condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return PollAsync(() => GetReconcileAsync(deviceId), latest => condition(latest.Report));
    }

    /// <summary>Polls the events route until it satisfies a condition, or gives up.</summary>
    public Task<DeviceEventsResponse> WaitForEventsAsync(
        string deviceId,
        Func<IReadOnlyList<DeviceEvent>, bool> condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return PollAsync(() => GetEventsAsync(deviceId), latest => condition(latest.Events));
    }

    /// <summary>Opens a device connection and runs the frozen handshake.</summary>
    /// <remarks>
    /// An adopted device is returned once the server holds its connection, not merely once it has
    /// been told <c>ok</c>. The server says so first and files the connection second, so in between
    /// the frame knows it is adopted while the operator's routes still call it offline, and a test
    /// that presses a button there is answered 409 or finds nothing to hang up on.
    /// </remarks>
    public async Task<TestAgent> ConnectAgentAsync(
        ECDsa key,
        int protocolVersion = ProtocolConstants.Version,
        bool signCorrectly = true,
        string? hardwareSerial = null,
        string? agentStatus = null)
    {
        ArgumentNullException.ThrowIfNull(key);

        var previous = ConnectionOf(DeviceIdentity.FingerprintOf(key.ExportSubjectPublicKeyInfo()));

        var agent = await TestAgent.ConnectAsync(
            BaseAddress,
            key,
            protocolVersion,
            signCorrectly,
            hardwareSerial,
            agentStatus);

        if (agent.Result.Status == HandshakeStatus.Ok
            && !await Patience.UntilAsync(() =>
                ConnectionOf(agent.DeviceId) is { } current && !ReferenceEquals(current, previous)))
        {
            throw new InvalidOperationException("The server said ok and never filed the connection.");
        }

        return agent;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        Client.Dispose();

        using var shutdown = new CancellationTokenSource(Patience.Limit);
        await _app.StopAsync(shutdown.Token);
        await _app.DisposeAsync();
        _workspace.Dispose();
    }
}

/// <summary>
/// A device, as far as the wire is concerned.
/// </summary>
/// <remarks>
/// Speaks only the frozen contract in <c>FrameLink.Protocol</c>, so it stays a faithful stand-in
/// for the real agent being built against the same types by a separate workstream.
/// </remarks>
public sealed class TestAgent : IAsyncDisposable
{
    private readonly ClientWebSocket _socket;
    private readonly Channel<WireEnvelope> _inbound =
        Channel.CreateUnbounded<WireEnvelope>(new UnboundedChannelOptions { SingleWriter = true });

    private readonly CancellationTokenSource _reading;
    private readonly Task _pump;

    private TestAgent(ClientWebSocket socket, string deviceId, HandshakeResult result)
    {
        _socket = socket;
        DeviceId = deviceId;
        Result = result;

        // The read side starts here and never stops until the socket does. See PumpAsync for why
        // it cannot be one receive per caller.
        _reading = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _pump = PumpAsync(_reading.Token);
    }

    /// <summary>The fingerprint this agent proved.</summary>
    public string DeviceId { get; }

    /// <summary>The server's verdict.</summary>
    public HandshakeResult Result { get; }

    /// <summary>Whether the server left the socket open after answering.</summary>
    public bool IsOpen => _socket.State is WebSocketState.Open;

    /// <summary>Connects, sends a hello, answers the challenge and reads the verdict.</summary>
    public static async Task<TestAgent> ConnectAsync(
        Uri baseAddress,
        ECDsa key,
        int protocolVersion = ProtocolConstants.Version,
        bool signCorrectly = true,
        string? hardwareSerial = null,
        string? agentStatus = null)
    {
        ArgumentNullException.ThrowIfNull(baseAddress);
        ArgumentNullException.ThrowIfNull(key);

        var spki = key.ExportSubjectPublicKeyInfo();
        var deviceId = DeviceIdentity.FingerprintOf(spki);
        var clientNonce = DeviceIdentity.NewNonce();

        var socket = new ClientWebSocket();
        var target = new Uri($"ws://{baseAddress.Authority}/agent");
        await socket.ConnectAsync(target, TestContext.Current.CancellationToken);

        await SendAsync(
            socket,
            WireMessage.KindHello,
            new HandshakeHello
            {
                ProtocolVersion = protocolVersion,
                AgentVersion = "0.0.1+test",
                DeviceId = deviceId,
                PublicKey = Convert.ToBase64String(spki),
                Nonce = clientNonce,
                HardwareSerial = hardwareSerial,
                AgentStatus = agentStatus,
            },
            ProtocolJson.Default.HandshakeHello);

        var challengeEnvelope = await ReceiveAsync(socket)
            ?? throw new InvalidOperationException("The server did not send a challenge.");
        var challenge = challengeEnvelope.PayloadAs(ProtocolJson.Default.HandshakeChallenge)
            ?? throw new InvalidOperationException("The challenge could not be read.");

        // The wrong-signature case signs a nonce the server never issued, which is exactly
        // what a replayed or forged proof looks like.
        var signedServerNonce = signCorrectly ? challenge.Nonce : DeviceIdentity.NewNonce();
        var signature = key.SignData(
            DeviceIdentity.ChallengeBytes(clientNonce, signedServerNonce, deviceId),
            HashAlgorithmName.SHA256);

        await SendAsync(
            socket,
            WireMessage.KindProof,
            new HandshakeProof { Signature = Convert.ToBase64String(signature) },
            ProtocolJson.Default.HandshakeProof);

        var resultEnvelope = await ReceiveAsync(socket)
            ?? throw new InvalidOperationException("The server did not answer the handshake.");
        var result = resultEnvelope.PayloadAs(ProtocolJson.Default.HandshakeResult)
            ?? throw new InvalidOperationException("The handshake result could not be read.");

        return new TestAgent(socket, deviceId, result);
    }

    /// <summary>
    /// Reads the next envelope, or null when the socket has closed and there is none.
    /// </summary>
    /// <param name="timeout">
    /// How long to listen. Only a test about listening itself names one; "nothing arrived within so
    /// many milliseconds" is never evidence that nothing was sent. A test that has to show that uses
    /// <see cref="ReadToCloseAsync"/>, or asks for something that is certain to come after it.
    /// </param>
    /// <remarks>
    /// The timeout is taken against the queue the pump fills, never against the socket. Timing
    /// out a read here is therefore an observation about traffic and nothing else: it leaves
    /// the connection exactly as it found it, which is the assumption every caller of this
    /// method was already making.
    /// </remarks>
    public async Task<WireEnvelope?> ReceiveAsync(TimeSpan? timeout = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        deadline.CancelAfter(timeout ?? Patience.Limit);

        try
        {
            return await _inbound.Reader.ReadAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (ChannelClosedException)
        {
            // The socket closed and everything it delivered has been read.
            return null;
        }
    }

    /// <summary>Reads on, as a healthy frame does, until an envelope of this kind arrives.</summary>
    /// <param name="kind">The kind to stop at. A ping is handed over rather than answered when it is asked for.</param>
    /// <param name="passed">Collects everything else that arrived on the way, pings excepted.</param>
    /// <returns>The envelope, or null when the socket closed without one or it never came.</returns>
    public async Task<WireEnvelope?> ReceiveKindAsync(string kind, ICollection<WireEnvelope>? passed = null)
    {
        // The guard is on the whole of it. A server that sends everything but the one thing asked for
        // still pings, so there is always a next envelope to read.
        var started = TimeProvider.System.GetTimestamp();

        while (TimeProvider.System.GetElapsedTime(started) < Patience.Limit
            && await ReceiveAsync() is { } envelope)
        {
            if (string.Equals(envelope.Kind, kind, StringComparison.Ordinal))
            {
                return envelope;
            }

            if (string.Equals(envelope.Kind, ControlWire.KindPing, StringComparison.Ordinal))
            {
                await PongAsync(ControlWire.SequenceOf(envelope));
            }
            else
            {
                passed?.Add(envelope);
            }
        }

        return null;
    }

    /// <summary>Reads everything the server still sends, up to and including its closing the socket.</summary>
    /// <remarks>
    /// What a test asserts "it was told nothing more" with. A socket that has closed delivers
    /// nothing afterwards, so what this returns is everything there will ever be, however slowly it
    /// came; listening for a while and hearing nothing is a statement about the while.
    /// </remarks>
    public async Task<IReadOnlyList<WireEnvelope>> ReadToCloseAsync()
    {
        await _pump.WaitAsync(Patience.Limit, TestContext.Current.CancellationToken);

        var rest = new List<WireEnvelope>();
        while (_inbound.Reader.TryRead(out var envelope))
        {
            rest.Add(envelope);
        }

        return rest;
    }

    /// <summary>Waits for the socket to stop being open, or gives up.</summary>
    /// <remarks>
    /// A close only becomes visible once a receive observes it, and the pump is the only thing
    /// receiving, so the close is awaited where it actually happens rather than polled for.
    /// </remarks>
    public async Task<bool> WaitForCloseAsync()
    {
        try
        {
            await _pump.WaitAsync(Patience.Limit, TestContext.Current.CancellationToken);
        }
        catch (TimeoutException)
        {
        }

        return _socket.State is not WebSocketState.Open;
    }

    /// <summary>Sends a reconciliation report on the <c>telemetry</c> channel (§4.1).</summary>
    public Task SendReportAsync(ReconcileReport report) =>
        SendAsync(
            _socket,
            ControlWire.KindReconcileReport,
            report,
            ProtocolJson.Default.ReconcileReport,
            ProtocolConstants.ChannelTelemetry);

    /// <summary>Sends a changed self-report on the <c>telemetry</c> channel (§3.5).</summary>
    public Task SendStatusAsync(string status) =>
        SendAsync(
            _socket,
            ControlWire.KindAgentStatus,
            new AgentStatusUpdate { DeviceId = DeviceId, Status = status },
            ProtocolJson.Default.AgentStatusUpdate,
            ProtocolConstants.ChannelTelemetry);

    /// <summary>Sends a package inventory on the <c>telemetry</c> channel (§4.1).</summary>
    public Task SendPackagesAsync(PackageInventory inventory) =>
        SendAsync(
            _socket,
            ControlWire.KindPackageInventory,
            inventory,
            ProtocolJson.Default.PackageInventory,
            ProtocolConstants.ChannelTelemetry);

    /// <summary>Sends one device event on the <c>events</c> channel (§4.1).</summary>
    public Task SendEventAsync(DeviceEvent deviceEvent) =>
        SendAsync(
            _socket,
            ControlWire.KindDeviceEvent,
            deviceEvent,
            ProtocolJson.Default.DeviceEvent,
            ProtocolConstants.ChannelEvents);

    /// <summary>Sends a well-formed envelope whose payload the server cannot read.</summary>
    /// <remarks>
    /// The shape a newer agent, or a damaged one, produces: the frozen envelope parses and the
    /// body does not. §4.2 makes that legible on purpose, so it must not close the socket.
    /// </remarks>
    public async Task SendGarbageOnAsync(string kind, string channel)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(
            $$"""{"magic":"framelink","kind":"{{kind}}","channel":"{{channel}}","payload":"not an object"}""");

        await _socket.SendAsync(
            bytes,
            WebSocketMessageType.Text,
            endOfMessage: true,
            TestContext.Current.CancellationToken);
    }

    /// <summary>Sends a pong, the way a live agent answers the server's liveness probe.</summary>
    public Task PongAsync(long sequence) =>
        SendAsync(
            _socket,
            ControlWire.KindPong,
            new AgentPong { Sequence = sequence },
            ProtocolJson.Default.AgentPong,
            ProtocolConstants.ChannelControl);

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_socket.State is WebSocketState.Open)
            {
                // Output half only. CloseAsync waits for the peer's answering close, and waiting
                // means receiving — which is the pump's job and cannot be done twice at once on
                // one socket.
                await _socket.CloseOutputAsync(
                    WebSocketCloseStatus.NormalClosure,
                    "done",
                    CancellationToken.None);
            }
        }
        catch (WebSocketException)
        {
        }
        catch (OperationCanceledException)
        {
        }

        // The pump ends by itself as soon as the peer tears the connection down, which it does
        // on seeing the close frame already flushed above. Cancelling is only the fallback for a
        // peer that leaves the socket hanging, and it aborts nothing that is still needed.
        try
        {
            await _pump.WaitAsync(Patience.Limit, TestContext.Current.CancellationToken);
        }
        catch (TimeoutException)
        {
            await _reading.CancelAsync();
            await _pump;
        }
        catch (OperationCanceledException)
        {
            await _pump;
        }

        _reading.Dispose();
        _socket.Dispose();
    }

    /// <summary>
    /// Drains the socket into <see cref="_inbound"/> for as long as the connection lives.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The read side has to be one uninterrupted loop, and this is the reason: cancelling a
    /// <see cref="ClientWebSocket"/> receive does not abandon the read, it aborts the
    /// connection. A "wait up to N milliseconds for a frame" built directly on the socket
    /// therefore destroys the thing the caller is about to assert against — and only on the
    /// runs where the frame happened to be late, which is what made it a flake rather than a
    /// bug. Draining here and timing out against the channel keeps a timeout meaning "nothing
    /// arrived", which is what every caller already assumed it meant.
    /// </para>
    /// <para>
    /// Frames that do not decode are dropped rather than treated as a close, matching what the
    /// server does with unreadable traffic on its side (§4.2).
    /// </para>
    /// </remarks>
    private async Task PumpAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];

        try
        {
            while (true)
            {
                using var assembled = new MemoryStream();
                WebSocketReceiveResult received;

                do
                {
                    received = await _socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
                    if (received.MessageType is WebSocketMessageType.Close)
                    {
                        return;
                    }

                    assembled.Write(buffer, 0, received.Count);
                }
                while (!received.EndOfMessage);

                if (WireMessage.Decode(assembled.ToArray()) is { } envelope)
                {
                    await _inbound.Writer.WriteAsync(envelope, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _inbound.Writer.TryComplete();
        }
    }

    private static async Task SendAsync<TPayload>(
        ClientWebSocket socket,
        string kind,
        TPayload payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TPayload> typeInfo,
        string? channel = null)
    {
        var bytes = WireMessage.Encode(kind, payload, typeInfo, channel);
        await socket.SendAsync(
            bytes,
            WebSocketMessageType.Text,
            endOfMessage: true,
            TestContext.Current.CancellationToken);
    }

    private static Task<WireEnvelope?> ReceiveAsync(ClientWebSocket socket) =>
        ReceiveAsync(socket, TestContext.Current.CancellationToken);

    private static async Task<WireEnvelope?> ReceiveAsync(
        ClientWebSocket socket,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        using var assembled = new MemoryStream();

        while (true)
        {
            var received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
            if (received.MessageType is WebSocketMessageType.Close)
            {
                return null;
            }

            assembled.Write(buffer, 0, received.Count);
            if (received.EndOfMessage)
            {
                return WireMessage.Decode(assembled.ToArray());
            }
        }
    }
}

/// <summary>Small helpers shared by the Fleet Manager tests.</summary>
public static class ControlTestHelpers
{
    /// <summary>Reads a JSON body with a source-generated contract.</summary>
    public static async Task<TValue> ReadAsync<TValue>(
        this HttpResponseMessage response,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TValue> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(response);

        var value = await response.Content.ReadFromJsonAsync(
            typeInfo,
            TestContext.Current.CancellationToken);

        return value ?? throw new JsonException($"The response body was not a {typeof(TValue).Name}.");
    }
}
