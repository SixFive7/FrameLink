using System.Globalization;
using FrameLink.Agent.Hosting;
using FrameLink.Agent.Reconcile;

namespace FrameLink.Agent.Resources;

/// <summary>
/// <c>unit.userconfig.disabled</c>: the image's own first-start questions stay off.
/// </summary>
/// <remarks>
/// <para>
/// <b>A fresh Raspberry Pi OS card asks for a keyboard layout, a user name and a password before
/// anything else, at every start, until somebody answers.</b> <c>userconfig.service</c> does that,
/// and it is enabled in the image. The generated card has no account on it and a frame has no
/// keyboard, so without this entry the questions stay for ever (decision 102).
/// </para>
/// <para>
/// <b>They stand on the terminal the agent paints its own text on.</b> The unit takes
/// <c>/dev/tty8</c>, brings it to the front and hangs it up when it ends, and that is the agent's
/// own terminal too (<c>TTYPath</c> in <c>fl-agent.service</c>). So this entry comes directly behind
/// <see cref="ScreenOwnerResource"/>: the right terminal can be in front with somebody else's
/// picture on it, and everything after it reports to a person through that screen.
/// </para>
/// <para>
/// <b>Before the account, because the questions rename the same one.</b> Whoever answers them has
/// their name put on uid 1000, and that is the account <see cref="LoginAccountResource"/> gives
/// this frame's name. Two programs that rename one account at one moment is the state neither of
/// them can repair.
/// </para>
/// <para>
/// <b>Masked by this agent, and as good when it is only disabled.</b> A mask is what cloud-init
/// leaves behind when the card carried an account, and it also stops somebody from starting the
/// questions by hand over the frame's screen. The image's own tool disables the unit when the
/// questions were answered; that is what a frame that was set up by hand looks like, and it is
/// left as it is.
/// </para>
/// </remarks>
public sealed class VendorSetupQuestionsResource : IResource
{
    /// <summary>The catalog id.</summary>
    public const string ResourceName = "unit.userconfig.disabled";

    /// <summary>The unit that asks them.</summary>
    public const string UnitName = "userconfig.service";

    private readonly ISystemControl _systemControl;

    /// <summary>Creates the resource.</summary>
    public VendorSetupQuestionsResource(ISystemControl systemControl)
    {
        ArgumentNullException.ThrowIfNull(systemControl);
        _systemControl = systemControl;
    }

    /// <inheritdoc/>
    public string Name => ResourceName;

    /// <inheritdoc/>
    public string Detected => "The setup questions that came with this frame's memory card are still switched on.";

    /// <inheritdoc/>
    public string WhyItMatters =>
        "They would cover the screen every time the frame starts, and wait for a keyboard that is not there.";

