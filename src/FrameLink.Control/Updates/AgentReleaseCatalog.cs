using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using FrameLink.Protocol;

namespace FrameLink.Control.Updates;

/// <summary>The starter this Fleet Manager puts in a generated image.</summary>
/// <param name="Path">Absolute path of the program.</param>
/// <param name="Version">Its version, which is not an agent version and is never matched against one.</param>
public sealed record StarterBuild(string Path, string Version);

/// <summary>
/// The update feed: what agent build this Fleet Manager serves, per runtime identifier.
/// </summary>
/// <remarks>
/// <para>
/// §1.2 principle 4 in one class. The container is the feed — no S3, no CDN, no
/// project-operated bucket in anyone's deployment — so agent version is a function of server
/// version and the wire protocol always matches. Reverting the container tag reverts the
/// fleet within the hour, because agents <i>match</i> the served version rather than taking
/// the greater of the two.
/// </para>
/// <para>
/// The binaries are produced by a separate workstream into a directory this class only ever
/// reads. Two layouts are accepted, and the version is what the file beside the program says.
/// </para>
/// <para>
/// <b>A version is served only when the program itself carries it.</b> An agent compares the served
/// name with its own and fetches the served build when the two differ. A name that the served build
/// does not have is never reached, and an agent from before decision 104, which goes by the name alone,
/// fetches the build it is already running, restarts into it, and starts over. So a program without its
/// version file, or with the version file of another build beside it, is not served at all, and a frame
/// that is told nothing keeps running what it has.
/// </para>
/// </remarks>
public sealed class AgentReleaseCatalog(ControlOptions options, ILogger<AgentReleaseCatalog> logger)
{
    /// <summary>The frame is a Pi 5, so this is the runtime identifier that matters (§1.1).</summary>
    public const string PrimaryRuntimeIdentifier = "linux-arm64";

    private const string BinaryName = "fl-agent";

    private const string StarterName = "fl-starter";

    private const string VersionSuffix = ".version";

