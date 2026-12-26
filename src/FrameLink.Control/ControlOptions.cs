using System.Globalization;

namespace FrameLink.Control;

/// <summary>
/// Everything the Fleet Manager needs that is not code: paths, deadlines and the abuse
/// budgets of the open registration path.
/// </summary>
/// <remarks>
/// Read from environment variables rather than a config file, because §3.1 ships one
/// container with one volume — the operator authors a Compose file, not an appsettings
/// tree. Every value has a working default, so the only variable an operator must set is
/// <see cref="Authentication.OperatorCredential.EnvironmentVariable"/>, and even that one is
/// optional at start-up (§3.2).
/// </remarks>
public sealed record ControlOptions
{
    private readonly string _imageDirectory = "";

    /// <summary>Directory holding the SQLite database. The volume-mapped path in Docker.</summary>
    public string DataDirectory { get; init; } = "/var/lib/fl-control";

    /// <summary>Where the served agent binaries live. A concurrent workstream fills it.</summary>
    public string ReleaseDirectory { get; init; } = "";

    /// <summary>
    /// Where the pinned base image is kept and generated images are written (§3.9).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Defaults inside the data directory, so a self-hoster who does nothing gets a working
    /// setup on the one volume §3.1 already asks for. It is separately settable — and named
    /// in the refusal an operator sees when space runs out — because §3.1's budget genuinely
    /// does not cover this: a 2.8 GB base image, a 2.8 GB working copy and a 2.8 GB artifact
    /// are three orders of magnitude more than a SQLite file, and a database sharing a volume
    /// with a full disk is a worse failure than a refused image build.
    /// </para>
    /// <para>
    /// The working copy is made <i>inside</i> this directory rather than in a temporary one, so
    /// that publishing a finished image is a rename on the same filesystem rather than a second
    /// 2.8 GB copy. Pointing this somewhere else therefore moves all three files together, which
    /// is the only way the arithmetic stays true.
    /// </para>
    /// </remarks>
    public string ImageDirectory
    {
        get => string.IsNullOrEmpty(_imageDirectory) ? Path.Combine(DataDirectory, "images") : _imageDirectory;
        init => _imageDirectory = value ?? "";
    }

    /// <summary>Headroom demanded on top of one working copy before a build starts.</summary>
    /// <remarks>
    /// 256 MiB. The build itself needs exactly one image-sized copy, and this is what stops a
    /// volume being taken to literally zero bytes free — which would take the SQLite database
    /// down with it if the operator left both on the default volume.
    /// </remarks>
    public long ImageFreeSpaceSlackBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>
    /// Proxy addresses whose <c>X-Forwarded-For</c> is believed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Empty by default, and that default is a security decision rather than laziness: the
    /// address window of §3.3 is what stands between an internet-exposed registration path and
    /// unbounded anonymous noise, and trusting an unauthenticated header would let one attacker
    /// present a fresh source address per request. Behind Traefik (§3.8) the operator names the
    /// proxy explicitly.
    /// </para>
    /// <para>
    /// It is <b>not</b> the answer to a fleet sharing one budget, and reaching for it there was
    /// the mistake decision 87 records. The agent opens a bare <c>ClientWebSocket</c> and sets
    /// no forwarded header, so on a container's NAT'd published port there is no header to
    /// recover an address from and naming the gateway would only let every client on the LAN
    /// declare its own. That fault is fixed where it belongs, in
    /// <see cref="Agent.RegistrationRateLimiter"/>, by charging a proven device rather than an
    /// address.
    /// </para>
    /// </remarks>
    public IReadOnlyList<string> TrustedProxies { get; init; } = [];

    /// <summary>Interval between application-level pings on an adopted device's socket.</summary>
    public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(25);