    /// <inheritdoc/>
    public async ValueTask<ResourceObservation> ObserveAsync(CancellationToken cancellationToken)
    {
        var enablement = await SystemdUnits
            .AnswerAsync(_systemControl, "is-enabled", UnitName, cancellationToken)
            .ConfigureAwait(false);

        // Only the three answers that outlive a restart. `masked-runtime` reads like the first of
        // them and is written under /run, so the questions would be back at the next start.
        return new ResourceObservation(
            enablement is "masked" or "disabled" or "not-found",
            $"{UnitName} masked, disabled or not there",
            enablement);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <c>--now</c>, unlike the enablements in this catalog: the questions are on the screen at this
    /// moment, and somebody could still answer them during the countdown to the restart.
    /// </remarks>
    public async ValueTask<ResourceAction> ActAsync(CancellationToken cancellationToken)
    {
        var result = await _systemControl
            .RunAsync(["mask", "--now", UnitName], cancellationToken)
            .ConfigureAwait(false);

        return new ResourceAction(
            $"systemctl mask --now {UnitName}" + (result.Succeeded ? string.Empty : $" (refused: {result.Output})"),
            "Switching off the setup questions that came with this frame's memory card. The frame answers them itself.");
    }
}

/// <summary>
/// <c>user.framelink.account</c>: the account this frame logs in with exists, and it is whole.
/// </summary>
/// <remarks>
/// <para>
/// <b>Nothing in the graph made it, and every card needs one.</b> The groups, the console login,
/// the compositor and the browser all belong to one unprivileged account, and until this entry
/// existed the frame took it for granted: the guides have a person type it into Raspberry Pi
/// Imager. A generated card has no such person (decision 102).
/// </para>
/// <para>
/// <b>Whole means what the rest of the frame relies on.</b> The home directory is the one that
/// carries its name, in the database and on the card, because every file for that session is written
/// there. The shell is one that logs in. The group has its name, because files are handed over to
/// <c>name:name</c>. And there is a password that somebody chose, or a lock; never nothing, because
/// the account is in <c>sudo</c> and an empty password makes everything that runs under it root, and
/// never an account <c>/etc/shadow</c> does not know, because every login refuses that one.
/// </para>
/// <para>
/// <b>Silence is not a fault.</b> When the accounts cannot be read there is nothing to conclude, so
/// nothing is changed, no restart is spent and the question is put again. The three restarts of this
/// entry would otherwise stop a frame on which nothing was ever wrong.
/// </para>
/// <para>
/// <b>An account that works is never touched.</b> A frame that was set up by hand is in sync with
/// the name, the password and the shell somebody gave it. No password is ever written by this agent
/// and none is read: <c>passwd -S</c> says whether there is one and nothing about it.
/// </para>
/// <para>
/// <b>Making and repairing are the same steps.</b> A fresh image keeps a place for the account:
/// <c>pi</c> under uid 1000, in every group the hardware needs, with <c>nologin</c> for a shell and
/// a locked password. The Act gives it this frame's name and then goes on with the steps that finish
/// an unfinished account, in the order in which the image's own tool takes them. So a frame that
/// lost its power between two of them, or a card on which that tool was cut off after the name,
/// comes back to an account that is unfinished in a way the next Act already repairs. That holds
/// inside the new name too: it is written to one file after another, and a cut between the first two
/// leaves an account without a line in <c>/etc/shadow</c>. The image's own tool is not used: it
/// ends without an error whatever happened inside it, and when the name is already right it skips
/// everything that comes after the name.
/// </para>
/// <para>
/// <b>Nobody can be moved while they are logged in.</b> <c>usermod</c> gives no new name and no new
/// home to an account that runs anything, and a frame logs its account in on the first terminal at
/// every start. So an unfinished account that already has that login would refuse all three
/// attempts. The Act then ends the login and asks once more, and the restart behind every change
/// brings the login back.
/// </para>
/// <para>
/// <b>Only the place the image keeps gets this frame's name.</b> Its home says which one that is. An
/// account under uid 1000 that nobody can log in to and that lives anywhere else belongs to a
/// service, and this frame's own account is made beside it.
/// </para>
/// <para>
/// <b>Three things are left to a person.</b> A name that belongs to the system, a name the image's
/// own questions would refuse, and an account with its home somewhere else than the image or this
/// frame puts it: moving somebody's files is not a repair.
/// </para>
/// </remarks>
public sealed class LoginAccountResource : IResource
{
    /// <summary>The catalog id.</summary>
    public const string ResourceName = "user.framelink.account";

    /// <summary>The name of the place a fresh image keeps, and of its group.</summary>
    public const string ImageAccount = "pi";

    /// <summary>Where that place has its home.</summary>
    public const string ImageHome = LoginUserSession.HomeRoot + "/" + ImageAccount;

    /// <summary>The shell this agent gives an account that has none to log in with.</summary>
    public const string LoginShell = "/bin/bash";

    /// <summary>What <c>usermod</c> ends with when the account it should change is running something.</summary>
    private const int IsInUse = 8;

    /// <summary>The longest name the image's own questions take.</summary>
    private const int LongestName = 32;

    private readonly ISystemFiles _files;
    private readonly IProcessRunner _processes;
    private readonly IUserSession _session;
    private readonly FleetValues _values;

    /// <summary>Creates the resource.</summary>
    /// <param name="files">Where the home directory is looked for.</param>
    /// <param name="processes">How the account tools are run.</param>
    /// <param name="session">Whose name the account should have.</param>
    /// <param name="values">
    /// Whether that name was asked for. An account under another name that works is only passed over
    /// for a second one when somebody asked for the second one by name.
    /// </param>
    public LoginAccountResource(
        ISystemFiles files,
        IProcessRunner processes,
        IUserSession session,
        FleetValues values)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(processes);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(values);

