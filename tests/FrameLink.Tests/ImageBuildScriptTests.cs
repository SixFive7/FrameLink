using System.ComponentModel;
using System.Diagnostics;

namespace FrameLink.Tests;

/// <summary>
/// The question <c>deploy/fleet-manager/build-image.sh</c> asks before it builds anything: were the
/// frame programs in <c>build/out</c> made from the commit this image is made from.
/// </summary>
/// <remarks>
/// The script runs for real, in a small repository of its own, and no container is involved: a file
/// called <c>wslc</c> stands first on the path, answers that it is there and refuses to build. So an
/// exit code of 6 means that the script was content with the programs, and 9 that it was not.
/// </remarks>
public sealed class ImageBuildScriptTests : IDisposable
{
    private const string Content = "6";
    private const string Refused = "9";

    private readonly TempWorkspace _workspace = new();

    [Theory]
    [InlineData("both of this commit", Content)]
    [InlineData("no programs", Content)]
    [InlineData("changes in the checkout, programs of the commit", Content)]
    [InlineData("an agent of another commit", Refused)]
    [InlineData("an agent of another commit, and the image was given a version", Refused)]
    [InlineData("an agent of another commit, for the other architecture", Refused)]
    [InlineData("an agent made with changes that were not committed", Refused)]
    [InlineData("a starter of another commit", Refused)]
    [InlineData("a starter that nobody knows the commit of", Refused)]
    [InlineData("an agent of another commit, and that is meant", Content)]
    [InlineData("a starter of another commit, and that is meant", Content)]
    public void An_image_takes_only_frame_programs_of_its_own_commit(string what, string expected)
    {
        var bash = GitBash();
        var commit = Checkout();
        var own = $"0.0.0+{commit}";
        const string Other = "0.0.0+0f21919";

        var agent = what.StartsWith("an agent of another commit", StringComparison.Ordinal) ? Other : own;
        var starter = what.StartsWith("a starter of another commit", StringComparison.Ordinal) ? Other : own;

        if (what == "an agent made with changes that were not committed")
        {
            agent = own + ".dirty";
        }

        if (what.Contains("changes", StringComparison.Ordinal))
        {
            File.WriteAllText(Path.Combine(_workspace.Root, "FrameLink.slnx"), "changed");
        }

        if (what != "no programs")
        {
            var elsewhere = what.EndsWith("for the other architecture", StringComparison.Ordinal);
            Program("linux-arm64", "fl-agent", elsewhere ? own : agent);
            Program("linux-arm64", "fl-starter", "1.0.0");

            if (elsewhere)
            {
                Program("linux-x64", "fl-agent", agent);
            }

            if (what != "a starter that nobody knows the commit of")
            {
                File.WriteAllText(Out("linux-arm64", "fl-starter.built-from"), starter);
            }
        }

        var (exit, said) = Run(
            bash,
            what.EndsWith("that is meant", StringComparison.Ordinal),
            what.EndsWith("was given a version", StringComparison.Ordinal) ? Other : null);

        Assert.True(expected == $"{exit}", $"exit {exit} instead of {expected}:\n{said}");

        if (expected == Refused)
        {
            // What is wrong, and the command that puts it right.
            var name = what.StartsWith("an agent", StringComparison.Ordinal) ? "fl-agent" : "fl-starter";
            Assert.Contains($"{name} is of build ", said, StringComparison.Ordinal);
            Assert.Contains($"this image is of commit {commit}.", said, StringComparison.Ordinal);
            Assert.Contains("python tools/harness/fl.py build", said, StringComparison.Ordinal);
            Assert.Equal(
                what.Contains("changes", StringComparison.Ordinal),
                said.Contains("Commit them first.", StringComparison.Ordinal));
            Assert.Equal(
                what.EndsWith("for the other architecture", StringComparison.Ordinal),
                said.Contains("fl.py build --rid linux-x64", StringComparison.Ordinal));
        }
    }

