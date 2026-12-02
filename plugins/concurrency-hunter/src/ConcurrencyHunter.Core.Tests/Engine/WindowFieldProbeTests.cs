using System.Text.Json;
using ConcurrencyHunter.Accesses;
using ConcurrencyHunter.Analysis;
using ConcurrencyHunter.Core.Tests.Fixtures;
using ConcurrencyHunter.Execution;
using ConcurrencyHunter.Heap;
using ConcurrencyHunter.Ir;
using ConcurrencyHunter.Providers;
using Microsoft.CodeAnalysis;
using Xunit;
using static ConcurrencyHunter.Core.Tests.Engine.EngineFixture;

namespace ConcurrencyHunter.Core.Tests.Engine;

/// <summary>Pins the slice 2 findings and accesses for cells reached through window fields (issue 545).</summary>
public sealed partial class WindowFieldProbeTests
{
    private const string FRAMEWORK_FIELD_CONTROL = "framework-field-control";
    private const string FINDING_SEPARATOR = " || ";
    private const string RENAMED = "RENAMED: ";
    private const string TRUTH = "TRUTH";
    private const string FEED_MARK = "/* feed */ ";
    private const string WINDOW_FIELD_NAME = "Issue 545: the access is named after the window field instead of the backing array holder.";

    private static readonly Lazy<Dictionary<string, Dictionary<string, string[]>>> Slice2Answers = new(() =>
        JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string[]>>>(File.ReadAllText(RepositoryFiles.FindRepositoryFile(
            "plugins", "concurrency-hunter", "src", "ConcurrencyHunter.Core.Tests", "Engine", "WindowFieldSlice2Answers.json")))!);

