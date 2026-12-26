using System.Globalization;

namespace FrameLink.Agent.Hosting;

/// <summary>One account, as the passwd database describes it.</summary>
/// <param name="Name">The account's name.</param>
/// <param name="Uid">Its number, which survives a change of name.</param>
/// <param name="Home">The home directory the login will use.</param>
/// <param name="Shell">What the login starts.</param>
public sealed record PasswdEntry(string Name, int Uid, string Home, string Shell)
{
    /// <summary>
    /// Whether anybody can be logged in as this account at all.
    /// </summary>
    /// <remarks>
    /// The shell is where Raspberry Pi OS keeps this. A fresh image already has an account under
    /// uid 1000: <c>pi</c>, in every group the hardware needs, with <c>nologin</c> for a shell. It
    /// is a place that is being kept for whoever sets the machine up, and it is nobody's account
    /// until it has been given a name and a shell. <c>su</c>, <c>runuser</c> and
    /// <c>agetty --autologin</c> all read the same field.
    /// </remarks>
    public bool CanLogIn =>
        !Shell.EndsWith("/nologin", StringComparison.Ordinal) && !Shell.EndsWith("/false", StringComparison.Ordinal);

    /// <summary>
    /// Whether the password is kept in <c>/etc/shadow</c>, which is what an <c>x</c> in its place means.
    /// </summary>
    public bool Shadowed { get; init; }

    /// <summary>Reads one line of <c>getent passwd</c>, or null when it is not one.</summary>
    public static PasswdEntry? Parse(string line)
    {
        ArgumentNullException.ThrowIfNull(line);

        var fields = line.Trim().Split(':');

        return fields.Length == 7
            && fields[0].Length > 0
            && int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var uid)
                ? new PasswdEntry(fields[0], uid, fields[5], fields[6]) { Shadowed = fields[1] == "x" }
                : null;
    }
}

/// <summary>What the passwd database said about one name or number.</summary>
/// <param name="Answered">
/// False when it said nothing: <c>getent</c> did not start, was killed at its deadline or failed.
/// </param>
/// <param name="Entry">The account, or null when there is none or nothing was said.</param>
/// <param name="Why">What went wrong, when it said nothing.</param>
/// <remarks>
/// Three answers and not two, because the agent makes accounts. "There is no such account" is a
/// reason to make one, "I could not look" never is.
/// </remarks>
public sealed record PasswdAnswer(bool Answered, PasswdEntry? Entry, string Why)
{
    /// <summary>The exit code <c>getent</c> has for a name that is not in the database.</summary>
    private const int NotFound = 2;

    /// <summary>Reads what <c>getent passwd</c> answered.</summary>
    public static PasswdAnswer From(ProcessResult result)
    {
        if (result.Succeeded && PasswdEntry.Parse(result.StandardOutput) is { } entry)
        {
            return new PasswdAnswer(true, entry, string.Empty);
        }

        return result.ExitCode == NotFound
            ? new PasswdAnswer(true, null, string.Empty)
            : new PasswdAnswer(
                false,
                null,
                result.Combined.Trim() is { Length: > 0 } said ? said.Replace('\n', ' ') : "no answer from getent");
    }
}

/// <summary>The one place that asks the passwd database about an account.</summary>
public static class PasswdDatabase
{
    /// <summary>The number of the first ordinary account on Debian; everything below is the system's.</summary>
    public const int FirstOrdinaryUid = 1000;

    /// <summary>The tool that reads the database the login itself will read.</summary>
    public const string Executable = "getent";

    /// <summary>Asks about one account.</summary>
    /// <param name="processes">How the question is put.</param>
    /// <param name="key">A name, or a number in decimals.</param>
    /// <param name="cancellationToken">Stops the wait.</param>
    public static async Task<PasswdAnswer> FindAsync(
        IProcessRunner processes,
        string key,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(processes);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        return PasswdAnswer.From(await processes
            .RunAsync(Executable, ["passwd", key], ProcessDeadline.Local, cancellationToken)
            .ConfigureAwait(false));
    }

    /// <summary>Asks who has the first ordinary uid.</summary>
    public static Task<PasswdAnswer> FindFirstOrdinaryAsync(
        IProcessRunner processes,
        CancellationToken cancellationToken) =>
        FindAsync(processes, FirstOrdinaryUid.ToString(CultureInfo.InvariantCulture), cancellationToken);
}
