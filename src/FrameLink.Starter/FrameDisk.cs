using System.Security.Cryptography;
using System.Text;
using FrameLink.Agent.Discovery;

namespace FrameLink.Starter;

/// <summary>What this program keeps on the card. Each member that changes something is one step.</summary>
/// <remarks>
/// One place for them, because the order of these steps is what makes a power cut harmless, and a test
/// can cut the power before and after each one.
/// </remarks>
public interface IFrameDisk
{
    /// <summary>Whether a whole agent is in place. Only a checked file ever gets that name.</summary>
    bool AgentIsThere { get; }

    /// <summary>Whether an agent on this card has been installed and started before.</summary>
    bool AgentIsHandedOver { get; }

    /// <summary>SHA-256 of the agent in place, or null when it cannot be read.</summary>
    string? AgentDigest();

    /// <summary>Starts an empty download beside the agent. It is never the file systemd starts.</summary>
    FileStream StartDownload();

    /// <summary>Gets every byte of the download onto the card and closes it.</summary>
    void FinishDownload(FileStream download);

    /// <summary>Gives the finished download the agent's name, in one step that is done or not done.</summary>
    void PlaceAgent();

    /// <summary>Records that the agent was handed over, and which Fleet Manager it came from.</summary>
    void RememberServer(IReadOnlyList<Uri> servers);
}

/// <summary>The real card.</summary>
public sealed class FrameDisk : IFrameDisk
{
    /// <summary>
    /// Where the agent lives. Every card ever made names this path, so it can never move.
    /// </summary>
    public const string DefaultAgentPath = "/usr/local/bin/fl-agent";

    /// <summary>The file that says the agent was handed over, and with which address.</summary>
    /// <remarks>
    /// The same <c>key=value</c> form as <c>framelink.conf</c> on the boot partition, read by the same
    /// code. Keeping the address matters for a frame that found its Fleet Manager on the local network:
    /// a frame that has been told where it belongs never asks the network again (§4.3).
    /// </remarks>
    public const string DefaultServerPath = "/var/lib/fl-starter/server.conf";

    /// <summary>Suffix of the download. Not <c>.new</c>, which is what the agent's own updater uses.</summary>
    public const string DownloadSuffix = ".starter";

    private const UnixFileMode Executable =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    /// <summary>Creates a disk over the paths of a frame, or over a test's own.</summary>
    public FrameDisk(string agentPath = DefaultAgentPath, string serverPath = DefaultServerPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverPath);

        AgentPath = agentPath;
        ServerPath = serverPath;
    }

    /// <summary>Path of the agent.</summary>
    public string AgentPath { get; }

    /// <summary>Path of the download. Beside the agent, because a rename is one step only within one folder.</summary>
    public string DownloadPath => AgentPath + DownloadSuffix;

    /// <summary>Path of the remembered address.</summary>
    public string ServerPath { get; }

    /// <inheritdoc/>
    public bool AgentIsThere => new FileInfo(AgentPath) is { Exists: true, Length: > 0 };

    /// <inheritdoc/>
    public bool AgentIsHandedOver => File.Exists(ServerPath);

    /// <inheritdoc/>
    public string? AgentDigest()
    {
        try
        {
            using var agent = File.OpenRead(AgentPath);
            return Convert.ToHexStringLower(SHA256.HashData(agent));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <inheritdoc/>
    public FileStream StartDownload()
    {
        var download = new FileStream(DownloadPath, FileMode.Create, FileAccess.Write, FileShare.None);

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(DownloadPath, Executable);
        }

        return download;
    }

    /// <inheritdoc/>
    public void FinishDownload(FileStream download)
    {
        ArgumentNullException.ThrowIfNull(download);

        // The rename below is one step for anybody who looks, but says nothing about whether the bytes
        // have reached the card. Without this a power cut could leave the right name on an empty file.
        download.Flush(flushToDisk: true);
        download.Dispose();
    }

    /// <inheritdoc/>
    public void PlaceAgent() => File.Move(DownloadPath, AgentPath, overwrite: true);

    /// <inheritdoc/>
    public void RememberServer(IReadOnlyList<Uri> servers)
    {
        ArgumentNullException.ThrowIfNull(servers);

        var text = new StringBuilder("# This frame's agent was handed over, from this Fleet Manager.\n");
        for (var index = 0; index < servers.Count && index < 2; index++)
        {
            text.Append(index == 0 ? BootFileEndpointSource.ControlUrlKey : BootFileEndpointSource.LanUrlKey)
                .Append('=').Append(servers[index].AbsoluteUri).Append('\n');
        }

        var staging = ServerPath + DownloadSuffix;
        Directory.CreateDirectory(Path.GetDirectoryName(ServerPath)!);

        using (var file = new FileStream(staging, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(Encoding.UTF8.GetBytes(text.ToString()));
            file.Flush(flushToDisk: true);
        }

        File.Move(staging, ServerPath, overwrite: true);
    }
}
