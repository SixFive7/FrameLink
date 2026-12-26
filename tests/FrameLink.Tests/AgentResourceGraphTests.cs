using FrameLink.Agent.Firmware;
using FrameLink.Agent.Hosting;
using FrameLink.Agent.Local;
using FrameLink.Agent.Reconcile;
using FrameLink.Agent.Resources;
using FrameLink.Agent.Stage;

namespace FrameLink.Tests;

/// <summary>
/// §2.2's explicit lightweight DAG, and §5.1's requirement that dependents be marked
/// <c>Blocked(dependency)</c> rather than left to fail confusingly on their own.
/// </summary>
public sealed class AgentResourceGraphTests
{
    [Fact]
    public void Resources_are_ordered_with_their_dependencies_first()
    {
        var graph = new ResourceGraph(
        [
            new ScriptedResource("governor", "x", "x", "enabled"),
            new ScriptedResource("enabled", "x", "x", "unit"),
            new ScriptedResource("unit", "x", "x"),
        ]);

        Assert.Equal(["unit", "enabled", "governor"], graph.Ordered.Select(resource => resource.Name));
    }

    [Fact]
    public void Independent_resources_keep_the_order_the_catalog_declared_them_in()
    {
        // §2.2 asks for sequential and single-threaded execution because "determinism beats
        // throughput on a 2 GB appliance". A sort that could return two different valid orders on
        // two boots would give half of that back, and the order is what puts the display first.
        var graph = new ResourceGraph(
        [
            new ScriptedResource("display", "x", "x"),
            new ScriptedResource("journal", "x", "x"),
            new ScriptedResource("adoption", "x", "x"),
        ]);

        Assert.Equal(["display", "journal", "adoption"], graph.Ordered.Select(resource => resource.Name));
    }

