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

    /// <summary>
    /// SHA-256 of the agent that had to go when a hand-over began that is not finished, empty when there
    /// was none, and null when no hand-over is unfinished.
    /// </summary>
    string? UnfinishedHandOver { get; }

    /// <summary>SHA-256 of the agent in place, or null when it cannot be read.</summary>
    string? AgentDigest();

    /// <summary>Starts an empty download beside the agent. It is never the file systemd starts.</summary>
    FileStream StartDownload();

    /// <summary>Gets every byte of the download onto the card and closes it.</summary>
    void FinishDownload(FileStream download);

    /// <summary>Takes away what is left of a download that did not become the agent.</summary>
    void DiscardDownload();

    /// <summary>Records that a hand-over begins, before anything on the frame is changed for it.</summary>
    void BeginHandOver();

    /// <summary>Gives the finished download the agent's name, in one step that is done or not done.</summary>
    void PlaceAgent();

    /// <summary>Records which Fleet Manager the agent came from.</summary>
    void RememberServer(IReadOnlyList<Uri> servers);

    /// <summary>Records that the agent has the frame now.</summary>
    void FinishHandOver();
}

/// <summary>The real card.</summary>
public sealed class FrameDisk : IFrameDisk
{
    /// <summary>
    /// Where the agent lives. Every card ever made names this path, so it can never move.
    /// </summary>
    public const string DefaultAgentPath = "/usr/local/bin/fl-agent";

    /// <summary>The file that says which Fleet Manager the agent came from.</summary>
    /// <remarks>
    /// It holds an address and says nothing about the agent; <see cref="HandOverPath"/> does that. The
    /// same <c>key=value</c> form as <c>framelink.conf</c> on the boot partition, read by the same code.
    /// Keeping the address matters for a frame that found its Fleet Manager on the local network: a frame
    /// that has been told where it belongs never asks the network again (§4.3).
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

    /// <summary>Path of the file that is there while a hand-over is not finished.</summary>
    /// <remarks>
    /// It marks what is unfinished and not what is done, because systemd reports an agent that a person
    /// stopped and one that was never started after a repair in exactly the same words. Without this
    /// file such an agent is taken for a stopped one and left alone.
    /// </remarks>
    public string HandOverPath => Path.Combine(Path.GetDirectoryName(ServerPath)!, "hand-over-unfinished");

    /// <summary>How a file on the card is opened to be written from the start.</summary>
    /// <remarks>
    /// Replaced only by a test, which cannot pull a plug and so looks at whether each file was forced
    /// onto the card before it got its name.
    /// </remarks>
    public Func<string, FileStream> Create { get; init; } =
        path => new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);

    /// <summary>How a file gets its permissions. Windows, where the tests run, has none to give.</summary>
    public Action<string, UnixFileMode> SetMode { get; init; } =
        OperatingSystem.IsWindows() ? (_, _) => { } : File.SetUnixFileMode;

    /// <inheritdoc/>
    public bool AgentIsThere => new FileInfo(AgentPath) is { Exists: true, Length: > 0 };

    /// <inheritdoc/>
    public string? UnfinishedHandOver
    {
        get
        {
            try
            {
                return File.Exists(HandOverPath) ? File.ReadAllText(HandOverPath) : null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return string.Empty;
            }
        }
    }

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
        var download = Create(DownloadPath);
        SetMode(DownloadPath, Executable);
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
    public void DiscardDownload()
    {
        try
        {
            File.Delete(DownloadPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // It only takes up room, and the next download writes over it.
        }
    }

    /// <inheritdoc/>
    public void BeginHandOver() => Write(HandOverPath, AgentDigest() ?? string.Empty);

    /// <inheritdoc/>
    public void PlaceAgent() => File.Move(DownloadPath, AgentPath, overwrite: true);

    /// <inheritdoc/>
    public void RememberServer(IReadOnlyList<Uri> servers)
    {
        ArgumentNullException.ThrowIfNull(servers);

        var text = new StringBuilder("# This frame's agent came from this Fleet Manager.\n");
        for (var index = 0; index < servers.Count && index < 2; index++)
        {
            text.Append(index == 0 ? BootFileEndpointSource.ControlUrlKey : BootFileEndpointSource.LanUrlKey)
                .Append('=').Append(servers[index].AbsoluteUri).Append('\n');
        }

        Write(ServerPath, text.ToString());
    }

    /// <inheritdoc/>
    public void FinishHandOver() => File.Delete(HandOverPath);

    private void Write(string path, string text)
    {
        var staging = path + DownloadSuffix;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        using (var file = Create(staging))
        {
            file.Write(Encoding.UTF8.GetBytes(text));
            file.Flush(flushToDisk: true);
        }

        File.Move(staging, path, overwrite: true);
    }
}