    private static readonly Dictionary<string, FieldDifference> Differences = new(StringComparer.Ordinal)
    {
        ["callee-array-past-the-depth-bound"] = new([
                "DCA1001 unprotected *: Read Registry.Fill | Write Registry.Set",
                "DCA1001 unprotected *: Read Registry.Set | Write Registry.Write",
                "DCA1001 unprotected *: Write Registry.Set | Write Registry.Write"
            ],
            "Issue 588: the array path exceeds the depth bound. Set uses a wildcard and the callee keeps the window field.",
            Slice2WindowAccesses("callee-array-past-the-depth-bound")),
        ["callee-first-holder-wider"] = new(["DCA1001 unprotected _window.[0]: Write Registry.Set | Write Registry.Write"],
            "Issue 545: the callee names the window field in place of _either while retaining the one backing collection.",
            Slice2WindowAccesses("callee-first-holder-wider")),
        ["callee-of-a-per-call-object"] = new(["DCA1001 unprotected _window.[0]: Write Registry.Set | Write Writer.Write"],
            "Issue 545: the callee names Writer._window on the per-call Writer. The shared collection still pairs with Set's write.",
            Slice2WindowAccesses("callee-of-a-per-call-object")),
        ["callee-of-another-object"] = new(["DCA1001 unprotected _window.[0]: Write Registry.Set | Write Registry.Write"],
            "Issue 545: the callee keeps the window field on Registry in place of the Cells holder on Store.",
            Slice2WindowAccesses("callee-of-another-object")),
        ["callee-of-two-arrays"] = new(["DCA1001 unprotected _window.[0]: Write Registry.Set | Write Registry.Write"],
            "Issue 545: the callee keeps both collection identities and names both accesses after the window field.",
            Slice2WindowAccesses("callee-of-two-arrays")),
        ["callee-read-feeds-a-write"] = new(["DCA1002 unprotected _window.[0]: ReadModifyWrite Registry.Bump | Write Registry.Set"],
            WINDOW_FIELD_NAME, Slice2WindowAccesses("callee-read-feeds-a-write")),
        ["callee-struct-cell-member"] = new(["DCA1001 unprotected _counters.Count.[0]: Write Registry.Set | Write Registry.Touch"],
            "Issue 588: the callee's store of Count keeps the unknown selector because the struct place lacks a bound index.",
            Slice2WindowAccesses("callee-struct-cell-member")),
        ["callee-window-past-the-depth-bound"] = new([
                "DCA1001 unprotected *: Read Registry.Fill | Write Registry.Set",
                "DCA1001 unprotected *: Read Registry.Set | Write Registry.Write",
                "DCA1001 unprotected *: Write Registry.Set | Write Registry.Write"
            ],
            "Issue 588: the callee receives a window from past the depth bound, so its access has wildcard storage and no collection identity.",
            Slice2WindowAccesses("callee-window-past-the-depth-bound")),
        ["field-array-at-the-depth-bound"] = new(["DCA1001 unprotected _window.[0]: Write Registry.Fill | Write Registry.Set"],
            "Issue 545: the access is named after _window. The array holder at the depth bound is reached through a struct path.",
            Slice2WindowAccesses("field-array-at-the-depth-bound")),
        ["field-array-past-the-depth-bound"] = new([
                "DCA1001 unprotected *: Read Registry.Fill | Write Registry.Set",
                "DCA1001 unprotected *: Read Registry.Set | Write Registry.Fill",
                "DCA1001 unprotected *: Write Registry.Fill | Write Registry.Set"
            ],
            "Issue 588: the array path exceeds the depth bound. Set uses a wildcard and Fill keeps the window field.",
            Slice2WindowAccesses("field-array-past-the-depth-bound")),
        ["field-as-memory"] = new(["DCA1001 unprotected _window.[0]: Write Registry.Fill | Write Registry.Set"],
            WINDOW_FIELD_NAME, Slice2WindowAccesses("field-as-memory")),
        ["field-conditional-ref"] = new([
                "DCA1001 unprotected _other.[0]: Write Registry.Fill | Write Registry.Set",
                "DCA1001 unprotected _window.[0]: Write Registry.Fill | Write Registry.Set"
            ],
            "Issue 545: the window arm keeps the window field name. The other arm is already named after its array.",
            Slice2WindowAccesses("field-conditional-ref")),
        ["field-conversion"] = new(["DCA1001 unprotected _window.[0]: Write Registry.Fill | Write Registry.Set"],
            WINDOW_FIELD_NAME, Slice2WindowAccesses("field-conversion")),
        ["field-effect-keeps-its-place"] = new(["DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill | Write Registry.Set"],
            "TD-034: the unmodelled CopyTo emits unknown effects on the backing array and the destination instead of reads of the source cells.",
            Slice2WindowAccesses("field-effect-keeps-its-place")),
        ["field-first-holder-wider"] = new(["DCA1001 unprotected _window.[0]: Write Registry.Fill | Write Registry.Set"],
            "Issue 545: the access is named after the window field in place of the first array holder, _either.",
            Slice2WindowAccesses("field-first-holder-wider")),
        ["field-handed-to-a-callee"] = new(["DCA1001 unprotected _window.[0]: Write Registry.Set | Write Registry.Write"],
            WINDOW_FIELD_NAME, Slice2WindowAccesses("field-handed-to-a-callee")),
        ["field-in-cell-argument"] = new(["DCA1001 unprotected _view.[0]: Read Registry.Peek | Write Registry.Set"],
            WINDOW_FIELD_NAME, Slice2WindowAccesses("field-in-cell-argument")),
        ["field-local-slice"] = new(["DCA1001 unprotected _window.[1]: Write Registry.Fill | Write Registry.Set"],
            WINDOW_FIELD_NAME, Slice2WindowAccesses("field-local-slice")),
        ["field-memory-ctor"] = new(["DCA1001 unprotected _window.[0]: Write Registry.Fill | Write Registry.Set"],
            WINDOW_FIELD_NAME, Slice2WindowAccesses("field-memory-ctor")),
        ["field-of-a-nested-holder"] = new(["DCA1001 unprotected _window.[0]: Write Registry.Fill | Write Registry.Set"],
            "Issue 545: the access is named after the window field in place of the array holder at _box.Cells.",
            Slice2WindowAccesses("field-of-a-nested-holder")),
        ["field-of-a-per-call-object"] = new([],
            "Issue 545: the write is named after Writer._window. The per-call Writer's ownership suppresses its pair with the write to the shared array.",
            Slice2WindowAccesses("field-of-a-per-call-object")),
        ["field-of-another-object"] = new(["DCA1001 unprotected _window.[0]: Write Registry.Fill | Write Registry.Set"],
            "Issue 545: the access keeps the window field on Registry in place of the Cells holder on Store.",
            Slice2WindowAccesses("field-of-another-object")),
        ["field-of-two-arrays"] = new(["DCA1001 unprotected _window.[0]: Write Registry.Fill | Write Registry.Set"],
            "Issue 545: both array targets are found and both accesses are named after the window field.",
            Slice2WindowAccesses("field-of-two-arrays")),
        ["field-other-cell"] = new([],
            "Issue 545: the non-racing write is still named after the window field.",
            Slice2WindowAccesses("field-other-cell")),
        ["field-read-feeds-a-write"] = new(["DCA1002 unprotected _window.[0]: ReadModifyWrite Registry.Fill | Write Registry.Set"],
            WINDOW_FIELD_NAME, Slice2WindowAccesses("field-read-feeds-a-write")),
        ["field-read-only-read"] = new(["DCA1001 unprotected _view.[0]: Read Registry.Fill | Write Registry.Set"],
            WINDOW_FIELD_NAME, Slice2WindowAccesses("field-read-only-read")),
        ["field-read-other-cell"] = new(["DCA1001 unprotected _window.[1]: Read Registry.Fill | Write Registry.Set"],
            WINDOW_FIELD_NAME, Slice2WindowAccesses("field-read-other-cell")),
        ["field-ref-cell-argument"] = new(["DCA1001 unprotected _window.[0]: Write Registry.Put | Write Registry.Set"],
            WINDOW_FIELD_NAME, Slice2WindowAccesses("field-ref-cell-argument")),
        ["field-ref-iteration"] = new(["DCA1001 unprotected _cells.[0]: Write Registry.Fill | Write Registry.Set"],
            "Issue 545: the iteration access keeps the window field name. Pairing uses Set's exact cell to name the finding.",
            Slice2WindowAccesses("field-ref-iteration")),
        ["field-ref-local"] = new(["DCA1001 unprotected _window.[0]: Write Registry.Fill | Write Registry.Set"],
            WINDOW_FIELD_NAME, Slice2WindowAccesses("field-ref-local")),
        ["field-ref-readonly-iteration"] = new(["DCA1001 unprotected _cells.[0]: Read Registry.Fill | Write Registry.Set"],
            "Issue 545: the iteration read keeps the window field name. Pairing uses Set's exact cell to name the finding.",
            Slice2WindowAccesses("field-ref-readonly-iteration")),
        ["field-ref-readonly-local"] = new(["DCA1001 unprotected _view.[0]: Read Registry.Fill | Write Registry.Set"],
            WINDOW_FIELD_NAME, Slice2WindowAccesses("field-ref-readonly-local")),
        ["field-ref-readonly-return"] = new(["DCA1001 unprotected _view.[0]: Read Registry.Fill | Write Registry.Set"],
            WINDOW_FIELD_NAME, Slice2WindowAccesses("field-ref-readonly-return")),
        ["field-ref-return"] = new(["DCA1001 unprotected _window.[0]: Write Registry.Fill | Write Registry.Set"],
            WINDOW_FIELD_NAME, Slice2WindowAccesses("field-ref-return")),
        ["field-static"] = new(["DCA1001 unprotected Window.[0]: Write Registry.Fill | Write Registry.Set"],
            WINDOW_FIELD_NAME, Slice2WindowAccesses("field-static")),
        ["field-struct-member-window-first"] = new(["DCA1001 unprotected _window.Count.[0]: Write Registry.Fill | Write Registry.Set"],
            "Issue 588: the struct cell prefix uses the first holder, the window field declared before _counters.",
            Slice2WindowAccesses("field-struct-member-window-first")),
        ["field-window-at-the-depth-bound"] = new(["DCA1001 unprotected _deep.N.N.N.N.N.N.Window.[0]: Write Registry.Fill | Write Registry.Set"],
            "Issue 545: the access keeps its window field at the depth bound in place of the array holder.",
            Slice2WindowAccesses("field-window-at-the-depth-bound")),
        ["field-window-past-the-depth-bound"] = new([
                "DCA1001 unprotected *: Read Registry.Fill | Write Registry.Set",
                "DCA1001 unprotected *: Read Registry.Set | Write Registry.Fill",
                "DCA1001 unprotected *: Write Registry.Fill | Write Registry.Set"
            ],
            "Issue 588: the window path exceeds the depth bound, so the access through it has wildcard storage and no collection identity.",
            Slice2WindowAccesses("field-window-past-the-depth-bound")),
        ["field-with-a-start"] = new([],
            "Issue 545: the field holds a window with a start. Its cell stays at _window.[0] without a backing collection, so the write to _cells.[1] does not pair.",
            Slice2WindowAccesses("field-with-a-start")),
        ["framework-field-control"] = new(["DCA1001 unprotected _window.[0]: Write Registry.Fill | Write Registry.Set"],
            "Issue 545: the framework Memory<int> field keeps its own name on the slice 2 engine.",
            Slice2WindowAccesses("field-conversion")),
        ["mixed-read-feeds-a-write"] = new(["DCA1002 unprotected _window.[0]: ReadModifyWrite Registry.Fill | Write Registry.Set"],
            WINDOW_FIELD_NAME, Slice2WindowAccesses("mixed-read-feeds-a-write")),
        ["callee-alias-beside-a-deep-write"] = new([
                "DCA1001 unprotected *: Read Registry.Fill | Write Registry.Set",
                "DCA1001 unprotected *: Read Registry.Set | Write Registry.Write",
                "DCA1001 unprotected *: Write Registry.Set | Write Registry.Write"
            ],
            "Issue 588: Set's deep write is a wildcard. It pairs with the write through the window and also produces read/write findings.",
            Slice2WindowAccesses("callee-alias-beside-a-deep-write")),
        ["field-alias-beside-a-deep-write"] = new([
                "DCA1001 unprotected *: Read Registry.Fill | Write Registry.Set",
                "DCA1001 unprotected *: Read Registry.Set | Write Registry.Fill",
                "DCA1001 unprotected *: Write Registry.Fill | Write Registry.Set"
            ],
            "Issue 588: Set's deep write is a wildcard. It pairs with the write through the window and also produces read/write findings.",
            Slice2WindowAccesses("field-alias-beside-a-deep-write")),
    };
    private static readonly Dictionary<string, FindingDelta[]> Removed = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, FindingDelta[]> Added = new(StringComparer.Ordinal);

