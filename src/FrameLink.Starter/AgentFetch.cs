using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using FrameLink.Protocol;

namespace FrameLink.Starter;

/// <summary>What the Fleet Manager answered: a build to fetch, or why there is none.</summary>
/// <param name="Server">Who answered, when somebody did.</param>
/// <param name="Release">The build it serves for this frame.</param>
/// <param name="Trouble">Why there is no build. Set exactly when <paramref name="Release"/> is not.</param>
public sealed record FetchAnswer(Uri? Server, AgentRelease? Release, Trouble? Trouble);

/// <summary>
/// Asks the Fleet Manager which agent it serves, and brings exactly that file to the card.
/// </summary>
/// <remarks>
/// <para>
/// It uses the update route the agent uses (§4.2): <c>/agent/release/&lt;runtime&gt;</c>, answered with
/// the frozen <see cref="AgentRelease"/>. Neither ever changes shape, which is what lets a card made
/// years ago fetch the agent of today.
/// </para>
/// <para>
/// <b>Nothing gets the agent's name before all of it is checked</b>: that the answer is about this kind
/// of computer, that the file has exactly the promised size and digest, and that it really is a program
/// for this processor. The last one is there because a server that has the wrong file under the right
/// name publishes a digest that fits it perfectly.
/// </para>
/// </remarks>
public sealed class AgentFetch
{
    /// <summary>Far above any agent and far below what a card can hold.</summary>
    public const long LargestAgent = 256L * 1024 * 1024;

    private const int HeaderLength = 20;

    private readonly HttpClient _http;
    private readonly IFrameDisk _disk;
    private readonly string _runtime;

