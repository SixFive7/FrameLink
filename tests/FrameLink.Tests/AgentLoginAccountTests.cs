using FrameLink.Agent.Hosting;
using FrameLink.Agent.Reconcile;
using FrameLink.Agent.Resources;

namespace FrameLink.Tests;

/// <summary>
/// <c>unit.userconfig.disabled</c>, <c>user.framelink.account</c>, <c>unit.getty-tty1.enabled</c>
/// and the rule for whose account a frame uses (decision 102).
/// </summary>
/// <remarks>
/// The accounts are a stand-in that behaves like the tools do, refusals included, so that these
/// tests can take a frame from one state to the next. What the tools themselves say was read off a
/// Raspberry Pi OS image that ran.
/// </remarks>
public sealed class AgentLoginAccountTests
{
    private static CancellationToken None => TestContext.Current.CancellationToken;

    // ---- Whose account it is ----

    [Fact]
    public async Task The_place_a_fresh_image_keeps_is_not_this_frames_account()
    {
        using var frame = Frame.Fresh();

        Assert.Equal("framelink", frame.Session().UserName);
        Assert.Equal("/home/framelink", frame.Session().HomeDirectory);

        var observed = await frame.Account().ObserveAsync(None);

        Assert.False(observed.InSync);
        Assert.Equal("there is no account called framelink", observed.Observed);
    }

    [Theory]
    [InlineData("framelink")]
    [InlineData("pi")]
    [InlineData("alice")]
    public async Task An_account_that_works_is_the_frames_own_and_is_never_touched(string name)
    {
        using var frame = new Frame();
        frame.Accounts.Add(name, 1000, $"/home/{name}", "/bin/bash", password: "P");

        Assert.Equal(name, frame.Session().UserName);

        var observed = await frame.Account().ObserveAsync(None);

        Assert.True(observed.InSync, observed.Observed);
        Assert.Contains("password chosen by somebody", observed.Observed, StringComparison.Ordinal);
        Assert.Empty(frame.Accounts.Changes);

        // And an Act that ran all the same finds nothing to do.
        await frame.Account().ActAsync(None);
        Assert.Empty(frame.Accounts.Changes);
    }

    [Fact]
    public void Only_an_account_that_works_is_remembered()
    {
        using var frame = Frame.Fresh();
        var session = frame.Session();

        Assert.Equal("framelink", session.UserName);

        // Somebody was at the keyboard after all and answered the image's own questions.
        frame.Accounts.Rename("pi", "alice");
        frame.Accounts.SetShell("alice", "/bin/bash");

        Assert.Equal("alice", session.UserName);

        var asked = frame.Accounts.Commands.Count;
        Assert.Equal("alice", session.UserName);
        Assert.Equal(asked, frame.Accounts.Commands.Count);
    }

    [Fact]
    public void A_look_that_failed_is_not_remembered_as_an_answer()
    {
        using var frame = new Frame();
        frame.Accounts.Add("alice", 1000, "/home/alice", "/bin/bash", password: "P");
        frame.Accounts.Silent = true;
        var session = frame.Session();

        Assert.Equal("framelink", session.UserName);

        frame.Accounts.Silent = false;
        Assert.Equal("alice", session.UserName);
    }

    // ---- Making it ----

    [Fact]
    public async Task On_a_fresh_image_the_kept_place_gets_the_frames_name()
    {
        using var frame = Frame.Fresh();

        var action = await frame.Account().ActAsync(None);

        Assert.Equal(
            [
                "usermod -l framelink pi",
                "usermod -d /home/framelink -m framelink",
                "groupmod -n framelink pi",
                "usermod -s /bin/bash framelink",
            ],
            frame.Accounts.Changes);
        Assert.Equal(string.Join("; ", frame.Accounts.Changes), action.Change);

        var observed = await frame.Account().ObserveAsync(None);

        Assert.True(observed.InSync, observed.Observed);
        Assert.Equal("framelink, uid 1000, home /home/framelink, shell /bin/bash, password locked", observed.Observed);
        Assert.Equal("framelink", frame.Session().UserName);
        Assert.False(frame.Files.Files.DirectoryExists("/home/pi"));
    }

