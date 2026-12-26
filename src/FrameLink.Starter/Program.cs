using System.Reflection;
using System.Runtime.InteropServices;
using FrameLink.Agent.Discovery;
using FrameLink.Agent.Hosting;

namespace FrameLink.Starter;

/// <summary>Entry point of <c>fl-starter</c>. It takes no arguments and reads no settings.</summary>
public static class Program
{
    /// <summary>Runs until systemd stops it.</summary>
    public static async Task<int> Main()
    {
        IAgentLog log = new StandardOutputLog();

        var version = typeof(Program).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
        var runtime = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? "linux-x64" : "linux-arm64";
        log.Info($"FrameLink starter {version} ({runtime}).");

        using var stop = new CancellationTokenSource();
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            stop.Cancel();
        });

        // The two waits that matter are in AgentFetch, where a slow link and a dead one can be told
        // apart. One limit over a whole download would cut off a frame on a slow line for ever.
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };

        var disk = new FrameDisk();
        var starter = new AgentStarter(
            disk,
            AddressSources(disk.ServerPath, HostTextFileReader.Instance, new UdpMulticastQuery(log)),
            new AgentFetch(http, disk, runtime),
            new AgentService(new CommandRunner(), disk.AgentPath),
            new ConsoleScreen(),
            log);

        try
        {
            await starter.RunAsync(stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // systemd asked for a stop. Whatever was half done is done again on the next start.
        }

        return 0;
    }

    /// <summary>Where the address of the Fleet Manager comes from, the first that has one deciding.</summary>
    /// <remarks>
    /// A frame that was told once where it belongs keeps to that (§4.3), then comes what the card was
    /// made with, and only a frame that has neither asks the network, where anything can answer.
    /// </remarks>
    public static IReadOnlyList<IEndpointSource> AddressSources(
        string rememberedPath,
        ITextFileReader files,
        IMulticastQuery network) =>
    [
        new BootFileEndpointSource(files, [rememberedPath]),
        new BootFileEndpointSource(files),
        new MdnsEndpointSource(network),
    ];
}
