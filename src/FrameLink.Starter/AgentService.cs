using System.ComponentModel;
using System.Diagnostics;

namespace FrameLink.Starter;

/// <summary>What a command did.</summary>
/// <param name="Succeeded">Whether it ran and reported success.</param>
/// <param name="Output">What it said, trimmed.</param>
public readonly record struct CommandResult(bool Succeeded, string Output);

/// <summary>Runs a program and waits for it.</summary>
public interface ICommandRunner
{
    /// <summary>Runs <paramref name="program"/> with <paramref name="arguments"/>.</summary>
    Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken);
}

/// <summary>Runs real programs.</summary>
public sealed class CommandRunner : ICommandRunner
{
    /// <summary>
    /// How long a command may take. Starting the agent can wait for the network, so minutes.
    /// </summary>
    public TimeSpan Limit { get; init; } = TimeSpan.FromMinutes(5);

    /// <inheritdoc/>
    public async Task<CommandResult> RunAsync(
        string program,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var start = new ProcessStartInfo(program, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Limit);

        try
        {
            using var process = Process.Start(start)!;

            try
            {
                // Both at once: a program that fills the pipe nobody reads never ends.
                var output = process.StandardOutput.ReadToEndAsync(limit.Token);
                var errors = process.StandardError.ReadToEndAsync(limit.Token);
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);

                var said = $"{await output.ConfigureAwait(false)}\n{await errors.ConfigureAwait(false)}".Trim();
                return new CommandResult(process.ExitCode == 0, said);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                cancellationToken.ThrowIfCancellationRequested();
                return new CommandResult(false, $"{program} did not finish within {Limit.TotalMinutes} minutes");
            }
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            // The file is there and this machine cannot run it.
            return new CommandResult(false, exception.Message);
        }
    }
}

/// <summary>What systemd says about the agent.</summary>
public enum AgentCondition
{
    /// <summary>It runs, or it is on its way up or down.</summary>
    Runs,

    /// <summary>
    /// It stands still and nothing is wrong with it. A person stopped it, or a hand-over was cut
    /// short: systemd says the same about both, so the card has to tell them apart.
    /// </summary>
    Stopped,

    /// <summary>A person masked or disabled it, or stopped it and it was slow to go. Not ours.</summary>
    LeftAlone,

    /// <summary>systemd has no usable instruction to start it with.</summary>
    NotInstalled,

    /// <summary>It stopped so often that systemd no longer starts it.</summary>
    GaveUp,
}

/// <summary>
/// The hand-over to the agent, and the one question asked about it afterwards.
/// </summary>
/// <remarks>
/// <para>
/// <b>The agent installs itself.</b> <c>fl-agent install</c> records the address, writes the agent's own
/// unit file and starts it, and has done so since the first agent. Using it means a card holds nothing
/// about how an agent is started, so an agent that changes its own unit needs no new card.
/// </para>
/// <para>
/// <b>Cards that are already in frames rely on four things here, and none of them may change:</b> the
/// verb <c>install</c>, its flags <c>--control-url</c> and <c>--lan-url</c>, exit code zero for success,
/// and the unit's name. <c>StarterTests</c> holds the agent to them.
/// </para>
/// </remarks>
public sealed class AgentService
{
    /// <summary>The agent's unit.</summary>
    public const string UnitName = "fl-agent.service";

    private const string Systemctl = "systemctl";

    private readonly ICommandRunner _commands;
    private readonly string _agentPath;

    /// <summary>Creates the service for the agent at <paramref name="agentPath"/>.</summary>
    public AgentService(ICommandRunner commands, string agentPath)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentPath);

        _commands = commands;
        _agentPath = agentPath;
    }

    /// <summary>Lets systemd start the agent again after it has given up on it.</summary>
    /// <remarks>
    /// This takes off the brake in the agent's own unit, so it is only for an agent that has not been
    /// tried yet. On a new card there is nothing to forget and the command fails, which is no news.
    /// </remarks>
    public async Task<bool> ForgetFailuresAsync(CancellationToken cancellationToken) =>
        (await _commands.RunAsync(Systemctl, ["reset-failed", UnitName], cancellationToken).ConfigureAwait(false))
        .Succeeded;

    /// <summary>Lets the agent on the card install and start itself.</summary>
    public async Task<CommandResult> HandOverAsync(IReadOnlyList<Uri> servers, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(servers);

        // Without an address the agent uses the one it already has, and says so when it has none.
        List<string> arguments = ["install"];
        if (servers.Count > 0)
        {
            arguments.AddRange(["--control-url", servers[0].AbsoluteUri]);
        }

        if (servers.Count > 1)
        {
            arguments.AddRange(["--lan-url", servers[1].AbsoluteUri]);
        }

        return await _commands.RunAsync(_agentPath, arguments, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Asks systemd how the agent is doing.</summary>
    public async Task<AgentCondition> ReadAsync(CancellationToken cancellationToken)
    {
        var shown = await _commands
            .RunAsync(
                Systemctl,
                ["show", UnitName, "-p", "LoadState", "-p", "UnitFileState", "-p", "ActiveState", "-p", "Result"],
                cancellationToken)
            .ConfigureAwait(false);

        var lines = shown.Output.Split('\n', StringSplitOptions.TrimEntries);

        if (lines.Contains("LoadState=not-found")
            || lines.Contains("LoadState=bad-setting")
            || lines.Contains("LoadState=error"))
        {
            return AgentCondition.NotInstalled;
        }

        if (lines.Contains("LoadState=masked"))
        {
            return AgentCondition.LeftAlone;
        }

        // Failed is where systemd leaves a unit it no longer starts. It leaves one there too when a
        // person stopped the agent and the agent was too slow to go, which it reports as a timeout.
        // That is a decision, and so is disabling it: starting the agent again would overrule it.
        if (lines.Contains("ActiveState=failed"))
        {
            return lines.Contains("Result=timeout") || lines.Contains("UnitFileState=disabled")
                ? AgentCondition.LeftAlone
                : AgentCondition.GaveUp;
        }

        if (lines.Contains("ActiveState=inactive"))
        {
            return AgentCondition.Stopped;
        }

        // Everything else is a word for running, starting or stopping. No word at all is no answer,
        // and no reason to touch anything.
        return lines.Any(line => line.StartsWith("ActiveState=", StringComparison.Ordinal))
            ? AgentCondition.Runs
            : AgentCondition.LeftAlone;
    }
}