        _files = files;
        _processes = processes;
        _session = session;
        _values = values;
    }

    /// <inheritdoc/>
    public string Name => ResourceName;

    /// <inheritdoc/>
    public IReadOnlyList<string> DependsOn => [VendorSetupQuestionsResource.ResourceName];

    /// <inheritdoc/>
    public string Detected => "The account this frame logs in with is missing, or only half made.";

    /// <inheritdoc/>
    public string WhyItMatters => "The pictures and the calls run under that account, so without it nothing can start.";

    /// <summary>Whether this agent may make an account with that name.</summary>
    /// <remarks>
    /// The image's own rule: a small letter, then small letters, digits and hyphens. It is also what
    /// keeps a value from the Fleet Manager from being read as an option by the tools below.
    /// </remarks>
    public static bool MayBeMade(string user)
    {
        ArgumentNullException.ThrowIfNull(user);

        return user.Length is > 0 and <= LongestName
            && char.IsAsciiLetterLower(user[0])
            && user.All(letter => char.IsAsciiLetterLower(letter) || char.IsAsciiDigit(letter) || letter == '-');
    }

    /// <inheritdoc/>
    public async ValueTask<ResourceObservation> ObserveAsync(CancellationToken cancellationToken)
    {
        // Asked before the name is, as in the Act and for its reason.
        var first = await PasswdDatabase.FindFirstOrdinaryAsync(_processes, cancellationToken).ConfigureAwait(false);
        var user = _session.UserName;
        var home = _session.HomeDirectory;
        var expected = $"{user}, with its home in {home}, a shell to log in with, and a password that is locked or was chosen by somebody";

        var answer = await PasswdDatabase.FindAsync(_processes, user, cancellationToken).ConfigureAwait(false);

        if (!first.Answered || !answer.Answered)
        {
            return ResourceObservation.Unevaluable(
                expected,
                $"the accounts on this frame could not be read ({(first.Answered ? answer.Why : first.Why)})");
        }

        if (answer.Entry is not { } account)
        {
            return new ResourceObservation(false, expected, $"there is no account called {user}");
        }

        if (account.Uid < PasswdDatabase.FirstOrdinaryUid)
        {
            return new ResourceObservation(false, expected, BelongsToTheSystem(account));
        }

        var state = await LookAsync(account, home, cancellationToken).ConfigureAwait(false);
        var wrong = state.Wrong(account, home);

        return new ResourceObservation(
            wrong.Count == 0,
            expected,
            wrong.Count == 0
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"{user}, uid {account.Uid}, home {account.Home}, shell {account.Shell}, {state.Password}")
                : string.Join("; ", wrong));
    }

    /// <inheritdoc/>
    public async ValueTask<ResourceAction> ActAsync(CancellationToken cancellationToken)
    {
        // Asked before the name is. When the first ordinary account could not be seen, the name
        // below it may be the fallback instead of the one somebody gave this frame.
        var first = await PasswdDatabase.FindFirstOrdinaryAsync(_processes, cancellationToken).ConfigureAwait(false);
        var user = _session.UserName;
        var home = _session.HomeDirectory;
        var own = await PasswdDatabase.FindAsync(_processes, user, cancellationToken).ConfigureAwait(false);

        if (!first.Answered || !own.Answered)
        {
            return Left(
                $"no account made or changed: the ones on this frame could not be read ({(first.Answered ? own.Why : first.Why)})",
                "This frame could not see which accounts it has, so it changed none of them.");
        }

        var done = new List<string>(6);

        if (own.Entry is null)
        {
            if (!MayBeMade(user))
            {
                return Left(
                    $"no account made: '{user}' is not a name this frame may give one",
                    "The name this frame was given for its own account cannot be used. Somebody has to choose another one.");
            }

            if (first.Entry is { CanLogIn: false } kept && IsWhereItMayBe(kept.Home, home))
            {
                await MoveAsync(done, kept.Uid, ["-l", user, kept.Name], cancellationToken).ConfigureAwait(false);
            }
            else if (first.Entry is { CanLogIn: true } somebody && _values.Find(LoginUserSession.SettingKey) is null)
            {
                return Left(
                    $"no account made: {somebody.Name} is the account of this frame, and it is used after a restart",
                    "This frame already has an account to log in with. Starting again so that it is used.");
            }
            else
            {
                await RunAsync(done, "useradd", ["-m", "-U", "-s", LoginShell, user], cancellationToken).ConfigureAwait(false);
            }

            own = await PasswdDatabase.FindAsync(_processes, user, cancellationToken).ConfigureAwait(false);
        }

        if (own.Entry is { } account)
        {
            if (account.Uid < PasswdDatabase.FirstOrdinaryUid)
            {
                return Left(
                    Record(done, $"nothing changed: {BelongsToTheSystem(account)}"),
                    "The name this frame was given for its own account is taken by the system. Somebody has to choose another one.");
            }

            if (!IsWhereItMayBe(account.Home, home))
            {
                return Left(
                    Record(done, $"nothing changed: the home of {account.Name} is {account.Home}, and moving somebody's files is a person's decision"),
                    "The account of this frame keeps its files in another place than the frame expects. Somebody has to look at that.");
            }

            await FinishAsync(done, account, home, cancellationToken).ConfigureAwait(false);
        }

        return new ResourceAction(
            done.Count == 0 ? "nothing left to change" : string.Join("; ", done),
            $"Making the account '{user}', which this frame logs in with, and finishing what was missing from it.");
    }

    /// <summary>Everything between an account that has the right name and one that is whole.</summary>
    private async Task FinishAsync(
        List<string> done,
        PasswdEntry account,
        string home,
        CancellationToken cancellationToken)
    {
        var user = account.Name;
        var state = await LookAsync(account, home, cancellationToken).ConfigureAwait(false);

        if (!string.Equals(account.Home, home, StringComparison.Ordinal))
        {
            // `-m` moves the old directory along and refuses when the new one is already there. In
            // that case only the entry is still wrong.
            await MoveAsync(
                done,
                account.Uid,
                _files.DirectoryExists(home) ? ["-d", home, user] : ["-d", home, "-m", user],
                cancellationToken).ConfigureAwait(false);
        }

        if (!state.GroupHasItsName)
        {
            await RunAsync(done, "groupmod", ["-n", user, ImageAccount], cancellationToken).ConfigureAwait(false);
        }

        if (!account.CanLogIn)
        {
            await RunAsync(done, "usermod", ["-s", LoginShell, user], cancellationToken).ConfigureAwait(false);
        }

        if (!_files.DirectoryExists(home))
        {
            // The entry is right and there is nothing behind it: the power went between the two.
            // 0077 leaves the directory to its owner alone, as Debian's own useradd does.
            await RunAsync(done, "mkhomedir_helper", [user, "0077"], cancellationToken).ConfigureAwait(false);
        }

        if (state.Password == PasswordState.None)
        {
            await RunAsync(done, "passwd", ["-l", user], cancellationToken).ConfigureAwait(false);
        }

        if (state.Password == PasswordState.NoLine)
        {
            // Makes the missing line, with a lock where a password would stand. `passwd -l` cannot:
            // it changes a line that is there.
            await RunAsync(done, "usermod", ["-p", "!", user], cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<AccountState> LookAsync(PasswdEntry account, string home, CancellationToken cancellationToken)
    {
        var group = await _processes
            .RunAsync("id", ["-gn", account.Name], ProcessDeadline.Local, cancellationToken)
            .ConfigureAwait(false);

        var password = await _processes
            .RunAsync("passwd", ["-S", account.Name], ProcessDeadline.Local, cancellationToken)
            .ConfigureAwait(false);

        return new AccountState(
            _files.DirectoryExists(home),
            string.Equals(account.Name, ImageAccount, StringComparison.Ordinal)
                || !string.Equals(group.StandardOutput.Trim(), ImageAccount, StringComparison.Ordinal),
            PasswordState.In(password, account.Shadowed));
    }

    /// <summary>
    /// Gives an account another name or another home, and ends what it is logged in with when that is
    /// in the way.
    /// </summary>
    /// <remarks>
    /// The login on the first terminal is stopped together with everything of that user, because it
    /// would log the account in again at once. Both come back with the restart.
    /// </remarks>
    private async Task MoveAsync(
        List<string> done,
        int uid,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var result = await RunAsync(done, "usermod", arguments, cancellationToken).ConfigureAwait(false);

        if (result.ExitCode == IsInUse)
        {
            await RunAsync(
                done,
                "systemctl",
                ["stop", ConsoleAutologinResource.UnitName, string.Create(CultureInfo.InvariantCulture, $"user-{uid}.slice")],
                cancellationToken).ConfigureAwait(false);
            await RunAsync(done, "usermod", arguments, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Runs one step, and writes down what it was and what came of it.</summary>
    /// <remarks>
    /// Every step runs whatever became of the one before it, because each of them mends one thing
    /// and none makes another worse. What is still wrong afterwards is what the next Observe finds.
    /// </remarks>
    private async Task<ProcessResult> RunAsync(
        List<string> done,
        string tool,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var result = await _processes
            .RunAsync(tool, arguments, ProcessDeadline.Service, cancellationToken)
            .ConfigureAwait(false);

        done.Add(
            $"{tool} {string.Join(' ', arguments)}"
            + (result.Succeeded ? string.Empty : $" (refused: {result.Combined.Replace('\n', ' ').Trim()})"));

        return result;
    }

    private static ResourceAction Left(string change, string gloss) => new(change, gloss);

    /// <summary>Whether an account with that home is one this agent may finish or give a name.</summary>
    private static bool IsWhereItMayBe(string accountHome, string home) =>
        string.Equals(accountHome, home, StringComparison.Ordinal)
            || string.Equals(accountHome, ImageHome, StringComparison.Ordinal);

    /// <summary>The steps already taken, if any, and then why it went no further.</summary>
    private static string Record(List<string> done, string rest) =>
        done.Count == 0 ? rest : $"{string.Join("; ", done)}; after that {rest}";

    private static string BelongsToTheSystem(PasswdEntry account) => string.Create(
        CultureInfo.InvariantCulture,
        $"{account.Name} is an account of the system itself (uid {account.Uid}), not one to log in with");

    /// <summary>What <c>passwd -S</c> says about a password, in words, without saying the password.</summary>
    private static class PasswordState
    {
        public const string Locked = "password locked";

        public const string Chosen = "password chosen by somebody";

        public const string None = "no password at all, so whatever reaches this account can also become root";

        public const string NoLine = "no line in /etc/shadow, so every login refuses it";

        public const string Unread = "password not looked at";

        /// <remarks>
        /// <para>
        /// The second word of the line: <c>L</c>, <c>NP</c> or <c>P</c>. A line that says none of the
        /// three is reported and not judged, because the login on the console does not ask for one.
        /// </para>
        /// <para>
        /// Five more words follow, about the age of the password, and they come out of
        /// <c>/etc/shadow</c>. Without a line there <c>passwd -S</c> stops after the second word. It
        /// takes that one from the <c>x</c> in <c>/etc/passwd</c>, and reads it as a password somebody
        /// chose.
        /// </para>
        /// </remarks>
        public static string In(ProcessResult answer, bool shadowed)
        {
            var words = answer.Succeeded
                ? answer.StandardOutput.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                : [];

            return words switch
            {
                [_, _] when shadowed => NoLine,
                [_, "L", ..] => Locked,
                [_, "NP", ..] => None,
                [_, "P", ..] => Chosen,
                _ => Unread,
            };
        }
    }

    /// <summary>What is on the frame besides the one line in the passwd database.</summary>
    private sealed record AccountState(bool HomeExists, bool GroupHasItsName, string Password)
    {
        public List<string> Wrong(PasswdEntry account, string home)
        {
            var wrong = new List<string>(5);

            if (!string.Equals(account.Home, home, StringComparison.Ordinal))
            {
                wrong.Add($"the home of {account.Name} is {account.Home}");
            }

            if (!HomeExists)
            {
                wrong.Add($"{home} does not exist");
            }

            if (!account.CanLogIn)
            {
                wrong.Add($"the shell of {account.Name} is {account.Shell}, so nobody can log in to it");
            }

            if (!GroupHasItsName)
            {
                wrong.Add($"the group of {account.Name} is still called {ImageAccount}");
            }

            if (Password is PasswordState.None or PasswordState.NoLine)
            {
                wrong.Add($"{account.Name} has {Password}");
            }

            return wrong;
        }
    }
}

/// <summary>
/// <c>unit.getty-tty1.enabled</c>: a login starts on the frame's first terminal at every start.
/// </summary>
/// <remarks>
/// <para>
/// <b>The image leaves this one switched off, and nothing in the graph switched it on.</b> Its
/// first-start questions enable <c>getty@tty1</c> when they have been answered, and until then
/// tty1 has no login at all. <see cref="ConsoleAutologinResource"/> writes what that login does. On a
/// card nobody answered the questions on, it was a perfect drop-in for a unit that never started,
/// and the frame spent its three restarts on it (decision 102).
/// </para>
/// <para>
/// Separate from the drop-in for the reason every unit here has two entries: a file can be right
/// while nothing ever starts it, and the two have different repairs. A mask is a decision somebody
/// made, and is reported instead of reversed.
/// </para>
/// </remarks>
public sealed class ConsoleLoginEnabledResource : IResource
{
    /// <summary>The catalog id.</summary>
    public const string ResourceName = "unit.getty-tty1.enabled";

    private readonly ISystemControl _systemControl;

    /// <summary>Creates the resource.</summary>
    public ConsoleLoginEnabledResource(ISystemControl systemControl)
    {
        ArgumentNullException.ThrowIfNull(systemControl);
        _systemControl = systemControl;
    }

    /// <inheritdoc/>
    public string Name => ResourceName;

    /// <inheritdoc/>
    public string Detected => "This frame does not start a login on its own screen.";

    /// <inheritdoc/>
    public string WhyItMatters => "Everything it shows you starts from that login.";

    /// <inheritdoc/>
    public async ValueTask<ResourceObservation> ObserveAsync(CancellationToken cancellationToken)
    {
        var enablement = await SystemdUnits
            .AnswerAsync(_systemControl, "is-enabled", ConsoleAutologinResource.UnitName, cancellationToken)
            .ConfigureAwait(false);

        // A machine without a console has no such unit, and is not a frame with a broken login:
        // the same way out as the drop-in's own entry takes.
        return enablement is "not-found"
            ? new ResourceObservation(
                true,
                SystemdUnits.EnabledState,
                $"there is no {ConsoleAutologinResource.UnitName} on this machine")
            : new ResourceObservation(
                string.Equals(enablement, SystemdUnits.EnabledState, StringComparison.Ordinal),
                SystemdUnits.EnabledState,
                enablement + Note(enablement));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Without <c>--now</c>. The login it starts belongs after the restart, when the drop-in that
    /// says whom to log in is there as well.
    /// </remarks>
    public async ValueTask<ResourceAction> ActAsync(CancellationToken cancellationToken)
    {
        var enablement = await SystemdUnits
            .AnswerAsync(_systemControl, "is-enabled", ConsoleAutologinResource.UnitName, cancellationToken)
            .ConfigureAwait(false);

        if (SystemdUnits.IsMasked(enablement))
        {
            return new ResourceAction(
                $"{ConsoleAutologinResource.UnitName} left {enablement}: reversing a mask is the decision of whoever "
                    + "made it, not this agent's",
                "Somebody with access to this frame switched off its login, and only a person can put that back.");
        }

        var result = await _systemControl
            .RunAsync(["enable", ConsoleAutologinResource.UnitName], cancellationToken)
            .ConfigureAwait(false);

        return new ResourceAction(
            $"systemctl enable {ConsoleAutologinResource.UnitName}"
                + (result.Succeeded ? string.Empty : $" (refused: {result.Output})"),
            "Setting this frame to start a login on its own screen every time it comes on.");
    }

    private static string Note(string enablement) => SystemdUnits.IsMasked(enablement)
        ? $", which 'systemctl enable' cannot undo; only 'systemctl unmask {ConsoleAutologinResource.UnitName}' "
            + "run by a person puts it back"
        : string.Empty;
}
