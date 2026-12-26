using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace FrameLink.Agent;

/// <summary>Facts about this build of the agent.</summary>
/// <remarks>
/// The version is the value the hourly update check <i>matches</i> against the served release
/// (§2.8) — not compares. Nothing here ever decides that one version is newer than another,
/// because downgrade is a first-class operation: reverting the container tag reverts the fleet
/// within the hour.
/// </remarks>
public static class AgentBuild
{
    /// <summary>Informational build version, e.g. <c>0.1.0+a1b2c3d</c>.</summary>
    public static string Version { get; } =
        typeof(AgentBuild).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion
        ?? "0.0.0-unknown";

    /// <summary>Runtime identifier of the running process, e.g. <c>linux-arm64</c>.</summary>
    /// <remarks>
    /// Sent to the update endpoint so the Fleet Manager serves the right binary. Virtual
    /// agents (§5.3) are the same agent built <c>linux-x64</c>, so this is genuinely varying
    /// rather than a constant waiting to be inlined.
    /// </remarks>
    public static string RuntimeIdentifier { get; } = BuildRuntimeIdentifier();

    /// <summary>Absolute path of the running binary, or <see langword="null"/> if unknown.</summary>
    /// <remarks>
    /// The updater renames over <i>this</i> path rather than a compiled-in one, so an agent
    /// installed somewhere unusual still updates itself correctly.
    /// </remarks>
    public static string? ExecutablePath => Environment.ProcessPath;

    private static string? _executableSha256;

    /// <summary>SHA-256 of the program this process is running, or null if it cannot be read.</summary>
    /// <remarks>
    /// <para>
    /// Through <c>/proc/self/exe</c> on a frame, and not through <see cref="ExecutablePath"/>: an
    /// update renames the new binary over that path while this process goes on, and the path then
    /// names the program that will run next. The kernel's link stays with the one that is running.
    /// </para>
    /// <para>
    /// Read once and kept, because it cannot change under a running process.
    /// </para>
    /// </remarks>
    public static string? ExecutableSha256()
    {
        if (_executableSha256 is { } known)
        {
            return known;
        }

        var path = OperatingSystem.IsLinux() ? "/proc/self/exe" : ExecutablePath;

        try
        {
            if (path is not null)
            {
                using var program = File.OpenRead(path);
                _executableSha256 = Convert.ToHexStringLower(SHA256.HashData(program));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Not knowing is not a fault: the version's name decides then, as it always did.
        }

        return _executableSha256;
    }

    private static string BuildRuntimeIdentifier()
    {
        var platform =
            OperatingSystem.IsLinux() ? "linux"
            : OperatingSystem.IsWindows() ? "win"
            : OperatingSystem.IsMacOS() ? "osx"
            : "unknown";

        var architecture = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X64 => "x64",
            Architecture.Arm => "arm",
            Architecture.X86 => "x86",
            _ => RuntimeInformation.ProcessArchitecture.ToString().ToUpperInvariant(),
        };

        return $"{platform}-{architecture}";
    }
}

/// <summary>Process exit codes the systemd unit and the harness both read.</summary>
public static class ExitCodes
{
    /// <summary>Ordinary shutdown, e.g. on SIGTERM.</summary>
    public const int Success = 0;

    /// <summary>The agent could not start at all; the reason is on the console and in the journal.</summary>
    public const int Unrecoverable = 1;

    /// <summary>
    /// A new binary is in place and the process is standing aside for it (§2.8).
    /// </summary>
    /// <remarks>
    /// Distinct from <see cref="Success"/> so that a restart caused by an update is legible in
    /// <c>systemctl status</c> instead of looking like an unexplained exit. The unit's
    /// <c>Restart=always</c> brings the new binary up either way.
    /// </remarks>
    public const int RestartToApplyUpdate = 75;
}