    // The name every .NET program carries of itself. The agent has other names in it, and not this one.
    private const string StarterIdentity = StarterName + ".dll";

    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);

    /// <summary>Metadata for the runtime identifier the fleet actually runs, or null.</summary>
    public AgentRelease? TryGetDefault() => TryGet(PrimaryRuntimeIdentifier);

    /// <summary>Metadata for one runtime identifier, or null if nothing is published for it.</summary>
    /// <remarks>
    /// The program is read again only when it or its version file changes, so the hourly poll of an
    /// entire fleet costs two stat calls each rather than a rehash each. A refusal is remembered the
    /// same way: this answers a route that anybody can ask.
    /// </remarks>
    public AgentRelease? TryGet(string runtimeIdentifier)
    {
        if (!IsSafeRuntimeIdentifier(runtimeIdentifier))
        {
            return null;
        }

        var path = ResolveBinaryPath(runtimeIdentifier);
        if (path is null)
        {
            return null;
        }

        // Taken before the files are read: one that is replaced meanwhile is then read again.
        var stamp = Stamp.Of(path);
        if (_cache.TryGetValue(runtimeIdentifier, out var cached) && cached.Stamp == stamp)
        {
            return cached.Release;
        }

        if (!TryReadVersion(path, out var version) || !TryRead(path, out var program))
        {
            // A half-written binary from the build workstream is a transient state, not a
            // reason to serve wrong metadata. The next poll picks it up. The same goes for a version
            // file that could not be read just now: it says nothing about the build (decision 106).
            return null;
        }

        if (!Reports(path, program, version))
        {
            _cache[runtimeIdentifier] = new CacheEntry(null, stamp);
            return null;
        }

        var release = new AgentRelease
        {
            Version = version,
            RuntimeIdentifier = runtimeIdentifier,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(program)),
            SizeBytes = program.Length,

            // Server-relative and versionless (§4.2). The one route an agent too old to speak
            // the protocol must still be able to use to repair itself.
            Url = $"/agent/binary/{runtimeIdentifier}",
        };

        _cache[runtimeIdentifier] = new CacheEntry(release, stamp);
        return release;
    }

    /// <summary>
    /// The starter for a runtime identifier, or null if this server holds none.
    /// </summary>
    /// <remarks>
    /// It lies beside the agent and is found the same way, but it is not part of the feed: no route
    /// serves it and no frame asks for it. The one thing that reads it is the image generator (§3.9).
    /// A file that is not the starter is no starter, whatever it is called: on a card it would be the
    /// only program of ours, and a frame that cannot run it stays dark without a word.
    /// </remarks>
    public StarterBuild? TryGetStarter(string runtimeIdentifier)
    {
        if (Resolve(StarterName, runtimeIdentifier) is not { } path || !TryRead(path, out var program))
        {
            return null;
        }

        if (!IsProgramFor(runtimeIdentifier, program) || !Carries(program, StarterIdentity))
        {
            logger.ProgramRefused(path, $"it is not a {StarterName} for {runtimeIdentifier}");
            return null;
        }

        return TryReadVersion(path, out var version) && Reports(path, program, version)
            ? new StarterBuild(path, version)
            : null;
    }

    /// <summary>Absolute path of the served binary for a runtime identifier, or null.</summary>
    public string? ResolveBinaryPath(string runtimeIdentifier) => Resolve(BinaryName, runtimeIdentifier);

    private string? Resolve(string binaryName, string runtimeIdentifier)
    {
        if (!IsSafeRuntimeIdentifier(runtimeIdentifier) || string.IsNullOrEmpty(options.ReleaseDirectory))
        {
            return null;
        }

        // Layout A: build/out/<rid>/fl-agent — one directory per target.
        var nested = Path.Combine(options.ReleaseDirectory, runtimeIdentifier, binaryName);
        if (File.Exists(nested))
        {
            return Path.GetFullPath(nested);
        }

        // Layout B: build/out/fl-agent-<rid> — flat, one file per target.
        var flat = Path.Combine(options.ReleaseDirectory, $"{binaryName}-{runtimeIdentifier}");
        return File.Exists(flat) ? Path.GetFullPath(flat) : null;
    }

    /// <summary>
    /// Rejects anything that is not a plain runtime identifier.
    /// </summary>
    /// <remarks>
    /// The value arrives in a URL on a route with no authentication, and it is concatenated
    /// into a filesystem path. Allowing only lowercase letters, digits and hyphens is what
    /// keeps <c>/agent/binary/..%2f..%2fetc%2fpasswd</c> a 404 rather than a disclosure.
    /// </remarks>
    private static bool IsSafeRuntimeIdentifier(string value) =>
        !string.IsNullOrEmpty(value)
        && value.Length <= 32
        && value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    private bool TryRead(string path, out byte[] program)
    {
        try
        {
            program = File.ReadAllBytes(path);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.ProgramUnreadable(exception, path);
            program = [];
            return false;
        }
    }

    /// <summary>What the file beside a program says, empty when there is none; false when it cannot be read.</summary>
    private bool TryReadVersion(string binaryPath, out string declared)
    {
        var sidecar = binaryPath + VersionSuffix;

        try
        {
            declared = File.Exists(sidecar) ? File.ReadAllText(sidecar).Trim() : string.Empty;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.ProgramUnreadable(exception, sidecar);
            declared = string.Empty;
            return false;
        }
    }

    /// <summary>Whether a program reports the version that the file beside it gives it.</summary>
    /// <remarks>
    /// The same two looks inside the program that <c>build/build.sh</c> takes when it makes one. A
    /// frame's program cannot run on this machine, so it cannot be asked.
    /// </remarks>
    private bool Reports(string binaryPath, byte[] program, string declared)
    {
        var sidecar = binaryPath + VersionSuffix;

        if (declared.Length is 0 or > 128)
        {
            logger.ProgramRefused(binaryPath, $"there is no version in {sidecar}");
            return false;
        }

        // The build tools can lengthen a version by themselves, with a dot or a plus and a commit.
        // The program then reports the longer one.
        var lengthened = declared + (declared.Contains('+', StringComparison.Ordinal) ? '.' : '+');
        if (!Carries(program, declared) || Carries(program, lengthened))
        {
            logger.ProgramRefused(binaryPath, $"the program does not report version {declared}, which {sidecar} says it is");
            return false;
        }

        return true;
    }

    private static bool Carries(ReadOnlySpan<byte> program, string text) =>
        program.IndexOf(Encoding.UTF8.GetBytes(text)) >= 0;

    /// <summary>Whether a file is a 64-bit Linux program for this kind of computer.</summary>
    private static bool IsProgramFor(string runtimeIdentifier, ReadOnlySpan<byte> program)
    {
        // The processor number in an ELF header: 183 is 64-bit Arm, 62 is x86-64.
        ushort machine = runtimeIdentifier switch
        {
            "linux-arm64" => 183,
            "linux-x64" => 62,
            _ => 0,
        };

        return machine != 0
            && program.Length >= 20
            && program[..6].SequenceEqual("\u007fELF\u0002\u0001"u8)
            && BinaryPrimitives.ReadUInt16LittleEndian(program[18..]) == machine;
    }

    /// <summary>What a program and its version file looked like when they were read.</summary>
    private readonly record struct Stamp(
        long Length, DateTime WriteTimeUtc, long VersionLength, DateTime VersionWriteTimeUtc)
    {
        public static Stamp Of(string path)
        {
            var program = new FileInfo(path);
            var version = new FileInfo(path + VersionSuffix);
            return new Stamp(
                program.Exists ? program.Length : -1,
                program.LastWriteTimeUtc,
                version.Exists ? version.Length : -1,
                version.LastWriteTimeUtc);
        }
    }

    private sealed record CacheEntry(AgentRelease? Release, Stamp Stamp);
}