    [Fact]
    public void A_dependency_cycle_is_refused_at_construction_and_names_everyone_in_it()
    {
        // Detected at construction, not at run time: a cycle is a mistake in the compiled catalog
        // and can never be a condition a frame finds itself in.
        var thrown = Assert.Throws<ResourceGraphException>(() => new ResourceGraph(
        [
            new ScriptedResource("a", "x", "x", "c"),
            new ScriptedResource("b", "x", "x", "a"),
            new ScriptedResource("c", "x", "x", "b"),
        ]));

        Assert.Contains("cycle", thrown.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("a, b, c", thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_dependency_that_is_not_in_the_catalog_is_refused_at_construction()
    {
        var thrown = Assert.Throws<ResourceGraphException>(() => new ResourceGraph(
        [
            new ScriptedResource("a", "x", "x", "nowhere"),
        ]));

        Assert.Contains("nowhere", thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Two_resources_with_the_same_id_are_refused_at_construction()
    {
        var thrown = Assert.Throws<ResourceGraphException>(() => new ResourceGraph(
        [
            new ScriptedResource("same", "x", "x"),
            new ScriptedResource("same", "x", "x"),
        ]));

        Assert.Contains("same", thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_dependent_of_a_drifted_resource_is_blocked_and_never_attempted()
    {
        var root = new ScriptedResource("root", "want", "have-not") { ActHasNoEffect = true };
        var dependent = new ScriptedResource("dependent", "want", "have-not", "root");
        using var harness = new ReconcileHarness(root, dependent);

        var outcome = await harness.PassAsync();
        var status = ReconcileHarness.StatusOf(outcome, "dependent");

        Assert.Equal(ResourceStatusKind.Blocked, status.Kind);
        Assert.Equal("root", status.BlockedBy);
        Assert.Equal(0, dependent.Acts);

        // Not observed either. §2.2's point is that a dependent must not "fail confusingly on its
        // own", and observing it would put a meaningless value in the delta the operator reads.
        Assert.Equal(0, dependent.Observations);
    }

    [Fact]
    public async Task A_blocked_resource_becomes_reachable_once_its_dependency_converges()
    {
        var root = new ScriptedResource("root", "want", "have-not");
        var dependent = new ScriptedResource("dependent", "want", "have-not", "root");
        using var harness = new ReconcileHarness(root, dependent);

        var outcome = await harness.ConvergeAsync();

        Assert.Equal(PassResult.Converged, outcome.Result);
        Assert.Equal(1, root.Acts);
        Assert.Equal(1, dependent.Acts);
        Assert.All(outcome.Statuses, status => Assert.Equal(ResourceStatusKind.InSync, status.Kind));

        // One reboot each, no exceptions (§2.4).
        Assert.Equal(2, harness.Boundary.Crossings.Count);
    }

    [Fact]
    public void The_shipped_catalog_orders_the_display_first_and_needs_nothing_to_do_it()
    {
        using var files = new TemporaryFiles();
        var graph = DeviceCatalog.BuildGraph(Context(files));

        // Positions 1–3 of the catalog's own ordering table: the agent-version root, then the
        // display carve-out, ahead of the keypair and adoption.
        Assert.Equal(AgentVersionResource.ResourceName, graph.Ordered[0].Name);
        Assert.Equal(DisplayPanelOverlayResource.ResourceName, graph.Ordered[1].Name);
        Assert.Equal(ConsoleRotationResource.ResourceName, graph.Ordered[2].Name);

        // The whole point of moving it: it declares nothing. A pending frame has to be able to
        // show its own fingerprint (§3.3), so an adoption dependency here would defeat the change.
        Assert.Empty(graph.Ordered[0].DependsOn);
        Assert.Empty(graph.Ordered[1].DependsOn);
        Assert.Equal([DisplayPanelOverlayResource.ResourceName], graph.Ordered[2].DependsOn);
    }

    [Fact]
    public void Everything_in_the_shipped_catalog_waits_for_the_version_whether_or_not_it_says_so()
    {
        using var files = new TemporaryFiles();
        var graph = DeviceCatalog.BuildGraph(Context(files));

        // Decision 95. Asserted over every resource and through the method the loop reads, so a
        // resource added next year is covered by this test on the day it is added.
        Assert.Equal(AgentVersionResource.ResourceName, graph.Root);

        foreach (var resource in graph.Ordered.Skip(1))
        {
            Assert.Equal(AgentVersionResource.ResourceName, graph.DependenciesOf(resource)[0]);
        }

        Assert.Empty(graph.DependenciesOf(graph.Ordered[0]));

        // The two that may run while the Fleet Manager has never answered, because without them
        // there is no picture to say so with. Named here so that the list cannot grow quietly.
        Assert.Equal(
            [DisplayPanelOverlayResource.ResourceName, ConsoleRotationResource.ResourceName],
            graph.Ordered
                .Select(resource => resource.Name)
                .Where(graph.MayRunWhileRootIsUnanswered));
    }

    [Fact]
    public void The_page_never_waits_for_anything_that_goes_down_with_it()
    {
        using var files = new TemporaryFiles();
        var graph = DeviceCatalog.BuildGraph(Context(files));

        // Decision 96. When a page fails the stage holds the session down, which makes these wrong
        // for as long as it does. If the entry that brings the session back waited for one of
        // them, however far away, the frame would sit on its explanation for ever.
        var closure = new HashSet<string>(StringComparer.Ordinal);
        var open = new Queue<string>([PageRenderedResource.ResourceName]);

        while (open.TryDequeue(out var name))
        {
            foreach (var dependency in graph.DependenciesOf(graph.Find(name)!))
            {
                if (closure.Add(dependency))
                {
                    open.Enqueue(dependency);
                }
            }
        }

        Assert.DoesNotContain(closure, name => BrowserStage.SessionResources.Contains(name));
        Assert.Contains(LocalOriginResource.ResourceName, closure);

        // Nor may it be excused by the window over them, or nobody would ever hear of it.
        Assert.DoesNotContain(PageRenderedResource.ResourceName, BrowserStage.SessionResources);

        // The graph's order, for the same reason: other things live in that session too, and they
        // are repaired after it and not instead of it.
        var order = graph.Ordered.Select(resource => resource.Name).ToList();
        Assert.Equal(
            order.IndexOf(ChromiumKioskRunningResource.ResourceName) + 1,
            order.IndexOf(PageRenderedResource.ResourceName));
        Assert.Equal(3, order.IndexOf(ScreenOwnerResource.ResourceName));
    }

    [Fact]
    public void A_root_that_could_never_open_is_refused_at_construction()
    {
        // Three ways to write a graph in which everything waits for ever. Each is a mistake in the
        // compiled catalog, so each is an error here and not a frame that never starts.
        IResource[] resources =
        [
            new ScriptedResource("root", "x", "x"),
            new ScriptedResource("late", "x", "x", "root"),
            new ScriptedResource("panel", "x", "x", "late"),
        ];

        Assert.Contains(
            "nowhere",
            Assert.Throws<ResourceGraphException>(() => new ResourceGraph(resources, "nowhere", null)).Message,
            StringComparison.Ordinal);

        Assert.Contains(
            "can wait for nothing",
            Assert.Throws<ResourceGraphException>(() => new ResourceGraph(resources, "late", null)).Message,
            StringComparison.Ordinal);

        Assert.Contains(
            "'late'",
            Assert.Throws<ResourceGraphException>(() => new ResourceGraph(resources, "root", ["panel"])).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void The_shipped_catalog_is_a_valid_dag_with_the_dependencies_the_catalog_document_states()
    {
        using var files = new TemporaryFiles();
        var graph = DeviceCatalog.BuildGraph(Context(files));

        // <b>The whole catalog.</b> `reference/resource-catalog.md` enumerates 80 resources, one of
        // which — `pkg.git` — open question 3's adopted reading deletes, because `xvf_host` arrives
        // as a pinned checksum-verified artifact rather than a clone and guide 10's other use of
        // git went with the embedded app. That leaves 79 implementable entries, all of them here.
        // Two shipped resources are *not* in the catalog: `agent.device-name`, the display name the
        // Fleet Manager assigns at adoption, which the cross-guide section never enumerated; and
        // `kiosk.config.albums`, which scopes what the slideshow selects from and which neither
        // guide 9's Compose file nor the catalog ever had — a gap the frame proved by finding no
        // photos at all. 79 catalog entries plus those two is the arithmetic.
        //
        // It was 80 until decision 90 removed `firmware.xvf3800.version`: a firmware version has no
        // Act that can succeed, because the only one is a DFU write, and a resource that cannot act
        // spends three attempts, three reboots and an escalation instead of reporting. Decision 91
        // reversed the product decision without touching that reasoning — the agent writes firmware
        // again, but from `ArrayFirmwareFlash` beside the loop, and what came back into the graph is
        // `firmware.xvf3800.image`, which converges the pinned images on the card and never the
        // array.
        // 82 since the recognition gate landed: the operator moved "is this microphone unit one we
        // have been told about" into the graph, so an unrecognised board is drift that escalates and
        // stops the pass rather than a refusal only the flash path would ever have seen. It is a
        // gate — IResource.IsGate — so it costs no attempts and no reboots on its way there, which
        // is the objection decision 90 raised against firmware in the graph and the reason it can
        // be answered now.
        // 83 since the apt timers came in. `reference/outside-the-dag-review.md` item 39 is the one
        // entry in that review with no recommendation attached, and the gap it named is that the
        // frame reconciles apt's configuration while nothing asserts the timers that consume it are
        // running: a frame whose apt-daily.timer was disabled reported green for ever and silently
        // stopped taking security updates. Unlike the recognition gate this one is an ordinary
        // resource — observing it is a status query and `systemctl enable --now` plainly works.
        // 87 since the rest of the flash followed the recognition gate into the graph, on the
        // operator's instruction: the whole of "make this frame carry out the write somebody
        // authorised" is now six rungs rather than one operation beside the loop. Decision 90's
        // diagnosis is untouched and is what shapes them — none of the four claims that this array
        // runs a particular firmware, because that is the claim with no Act that can succeed. They
        // claim that no *instruction* is outstanding, which every frame in the fleet satisfies
        // almost always, so the chain is dormant rather than merely quiet.
        // 90 since the agent brought its own unit into the graph. Every systemd unit this product
        // installs was reconciled except fl-agent.service, the one that starts the reconciler:
        // written once by `fl-agent install` and never audited again, so a unit from an old
        // installer survives for the life of the card while an update replaces only the binary.
        // `reference/outside-the-dag-review.md` item 1 asked for two resources and the operator
        // approved three; the third is the enablement, which is the half whose failure is
        // invisible until the boot that does not come back, after which nothing is left to report
        // it. All three are repairable only while the agent is running, which is why they are
        // declared as early in the walk as anything that is not the display or the journal.
        // 92 since the two things that decide what is on the panel got an entry each (decision 96):
        // `stage.screen-owner` for which of the two terminals is in front, start-up included, and
        // `stage.page-rendered` for whether the page that should be on it ever drew anything. Both
        // keep a fast loop beside the graph, because a blank panel cannot wait five minutes; what
        // moved is who says that it went wrong, and who repairs it.
        Assert.Equal(92, graph.Count);
        Assert.Contains(ArrayRecognitionResource.ResourceName, graph.Ordered.Select(resource => resource.Name));
        Assert.True(graph.Find(ArrayRecognitionResource.ResourceName)!.IsGate);

        // Three of the four are gates, and the assertion is worth making here rather than only in
        // AgentArrayFlashTests: a gate that quietly became an ordinary resource would spend three
        // attempts and three reboots on a household's frame reaching the conclusion it had already
        // reached, which is the exact cost IResource.IsGate exists to avoid.
        Assert.True(graph.Find(ArrayFlashAuthorisationResource.ResourceName)!.IsGate);
        Assert.True(graph.Find(ArrayFlashConsentResource.ResourceName)!.IsGate);
        Assert.False(graph.Find(ArrayFlashWriteResource.ResourceName)!.IsGate);
        Assert.True(graph.Find(ArrayFlashVerifiedResource.ResourceName)!.IsGate);

        // The chain, edge by edge. It is the operator's own order and the order the file declares,
        // so a dependency dropped by an edit would otherwise show up only as a frame writing
        // firmware nobody had agreed to.
        Assert.Equal(
            [XvfFirmwareImageResource.ResourceName, ArrayRecognitionResource.ResourceName],
            graph.Find(ArrayFlashAuthorisationResource.ResourceName)!.DependsOn);
        Assert.Equal(
            [ArrayFlashAuthorisationResource.ResourceName],
            graph.Find(ArrayFlashConsentResource.ResourceName)!.DependsOn);
        Assert.Equal(
            [ArrayFlashConsentResource.ResourceName, PackageResource.Prefix + "dfu-util"],
            graph.Find(ArrayFlashWriteResource.ResourceName)!.DependsOn);
        Assert.Equal(
            [ArrayFlashWriteResource.ResourceName],
            graph.Find(ArrayFlashVerifiedResource.ResourceName)!.DependsOn);

        var names = graph.Ordered.Select(resource => resource.Name).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain(PackageResource.Prefix + "git", names);
        Assert.Contains("agent.device-name", names);
        Assert.Contains("kiosk.config.albums", names);
        Assert.Equal([AdoptionResource.ResourceName], graph.Find(HostnameResource.ResourceName)!.DependsOn);
        Assert.Equal(
            [CpuGovernorUnitResource.ResourceName],
            graph.Find(CpuGovernorUnitEnabledResource.ResourceName)!.DependsOn);
        Assert.Equal(
            [CpuGovernorUnitEnabledResource.ResourceName],
            graph.Find(CpuGovernorResource.ResourceName)!.DependsOn);

        // Ordering is a property of the graph, so the governor cannot precede its unit whatever
        // order the catalog happens to declare them in.
        var order = graph.Ordered.Select(resource => resource.Name).ToList();
        Assert.True(order.IndexOf(CpuGovernorUnitResource.ResourceName)
            < order.IndexOf(CpuGovernorUnitEnabledResource.ResourceName));
        Assert.True(order.IndexOf(CpuGovernorUnitEnabledResource.ResourceName)
            < order.IndexOf(CpuGovernorResource.ResourceName));
    }

    [Fact]
    public void The_session_and_kiosk_block_depends_on_what_the_catalog_document_says_it_does()
    {
        using var files = new TemporaryFiles();
        var graph = DeviceCatalog.BuildGraph(Context(files));
        var order = graph.Ordered.Select(resource => resource.Name).ToList();

        // The whole user-unit layer hangs off the autologin drop-in, because there is no
        // `loginctl enable-linger` anywhere in this build.
        Assert.Contains(
            ConsoleAutologinResource.ResourceName,
            graph.Find(BashProfileLabwcResource.ResourceName)!.DependsOn);
        Assert.Contains(
            ConsoleAutologinResource.ResourceName,
            graph.Find(ChromiumKioskUnitResource.ResourceName)!.DependsOn);

        // The mode bit is its own resource and comes after the content it applies to; the running
        // browser comes after both the unit and its enablement.
        Assert.True(order.IndexOf(LabwcAutostartResource.ResourceName)
            < order.IndexOf(LabwcAutostartExecutableResource.ResourceName));
        Assert.True(order.IndexOf(ChromiumKioskEnabledResource.ResourceName)
            < order.IndexOf(ChromiumKioskRunningResource.ResourceName));

        // The kiosk unit's readiness guard polls the local origin, so the origin has to be up
        // first — the catalog puts app.http.local-origin ahead of the unit for exactly that.
        Assert.True(order.IndexOf(LocalOriginResource.ResourceName)
            < order.IndexOf(ChromiumKioskUnitResource.ResourceName));

        // The catalog's dependsOn rule: a resource declares agent.adoption when its desired value
        // is issued by the Fleet Manager and no catalog default is correct before adoption. The
        // four call values have no possible default — the address of somebody's LiveKit server is
        // not something this document can hold — so they are gated.
        foreach (var name in new[] { "app.config.identity", "app.config.room", "app.config.livekit-url" })
        {
            Assert.Contains(AdoptionResource.ResourceName, graph.Find(name)!.DependsOn);
        }

        Assert.Equal(
            ["app.config.identity", "app.config.room", "app.config.livekit-url"],
            graph.Find("app.config.livekit-token")!.DependsOn);

        // And the slideshow URL is not, because its base is fixed and slideshow.interval has a
        // catalog default that is correct on an unadopted frame. Nor is the kiosk stack itself:
        // §2.7's browser stage has to be able to render the "adopt me" screen on exactly the frame
        // that has not been adopted. What it does depend on is the address it names, which is the
        // one edge the catalog gives it.
        Assert.Equal(
            [KioskListenAddressResource.ResourceName],
            graph.Find("app.config.immich-kiosk-url")!.DependsOn);
        Assert.DoesNotContain(
            AdoptionResource.ResourceName,
            graph.Find("app.config.immich-kiosk-url")!.DependsOn);
        Assert.DoesNotContain(AdoptionResource.ResourceName, graph.Find(ChromiumKioskUnitResource.ResourceName)!.DependsOn);
        Assert.DoesNotContain(AdoptionResource.ResourceName, graph.Find(ConsoleAutologinResource.ResourceName)!.DependsOn);
    }

    /// <summary>
    /// The shipped catalog against the document that specifies it, read rather than remembered.
    /// </summary>
    /// <remarks>
    /// §7.1's "never asserted from memory", applied to the resource enumeration itself. This test
    /// parses <c>reference/resource-catalog.md</c> — the same headings a reader counts — so a
    /// resource added to the document and not to the code, or dropped from the code and left in
    /// the document, fails here rather than being noticed by somebody diffing two lists by eye.
    /// The one exclusion and the one addition are named individually, so neither can widen quietly.
    /// </remarks>
    [Fact]
    public void The_shipped_catalog_is_exactly_the_catalog_document_minus_its_one_exclusion()
    {
        // Open question 3: `xvf_host` arrives as a pinned, checksum-verified upstream artifact
        // rather than a git clone, and the catalog says outright that "if it does not, this
        // resource disappears". Guide 10's other use of git went with the embedded app.
        var excluded = new[] { PackageResource.Prefix + "git" };

        // Not in the document, and both named individually so neither can widen quietly.
        //
        // `agent.device-name` — the display name the Fleet Manager assigns at adoption. The
        // cross-guide section enumerates the keypair, the version and the adoption record, and
        // never enumerated this one.
        //
        // `kiosk.config.albums` — which albums the slideshow draws from. The document's guide 9
        // block is the v2 shape of guide 9's Compose file, and that file scoped selection not at
        // all, so there was nothing to carry across. It is a gap in the document rather than a
        // decision it took: measured on the mule 2026-08-16, a frame whose Immich account owns no
        // assets and sees photos only through a shared album selected nothing, for ever, and said
        // so about seven times a second.
        //
        // `apt.daily-timers.enabled-and-active` — the two systemd timers that run the unattended
        // upgrade. The document enumerates the apt *configuration* it inherited from guide 12 and
        // stops there; the timers were left to the stock image, which is exactly the gap
        // `reference/outside-the-dag-review.md` item 39 found and the operator approved closing.
        //
        // The four firmware-chain rungs — `firmware.xvf3800.authorised`, `.consent`, `.written` and
        // `.verified`. The document enumerates the flash as an operation beside the loop, because
        // that is what decision 91 built and what decision 93 simplified; the operator has since
        // asked for it as steps in the DAG, and these are those steps. Like the apt timers above,
        // they are a decision taken after the document rather than a gap in it.
        var extra = new[]
        {
            ScreenOwnerResource.ResourceName,
            PageRenderedResource.ResourceName,
            "agent.device-name",
            "kiosk.config.albums",
            AptDailyTimersResource.ResourceName,
            ArrayFlashAuthorisationResource.ResourceName,
            ArrayFlashConsentResource.ResourceName,
            ArrayFlashWriteResource.ResourceName,
            ArrayFlashVerifiedResource.ResourceName,

            // The agent's own unit: its content, its enablement, and whether the service systemd
            // is running is the one that file describes. The document enumerates every unit this
            // product installs except the one that starts the agent, which is the gap
            // `reference/outside-the-dag-review.md` item 1 found and the operator approved
            // closing.
            AgentUnitResource.ResourceName,
            AgentUnitEnabledResource.ResourceName,
            AgentUnitRunningResource.ResourceName,
        };

        var document = ResourceCatalogDocument.Ids();
        Assert.Equal(81, document.Count);

        using var files = new TemporaryFiles();
        var shipped = DeviceCatalog.BuildGraph(Context(files))
            .Ordered
            .Select(resource => resource.Name)
            .ToHashSet(StringComparer.Ordinal);

        var missing = document.Except(excluded, StringComparer.Ordinal)
            .Where(id => !shipped.Contains(id))
            .Order(StringComparer.Ordinal)
            .ToList();

        var unexpected = shipped
            .Except(document, StringComparer.Ordinal)
            .Except(extra, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Empty(missing);
        Assert.Empty(unexpected);
        Assert.DoesNotContain(excluded[0], shipped);
        Assert.Equal(document.Count - excluded.Length + extra.Length, shipped.Count);
    }

    internal static DeviceCatalogContext Context(TemporaryFiles files)
    {
        var channel = new LocalChannel();
        var clock = new ManualClock();

        return new DeviceCatalogContext
        {
            Files = files.Files,
            Store = files.Store,
            Processes = new RecordingProcessRunner(),
            SystemControl = new RecordingSystemControl(),
            Session = new FakeUserSession(),
            Channel = channel,
            Origin = new LocalOrigin(channel, clock, new RecordingLog(), port: 0),
            Display = StaticDisplayProbe.Visible,
            Boot = new MutableBootIdentity(),
            Clock = clock,
            Log = new RecordingLog(),
        };
    }
}

/// <summary>
/// <c>reference/resource-catalog.md</c>, read as the specification it is.
/// </summary>
/// <remarks>
/// The document gives one block per resource, headed by the id in bold code — and where several
/// resources share a block, by several ids separated by <c>·</c>. Nothing else in the file is a
/// line made <i>entirely</i> of bold code spans, which is what makes the heading recognisable
/// without a markdown parser: the ordering table's cells carry the same spelling but sit inside a
/// row with pipes and prose around them.
/// </remarks>
internal static class ResourceCatalogDocument
{
    /// <summary>Every resource id the catalog enumerates, in document order.</summary>
    public static IReadOnlyList<string> Ids()
    {
        var path = Path.Combine(GuiFreshnessTests.RepositoryRoot(), "reference", "resource-catalog.md");
        var ids = new List<string>();

        foreach (var line in File.ReadAllLines(path))
        {
            if (!line.StartsWith("**`", StringComparison.Ordinal))
            {
                continue;
            }

            var heading = new List<string>();
            var rest = line;

            while (rest.StartsWith("**`", StringComparison.Ordinal))
            {
                var close = rest.IndexOf("`**", 3, StringComparison.Ordinal);
                if (close < 0)
                {
                    break;
                }

                heading.Add(rest[3..close]);
                rest = rest[(close + 3)..].TrimStart(' ', '·');
            }

            // Only a line that is *nothing but* ids is a heading. Anything left over means this
            // was prose that happened to begin with one.
            if (rest.Length == 0)
            {
                ids.AddRange(heading);
            }
        }

        return ids;
    }
}

/// <summary>
/// A real filesystem, rooted somewhere throwaway.
/// </summary>
/// <remarks>
/// The point of <see cref="HostSystemFiles"/> taking a root is that the resources are exercised
/// against the implementation that ships — real paths, real UTF-8 bytes, real directory
/// creation, real SHA-256 — rather than against an in-memory stand-in that agrees with them by
/// construction.
/// </remarks>
internal sealed class TemporaryFiles : IDisposable
{
    private readonly TemporaryStore _store = new();

    public TemporaryFiles()
    {
        Root = Path.Combine(Path.GetTempPath(), "fl-agent-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        Files = new HostSystemFiles(Root);
    }

    public string Root { get; }

    public HostSystemFiles Files { get; }

    public IStateStore Store => _store.Store;

    /// <summary>Writes a file through the real implementation, as a frame would already have it.</summary>
    public void Seed(string path, string content) => Files.WriteText(path, content);

    /// <summary>Reads a file back through the real implementation.</summary>
    public string? Read(string path) => Files.ReadText(path);

    public void Dispose()
    {
        _store.Dispose();

        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
        catch (IOException)
        {
            // A leftover temp directory is not worth failing a test over.
        }
    }
}

/// <summary>Records every command and answers with a script.</summary>
internal sealed class RecordingProcessRunner : IProcessRunner
{
    public List<string> Commands { get; } = [];

    public Dictionary<string, ProcessResult> Answers { get; } = new(StringComparer.Ordinal);

    public ProcessResult Default { get; set; } = new(0, string.Empty, string.Empty);

    public Task<ProcessResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var line = executable + " " + string.Join(' ', arguments);
        Commands.Add(line);

        return Task.FromResult(Answers.TryGetValue(line, out var scripted) ? scripted : Default);
    }
}