    /// <summary>Creates a fetch for a frame of the kind <paramref name="runtimeIdentifier"/>.</summary>
    public AgentFetch(HttpClient http, IFrameDisk disk, string runtimeIdentifier)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeIdentifier);

        _http = http;
        _disk = disk;
        _runtime = runtimeIdentifier;
    }

    /// <summary>How long a server may take to answer.</summary>
    public TimeSpan AnswerWithin { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a download may stand still. A slow line keeps going, a dead one is let go.
    /// </summary>
    public TimeSpan StandstillLimit { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>What both limits run on. Replaced only by a test, which has no minutes to spend.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>Where <paramref name="server"/> publishes its build for one kind of computer.</summary>
    public static Uri ReleaseAddress(Uri server, string runtimeIdentifier)
    {
        ArgumentNullException.ThrowIfNull(server);

        return new UriBuilder(server)
        {
            Path = $"{server.AbsolutePath.TrimEnd('/')}/agent/release/{runtimeIdentifier}",
            Query = string.Empty,
            Fragment = string.Empty,
        }.Uri;
    }

    /// <summary>Asks each server in turn and takes the first usable answer.</summary>
    public async Task<FetchAnswer> AskAsync(IReadOnlyList<Uri> servers, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(servers);

        FetchAnswer? answer = null;

        foreach (var server in servers)
        {
            var (release, trouble) = await AskOneAsync(server, cancellationToken).ConfigureAwait(false);
            if (release is not null)
            {
                return new FetchAnswer(server, release, null);
            }

            // The first server is the public one and the one a person knows, so its trouble is the one
            // worth telling.
            answer ??= new FetchAnswer(server, null, trouble);
        }

        return answer ?? throw new ArgumentException("There is no server to ask.", nameof(servers));
    }

    /// <summary>Downloads, checks and places one build.</summary>
    /// <returns>Null when the agent is in place, and otherwise what went wrong.</returns>
    public async Task<Trouble?> FetchAsync(Uri server, AgentRelease release, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(release);

        if (!Uri.TryCreate(server, release.Url, out var address))
        {
            return new Trouble(StarterWords.NothingToFetch(server), $"unusable download address '{release.Url}'");
        }

        using var limit = new CancellationTokenSource(AnswerWithin, Clock);
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);

        HttpResponseMessage response;
        try
        {
            response = await _http
                .GetAsync(address, HttpCompletionOption.ResponseHeadersRead, patience.Token)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (IsNetworkFailure(exception, cancellationToken))
        {
            return new Trouble(StarterWords.NoAnswer(server), $"{address}: {exception.Message}");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                return new Trouble(
                    StarterWords.NothingToFetch(server), $"{address} answered {(int)response.StatusCode}");
            }

            try
            {
                return await SaveAsync(server, release, response, limit, patience.Token, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return new Trouble(StarterWords.CannotSave, exception.Message);
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="header"/> starts a 64-bit Linux program for this kind of computer.
    /// </summary>
    public static bool IsProgramFor(string runtimeIdentifier, ReadOnlySpan<byte> header)
    {
        // The processor number in an ELF header: 183 is 64-bit Arm, 62 is x86-64.
        ushort machine = runtimeIdentifier switch
        {
            "linux-arm64" => 183,
            "linux-x64" => 62,
            _ => 0,
        };

        return machine != 0
            && header.Length >= HeaderLength
            && header[..6].SequenceEqual("\u007fELF\u0002\u0001"u8)
            && BinaryPrimitives.ReadUInt16LittleEndian(header[18..]) == machine;
    }

    private async Task<Trouble?> SaveAsync(
        Uri server,
        AgentRelease release,
        HttpResponseMessage response,
        CancellationTokenSource limit,
        CancellationToken patience,
        CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var download = _disk.StartDownload();

        var buffer = new byte[64 * 1024];
        var header = new byte[HeaderLength];
        long written = 0;

        while (true)
        {
            int read;
            try
            {
                limit.CancelAfter(StandstillLimit);
                read = await body.ReadAsync(buffer, patience).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsNetworkFailure(exception, cancellationToken))
            {
                return new Trouble(
                    StarterWords.ArrivedDamaged(server),
                    $"the download stopped after {written} of {release.SizeBytes} bytes: {exception.Message}");
            }

            if (read == 0)
            {
                break;
            }

            if (written < HeaderLength)
            {
                buffer.AsSpan(0, (int)Math.Min(read, HeaderLength - written)).CopyTo(header.AsSpan((int)written));
            }

            written += read;
            if (written > release.SizeBytes)
            {
                return new Trouble(
                    StarterWords.ArrivedDamaged(server),
                    $"the server sent more than the {release.SizeBytes} bytes it promised");
            }

            hash.AppendData(buffer, 0, read);
            await download.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        if (written != release.SizeBytes)
        {
            return new Trouble(
                StarterWords.ArrivedDamaged(server), $"{written} of {release.SizeBytes} bytes arrived");
        }

        var digest = Convert.ToHexStringLower(hash.GetHashAndReset());
        if (!string.Equals(digest, release.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            return new Trouble(
                StarterWords.ArrivedDamaged(server), $"SHA-256 {digest} arrived, {release.Sha256} was promised");
        }

        if (!IsProgramFor(_runtime, header))
        {
            return new Trouble(
                StarterWords.NothingToFetch(server), $"the file served for {_runtime} is not a program for it");
        }

        _disk.FinishDownload(download);
        _disk.PlaceAgent();
        return null;
    }

    private async Task<(AgentRelease? Release, Trouble? Trouble)> AskOneAsync(
        Uri server,
        CancellationToken cancellationToken)
    {
        var address = ReleaseAddress(server, _runtime);

        using var limit = new CancellationTokenSource(AnswerWithin, Clock);
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);

        try
        {
            using var response = await _http.GetAsync(address, patience.Token).ConfigureAwait(false);

            if (response.StatusCode is HttpStatusCode.NotFound)
            {
                return (null, new Trouble(StarterWords.NothingToFetch(server), $"{address} answered 404"));
            }

            if (!response.IsSuccessStatusCode)
            {
                return (null, new Trouble(
                    StarterWords.NoAnswer(server), $"{address} answered {(int)response.StatusCode}"));
            }

            var release = await response.Content
                .ReadFromJsonAsync(StarterJson.Default.AgentRelease, patience.Token)
                .ConfigureAwait(false);

            return Refuse(release) is { } reason
                ? (null, new Trouble(StarterWords.NothingToFetch(server), $"{address}: {reason}"))
                : (release, null);
        }
        catch (JsonException exception)
        {
            // Something answers there and it is not a Fleet Manager: a router's login page, usually.
            return (null, new Trouble(StarterWords.NoAnswer(server), $"{address}: {exception.Message}"));
        }
        catch (Exception exception) when (IsNetworkFailure(exception, cancellationToken))
        {
            return (null, new Trouble(StarterWords.NoAnswer(server), $"{address}: {exception.Message}"));
        }
    }

    /// <summary>Why an answer cannot be used, or null.</summary>
    private string? Refuse(AgentRelease? release)
    {
        if (release is null)
        {
            return "the answer is empty";
        }

        if (!string.Equals(release.RuntimeIdentifier, _runtime, StringComparison.Ordinal))
        {
            return $"the build is for {release.RuntimeIdentifier} and this frame is {_runtime}";
        }

        if (release.SizeBytes is <= 0 or > LargestAgent)
        {
            return $"a size of {release.SizeBytes} bytes is not an agent";
        }

        return release.Sha256 is { Length: 64 } digest && digest.All(char.IsAsciiHexDigit)
            ? null
            : "the digest is not a SHA-256";
    }

    /// <summary>
    /// Whether the network let us down, as opposed to somebody stopping this program.
    /// </summary>
    private static bool IsNetworkFailure(Exception exception, CancellationToken stop) =>
        !stop.IsCancellationRequested
        && exception is HttpRequestException or IOException or OperationCanceledException;
}

/// <summary>Reads the one wire type this program knows, without reflection.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AgentRelease))]
public sealed partial class StarterJson : JsonSerializerContext;