    private sealed record FieldDifference(string[] Answer, string Reason, string[] Accesses);

    public static TheoryData<string> Names() => new(Probes.Keys);

    [Theory]
    [MemberData(nameof(Names))]
    public async Task Probe_answers_as_run_time_calls_for_or_as_its_named_difference(string name)
    {
        var probe = Probes[name];
        var result = await WindowHeapProbeRecord.AnalyzeAsync(probe.Probe);
        var findings = HostedServiceProbe.Describe(result.Findings, WindowHeapProbeRecord.Markers(probe.Probe), markUncertain: false);
        var answer = HostedServiceProbe.Canonical(findings.Select(finding => FindingForTruth(finding, probe)));
        var expected = Differences.TryGetValue(name, out var difference) ? difference.Answer
            : probe.MatchSetAtSite is { } site ? PairAtSet(result, probe, site) : probe.Truth;
        if (difference is null && probe.AlternateTruth is { } alternate && answer.SequenceEqual(alternate))
            return;

        if (probe is { MatchPairBySites: true, MatchSetAtSite: { } writeSite })
        {
            var pair = WritePairAtSet(writeSite);
            Assert.Contains(pair, answer);
            Assert.Equal(pair, FindingForTruth(Pair("_window.[0]", site: writeSite), probe));
            var readWrite = Pair("_window.[0]", AccessOperation.Read, writeSite);
            Assert.Equal(readWrite, FindingForTruth(readWrite, probe));
        }

        Assert.Equal(HostedServiceProbe.Canonical(expected.Select(finding => FindingForTruth(finding, probe))), answer);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task Window_site_names_its_holder(string name)
    {
        var probe = Probes[name];
        var result = await WindowHeapProbeRecord.AnalyzeAsync(probe.Probe);
        var actual = probe.MatchSetAtSite is { } site
            ? result.Accesses.Where(access => Site(access) == site && access.Operation == AccessOperation.Write).ToArray()
            : WindowAccesses(result, probe.Accesses.Select(access => access.Site));
        if (Differences.TryGetValue(name, out var difference))
        {
            Assert.Equal(HostedServiceProbe.Canonical(difference.Accesses),
                         HostedServiceProbe.Canonical(actual.Select(DescribeWindowAccess)));
            return;
        }

        if (probe.RecordedWindowSite is { } recordedSite)
        {
            Assert.Single(result.Accesses, access => Site(access) == "Store.Set" && access.Operation == AccessOperation.Write);
            var write = Assert.Single(WindowAccesses(result, [recordedSite]), access => access.Operation == AccessOperation.Write);
            Assert.Equal(Assert.Single(Slice2WindowAccesses(name)), DescribeWindowAccess(write));
            return;
        }

        if (probe.MatchSetAtSite is { } setSite)
        {
            Assert.Equal(DescribeWindowAccess(SetWrite(result) with { Symbol = setSite }), DescribeWindowAccess(Assert.Single(actual)));
            return;
        }

        Assert.Equal(probe.Accesses.Length, actual.Length);
        foreach (var expected in probe.Accesses)
        {
            // The second worker reaches the same array independently. Resolve the expected identity from its write,
            // including when the chosen name (_either or _b) differs from the name on the second worker's side.
            var target = SetAccess(result, expected.Target).Resource;
            var collection = Assert.IsType<string>(target.CollectionId);
            var access = Assert.Single(actual, candidate => Site(candidate) == expected.Site &&
                candidate.Operation == expected.Operation && candidate.Resource.CollectionId == collection &&
                candidate.Resource.Selector?.Text == expected.Selector);
            AssertAccess(expected, access, target, probe.Probe);
        }

        if (name == "field-window-tie")
        {
            var otherSide = SetAccess(result, "_a");
            AssertAccess(CellOf("Registry._a", site: SET), otherSide, otherSide.Resource, probe.Probe);
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public Task Probe_differs_from_slice_2_only_as_named(string name)
    {
        var probe = Probes[name];
        return AssertSlice2DeltaAsync(nameof(WindowFieldProbeTests), name, probe.Probe,
                                      [.. probe.Truth, .. (probe.AlternateTruth ?? [])],
                                      Removed.GetValueOrDefault(name) ?? [], Added.GetValueOrDefault(name) ?? []);
    }

    /// <summary>The probe's site-qualified findings are exactly its pinned answer in the window storage state, or its findings in the
    /// base where the state pins none, and the labels allow that answer.</summary>
    /// <param name="name">The probe's name.</param>
    [Theory]
    [MemberData(nameof(Names))]
    public async Task Probe_answers_as_the_storage_base(string name)
    {
        var probe = Probes[name].Probe;
        WindowStorageBase.AssertAnswersAsPinned(nameof(WindowFieldProbeTests), name, probe, await WindowHeapProbeRecord.AnalyzeAsync(probe));
    }

    [Fact]
    public async Task Every_difference_names_a_probe_and_differs_from_its_truth()
    {
        foreach (var (name, difference) in Differences)
        {
            Assert.False(string.IsNullOrWhiteSpace(difference.Reason));
            if (name == FRAMEWORK_FIELD_CONTROL)
            {
                Assert.False(HostedServiceProbe.Canonical(Probes["field-conversion"].Accesses.Select(AccessShape))
                            .SequenceEqual(HostedServiceProbe.Canonical(difference.Accesses.Select(RecordedShape))), name);
                continue;
            }

            Assert.True(Probes.TryGetValue(name, out var probe), name);
            var truth = probe.Truth;
            var accessShapes = probe.Accesses.Select(AccessShape);
            var recordedShapes = difference.Accesses.Select(RecordedShape);
            if (probe.MatchSetAtSite is { } site)
            {
                var result = await WindowHeapProbeRecord.AnalyzeAsync(probe.Probe);
                var set = SetWrite(result);
                truth = PairAtSet(result, probe, site);
                accessShapes = [DescribeWindowAccess(set with { Symbol = site })];
                recordedShapes = difference.Accesses;
            }

            var answer = HostedServiceProbe.Canonical(difference.Answer.Select(finding => FindingForTruth(finding, probe)));
            var alternate = HostedServiceProbe.Canonical(probe.AlternateTruth ?? truth);
            Assert.True(!answer.SequenceEqual(HostedServiceProbe.Canonical(truth)) && !answer.SequenceEqual(alternate) ||
                        !HostedServiceProbe.Canonical(recordedShapes).SequenceEqual(HostedServiceProbe.Canonical(accessShapes)), name);
        }
    }

    [Fact]
    public async Task Source_window_fields_in_a_framework_named_assembly_keep_their_names()
    {
        var sourceProbe = LookalikeWindow("System.Memory<int>", LOOKALIKE_MEMORY);
        foreach (var assembly in new[] { "Control", "System.Memory" })
        {
            var options = new FixtureOptions
            {
                ProjectAssemblyNames = new Dictionary<string, string> { ["Fixture"] = assembly }
            };
            var result = await AnalyzeControlAsync(sourceProbe, options, assembly, isSource: true);
            Assert.Equal(["_window", "[0]"], Assert.Single(WindowAccesses(result, [FILL])).Resource.AccessPath);
        }

        const string LIBRARY = "WindowLookalike";
        var reference = MetadataReference.CreateFromImage(EmittedAssemblies.Image(LIBRARY, LOOKALIKE_MEMORY))
                                         .WithAliases(["lookalike"]);
        var metadataProbe = LookalikeWindow("lookalike::System.Memory<int>");
        var metadataResult = await AnalyzeControlAsync(metadataProbe, new FixtureOptions { MetadataReferences = [reference] },
                                                       LIBRARY, isSource: false, prefix: "extern alias lookalike;\n");
        Assert.Equal(["_window", "[0]"], Assert.Single(WindowAccesses(metadataResult, [FILL])).Resource.AccessPath);

        var frameworkProbe = Probes["field-conversion"].Probe;
        var frameworkResult = await WindowHeapProbeRecord.AnalyzeAsync(frameworkProbe);
        var frameworkAccess = Assert.Single(WindowAccesses(frameworkResult, [FILL]));
        if (Differences.TryGetValue(FRAMEWORK_FIELD_CONTROL, out var difference))
            Assert.Equal(Assert.Single(difference.Accesses), DescribeWindowAccess(frameworkAccess));
        else
            AssertAccess(CellOf(), frameworkAccess, SetAccess(frameworkResult, "_cells").Resource, frameworkProbe);
    }

    /// <summary>A direct window write still races when the first array holder is a per-call alias.</summary>
    [Fact]
    public Task Window_cell_through_a_per_call_alias_keeps_its_pair() =>
        AssertPerCallAliasPairAsync(CELL_WRITE, FILL);

    /// <summary>A window write in a callee still races when the first array holder is a per-call alias.</summary>
    [Fact]
    public Task Window_handed_on_through_a_per_call_alias_keeps_its_pair() =>
        AssertPerCallAliasPairAsync("Write(_window, 0);", "Registry.Write", WRITE_WINDOW);

    /// <summary>The unknown effect of CopyTo keeps the first holder's name on its source collection.</summary>
    [Fact]
    public async Task Unknown_effect_through_a_window_declared_first_keeps_its_place()
    {
        var probe = Registry("""
            private readonly Memory<int> _window;
            private readonly int[] _cells = new int[4];
            private readonly int[] _copy = new int[4];
            public Registry() => _window = _cells;
            """, "_window.Span.CopyTo(_copy);");
        var result = await WindowHeapProbeRecord.AnalyzeAsync(probe);
        var collection = Assert.IsType<string>(SetWrite(result).Resource.CollectionId);
        var effects = WindowAccesses(result, [FILL]).Where(access => access.Operation.IsUnknownEffect()).ToArray();
        Assert.Equal(
            ["_window", "_window.[?]"],
            HostedServiceProbe.Canonical(effects.Where(access => access.Resource.CollectionId == collection)
                                                .Select(access => string.Join(".", access.Resource.AccessPath))));
        Assert.Equal(
            ["_copy", "_copy.[?]"],
            HostedServiceProbe.Canonical(effects.Where(access => access.Resource.CollectionId != collection)
                                                .Select(access => string.Join(".", access.Resource.AccessPath))));
    }

    private static async Task AssertPerCallAliasPairAsync(string write, string site, string? helpers = null)
    {
        var probe = Registry("""
            private readonly int[] _cells = new int[4];
            private readonly Memory<int> _window;
            public Registry() => _window = _cells;
            """, "_ = new Alias(_cells); " + write, helpers: helpers ?? string.Empty, types: """
            public sealed class Alias
            {
                private readonly int[] _alias;
                public Alias(int[] cells) => _alias = cells;
            }
            """);
        var result = await WindowHeapProbeRecord.AnalyzeAsync(probe);
        var set = SetAccess(result, "_cells");
        var window = Assert.Single(WindowAccesses(result, [site]), access => access.Operation == AccessOperation.Write);
        // Issue 545: the access keeps Registry._window, while the shared array still pairs with Set.
        AssertAccess(CellOf("Registry._window", site: site, target: "_cells"), window, set.Resource, probe);
        Assert.NotEqual(OwnershipKind.ThreadConfined, window.Ownership);
        var collection = window.Resource.CollectionId;
        var pair = Assert.Single(result.Findings, finding => finding.Resource.CollectionId == collection);
        Assert.Equal("DCA1001", pair.RuleId);
        Assert.All(new[] { pair.AccessA, pair.AccessB }, access =>
        {
            Assert.Equal(AccessOperation.Write, access.Operation);
            Assert.Equal(collection, access.Resource.CollectionId);
        });
        Assert.Equal(new[] { site, SET }.Order(StringComparer.Ordinal),
                     new[] { Site(pair.AccessA), Site(pair.AccessB) }.Order(StringComparer.Ordinal));
    }

    /// <summary>Checks the exact site-qualified delta against the accepted slice 2 answer for one window probe.</summary>
    /// <param name="section">The class that owns the probe.</param>
    /// <param name="name">The probe's name in that class.</param>
    /// <param name="probe">The fixture to analyze.</param>
    /// <param name="truth">The rendered findings the fixture calls for.</param>
    /// <param name="removed">The recorded removals and the twins that replace them.</param>
    /// <param name="added">The recorded additions and their dispositions.</param>
    internal static async Task AssertSlice2DeltaAsync(string section, string name, HostedServiceProbe probe, string[] truth,
                                                      FindingDelta[] removed, FindingDelta[] added)
    {
        if (WindowHeapProbeRecord.LeftOutOfHistory(section, name, Slice2Answers.Value[section][name], removed, added))
            return;

        var result = await WindowHeapProbeRecord.AnalyzeAsync(probe);
        var actual = WindowHeapProbeRecord.SiteFindings(result, WindowHeapProbeRecord.Markers(probe));
        var before = Slice2Answers.Value[section][name];
        var fieldProbe = section == nameof(WindowFieldProbeTests) ? Probes[name] : null;
        if (fieldProbe?.MatchSetAtSite is { } site)
            truth = PairAtSet(result, fieldProbe, site);
        Assert.Equal(removed.Select(entry => entry.Finding).Order(StringComparer.Ordinal), before.Except(actual, StringComparer.Ordinal));
        Assert.Equal(added.Select(entry => entry.Finding).Order(StringComparer.Ordinal), actual.Except(before, StringComparer.Ordinal));

        var twins = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in removed)
        {
            Assert.StartsWith(RENAMED, entry.Disposition, StringComparison.Ordinal);
            var twin = entry.Disposition[RENAMED.Length..];
            Assert.Contains(added, addition => addition.Finding == twin);
            Assert.True(twins.Add(twin), twin);
            Assert.DoesNotContain(FindingForTruth(WindowHeapProbeRecord.RenderedFinding(entry.Finding), fieldProbe), truth);

            var oldParts = entry.Finding.Split(FINDING_SEPARATOR, StringSplitOptions.None);
            var newParts = twin.Split(FINDING_SEPARATOR, StringSplitOptions.None);
            Assert.Equal(oldParts[1..], newParts[1..]);
            var oldHeading = oldParts[0].Split(' ', 3);
            var newHeading = newParts[0].Split(' ', 3);
            Assert.Equal(oldHeading[..2], newHeading[..2]);
            var oldResourceAndSides = oldHeading[2].Split(": ", 2, StringSplitOptions.None);
            var newResourceAndSides = newHeading[2].Split(": ", 2, StringSplitOptions.None);
            Assert.Equal(oldResourceAndSides[1], newResourceAndSides[1]);
            Assert.NotEqual(oldResourceAndSides[0], newResourceAndSides[0]);
        }

        foreach (var entry in added)
        {
            Assert.Equal(TRUTH, entry.Disposition);
            Assert.Contains(FindingForTruth(WindowHeapProbeRecord.RenderedFinding(entry.Finding), fieldProbe), truth);
        }
    }

    private static string[] Slice2WindowAccesses(string name) =>
        Slice2Answers.Value[nameof(WindowFieldProbeTests) + ".Accesses"][name];

    private static Access[] WindowAccesses(AnalysisResult result, IEnumerable<string> sites) =>
        result.Accesses.Where(access => !access.IsConstructionLocal && sites.Contains(Site(access), StringComparer.Ordinal) &&
            (access.Resource.Selector is not null || access.Resource.Storage is { Cell: > 0 } &&
             (access.Resource.IsWildcard || access.Operation.IsUnknownEffect()))).ToArray();

    private static Access SetWrite(AnalysisResult result) =>
        Assert.Single(result.Accesses, access => Site(access) == SET && access.Operation == AccessOperation.Write);

    private static string[] PairAtSet(AnalysisResult result, FieldProbe probe, string site) =>
        probe.MatchPairBySites ? [WritePairAtSet(site)] : [Pair(HostedServiceProbe.Resource(SetWrite(result).Resource), site: site)];

    private static string FindingForTruth(string finding, FieldProbe? probe)
    {
        if (probe is not { MatchPairBySites: true, MatchSetAtSite: { } site })
            return finding;

        var pair = WritePairAtSet(site);
        return finding.EndsWith(": " + pair, StringComparison.Ordinal) ? pair : finding;
    }

    private static string WritePairAtSet(string site) => string.CompareOrdinal(site, SET) < 0
        ? $"Write {site} | Write {SET}" : $"Write {SET} | Write {site}";

    private static Access SetAccess(AnalysisResult result, string holder) => Assert.Single(result.Accesses, access =>
        Site(access) == SET && access.Operation == AccessOperation.Write && access.Resource.Storage is { Cell: > 0 } storage &&
        string.Join(".", storage.Fields.Take(storage.Cell).Select(field => field.Name)) == holder);

    private static void AssertAccess(AccessTruth expected, Access access, AccessResource target, HostedServiceProbe probe)
    {
        var resource = access.Resource;
        Assert.Equal(expected.Site, Site(access));
        Assert.Equal(expected.Operation, access.Operation);
        Assert.Equal(expected.Region, resource.Region);
        if (expected.SeparateHolder)
        {
            Assert.NotNull(resource.RegionId);
            Assert.NotEqual(target.RegionId, resource.RegionId);
        }
        else
        {
            Assert.Equal(target.RegionId, resource.RegionId);
        }
        Assert.Equal(expected.Path, resource.AccessPath);
        Assert.Equal(expected.Selector, resource.Selector?.Text);
        Assert.Equal(Assert.IsType<string>(target.CollectionId), resource.CollectionId);

        var storage = Assert.IsType<StoragePath>(resource.Storage);
        var fields = storage.Fields.Select(field => $"{field.ContainingType}.{field.Name}").ToArray();
        Assert.Equal(expected.StorageFields, fields);
        Assert.Equal(expected.Cell, storage.Cell);
        Assert.Equal(MemberKey.Of(storage.Fields[expected.Cell - 1]), resource.Member);
        Assert.Equal(IrFieldKind.Field, resource.Member.Kind);

        var belowCell = expected.Cell < expected.StorageFields.Length;
        Assert.Equal(belowCell ? target.CollectionId : resource.RegionId, storage.Region);
        var slots = storage.Fields.Skip(belowCell ? expected.Cell : 0).Select(FieldSlot.Key);
        if (belowCell)
            slots = slots.Prepend(PathValue.ELEMENT);
        Assert.Equal(string.Join(FieldSlot.PATH_SEPARATOR, slots), storage.Slot);

        if (expected.Feed is { } feed)
        {
            var source = WindowHeapProbeRecord.CreateSolution(probe).Projects.Single().Documents.Single().GetTextAsync()
                                              .GetAwaiter().GetResult();
            var position = source.ToString().IndexOf(FEED_MARK + feed, StringComparison.Ordinal);
            Assert.True(position >= 0, feed);
            var line = source.Lines.GetLinePosition(position + FEED_MARK.Length);
            var read = Assert.Single(access.ReadSources);
            Assert.Equal(expected.Site, read.Symbol.Split('(')[0]);
            Assert.Equal(line.Line + 1, read.Source.StartLine);
            Assert.True(read.Source.StartColumn <= line.Character + 1 && read.Source.EndColumn >= line.Character + 1, feed);
        }
        else
        {
            Assert.Empty(access.ReadSources);
        }
    }

    private static string Site(Access access) => access.Symbol.Split('(')[0];

    private static string DescribeWindowAccess(Access access)
    {
        var resource = access.Resource;
        var storage = resource.Storage;
        var shape = AccessShape(Site(access), access.Operation, resource.Region, resource.AccessPath,
                                storage?.Fields.Select(field => $"{field.ContainingType}.{field.Name}") ?? [],
                                storage?.Cell, resource.Selector?.Text);
        var feeds = string.Join(" | ", access.ReadSources.Select(read => $"{read.Symbol} {read.Source}"));
        return $"{shape}{FINDING_SEPARATOR}{resource.RegionId} | {resource.Member.Identity} | {storage?.Region} | {storage?.Slot} | " +
               $"{resource.CollectionId} | {feeds}";
    }

    private static string AccessShape(AccessTruth access) =>
        AccessShape(access.Site, access.Operation, access.Region, access.Path, access.StorageFields, access.Cell, access.Selector) +
        $"{FINDING_SEPARATOR}{access.Feed is not null}";

    private static string AccessShape(string site, AccessOperation operation, string region, IEnumerable<string> path,
                                      IEnumerable<string> storage, int? cell, string? selector) =>
        $"{site} | {operation} | {region} | {string.Join(".", path)} | {string.Join("/", storage)} | {cell} | {selector}";

    private static string RecordedShape(string access) => access[..access.IndexOf(FINDING_SEPARATOR, StringComparison.Ordinal)] +
        $"{FINDING_SEPARATOR}{!access.EndsWith(" | ", StringComparison.Ordinal)}";

    private static async Task<AnalysisResult> AnalyzeControlAsync(HostedServiceProbe probe, FixtureOptions options, string assembly,
                                                                  bool isSource, string? prefix = null)
    {
        var solution = FixtureSolution.Create(options, ("Case.cs", prefix + Usings + probe.Source()));
        var compilation = await solution.Projects.Single().GetCompilationAsync();
        var registry = compilation!.GetTypeByMetadataName("Registry")!;
        var field = Assert.Single(registry.GetMembers("_window").OfType<IFieldSymbol>());
        Assert.Equal("System.Memory<int>", field.Type.ToDisplayString());
        Assert.Equal(assembly, field.Type.ContainingAssembly.Name);
        Assert.Equal(isSource, field.Type.Locations.Any(location => location.IsInSource));
        return await PhaseOneAnalyzer.AnalyzeAsync(solution, ROOT_DIRECTORY, ProviderRegistry.BuiltIn, CancellationToken.None);
    }
}