    [Fact]
    public async Task A_machine_without_any_ordinary_account_gets_one()
    {
        using var frame = new Frame();

        await frame.Account().ActAsync(None);

        Assert.Equal(["useradd -m -U -s /bin/bash framelink"], frame.Accounts.Changes);
        Assert.True((await frame.Account().ObserveAsync(None)).InSync);
    }

    [Fact]
    public async Task A_name_somebody_asked_for_gets_its_own_account_beside_one_that_works()
    {
        using var frame = new Frame { DeviceUser = "attic" };
        frame.Accounts.Add("framelink", 1000, "/home/framelink", "/bin/bash", password: "P");

        await frame.Account().ActAsync(None);

        Assert.Equal(["useradd -m -U -s /bin/bash attic"], frame.Accounts.Changes);
        Assert.True((await frame.Account().ObserveAsync(None)).InSync);
        Assert.Equal("framelink", frame.Accounts["framelink"]!.Name);
    }

    [Fact]
    public async Task No_second_account_is_made_when_nobody_asked_for_the_name()
    {
        // The session still says `framelink`, from before somebody answered the image's questions.
        using var frame = new Frame();
        frame.Accounts.Add("alice", 1000, "/home/alice", "/bin/bash", password: "P");
        var resource = new LoginAccountResource(
            frame.Files.Files, frame.Accounts, new FakeUserSession { UserName = "framelink" }, FleetValues.None);

        var action = await resource.ActAsync(None);

        Assert.Empty(frame.Accounts.Changes);
        Assert.Contains("alice is the account of this frame", action.Change, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("passwd 1000")]
    [InlineData("passwd framelink")]
    public async Task Nothing_is_made_when_the_accounts_could_not_be_read(string question)
    {
        using var frame = Frame.Fresh();
        frame.Accounts.SilentFor = "getent " + question;

        var action = await frame.Account().ActAsync(None);

        Assert.Empty(frame.Accounts.Changes);
        Assert.Contains("could not be read", action.Change, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("framelink", "passwd 1000")]
    [InlineData("framelink", "passwd framelink")]
    [InlineData("alice", "passwd 1000")]
    public async Task A_frame_that_works_is_not_restarted_because_nobody_answered(string name, string question)
    {
        using var frame = new Frame();
        frame.Accounts.Add(name, 1000, $"/home/{name}", "/bin/bash", password: "P");
        frame.Accounts.SilentFor = "getent " + question;
        using var loop = new ReconcileHarness(
            new ScriptedResource(VendorSetupQuestionsResource.ResourceName, "off", "off"),
            frame.Account());

        for (var pass = 0; pass < 5; pass++)
        {
            var status = ReconcileHarness.StatusOf(await loop.PassAsync(), LoginAccountResource.ResourceName);

            Assert.Equal(0, status.Attempts);
            Assert.Contains("could not be determined", status.Delta, StringComparison.Ordinal);
            loop.Clock.UtcNow = status.NextAttemptUtc!.Value;
        }

        Assert.Empty(loop.Boundary.Crossings);
        Assert.Empty(frame.Accounts.Changes);

        frame.Accounts.SilentFor = null;
        Assert.Equal(
            ResourceStatusKind.InSync,
            ReconcileHarness.StatusOf(await loop.PassAsync(), LoginAccountResource.ResourceName).Kind);
    }

    [Theory]
    [InlineData("mqtt", "/var/lib/mqtt", null, "framelink")]
    [InlineData("framelink", "/home/framelink", "attic", "attic")]
    public async Task An_account_that_is_not_the_images_own_place_keeps_its_name(
        string name,
        string path,
        string? asked,
        string made)
    {
        // A service nobody can log in to, and an account that was being made when the frame got
        // another name for it.
        using var frame = new Frame { DeviceUser = asked };
        frame.Accounts.Add(name, 1000, path, "/usr/sbin/nologin", password: "L");
        var before = frame.Accounts[name];

        var action = await frame.Account().ActAsync(None);

        Assert.Equal([$"useradd -m -U -s /bin/bash {made}"], frame.Accounts.Changes);
        Assert.Equal(frame.Accounts.Changes[0], action.Change);
        Assert.Equal(before, frame.Accounts[name]);
        Assert.True((await frame.Account().ObserveAsync(None)).InSync);
    }

    [Fact]
    public async Task What_was_done_is_told_when_it_goes_no_further()
    {
        // `useradd` puts homes where the machine is told to put them, and here that is not /home.
        using var frame = new Frame();
        frame.Accounts.HomeRoot = "/srv";

        var action = await frame.Account().ActAsync(None);

        Assert.Equal(["useradd -m -U -s /bin/bash framelink"], frame.Accounts.Changes);
        Assert.StartsWith(
            "useradd -m -U -s /bin/bash framelink; after that nothing changed: the home of framelink is /srv/framelink",
            action.Change,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("root")]
    [InlineData("daemon")]
    [InlineData("service")]
    public async Task An_account_of_the_system_is_refused(string name)
    {
        using var frame = Frame.Fresh();
        frame.Accounts.Add("root", 0, "/root", "/bin/bash", password: "L");
        frame.Accounts.Add("daemon", 1, "/usr/sbin", "/usr/sbin/nologin", password: "L");
        frame.Accounts.Add("service", 998, "/home/service", "/usr/sbin/nologin", password: "L");
        frame.DeviceUser = name;

        var observed = await frame.Account().ObserveAsync(None);
        await frame.Account().ActAsync(None);

        Assert.False(observed.InSync);
        Assert.Contains("an account of the system itself", observed.Observed, StringComparison.Ordinal);
        Assert.Empty(frame.Accounts.Changes);
    }

    [Theory]
    [InlineData("-m")]
    [InlineData("Frame")]
    [InlineData("1st")]
    [InlineData("living room")]
    [InlineData("a:b")]
    [InlineData("abcdefghijklmnopqrstuvwxyzabcdefg")]
    public async Task A_name_the_image_itself_would_refuse_is_not_made(string name)
    {
        using var frame = Frame.Fresh();
        frame.DeviceUser = name;

        await frame.Account().ActAsync(None);

        Assert.Empty(frame.Accounts.Changes);
        Assert.False(LoginAccountResource.MayBeMade(name));
        Assert.True(LoginAccountResource.MayBeMade("frame-link-2"));
    }

    // ---- Repairing it ----

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task A_power_cut_between_any_two_steps_leaves_something_the_next_try_finishes(int steps)
    {
        using var frame = Frame.Fresh();
        frame.Accounts.StopAfter = steps;
        await frame.Account().ActAsync(None);

        frame.Accounts.StopAfter = null;
        Assert.Equal(steps == 4, (await frame.Account().ObserveAsync(None)).InSync);

        await frame.Account().ActAsync(None);

        var observed = await frame.Account().ObserveAsync(None);
        Assert.True(observed.InSync, observed.Observed);
        Assert.Equal("framelink", frame.Session().UserName);
    }

    [Fact]
    public async Task An_account_the_images_own_tool_left_half_made_is_finished()
    {
        // `userconf` cut off right after the name: run again, it sees the right name and skips the
        // home directory and the group for good.
        using var frame = Frame.Fresh();
        frame.Accounts.Rename("pi", "framelink");
        frame.Accounts.SetShell("framelink", "/bin/bash");

        var before = await frame.Account().ObserveAsync(None);
        await frame.Account().ActAsync(None);

        Assert.False(before.InSync);
        Assert.Equal(
            "the home of framelink is /home/pi; /home/framelink does not exist; the group of framelink is still called pi",
            before.Observed);
        Assert.Equal(
            ["usermod -d /home/framelink -m framelink", "groupmod -n framelink pi"],
            frame.Accounts.Changes);
        Assert.True((await frame.Account().ObserveAsync(None)).InSync);
    }

    [Fact]
    public async Task An_unfinished_account_that_is_logged_in_is_finished_as_well()
    {
        // A frame logs its account in on the first terminal at every start, so an account with that
        // login is in use at every one of the three attempts.
        using var frame = Frame.Fresh();
        frame.Accounts.Rename("pi", "framelink");
        frame.Accounts.SetShell("framelink", "/bin/bash");
        frame.Accounts.LogIn("framelink");

        var action = await frame.Account().ActAsync(None);

        Assert.Equal(
            "usermod -d /home/framelink -m framelink (refused: usermod: user framelink is currently used by process 705); "
                + "systemctl stop getty@tty1.service user-1000.slice; "
                + "usermod -d /home/framelink -m framelink; groupmod -n framelink pi",
            action.Change);
        Assert.True((await frame.Account().ObserveAsync(None)).InSync);
    }

    [Fact]
    public async Task A_place_that_is_logged_in_gets_its_name_as_well()
    {
        using var frame = Frame.Fresh();
        frame.Accounts.LogIn("pi");

        await frame.Account().ActAsync(None);

        Assert.Equal(
            ["usermod -l framelink pi", "systemctl stop getty@tty1.service user-1000.slice", "usermod -l framelink pi"],
            frame.Accounts.Changes.Take(3));
        Assert.True((await frame.Account().ObserveAsync(None)).InSync);
    }

    [Fact]
    public async Task A_new_name_that_only_reached_the_first_file_is_finished()
    {
        // `usermod -l` cut off between /etc/passwd and /etc/shadow. Every login refuses such an
        // account, and `passwd -S` calls it one with a password.
        using var frame = Frame.Fresh();
        frame.Accounts.Rename("pi", "framelink");
        frame.Accounts.LoseShadowLine("framelink");

        await frame.Account().ActAsync(None);

        Assert.Equal("usermod -p ! framelink", frame.Accounts.Changes[^1]);
        Assert.True((await frame.Account().ObserveAsync(None)).InSync);

        // And when nothing else is wrong with it, because an earlier try finished the rest.
        frame.Accounts.LoseShadowLine("framelink");
        var before = await frame.Account().ObserveAsync(None);
        frame.Accounts.Changes.Clear();
        await frame.Account().ActAsync(None);

        Assert.False(before.InSync);
        Assert.Equal("framelink has no line in /etc/shadow, so every login refuses it", before.Observed);
        Assert.Equal(["usermod -p ! framelink"], frame.Accounts.Changes);
        Assert.Contains("password locked", (await frame.Account().ObserveAsync(None)).Observed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_password_that_is_kept_in_the_first_file_is_one_somebody_chose()
    {
        using var frame = new Frame();
        frame.Accounts.Add("framelink", 1000, "/home/framelink", "/bin/bash", password: "P");
        frame.Accounts.LoseShadowLine("framelink", shadowed: false);

        var observed = await frame.Account().ObserveAsync(None);

        Assert.True(observed.InSync, observed.Observed);
    }

    [Fact]
    public async Task A_home_that_is_only_missing_from_the_card_is_made()
    {
        using var frame = new Frame();
        frame.Accounts.Add("framelink", 1000, "/home/framelink", "/bin/bash", password: "P", home: false);

        Assert.Equal("/home/framelink does not exist", (await frame.Account().ObserveAsync(None)).Observed);

        await frame.Account().ActAsync(None);

        Assert.Equal(["mkhomedir_helper framelink 0077"], frame.Accounts.Changes);
        Assert.True((await frame.Account().ObserveAsync(None)).InSync);
    }

    [Fact]
    public async Task A_home_that_is_already_there_is_not_moved_over()
    {
        using var frame = Frame.Fresh();
        frame.Accounts.Rename("pi", "framelink");
        frame.Files.Files.EnsureDirectory("/home/framelink");

        await frame.Account().ActAsync(None);

        Assert.Contains("usermod -d /home/framelink framelink", frame.Accounts.Changes);
        Assert.True((await frame.Account().ObserveAsync(None)).InSync);
    }

    [Fact]
    public async Task Files_that_somebody_keeps_elsewhere_are_not_moved()
    {
        using var frame = new Frame();
        frame.Accounts.Add("framelink", 1000, "/srv/framelink", "/bin/bash", password: "P");

        var observed = await frame.Account().ObserveAsync(None);
        var action = await frame.Account().ActAsync(None);

        Assert.False(observed.InSync);
        Assert.Empty(frame.Accounts.Changes);
        Assert.Contains("a person's decision", action.Change, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_password_is_locked_and_no_password_is_ever_named()
    {
        using var frame = new Frame();
        frame.Accounts.Add("framelink", 1000, "/home/framelink", "/bin/bash", password: "NP");

        var before = await frame.Account().ObserveAsync(None);
        Assert.False(before.InSync);
        Assert.Contains("no password at all", before.Observed, StringComparison.Ordinal);

        await frame.Account().ActAsync(None);

        Assert.Equal(["passwd -l framelink"], frame.Accounts.Changes);
        Assert.True((await frame.Account().ObserveAsync(None)).InSync);

        // Neither asked for nor written, anywhere: the only thing that can read or set one is a tool
        // this agent does not run.
        using var fresh = Frame.Fresh();
        await fresh.Account().ObserveAsync(None);
        await fresh.Account().ActAsync(None);
        Assert.DoesNotContain(
            fresh.Accounts.Commands,
            command => command.Contains("shadow", StringComparison.Ordinal)
                || command.StartsWith("chpasswd", StringComparison.Ordinal)
                || command.Contains(" -p", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_tool_that_refused_is_named_with_what_it_said()
    {
        using var frame = Frame.Fresh();
        frame.Accounts.Refuse = "usermod: cannot lock /etc/passwd; try again later.";

        var action = await frame.Account().ActAsync(None);

        Assert.Contains(
            "usermod -l framelink pi (refused: usermod: cannot lock /etc/passwd; try again later.)",
            action.Change,
            StringComparison.Ordinal);
        Assert.DoesNotContain("systemctl stop", action.Change, StringComparison.Ordinal);
        Assert.False((await frame.Account().ObserveAsync(None)).InSync);
    }

    // ---- The two units ----

    [Theory]
    [InlineData("masked", true)]
    [InlineData("disabled", true)]
    [InlineData("not-found", true)]
    [InlineData("enabled", false)]
    [InlineData("enabled-runtime", false)]
    [InlineData("masked-runtime", false)]
    [InlineData("static", false)]
    [InlineData("", false)]
    public async Task The_images_own_questions_are_off_when_no_restart_brings_them_back(string answer, bool off)
    {
        var systemd = new RecordingSystemControl();
        systemd.Answer("is-enabled userconfig.service", answer + "\n", succeeded: false);
        var resource = new VendorSetupQuestionsResource(systemd);

        Assert.Equal(off, (await resource.ObserveAsync(None)).InSync);

        await resource.ActAsync(None);
        Assert.Equal("mask --now userconfig.service", systemd.Commands[^1]);
    }

    [Theory]
    [InlineData("enabled", true)]
    [InlineData("not-found", true)]
    [InlineData("disabled", false)]
    [InlineData("enabled-runtime", false)]
    [InlineData("masked", false)]
    [InlineData("", false)]
    public async Task The_console_login_has_to_start_at_every_start(string answer, bool right)
    {
        var systemd = new RecordingSystemControl();
        systemd.Answer("is-enabled getty@tty1.service", answer + "\n", succeeded: false);
        var resource = new ConsoleLoginEnabledResource(systemd);

        Assert.Equal(right, (await resource.ObserveAsync(None)).InSync);

        await resource.ActAsync(None);

        // A mask is somebody's decision, and `enable` could not undo it anyway.
        Assert.Equal(answer != "masked", systemd.Commands.Contains("enable getty@tty1.service"));
    }

    // ---- Where they stand ----

    [Fact]
    public void The_questions_go_first_and_everything_user_scoped_waits_for_the_account()
    {
        using var files = new TemporaryFiles();
        var graph = DeviceCatalog.BuildGraph(AgentResourceGraphTests.Context(files));
        var order = graph.Ordered.Select(resource => resource.Name).ToList();

        // The questions stand on the agent's own terminal, so they go as soon as there is a panel.
        Assert.Equal(
            order.IndexOf(ScreenOwnerResource.ResourceName) + 1,
            order.IndexOf(VendorSetupQuestionsResource.ResourceName));
        Assert.Empty(graph.Find(VendorSetupQuestionsResource.ResourceName)!.DependsOn);

        // They rename the same account the next one makes.
        Assert.Equal(
            [VendorSetupQuestionsResource.ResourceName],
            graph.Find(LoginAccountResource.ResourceName)!.DependsOn);
        Assert.Equal(
            [LoginAccountResource.ResourceName],
            graph.Find(UserGroupsResource.ResourceName)!.DependsOn);
        Assert.Equal(
            [LoginAccountResource.ResourceName, ConsoleLoginEnabledResource.ResourceName],
            graph.Find(ConsoleAutologinResource.ResourceName)!.DependsOn);

        // A frame that nobody adopted yet shows its own number on a page, and that takes a session.
        Assert.DoesNotContain(
            AdoptionResource.ResourceName,
            new[]
            {
                VendorSetupQuestionsResource.ResourceName,
                LoginAccountResource.ResourceName,
                ConsoleLoginEnabledResource.ResourceName,
            }.SelectMany(name => graph.Find(name)!.DependsOn));
    }

    /// <summary>One frame: a card's file system and the accounts on it.</summary>
    private sealed class Frame : IDisposable
    {
        public Frame()
        {
            Files = new TemporaryFiles();
            Accounts = new FakeAccounts(Files.Files);
        }

        public TemporaryFiles Files { get; }

        public FakeAccounts Accounts { get; }

        public string? DeviceUser { get; set; }

        private FleetValues Values => new(key => key == LoginUserSession.SettingKey ? DeviceUser : null);

        /// <summary>What a card has on it before anybody was near it.</summary>
        public static Frame Fresh()
        {
            var frame = new Frame();
            frame.Accounts.Add("pi", 1000, "/home/pi", "/usr/sbin/nologin", password: "L");
            return frame;
        }

        /// <summary>A new one each time, as after a restart.</summary>
        public LoginUserSession Session() =>
            new(Accounts, () => Values.Get(LoginUserSession.SettingKey, string.Empty), Files.Files);

        public LoginAccountResource Account() => new(Files.Files, Accounts, Session(), Values);

        public void Dispose() => Files.Dispose();
    }

    /// <summary>
    /// <c>getent</c>, <c>id</c>, <c>passwd</c>, <c>usermod</c>, <c>groupmod</c>, <c>useradd</c> and
    /// <c>mkhomedir_helper</c> over one small set of accounts.
    /// </summary>
    private sealed class FakeAccounts(ISystemFiles files) : IProcessRunner
    {
        private readonly Dictionary<string, Account> _accounts = new(StringComparer.Ordinal);

        public List<string> Commands { get; } = [];

        /// <summary>Those of them that changed something, or tried to.</summary>
        public List<string> Changes { get; } = [];

        /// <summary>Whether <c>getent</c> says nothing at all.</summary>
        public bool Silent { get; set; }

        /// <summary>The one command that says nothing.</summary>
        public string? SilentFor { get; set; }

        /// <summary>What every tool that changes something refuses with.</summary>
        public string? Refuse { get; set; }

        /// <summary>Where <c>useradd</c> puts a new home.</summary>
        public string HomeRoot { get; set; } = "/home";

        /// <summary>How many changes still happen before the power goes.</summary>
        public int? StopAfter { get; set; }

        /// <summary>The uid of whoever is logged in, which keeps <c>usermod</c> from moving them.</summary>
        private int? _loggedIn;

        public Account? this[string name] => _accounts.GetValueOrDefault(name);

        public void LogIn(string name) => _loggedIn = _accounts[name].Uid;

        public void Add(string name, int uid, string path, string shell, string password, bool home = true)
        {
            _accounts[name] = new Account(name, uid, path, shell, name, password);

            if (home)
            {
                files.EnsureDirectory(path);
            }
        }

        public void Rename(string from, string to)
        {
            _accounts[to] = _accounts[from] with { Name = to };
            _accounts.Remove(from);
        }

        /// <summary>The account as it is without a line in <c>/etc/shadow</c>.</summary>
        public void LoseShadowLine(string name, bool shadowed = true) =>
            _accounts[name] = _accounts[name] with { InShadow = false, Shadowed = shadowed };

        public void SetShell(string name, string shell) => _accounts[name] = _accounts[name] with { Shell = shell };

        public Task<ProcessResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken)
        {
            var line = executable + " " + string.Join(' ', arguments);
            Commands.Add(line);

            return Task.FromResult(executable switch
            {
                "getent" when Silent || line == SilentFor => new ProcessResult(-1, string.Empty, "it did not start"),
                "getent" => Find(arguments[1]) is { } found ? Said(found.Line) : new ProcessResult(2, string.Empty, string.Empty),
                "id" when arguments[0] == "-gn" => Find(arguments[1]) is { } found ? Said(found.Group) : No("no such user"),
                "passwd" when arguments[0] == "-S" => Find(arguments[1]) is { } found
                    ? Said(found.InShadow
                        ? $"{found.Name} {found.Password} 2026-06-18 0 99999 7 -1"
                        : $"{found.Name} {(found.Shadowed ? "P" : found.Password)}")
                    : No($"passwd: user '{arguments[1]}' does not exist"),
                _ => Change(line, executable, arguments),
            });
        }

        private ProcessResult Change(string line, string tool, IReadOnlyList<string> arguments)
        {
            if (StopAfter is { } left && Changes.Count >= left)
            {
                return new ProcessResult(-1, string.Empty, "the power is gone");
            }

            Changes.Add(line);

            if (Refuse is { } refusal)
            {
                return new ProcessResult(1, string.Empty, refusal);
            }

            var name = arguments[^1];

            switch (tool, arguments[0])
            {
                // Its own exit code, and nothing has changed yet.
                case ("usermod", "-l" or "-d") when this[name] is { } busy && busy.Uid == _loggedIn:
                    return new ProcessResult(8, string.Empty, $"usermod: user {name} is currently used by process 705");

                // The slice alone is not enough: the terminal logs the account in again.
                case ("systemctl", "stop") when arguments.Contains("getty@tty1.service") && arguments.Contains($"user-{_loggedIn}.slice"):
                    _loggedIn = null;
                    return Said(string.Empty);

                case ("usermod", "-l") when this[name] is not null && this[arguments[1]] is null:
                    Rename(name, arguments[1]);
                    return Said(string.Empty);

                case ("usermod", "-s") when this[name] is not null:
                    SetShell(name, arguments[1]);
                    return Said(string.Empty);

                case ("usermod", "-d") when this[name] is { } account:
                    _accounts[name] = account with { Home = arguments[1] };

                    if (arguments.Contains("-m"))
                    {
                        if (files.DirectoryExists(arguments[1]))
                        {
                            return No($"usermod: directory {arguments[1]} exists");
                        }

                        Directory.Move(files.Resolve(account.Home), files.Resolve(arguments[1]));
                    }

                    return Said(string.Empty);

                case ("groupmod", "-n") when _accounts.Values.FirstOrDefault(account => account.Group == name) is { } member:
                    _accounts[member.Name] = member with { Group = arguments[1] };
                    return Said(string.Empty);

                case ("useradd", _) when this[name] is null:
                    Add(name, _accounts.Values.Select(account => account.Uid).DefaultIfEmpty(999).Max() + 1, $"{HomeRoot}/{name}", "/bin/bash", "L");
                    return Said(string.Empty);

                case ("mkhomedir_helper", _) when this[arguments[0]] is { } account:
                    files.EnsureDirectory(account.Home);
                    return Said(string.Empty);

                case ("usermod", "-p") when this[name] is not null && arguments[1] == "!":
                    _accounts[name] = _accounts[name] with { InShadow = true, Password = "L" };
                    return Said(string.Empty);

                case ("passwd", "-l") when this[name] is { InShadow: true } account:
                    _accounts[name] = account with { Password = "L" };
                    return Said("passwd: password changed.");

                default:
                    return No($"{line}: refused");
            }
        }

        private Account? Find(string key) =>
            this[key] ?? _accounts.Values.FirstOrDefault(account => account.Uid.ToString(System.Globalization.CultureInfo.InvariantCulture) == key);

        private static ProcessResult Said(string text) => new(0, text + "\n", string.Empty);

        private static ProcessResult No(string text) => new(1, string.Empty, text);

        internal sealed record Account(string Name, int Uid, string Home, string Shell, string Group, string Password)
        {
            /// <summary>Whether <c>/etc/shadow</c> has a line for it.</summary>
            public bool InShadow { get; init; } = true;

            /// <summary>Whether <c>/etc/passwd</c> says that is where to look.</summary>
            public bool Shadowed { get; init; } = true;

            public string Line => string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{Name}:{(Shadowed ? "x" : "kept-here")}:{Uid}:{Uid}::{Home}:{Shell}");
        }
    }
}