    /// <summary>
    /// How long a socket may go without inbound traffic before it is torn down.
    /// </summary>
    /// <remarks>
    /// Two missed pings. §3.5: a pulled plug leaves a half-open TCP connection that never
    /// closes, so "presence is the socket" is only true if something actively proves the
    /// socket is still there.
    /// </remarks>
    public TimeSpan PongDeadline { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How long the handshake may take before the connection is abandoned.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long this server may work on one message of a device before it gives up the connection.
    /// </summary>
    /// <remarks>
    /// A device is not called silent while the server is busy with what it said, so work that never
    /// ends would keep it online for ever with old news (decision 106). A message is a write to the
    /// database, and each of those has a limit of thirty seconds.
    /// </remarks>
    public TimeSpan MessageDeadline { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How long ending a connection waits for whoever is still busy with it.</summary>
    /// <remarks>
    /// The other side, which has to answer a close, on an endpoint that is open to the internet; and
    /// this server's own work on the last message (decision 106).
    /// </remarks>
    public TimeSpan CloseTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Largest single wire frame accepted, so a hostile peer cannot exhaust memory.</summary>
    public int MaxFrameBytes { get; init; } = 256 * 1024;

    /// <summary>Hard cap on un-adopted device rows (§3.3).</summary>
    /// <remarks>
    /// Enforced by evicting the least recently seen pending rows rather than by refusing the
    /// newcomer. Refusal would mean a jammed queue answers a genuine frame with silence, and
    /// §2.6 is explicit that rejection is an answer and silence is not. An evicted noise row
    /// costs an attacker another connection; an evicted genuine row reappears on that frame's
    /// next reconnect.
    /// </remarks>
    public int PendingDeviceCap { get; init; } = 200;

    /// <summary>Age after which an un-adopted row is deleted (§3.3 auto-expiry).</summary>
    /// <remarks>Measured from last contact, so any frame that is actually running is never
    /// expired — it refreshes the timestamp on every reconnect.</remarks>
    public TimeSpan PendingDeviceTtl { get; init; } = TimeSpan.FromDays(7);

    /// <summary>How often expired pending rows and old events are swept.</summary>
    public TimeSpan ReaperInterval { get; init; } = TimeSpan.FromHours(1);

    /// <summary>
    /// How long device events and reconciliation history are kept (§3.5, decision 21).
    /// </summary>
    /// <remarks>
    /// One month, and never any photo or call content. Long enough that a fault which showed up
    /// as drift three weeks ago is still explainable; short enough that a single-volume SQLite
    /// file on an operator's server stays a file rather than a database problem.
    /// </remarks>
    public TimeSpan TelemetryRetention { get; init; } = TimeSpan.FromDays(31);

    /// <summary>
    /// <i>Unidentified</i> handshake attempts allowed from one address per
    /// <see cref="RateLimitWindow"/>.
    /// </summary>
    /// <remarks>
    /// This is the budget for traffic that has proved nothing: an anonymous flood, a forged
    /// proof, and a keypair this Fleet Manager has never met or has not yet adopted. An attempt
    /// that goes on to prove an identity the operator has acted on is released from this window
    /// and charged to <see cref="DeviceRateLimitAttempts"/> instead, so a household of healthy
    /// frames behind one NAT does not spend it (decision 87).
    /// </remarks>
    public int RateLimitAttempts { get; init; } = 20;

    /// <summary>
    /// Handshake attempts allowed from one <i>device</i> per <see cref="RateLimitWindow"/>.
    /// </summary>
    /// <remarks>
    /// Keyed on the public-key fingerprint, which §3.3 already makes the immutable identity, and
    /// charged only after the proof verifies — so it is the frame's own budget and no other
    /// frame can spend it. Generous against §4.1's capped exponential backoff, under which a
    /// legitimate frame makes a handful of attempts a minute even with a server down; a frame
    /// that exceeds it is one restarting in a loop, and it is told so rather than dropped.
    /// </remarks>
    public int DeviceRateLimitAttempts { get; init; } = 20;

    /// <summary>Width of both rate limiting windows (§3.3).</summary>
    /// <remarks>
    /// One width for both, deliberately. Two would mean an operator reading a refusal in the log
    /// had to work out which clock it was against before knowing when it clears.
    /// </remarks>
    public TimeSpan RateLimitWindow { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Cap on how many client addresses the limiter tracks at once.
    /// </summary>
    /// <remarks>
    /// Without it the limiter is itself the memory-exhaustion vector it exists to prevent.
    /// </remarks>
    public int MaxTrackedAddresses { get; init; } = 20_000;

    /// <summary>
    /// Cap on how many devices the limiter tracks at once.
    /// </summary>
    /// <remarks>
    /// The same ceiling for the same reason, but reaching it means something other than an
    /// attack: only an identity the operator has adopted or blocked ever enters this dictionary,
    /// so its size is bounded by the fleet rather than by anything a stranger can send.
    /// </remarks>
    public int MaxTrackedDevices { get; init; } = 20_000;

    /// <summary>Lifetime of an operator's browser session.</summary>
    public TimeSpan SessionLifetime { get; init; } = TimeSpan.FromHours(12);

    /// <summary>Full path of the SQLite database file.</summary>
    public string DatabasePath => Path.Combine(DataDirectory, "framelink.db");

    /// <summary>Builds options from the process environment, falling back to the defaults above.</summary>
    public static ControlOptions FromEnvironment()
    {
        var defaults = new ControlOptions();
        return new ControlOptions
        {
            DataDirectory = Read("FRAMELINK_DATA_DIR") ?? defaults.DataDirectory,
            ReleaseDirectory = Read("FRAMELINK_RELEASE_DIR") ?? LocateReleaseDirectory(),
            ImageDirectory = Read("FRAMELINK_IMAGE_DIR") ?? "",
            TrustedProxies = (Read("FRAMELINK_TRUSTED_PROXIES") ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            PendingDeviceCap = ReadInt("FRAMELINK_PENDING_CAP", defaults.PendingDeviceCap),
            PendingDeviceTtl = ReadDays("FRAMELINK_PENDING_TTL_DAYS", defaults.PendingDeviceTtl),
            RateLimitAttempts = ReadInt("FRAMELINK_RATE_LIMIT_ATTEMPTS", defaults.RateLimitAttempts),
            DeviceRateLimitAttempts = ReadInt(
                "FRAMELINK_DEVICE_RATE_LIMIT_ATTEMPTS",
                defaults.DeviceRateLimitAttempts),
        };

        static string? Read(string name)
        {
            var value = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        static int ReadInt(string name, int fallback) =>
            int.TryParse(Read(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
                ? parsed
                : fallback;

        static TimeSpan ReadDays(string name, TimeSpan fallback) =>
            int.TryParse(Read(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
                ? TimeSpan.FromDays(parsed)
                : fallback;
    }

    /// <summary>
    /// Finds the directory the agent binaries are published into.
    /// </summary>
    /// <remarks>
    /// In the container they sit beside the executable in <c>agent/</c>. The walk up towards a
    /// repository <c>build/out</c> is a development convenience only, so that <c>dotnet run</c>
    /// from a source tree serves whatever the agent workstream last built without anyone
    /// having to set a variable.
    /// </remarks>
    private static string LocateReleaseDirectory()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "agent");
        if (Directory.Exists(beside))
        {
            return beside;
        }

        var probe = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 8 && probe is not null; depth++, probe = probe.Parent)
        {
            var candidate = Path.Combine(probe.FullName, "build", "out");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        return beside;
    }
}