    public void Dispose()
    {
        // Git writes its objects read-only, and Windows deletes no such file.
        foreach (var file in Directory.EnumerateFiles(_workspace.Root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        _workspace.Dispose();
    }

    /// <summary>The smallest repository the script takes for this one, with one commit in it.</summary>
    private string Checkout()
    {
        var root = _workspace.Root;
        var script = Path.Combine("deploy", "fleet-manager", "build-image.sh");

        Directory.CreateDirectory(Path.Combine(root, "deploy", "fleet-manager"));
        Directory.CreateDirectory(Path.Combine(root, "src", "FrameLink.Control"));
        File.Copy(Path.Combine(GuiFreshnessTests.RepositoryRoot(), script), Path.Combine(root, script));
        File.WriteAllText(Path.Combine(root, "src", "FrameLink.Control", "FrameLink.Control.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(root, "FrameLink.slnx"), "<Solution />");
        File.WriteAllText(Path.Combine(root, ".dockerignore"), "");
        File.WriteAllText(Path.Combine(root, ".gitignore"), "build/out/\nstand-in/\nrelease/\n");

        Directory.CreateDirectory(StandIn);
        File.WriteAllText(
            Path.Combine(StandIn, "wslc"),
            "#!/usr/bin/env bash\n[ \"$1\" = container ] || { echo \"no container is built here\" >&2; exit 1; }\n");

        Git("init", "--quiet");
        Git("add", ".");
        Git(
            "-c", "user.name=test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false",
            "-c", "core.hooksPath=no-hooks", "commit", "--quiet", "--message", "one commit");

        return Git("rev-parse", "--short=7", "HEAD").Trim();
    }

    private string StandIn => Path.Combine(_workspace.Root, "stand-in");

    private string Out(string runtime, string name) => Path.Combine(_workspace.Root, "build", "out", runtime, name);

    private void Program(string runtime, string name, string version)
    {
        Directory.CreateDirectory(Path.Combine(_workspace.Root, "build", "out", runtime));
        File.WriteAllText(Out(runtime, name), $"{name} {version}");
        File.WriteAllText(Out(runtime, name + ".version"), version);
    }

    private (int Exit, string Said) Run(string bash, bool asTheyAre, string? version)
    {
        // The stand-in goes in front inside the shell, because Git Bash puts folders of its own there.
        // $BASH is this very shell: by name it could be the one Windows has for its Linux containers.
        var start = Quiet(bash, "-c", "PATH=\"$(cygpath -u \"$1\"):$PATH\" exec \"$BASH\" deploy/fleet-manager/build-image.sh", "_", StandIn);

        foreach (var name in start.Environment.Keys.Where(key => key.StartsWith("FL_", StringComparison.Ordinal)).ToList())
        {
            start.Environment.Remove(name);
        }

        if (asTheyAre)
        {
            start.Environment["FL_PROGRAMS_AS_THEY_ARE"] = "1";
        }

        if (version is not null)
        {
            start.Environment["FL_VERSION"] = version;
        }

        return Finish(start);
    }

    private string Git(params string[] arguments)
    {
        var (exit, said) = Finish(Quiet("git", arguments));
        Assert.True(exit == 0, $"git {string.Join(' ', arguments)} exited {exit}: {said}");
        return said;
    }

    private ProcessStartInfo Quiet(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program, arguments)
        {
            WorkingDirectory = _workspace.Root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        // Set when the suite runs from a git hook, and they would point at that repository.
        foreach (var name in start.Environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.Ordinal)).ToList())
        {
            start.Environment.Remove(name);
        }

        return start;
    }

    private static (int Exit, string Said) Finish(ProcessStartInfo start)
    {
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + errors.GetAwaiter().GetResult());
    }

    /// <summary>The bash that comes with Git for Windows, which is the one the script is for.</summary>
    /// <remarks>
    /// Never <c>bash</c> by name: on Windows that can be the one that starts a Linux container.
    /// </remarks>
    private string GitBash()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "build-image.sh is written for Git Bash on Windows.");

        string programs;
        try
        {
            programs = Git("--exec-path").Trim();
        }
        catch (Win32Exception)
        {
            Assert.Skip("Git for Windows is not here, and build-image.sh runs in its bash.");
            throw;
        }

        for (var folder = new DirectoryInfo(programs); folder is not null; folder = folder.Parent)
        {
            var bash = Path.Combine(folder.FullName, "bin", "bash.exe");
            if (File.Exists(bash))
            {
                return bash;
            }
        }

        Assert.Skip($"There is no bash above {programs}, and build-image.sh runs in it.");
        return "";
    }
}
