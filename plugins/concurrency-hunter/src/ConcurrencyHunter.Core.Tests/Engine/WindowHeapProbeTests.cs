using System.Text.Json;
using ConcurrencyHunter.Accesses;
using ConcurrencyHunter.Analysis;
using ConcurrencyHunter.Core.Tests.Fixtures;
using ConcurrencyHunter.Heap;
using ConcurrencyHunter.Ir;
using ConcurrencyHunter.Providers;
using Microsoft.CodeAnalysis;
using Xunit;
using static ConcurrencyHunter.Core.Tests.Engine.EngineFixture;

namespace ConcurrencyHunter.Core.Tests.Engine;

/// <summary>The probe pipeline with the source positions retained for exact comparison against the base engine.</summary>
internal static class WindowHeapProbeRecord
{
    private const string FINDING_PART_SEPARATOR = " || ";
    private const string SIDE_SEPARATOR = " | ";
    private const string POSITION_SEPARATOR = " @ ";
    private const string NO_RACE = "NO_RACE: ";
    private const string REPLACED_BY = "REPLACED_BY: ";
    private const string TRUTH = "TRUTH";

    internal const string MERGED_OFFSETS = "MERGED_OFFSETS";
    internal const string UNMODELLED_CALL = "UNMODELLED_CALL";
    internal const string FIELD_NAME = "FIELD_NAME";

    private static readonly Lazy<Dictionary<string, Dictionary<string, string[]>>> Base = new(() =>
        JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string[]>>>(File.ReadAllText(RepositoryFiles.FindRepositoryFile(
            "plugins", "concurrency-hunter", "src", "ConcurrencyHunter.Core.Tests", "Engine", "WindowHeapProbeBase.json")))!);

    internal static string[] BaseFindings(string section, string name) => Base.Value[section][name];

    private static string Source(HostedServiceProbe probe) =>
        Usings + "using System.Collections.Generic;\nusing System.Linq;\n" + probe.Source();

    internal static Solution CreateSolution(HostedServiceProbe probe) =>
        FixtureSolution.Create(new FixtureOptions(), ("Case.cs", Source(probe)));

    internal static async Task<AnalysisResult> AnalyzeAsync(HostedServiceProbe probe)
    {
        var solution = CreateSolution(probe);
        var compilation = await solution.Projects.Single().GetCompilationAsync();
        Assert.Empty(compilation!.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        return await PhaseOneAnalyzer.AnalyzeAsync(solution, ROOT_DIRECTORY, ProviderRegistry.BuiltIn, CancellationToken.None);
    }

    internal static string[] SiteFindings(AnalysisResult result, IReadOnlyList<Marker> markers) =>
        HostedServiceProbe.Canonical(SiteFindingList(result, markers));

    /// <summary>The site-qualified findings of an analysis in ordinal order, each as often as the analysis gives it.</summary>
    /// <param name="result">The analysis.</param>
    /// <param name="markers">The probe's markers.</param>
    internal static string[] SiteFindingList(AnalysisResult result, IReadOnlyList<Marker> markers) =>
        result.Findings.Select(finding =>
                  HostedServiceProbe.Describe([finding], markers, false)[0] + FINDING_PART_SEPARATOR +
                  finding.Resource.Identity + FINDING_PART_SEPARATOR +
                  string.Join(SIDE_SEPARATOR, new[] { Site(finding.AccessA), Site(finding.AccessB) }.Order(StringComparer.Ordinal)))
              .Order(StringComparer.Ordinal)
              .ToArray();

    private static string Site(Access access)
    {
        var source = access.Source;
        return FormattableString.Invariant(
            $"{access.Symbol}{POSITION_SEPARATOR}{source.Path}:{source.StartLine}:{source.StartColumn}-{source.EndLine}:{source.EndColumn} ({access.Operation})");
    }

    internal static IReadOnlyList<Marker> Markers(HostedServiceProbe probe) => HostedServiceProbe.Markers(Source(probe));

    internal static string RenderedFinding(string finding) => finding[..finding.IndexOf(FINDING_PART_SEPARATOR, StringComparison.Ordinal)];

    internal static async Task AssertDeltaAsync(string section, string name, HostedServiceProbe probe, string[] truth,
                                                FindingDelta[] removed, FindingDelta[] added)
    {
        if (LeftOutOfHistory(section, name, BaseFindings(section, name), removed, added))
            return;

        var actual = SiteFindings(await AnalyzeAsync(probe), Markers(probe));
        var before = BaseFindings(section, name);
        Assert.Equal(removed.Select(entry => entry.Finding).Order(StringComparer.Ordinal), before.Except(actual, StringComparer.Ordinal));
        Assert.Equal(added.Select(entry => entry.Finding).Order(StringComparer.Ordinal), actual.Except(before, StringComparer.Ordinal));

        foreach (var entry in added)
        {
            Assert.Contains(entry.Disposition, new[] { TRUTH, MERGED_OFFSETS, UNMODELLED_CALL, FIELD_NAME });
            if (entry.Disposition == TRUTH)
                Assert.Contains(RenderedFinding(entry.Finding), truth);
        }

        foreach (var entry in removed)
        {
            if (entry.Disposition.StartsWith(NO_RACE, StringComparison.Ordinal))
            {
                Assert.False(string.IsNullOrWhiteSpace(entry.Disposition[NO_RACE.Length..]));
                continue;
            }

            Assert.StartsWith(REPLACED_BY, entry.Disposition, StringComparison.Ordinal);
            var replacement = entry.Disposition[REPLACED_BY.Length..];
            Assert.Contains(added, candidate => candidate.Finding == replacement);
            Assert.Equal(ResourceAndMembers(entry.Finding), ResourceAndMembers(replacement));
        }
    }

    /// <summary>Whether a probe is left out of the comparison with a historical base because issue 581 changed its fixture after
    /// that base was recorded (<see cref="MemoryWindowProbeTests.ChangedFixtures"/>); such a probe names no change against the
    /// base, and the base still records the answer it gave to the fixture as it was.</summary>
    /// <param name="section">The class that owns the probe.</param>
    /// <param name="name">The probe's name in that class.</param>
    /// <param name="history">The findings the historical base records for the probe.</param>
    /// <param name="removed">The removals the caller names against that base.</param>
    /// <param name="added">The additions the caller names against that base.</param>
    internal static bool LeftOutOfHistory(string section, string name, string[] history, FindingDelta[] removed, FindingDelta[] added)
    {
        if (section != nameof(MemoryWindowProbeTests) || !MemoryWindowProbeTests.ChangedFixtures.Contains(name))
            return false;

        Assert.NotNull(history);
        Assert.Empty(removed);
        Assert.Empty(added);
        return true;
    }

    private static string[] ResourceAndMembers(string finding)
    {
        var parts = finding.Split(FINDING_PART_SEPARATOR, StringSplitOptions.None);
        var members = parts[2].Split(SIDE_SEPARATOR, StringSplitOptions.None)
                              .Select(side => side[..side.IndexOf(POSITION_SEPARATOR, StringComparison.Ordinal)]);
        return [parts[1], .. members.Order(StringComparer.Ordinal)];
    }
}

/// <summary>Findings and marked accesses on the window heap grid.</summary>
public sealed partial class WindowHeapProbeTests
{
    private const string UNMODELLED_WINDOW =
        "TD-034: the unmodelled call reaches the backing array through its window. Its unknown effect covers every cell and may write a cell it only reads.";

    private const string FRESH_CONSTRUCTOR_MERGE =
        "issue 578: the merged receiver is classified as fresh because each alternative is a constructor result, suppressing the write even though its heap points reach the arrays.";

    private const string MERGED_WINDOW_PARAMETER =
        "issue 579: parameter element binding needs a single named argument collection and a merge supplies none.";

    private const string SHIFTED_WINDOW =
        "issue 580: the window starts past the first cell and the heap carries no points to its array with that offset.";

    private const string OPAQUE_SHIFTED_WINDOW =
        "issue 580 and TD-034: the shifted window has no points to its array, so the opaque call's unknown effect cannot reach it.";

    private const string UNRESOLVED_SHIFTED_CONSTRUCTOR =
        "issue 580 and TD-034: the shifted window has no array points with its offset. The unresolved Memory constructor's unknown effect reaches every cell of the array.";

    private const string WINDOW_IN_A_FIELD =
        "issue 545: the window access is named after the field that holds the window.";

    private const string SHIFTED_WINDOW_IN_A_FIELD =
        "issues 545 and 580: the window access is named after the field that holds it and the heap has lost its offset.";

    private const string REF_CONSTRUCTOR_STORAGE =
        "issue 582: by-reference span constructors do not bind their element access to the storage passed by reference.";

    /// <summary>The answers that disagree with the probe truths, with the cause of each disagreement.</summary>
    private static readonly Dictionary<string, ProbeDifference> Differences = new(StringComparer.Ordinal)
    {
        ["callee-merged-memory-cell"] = new([], MERGED_WINDOW_PARAMETER),
        ["callee-merged-memory-ctor-cell"] = new([], MERGED_WINDOW_PARAMETER),
        ["callee-merged-memory-ctor-other"] = new([], MERGED_WINDOW_PARAMETER),
        ["callee-merged-memory-other"] = new([], MERGED_WINDOW_PARAMETER),
        ["callee-merged-span-cell"] = new([], MERGED_WINDOW_PARAMETER),
        ["callee-merged-span-other"] = new([], MERGED_WINDOW_PARAMETER),
        ["copy-from-memory-at-1-cell"] = new([], OPAQUE_SHIFTED_WINDOW),
        ["copy-from-memory-cell"] = new(
            ["DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set"], UNMODELLED_WINDOW),
        ["copy-from-memory-ctor-at-1-cell"] = new(
            ["DCA1001 unprotected _cells.[1]: UnknownEffect Registry.Fill @use | Write Registry.Set"], UNRESOLVED_SHIFTED_CONSTRUCTOR),
        ["copy-from-memory-ctor-cell"] = new(
            ["DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set"], UNMODELLED_WINDOW),
        ["copy-from-span-at-1-cell"] = new([], OPAQUE_SHIFTED_WINDOW),
        ["copy-from-span-cell"] = new(
            ["DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set"], UNMODELLED_WINDOW),
        ["copy-into-memory-ctor-at-1-cell"] = new(
            ["DCA1001 unprotected _cells.[1]: UnknownEffect Registry.Fill | Write Registry.Set"], UNRESOLVED_SHIFTED_CONSTRUCTOR),
        ["copy-into-memory-ctor-cell"] = new(
            ["DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set"], UNMODELLED_WINDOW),
        ["copy-into-span-at-1-cell"] = new([], OPAQUE_SHIFTED_WINDOW),
        ["copy-into-span-cell"] = new(
            ["DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set"], UNMODELLED_WINDOW),
        ["fill-memory-at-1-cell"] = new([], OPAQUE_SHIFTED_WINDOW),
        ["fill-memory-cell"] = new(
            ["DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set"], UNMODELLED_WINDOW),
        ["fill-memory-ctor-at-1-cell"] = new(
            ["DCA1001 unprotected _cells.[1]: UnknownEffect Registry.Fill @use | Write Registry.Set"], UNRESOLVED_SHIFTED_CONSTRUCTOR),
        ["fill-memory-ctor-cell"] = new(
            ["DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set"], UNMODELLED_WINDOW),
        ["fill-slice-at-1-cell"] = new([], OPAQUE_SHIFTED_WINDOW),
        ["fill-span-at-1-cell"] = new([], OPAQUE_SHIFTED_WINDOW),
        ["fill-span-cell"] = new(
            ["DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set"], UNMODELLED_WINDOW),
        ["fill-span-ctor-cell"] = new(
            ["DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set"], UNMODELLED_WINDOW),
        ["fill-span-outside"] = new(
            ["DCA1001 unprotected _cells.[3]: UnknownEffect Registry.Fill @use | Write Registry.Set"], UNMODELLED_WINDOW),
        ["merged-memory-at-1-cell"] = new([], SHIFTED_WINDOW),
        ["merged-memory-at-1-other"] = new([], SHIFTED_WINDOW),
        ["merged-memory-ctor-at-1-cell"] = new(
            ["DCA1001 unprotected _cells.[1]: UnknownEffect Registry.Fill | Write Registry.Set"], UNRESOLVED_SHIFTED_CONSTRUCTOR),
        ["merged-memory-ctor-at-1-other"] = new(
            ["DCA1001 unprotected _other.[1]: UnknownEffect Registry.Fill | Write Registry.Set"], UNRESOLVED_SHIFTED_CONSTRUCTOR),
        ["merged-memory-ctor-at-1-outside"] = new(
            ["DCA1001 unprotected _cells.[3]: UnknownEffect Registry.Fill | Write Registry.Set"], UNRESOLVED_SHIFTED_CONSTRUCTOR),
        ["merged-memory-ctor-cell"] = new([], FRESH_CONSTRUCTOR_MERGE),
        ["merged-memory-ctor-other"] = new([], FRESH_CONSTRUCTOR_MERGE),
        ["merged-shifts-cell"] = new([], SHIFTED_WINDOW),
        ["merged-shifts-other"] = new([], SHIFTED_WINDOW),
        ["merged-slice-at-1-cell"] = new([], SHIFTED_WINDOW),
        ["merged-slice-at-1-other"] = new([], SHIFTED_WINDOW),
        ["merged-span-at-1-cell"] = new([], SHIFTED_WINDOW),
        ["merged-span-at-1-other"] = new([], SHIFTED_WINDOW),
        ["merged-span-ctor-cell"] = new([], FRESH_CONSTRUCTOR_MERGE),
        ["merged-span-ctor-other"] = new([], FRESH_CONSTRUCTOR_MERGE),
        ["opaque-read-memory-cell"] = new(
            ["DCA1001 unprotected _bytes.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set"], UNMODELLED_WINDOW),
        ["opaque-read-span-cell"] = new(
            ["DCA1001 unprotected _bytes.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set"], UNMODELLED_WINDOW),
        ["ref-slot-cell"] = new([], REF_CONSTRUCTOR_STORAGE),
        ["ref-span-cell"] = new([], REF_CONSTRUCTOR_STORAGE),
        ["returned-memory-at-1-cell"] = new([], SHIFTED_WINDOW),
        ["returned-memory-ctor-at-1-before"] = new(
            ["DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Cut | Write Registry.Set"], UNRESOLVED_SHIFTED_CONSTRUCTOR),
        ["returned-memory-ctor-at-1-cell"] = new(
            ["DCA1001 unprotected _cells.[1]: UnknownEffect Registry.Cut | Write Registry.Set"], UNRESOLVED_SHIFTED_CONSTRUCTOR),
        ["returned-memory-ctor-at-1-outside"] = new(
            ["DCA1001 unprotected _cells.[3]: UnknownEffect Registry.Cut | Write Registry.Set"], UNRESOLVED_SHIFTED_CONSTRUCTOR),
        ["returned-slice-at-1-cell"] = new([], SHIFTED_WINDOW),
        ["returned-span-at-1-cell"] = new([], SHIFTED_WINDOW),
        ["stored-memory-cell"] = new(
            ["DCA1001 unprotected _window.[0]: Write Registry.Fill @w | Write Registry.Set"], WINDOW_IN_A_FIELD),
        ["stored-memory-ctor-at-1-cell"] = new([], SHIFTED_WINDOW_IN_A_FIELD),
        ["stored-memory-ctor-cell"] = new(
            ["DCA1001 unprotected _window.[0]: Write Registry.Fill @w | Write Registry.Set"], WINDOW_IN_A_FIELD),
        ["task-run-memory-at-1-cell"] = new([], SHIFTED_WINDOW),
        ["task-run-memory-ctor-at-1-before"] = new(
            ["DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill | Write Registry.Set"], UNRESOLVED_SHIFTED_CONSTRUCTOR),
        ["task-run-memory-ctor-at-1-cell"] = new(
            ["DCA1001 unprotected _cells.[1]: UnknownEffect Registry.Fill | Write Registry.Set"], UNRESOLVED_SHIFTED_CONSTRUCTOR),
        ["copy-from-memory-read"] = new(
            ["DCA1001 unprotected _cells.[0]: Read Registry.Set | UnknownEffect Registry.Fill @use"], UNMODELLED_WINDOW),
        ["copy-from-span-read"] = new(
            ["DCA1001 unprotected _cells.[0]: Read Registry.Set | UnknownEffect Registry.Fill @use"], UNMODELLED_WINDOW),
        ["opaque-read-memory-read"] = new(
            ["DCA1001 unprotected _bytes.[0]: Read Registry.Set | UnknownEffect Registry.Fill @use"], UNMODELLED_WINDOW),
        ["opaque-read-span-read"] = new(
            ["DCA1001 unprotected _bytes.[0]: Read Registry.Set | UnknownEffect Registry.Fill @use"], UNMODELLED_WINDOW),
    };

    /// <summary>The marker and exact collected accesses at each pinned site.</summary>
    private static readonly Dictionary<string, (string Marker, string[] Accesses)> Sites = new(StringComparer.Ordinal)
    {
        ["callee-merged-memory-cell"] = ("@w", []),
        ["callee-merged-memory-ctor-cell"] = ("@w", []),
        ["callee-merged-span-cell"] = ("@w", []),
        ["cast-as-span-cell"] = ("@w", ["Write _boxed.[0] Registry.Fill @w"]),
        ["cast-memory-ctor-cell"] = ("@w", ["Write _boxed.[0] Registry.Fill @w"]),
        ["merged-conversion-cell"] = ("@w", ["Write _cells.[0] Registry.Fill @w", "Write _other.[0] Registry.Fill @w"]),
        ["merged-memory-at-1-cell"] = ("@w", []),
        ["merged-memory-cell"] = ("@w", ["Write _cells.[0] Registry.Fill @w", "Write _other.[0] Registry.Fill @w"]),
        ["merged-memory-ctor-at-1-cell"] = ("@w", []),
        ["merged-memory-ctor-cell"] = ("@w", []),
        ["merged-shifts-cell"] = ("@w", []),
        ["merged-slice-at-1-cell"] = ("@w", []),
        ["merged-span-at-1-cell"] = ("@w", []),
        ["merged-span-cell"] = ("@w", ["Write _cells.[0] Registry.Fill @w", "Write _other.[0] Registry.Fill @w"]),
        ["merged-span-ctor-cell"] = ("@w", []),
        ["opaque-read-memory-cell"] = ("@use",
            ["UnknownEffect _bytes structure Registry.Fill @use", "UnknownEffect _bytes.[?] Registry.Fill @use"]),
        ["opaque-read-span-cell"] = ("@use",
            ["UnknownEffect _bytes structure Registry.Fill @use", "UnknownEffect _bytes.[?] Registry.Fill @use"]),
        ["ref-slot-cell"] = ("@w", []),
        ["returned-merged-memory-cell"] = ("@w", ["Write _cells.[0] Registry.Fill @w", "Write _other.[0] Registry.Fill @w"]),
        ["returned-merged-memory-ctor-cell"] = ("@w", ["Write _cells.[0] Registry.Fill @w", "Write _other.[0] Registry.Fill @w"]),
        ["returned-merged-span-cell"] = ("@w", ["Write _cells.[0] Registry.Fill @w", "Write _other.[0] Registry.Fill @w"]),
        ["stored-memory-cell"] = ("@w", ["Read _window Registry.Fill @w", "Write _window.[0] Registry.Fill @w"]),
        ["stored-memory-ctor-at-1-cell"] = ("@w",
            ["Read _window Registry.Fill @w", "Write _window.[0] Registry.Fill @w"]),
        ["stored-memory-ctor-cell"] = ("@w", ["Read _window Registry.Fill @w", "Write _window.[0] Registry.Fill @w"]),
        ["task-run-memory-at-1-cell"] = ("@w", ["Read w Registry.Fill @w"]),
        ["task-run-memory-cell"] = ("@w", ["Read w Registry.Fill @w", "Write _cells.[0] Registry.Fill @w"]),
        ["task-run-memory-ctor-at-1-cell"] = ("@w", ["Read w Registry.Fill @w"]),
        ["task-run-memory-ctor-cell"] = ("@w", ["Read w Registry.Fill @w", "Write _cells.[0] Registry.Fill @w"]),
    };

    /// <summary>Base findings removed by the change, with their dispositions.</summary>
    private static readonly Dictionary<string, FindingDelta[]> Removed = new(StringComparer.Ordinal)
    {
        ["callee-merged-memory-ctor-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:21:61-21:84 (UnknownEffect) | Registry.Set() @ Case.cs:23:22-23:35 (Write)",
                "NO_RACE: The whole-array constructor stores the array reference without reading or writing this cell; the callee's write through the merged window stays missed (issue 579)."),
        ],
        ["callee-merged-memory-ctor-other"] =
        [
            new("DCA1001 unprotected _other.[0]: UnknownEffect Registry.Fill | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#2|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:21:87-21:110 (UnknownEffect) | Registry.Set() @ Case.cs:23:22-23:35 (Write)",
                "NO_RACE: The whole-array constructor stores the array reference without reading or writing this cell; the callee's write through the merged window stays missed (issue 579)."),
        ],
        ["cast-memory-ctor-cell"] =
        [
            new("DCA1001 unprotected _boxed.[0]: UnknownEffect Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#10|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:22:40-22:70 (UnknownEffect) | Registry.Set() @ Case.cs:23:22-23:44 (Write)",
                "REPLACED_BY: DCA1001 unprotected _boxed.[0]: Write Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#10|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:22:40-22:82 (Write) | Registry.Set() @ Case.cs:23:22-23:44 (Write)"),
        ],
        ["copy-from-memory-ctor-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:21:46-21:69 (UnknownEffect) | Registry.Set() @ Case.cs:22:22-22:35 (Write)",
                "NO_RACE: The whole-array constructor stores the array reference without reading or writing this cell."),
        ],
        ["copy-into-memory-ctor-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:21:70-21:93 (UnknownEffect) | Registry.Set() @ Case.cs:22:22-22:35 (Write)",
                "NO_RACE: The whole-array constructor stores the array reference without reading or writing this cell."),
        ],
        ["fill-memory-ctor-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:21:46-21:69 (UnknownEffect) | Registry.Set() @ Case.cs:22:22-22:35 (Write)",
                "NO_RACE: The whole-array constructor stores the array reference without reading or writing this cell."),
        ],
        ["merged-memory-ctor-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:23:30-23:53 (UnknownEffect) | Registry.Set() @ Case.cs:26:22-26:35 (Write)",
                "NO_RACE: The whole-array constructor stores the array reference without reading or writing this cell; the write through the merged window stays missed (issue 578)."),
        ],
        ["merged-memory-ctor-other"] =
        [
            new("DCA1001 unprotected _other.[0]: UnknownEffect Registry.Fill | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#2|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:23:56-23:79 (UnknownEffect) | Registry.Set() @ Case.cs:26:22-26:35 (Write)",
                "NO_RACE: The whole-array constructor stores the array reference without reading or writing this cell; the write through the merged window stays missed (issue 578)."),
        ],
        ["merged-memory-ctor-outside"] =
        [
            new("DCA1001 unprotected _cells.[3]: UnknownEffect Registry.Fill | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[3] || Registry.Fill(bool) @ Case.cs:23:30-23:53 (UnknownEffect) | Registry.Set() @ Case.cs:26:22-26:35 (Write)",
                "NO_RACE: The whole-array constructor stores the array reference without reading or writing this cell."),
        ],
        ["returned-memory-ctor-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Cut | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Cut() @ Case.cs:21:34-21:57 (UnknownEffect) | Registry.Set() @ Case.cs:23:22-23:35 (Write)",
                "NO_RACE: The whole-array constructor stores the array reference without reading or writing this cell."),
        ],
        ["returned-merged-memory-ctor-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Cut | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Cut(bool) @ Case.cs:21:54-21:77 (UnknownEffect) | Registry.Set() @ Case.cs:23:22-23:35 (Write)",
                "NO_RACE: The whole-array constructor stores the array reference without reading or writing this cell."),
        ],
        ["returned-merged-memory-ctor-other"] =
        [
            new("DCA1001 unprotected _other.[0]: UnknownEffect Registry.Cut | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#2|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Cut(bool) @ Case.cs:21:80-21:103 (UnknownEffect) | Registry.Set() @ Case.cs:23:22-23:35 (Write)",
                "NO_RACE: The whole-array constructor stores the array reference without reading or writing this cell."),
        ],
        ["task-run-memory-ctor-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:23:21-23:44 (UnknownEffect) | Registry.Set() @ Case.cs:26:22-26:35 (Write)",
                "REPLACED_BY: DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:24:26-24:39 (Write) | Registry.Set() @ Case.cs:26:22-26:35 (Write)"),
        ],
    };

    /// <summary>Findings added by the change, with their dispositions.</summary>
    private static readonly Dictionary<string, FindingDelta[]> Added = new(StringComparer.Ordinal)
    {
        ["cast-memory-ctor-cell"] =
        [
            new("DCA1001 unprotected _boxed.[0]: Write Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#10|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:22:40-22:82 (Write) | Registry.Set() @ Case.cs:23:22-23:44 (Write)",
                "TRUTH"),
        ],
        ["copy-from-memory-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:21:46-21:77 (UnknownEffect) | Registry.Set() @ Case.cs:22:22-22:35 (Write)",
                WindowHeapProbeRecord.UNMODELLED_CALL),
        ],
        ["copy-from-memory-ctor-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:21:46-21:83 (UnknownEffect) | Registry.Set() @ Case.cs:22:22-22:35 (Write)",
                WindowHeapProbeRecord.UNMODELLED_CALL),
        ],
        ["copy-from-memory-read"] =
        [
            new("DCA1001 unprotected _cells.[0]: Read Registry.Set | UnknownEffect Registry.Fill @use || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:21:46-21:77 (UnknownEffect) | Registry.Set() @ Case.cs:22:26-22:35 (Read)",
                WindowHeapProbeRecord.UNMODELLED_CALL),
        ],
        ["copy-from-span-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:21:46-21:75 (UnknownEffect) | Registry.Set() @ Case.cs:22:22-22:35 (Write)",
                WindowHeapProbeRecord.UNMODELLED_CALL),
        ],
        ["copy-from-span-read"] =
        [
            new("DCA1001 unprotected _cells.[0]: Read Registry.Set | UnknownEffect Registry.Fill @use || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:21:46-21:75 (UnknownEffect) | Registry.Set() @ Case.cs:22:26-22:35 (Read)",
                WindowHeapProbeRecord.UNMODELLED_CALL),
        ],
        ["copy-into-memory-ctor-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:21:46-21:99 (UnknownEffect) | Registry.Set() @ Case.cs:22:22-22:35 (Write)",
                WindowHeapProbeRecord.UNMODELLED_CALL),
        ],
        ["copy-into-span-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:21:46-21:86 (UnknownEffect) | Registry.Set() @ Case.cs:22:22-22:35 (Write)",
                WindowHeapProbeRecord.UNMODELLED_CALL),
        ],
        ["fill-memory-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:21:46-21:76 (UnknownEffect) | Registry.Set() @ Case.cs:22:22-22:35 (Write)",
                WindowHeapProbeRecord.UNMODELLED_CALL),
        ],
        ["fill-memory-ctor-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:21:46-21:82 (UnknownEffect) | Registry.Set() @ Case.cs:22:22-22:35 (Write)",
                WindowHeapProbeRecord.UNMODELLED_CALL),
        ],
        ["fill-span-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:21:46-21:69 (UnknownEffect) | Registry.Set() @ Case.cs:22:22-22:35 (Write)",
                WindowHeapProbeRecord.UNMODELLED_CALL),
        ],
        ["fill-span-ctor-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:21:46-21:75 (UnknownEffect) | Registry.Set() @ Case.cs:22:22-22:35 (Write)",
                WindowHeapProbeRecord.UNMODELLED_CALL),
        ],
        ["fill-span-outside"] =
        [
            new("DCA1001 unprotected _cells.[3]: UnknownEffect Registry.Fill @use | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[3] || Registry.Fill(bool) @ Case.cs:21:46-21:69 (UnknownEffect) | Registry.Set() @ Case.cs:22:22-22:35 (Write)",
                WindowHeapProbeRecord.UNMODELLED_CALL),
        ],
        ["merged-memory-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:24:11-24:24 (Write) | Registry.Set() @ Case.cs:26:22-26:35 (Write)",
                "TRUTH"),
        ],
        ["merged-memory-other"] =
        [
            new("DCA1001 unprotected _other.[0]: Write Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#2|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:24:11-24:24 (Write) | Registry.Set() @ Case.cs:26:22-26:35 (Write)",
                "TRUTH"),
        ],
        ["merged-span-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:24:11-24:19 (Write) | Registry.Set() @ Case.cs:26:22-26:35 (Write)",
                "TRUTH"),
        ],
        ["merged-span-other"] =
        [
            new("DCA1001 unprotected _other.[0]: Write Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#2|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:24:11-24:19 (Write) | Registry.Set() @ Case.cs:26:22-26:35 (Write)",
                "TRUTH"),
        ],
        ["opaque-read-memory-cell"] =
        [
            new("DCA1001 unprotected _bytes.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#8|System.Private.CoreLib:byte[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:21:50-21:94 (UnknownEffect) | Registry.Set() @ Case.cs:22:22-22:35 (Write)",
                WindowHeapProbeRecord.UNMODELLED_CALL),
        ],
        ["opaque-read-memory-read"] =
        [
            new("DCA1001 unprotected _bytes.[0]: Read Registry.Set | UnknownEffect Registry.Fill @use || solution|alloc|body:Fixture:M:Registry.#ctor#8|System.Private.CoreLib:byte[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:21:50-21:94 (UnknownEffect) | Registry.Set() @ Case.cs:22:26-22:35 (Read)",
                WindowHeapProbeRecord.UNMODELLED_CALL),
        ],
        ["opaque-read-span-cell"] =
        [
            new("DCA1001 unprotected _bytes.[0]: UnknownEffect Registry.Fill @use | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#8|System.Private.CoreLib:byte[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:21:50-21:87 (UnknownEffect) | Registry.Set() @ Case.cs:22:22-22:35 (Write)",
                WindowHeapProbeRecord.UNMODELLED_CALL),
        ],
        ["opaque-read-span-read"] =
        [
            new("DCA1001 unprotected _bytes.[0]: Read Registry.Set | UnknownEffect Registry.Fill @use || solution|alloc|body:Fixture:M:Registry.#ctor#8|System.Private.CoreLib:byte[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:21:50-21:87 (UnknownEffect) | Registry.Set() @ Case.cs:22:26-22:35 (Read)",
                WindowHeapProbeRecord.UNMODELLED_CALL),
        ],
        ["returned-memory-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:22:40-22:57 (Write) | Registry.Set() @ Case.cs:23:22-23:35 (Write)",
                "TRUTH"),
        ],
        ["returned-memory-ctor-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:22:40-22:57 (Write) | Registry.Set() @ Case.cs:23:22-23:35 (Write)",
                "TRUTH"),
        ],
        ["returned-merged-memory-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:22:40-22:63 (Write) | Registry.Set() @ Case.cs:23:22-23:35 (Write)",
                "TRUTH"),
        ],
        ["returned-merged-memory-ctor-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:22:40-22:63 (Write) | Registry.Set() @ Case.cs:23:22-23:35 (Write)",
                "TRUTH"),
        ],
        ["returned-merged-memory-ctor-other"] =
        [
            new("DCA1001 unprotected _other.[0]: Write Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#2|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:22:40-22:63 (Write) | Registry.Set() @ Case.cs:23:22-23:35 (Write)",
                "TRUTH"),
        ],
        ["returned-merged-memory-other"] =
        [
            new("DCA1001 unprotected _other.[0]: Write Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#2|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:22:40-22:63 (Write) | Registry.Set() @ Case.cs:23:22-23:35 (Write)",
                "TRUTH"),
        ],
        ["returned-merged-span-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:22:40-22:58 (Write) | Registry.Set() @ Case.cs:23:22-23:35 (Write)",
                "TRUTH"),
        ],
        ["returned-merged-span-other"] =
        [
            new("DCA1001 unprotected _other.[0]: Write Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#2|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:22:40-22:58 (Write) | Registry.Set() @ Case.cs:23:22-23:35 (Write)",
                "TRUTH"),
        ],
        ["returned-read-only-span-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: Read Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:22:44-22:52 (Read) | Registry.Set() @ Case.cs:23:22-23:35 (Write)",
                "TRUTH"),
        ],
        ["returned-span-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:22:40-22:52 (Write) | Registry.Set() @ Case.cs:23:22-23:35 (Write)",
                "TRUTH"),
        ],
        ["returned-span-ctor-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:22:40-22:52 (Write) | Registry.Set() @ Case.cs:23:22-23:35 (Write)",
                "TRUTH"),
        ],
        ["stored-memory-cell"] =
        [
            new("DCA1001 unprotected _window.[0]: Write Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:23:40-23:59 (Write) | Registry.Set() @ Case.cs:24:22-24:35 (Write)",
                WindowHeapProbeRecord.FIELD_NAME),
        ],
        ["stored-memory-ctor-cell"] =
        [
            new("DCA1001 unprotected _window.[0]: Write Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:23:40-23:59 (Write) | Registry.Set() @ Case.cs:24:22-24:35 (Write)",
                WindowHeapProbeRecord.FIELD_NAME),
        ],
        ["task-run-memory-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:24:26-24:39 (Write) | Registry.Set() @ Case.cs:26:22-26:35 (Write)",
                "TRUTH"),
        ],
        ["task-run-memory-ctor-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:24:26-24:39 (Write) | Registry.Set() @ Case.cs:26:22-26:35 (Write)",
                "TRUTH"),
        ],
        ["task-run-read-only-memory-cell"] =
        [
            new("DCA1001 unprotected _cells.[0]: Read Registry.Fill @w | Write Registry.Set || solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|[0] || Registry.Fill(bool) @ Case.cs:24:30-24:39 (Read) | Registry.Set() @ Case.cs:26:22-26:35 (Write)",
                "TRUTH"),
        ],
    };

    private enum WindowOrigin
    {
        Call,
        ArrayFromCall,
        ArrayFromTwoCalls,
        ArrayFromConstructor,
        Allocation,
        CallWithAllocation,
        CallWithCall
    }

    private sealed record WindowForm(string Expression, WindowOrigin Origin);

    private static readonly Dictionary<string, WindowForm> Forms = new(StringComparer.Ordinal)
    {
        ["as-span"] = new("_cells.AsSpan()", WindowOrigin.ArrayFromCall),
        ["as-memory"] = new("_cells.AsMemory()", WindowOrigin.ArrayFromCall),
        ["memory-span"] = new("_cells.AsMemory().Span", WindowOrigin.ArrayFromTwoCalls),
        ["read-only-memory-span"] = new("new ReadOnlyMemory<int>(_cells).Span", WindowOrigin.ArrayFromCall),
        ["span-ctor"] = new("new Span<int>(_cells)", WindowOrigin.ArrayFromConstructor),
        ["read-only-span-ctor"] = new("new ReadOnlySpan<int>(_cells)", WindowOrigin.ArrayFromConstructor),
        ["memory-ctor"] = new("new Memory<int>(_cells)", WindowOrigin.ArrayFromConstructor),
        ["read-only-memory-ctor"] = new("new ReadOnlyMemory<int>(_cells)", WindowOrigin.ArrayFromConstructor),
        ["as-span-at-1"] = new("_cells.AsSpan(1, 2)", WindowOrigin.Call),
        ["as-span-start-param"] = new("_cells.AsSpan(start, 2)", WindowOrigin.Call),
        ["span-slice-0"] = new("_cells.AsSpan().Slice(0)", WindowOrigin.Call),
        ["span-slice-1"] = new("_cells.AsSpan().Slice(1)", WindowOrigin.Call),
        ["memory-slice-0"] = new("_cells.AsMemory().Slice(0)", WindowOrigin.Call),
        ["read-only-span-slice-0"] = new("new ReadOnlySpan<int>(_cells).Slice(0)", WindowOrigin.Call),
        ["read-only-memory-slice-0"] = new("new ReadOnlyMemory<int>(_cells).Slice(0)", WindowOrigin.Call),
        ["string-as-span"] = new("_text.AsSpan()", WindowOrigin.Call),
        ["string-as-memory"] = new("_text.AsMemory()", WindowOrigin.Call),
        ["segment-as-span"] = new("new ArraySegment<int>(_cells).AsSpan()", WindowOrigin.Call),
        ["segment-as-memory"] = new("new ArraySegment<int>(_cells).AsMemory()", WindowOrigin.Call),
        ["marshal-as-span"] = new("System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_list)", WindowOrigin.Call),
        ["ref-span-slice"] = new("new Span<int>(ref _one).Slice(0)", WindowOrigin.Call),
        ["foreign-as-span"] = new("WindowLike.AsSpan(_cells)", WindowOrigin.Call),
        ["source-memory-extensions"] = new("_cells.AsSpan()", WindowOrigin.Call),
        ["memory-ctor-at-1-span"] = new("new Memory<int>(_cells, 1, 2).Span", WindowOrigin.CallWithAllocation),
        ["read-only-memory-ctor-at-1-span"] = new("new ReadOnlyMemory<int>(_cells, 1, 2).Span", WindowOrigin.CallWithAllocation),
        ["as-memory-at-1-span"] = new("_cells.AsMemory(1, 2).Span", WindowOrigin.CallWithCall),
        ["memory-ctor-at-1"] = new("new Memory<int>(_cells, 1, 2)", WindowOrigin.Allocation),
        ["span-ctor-at-1"] = new("new Span<int>(_cells, 1, 2)", WindowOrigin.Allocation),
        ["memory-ctor-zero-start"] = new("new Memory<int>(_cells, 0, 2)", WindowOrigin.Allocation),
        ["memory-ctor-named"] = new("new Memory<int>(start: 0, length: 2, array: _cells)", WindowOrigin.Allocation),
        ["memory-ctor-start-param"] = new("new Memory<int>(_cells, start, 2)", WindowOrigin.Allocation),
        ["span-ctor-ref"] = new("new Span<int>(ref _one)", WindowOrigin.Allocation),
        ["read-only-span-ctor-in"] = new("new ReadOnlySpan<int>(in _one)", WindowOrigin.Allocation),
        ["span-ctor-ref-array-slot"] = new("new Span<int[]>(ref _slot)", WindowOrigin.Allocation),
        ["foreign-ctor"] = new("new Holder<int>(_cells)", WindowOrigin.Allocation)
    };

    public static TheoryData<string> FormNames() => new(Forms.Keys);

    [Theory]
    [MemberData(nameof(FormNames))]
    public void Window_value_points_as_its_form_calls_for(string form)
    {
        var (expression, origin) = Forms[form];
        var extra = form == "source-memory-extensions"
            ? "namespace System { public static class MemoryExtensions { public static Span<T> AsSpan<T>(this T[] array) => default; } }"
            : string.Empty;
        var run = Solve(WindowSource($"Sink({expression});", extra));
        var body = WindowBody(run.Program);

        AssertWindowPoints(run, body, origin);
    }

    [Fact]
    public void Source_windows_in_a_framework_named_assembly_point_as_today()
    {
        const string SOURCE_WINDOWS = """
            namespace System
            {
                public static class MemoryExtensions
                {
                    public static Span<T> AsSpan<T>(T[] array) => new Span<T>(new T[array.Length]);
                    public static Memory<T> AsMemory<T>(T[] array) => new Memory<T>(new T[array.Length]);
                }
                public sealed class Memory<T>
                {
                    public Memory(T[] array) { }
                    public Span<T> Span => new Span<T>(new T[1]);
                }
                public sealed class ReadOnlyMemory<T>
                {
                    public ReadOnlyMemory(T[] array) { }
                    public ReadOnlySpan<T> Span => new ReadOnlySpan<T>(new T[1]);
                }
            }
            """;
        WindowForm[] forms =
        [
            new("MemoryExtensions.AsSpan(_cells)", WindowOrigin.Call),
            new("MemoryExtensions.AsMemory(_cells)", WindowOrigin.Call),
            new("new Memory<int>(_cells).Span", WindowOrigin.Call),
            new("new ReadOnlyMemory<int>(_cells).Span", WindowOrigin.Call),
            new("new Memory<int>(_cells)", WindowOrigin.Allocation),
            new("new ReadOnlyMemory<int>(_cells)", WindowOrigin.Allocation)
        ];

        foreach (var assembly in new[] { "Control", "System.Memory" })
        {
            var options = new FixtureOptions
            {
                ProjectAssemblyNames = new Dictionary<string, string> { ["Fixture"] = assembly }
            };
            foreach (var (expression, origin) in forms)
            {
                var source = WindowSource($"Sink({expression});", SOURCE_WINDOWS);
                var program = ReachScope(FixtureSolution.Create(options, ("Fixture.cs", Usings + source)), "scope:Fixture");
                var body = WindowBody(program);
                var windows = body.Blocks.SelectMany(block => block.Operations).OfType<IrCallOperation>()
                                  .Where(call => call.TargetContainingTypeKey?.StartsWith(assembly + ":System.", StringComparison.Ordinal) == true)
                                  .ToArray();

                Assert.Equal(expression.EndsWith(".Span", StringComparison.Ordinal) ? 2 : 1, windows.Length);
                Assert.All(windows, window => Assert.False(window.IsRecognized));
                AssertWindowPoints(Solve(program), body, origin, sourceAssembly: assembly);
            }
        }
    }

    [Fact]
    public void Window_without_its_method_id_points_as_today()
    {
        foreach (var (form, origin) in new[] { ("as-span", WindowOrigin.Call), ("memory-ctor", WindowOrigin.Allocation) })
        {
            var program = Reach(WindowSource($"Sink({Forms[form].Expression});"));
            var body = WindowBody(program);
            var producer = Assert.Single(body.Blocks.SelectMany(block => block.Operations).OfType<IrCallOperation>(),
                                         call => call.Method.Contains("AsSpan", StringComparison.Ordinal) ||
                                                 call.CallKind == IrCallKind.Constructor);
            Assert.NotNull(producer.TargetMethodId);
            body = body with
            {
                Blocks = body.Blocks.Select(block => block with
                {
                    Operations = block.Operations.Select(operation => operation == producer
                        ? producer with { TargetMethodId = null }
                        : operation).ToArray()
                }).ToArray()
            };
            var bodies = new Dictionary<string, IrBody>(program.Result.Bodies) { [body.BodyId] = body };

            AssertWindowPoints(Solve(program with { Result = program.Result with { Bodies = bodies } }), body, origin);
        }
    }

    [Fact]
    public void Memory_constructors_leave_no_gap()
    {
        var probe = Registry("""
            public void Fill(bool choose)
            {
                new Memory<int>(_cells).Span[0] = 1;
                _ = new ReadOnlyMemory<int>(_cells).Span[0];
            }
            public void Set() => _cells[0] = 2;
            """);
        var run = AnalyzeScope(WindowHeapProbeRecord.CreateSolution(probe), "scope:Fixture");

        Assert.DoesNotContain(run.Collection.Coverage.Gaps,
                              gap => gap.Callee.StartsWith("System.Memory<int>..ctor", StringComparison.Ordinal) ||
                                     gap.Callee.StartsWith("System.ReadOnlyMemory<int>..ctor", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Issue_552_forms_answer_their_truth()
    {
        string[] names = ["merged-span-cell", "merged-span-other", "merged-memory-cell", "merged-memory-other",
                          "returned-merged-span-cell", "returned-merged-span-other", "returned-merged-memory-cell",
                          "returned-merged-memory-other", "merged-conversion-cell"];
        foreach (var name in names)
        {
            var (probe, truth) = Probes[name];
            HostedServiceProbe.AssertAnswer(await probe.FindingsAsync(), truth, null);
        }

        await MemoryWindowProbeTests.AssertIssue552TruthAsync();
    }

    private static string WindowSource(string body, string extra = "") => $$"""
        using System.Collections.Generic;

        namespace WindowPoints
        {
            {{(extra.Length == 0 ? string.Empty : "using static global::System.MemoryExtensions;")}}

            [ApiController, Route("window")]
            public sealed class WindowController : ControllerBase
            {
                private readonly int[] _cells = new int[4];
                private readonly string _text = "abcd";
                private readonly List<int> _list = new();
                private int _one;
                private int[] _slot = new int[4];

                [HttpPost]
                public void Post(int start) { {{body}} }

                private static void Sink(Span<int> w) { }
                private static void Sink(ReadOnlySpan<int> w) { }
                private static void Sink(Memory<int> w) { }
                private static void Sink(ReadOnlyMemory<int> w) { }
                private static void Sink(ReadOnlySpan<char> w) { }
                private static void Sink(ReadOnlyMemory<char> w) { }
                private static void Sink(Span<int[]> w) { }
                private static void Sink(Holder<int> w) { }
            }

            public static class WindowLike { public static Span<T> AsSpan<T>(T[] array) => default; }
            public sealed class Holder<T> { public Holder(T[] items) { } }
        }

        {{extra}}
        """ + Startup();

    private static IrBody WindowBody(WholeProgramRun run) =>
        Assert.Single(run.Result.Bodies.Values, body => body.MethodSymbol.StartsWith("WindowPoints.WindowController.Post(", StringComparison.Ordinal));

    private static void AssertWindowPoints(HeapRun run, IrBody body, WindowOrigin origin, string? sourceAssembly = null)
    {
        var root = Assert.Single(run.Instances(body.BodyId));
        var sink = Assert.Single(root.Summary.Calls, call => call.Callee.StartsWith("WindowPoints.WindowController.Sink(", StringComparison.Ordinal));
        var argument = Assert.Single(sink.Arguments);
        var operations = body.Blocks.SelectMany(block => block.Operations).ToArray();
        var sinkOperation = Assert.IsType<IrCallOperation>(Assert.Single(operations, operation => operation.Id == sink.OperationId));
        var windows = operations.OfType<IrCallOperation>().Where(call => call.Id < sink.OperationId).ToArray();

        var expected = new HashSet<AbstractValue>();
        var array = origin is WindowOrigin.ArrayFromCall or WindowOrigin.ArrayFromTwoCalls or WindowOrigin.ArrayFromConstructor;
        if (array)
        {
            var load = Assert.Single(operations.OfType<IrLoadFieldOperation>(), load => load.Field.Name == "_cells");
            expected.Add(new PathValue(ThisValue.Instance, [FieldSlot.Key(load.Field)]));
        }

        if (origin is not (WindowOrigin.Allocation or WindowOrigin.ArrayFromConstructor))
            expected.Add(new CallResultValue(windows[^1].Id));
        if (origin is WindowOrigin.CallWithCall or WindowOrigin.ArrayFromTwoCalls)
            expected.Add(new CallResultValue(windows[^2].Id));
        if (origin is WindowOrigin.Allocation or WindowOrigin.CallWithAllocation)
        {
            var allocation = Assert.Single(operations.OfType<IrAllocateOperation>());
            if (origin == WindowOrigin.Allocation)
                Assert.Equal(allocation.ResultValue, sinkOperation.ArgumentAt(0));
            expected.Add(new AllocationValue(new CreationSite(body.BodyId, allocation.Id,
                                                              allocation.AllocatedTypeKey ?? allocation.AllocatedType,
                                                              allocation.SiteOrdinal)));
        }

        Assert.Equal(expected.OrderBy(value => value.ToString(), StringComparer.Ordinal),
                     argument.Values.OrderBy(value => value.ToString(), StringComparer.Ordinal));
        var regions = run.Heap.Resolve(root.Id, argument.Values);
        if (array)
        {
            var cells = Assert.Single(run.Heap.PointsTo(Assert.Single(root.Receivers), "Fixture:WindowPoints.WindowController._cells"));
            Assert.Equal([cells], regions);
        }
        else if (origin is WindowOrigin.Allocation or WindowOrigin.CallWithAllocation)
        {
            var region = run.Heap.Regions[Assert.Single(regions)];
            var site = Assert.Single(expected.OfType<AllocationValue>()).Site;
            Assert.Equal(site.BodyId, region.SiteBodyId);
            Assert.Equal(site.OperationId, region.SiteOperationId);
        }
        else if (sourceAssembly is not null)
        {
            var cells = Assert.Single(run.Heap.PointsTo(Assert.Single(root.Receivers), sourceAssembly + ":WindowPoints.WindowController._cells"));
            Assert.DoesNotContain(cells, regions);
        }
        else
        {
            Assert.Empty(regions);
        }
    }

    /// <summary>The names of the probes.</summary>
    public static TheoryData<string> Names() => new(Probes.Keys);

    /// <summary>The probe's findings agree with its truth or the answer its difference pins.</summary>
    /// <param name="name">The probe's name.</param>
    [Theory]
    [MemberData(nameof(Names))]
    public async Task Probe_answers_as_run_time_calls_for_or_as_its_named_difference(string name)
    {
        var (probe, truth) = Probes[name];

        var findings = await probe.FindingsAsync();

        HostedServiceProbe.AssertAnswer(findings, truth, Differences.GetValueOrDefault(name));

        // The missing pair does not show whether Slice mistakenly unwound the span to the array address.
        if (name == "ref-slot-cell")
            AssertRefConstructorCell(probe);
    }

    private static void AssertRefConstructorCell(HostedServiceProbe probe)
    {
        var run = ReachScope(WindowHeapProbeRecord.CreateSolution(probe), "scope:Fixture");
        var fill = Assert.Single(run.Result.Bodies.Values, body => body.MethodSymbol.StartsWith("Registry.Fill(", StringComparison.Ordinal));
        var summary = MethodSummaryBuilder.Build(fill, run.Input.Program, AnalysisLimits.Default);
        var write = Assert.Single(summary.Elements, element => element.Kind == ElementOperationKind.Store);
        var window = Assert.IsType<AllocationValue>(Assert.Single(write.Arrays));
        var allocation = Assert.Single(fill.Blocks.SelectMany(block => block.Operations).OfType<IrAllocateOperation>());
        Assert.Equal(allocation.Id, window.Site.OperationId);
    }

    [Fact]
    public async Task Answers_differ_from_slice_2_only_as_named()
    {
        foreach (var (name, probe) in Probes)
            await WindowFieldProbeTests.AssertSlice2DeltaAsync(nameof(WindowHeapProbeTests), name, probe.Probe, probe.Truth, [], []);
    }

    /// <summary>The probe's site-qualified findings differ from the base only by their recorded additions and removals.</summary>
    /// <param name="name">The probe's name.</param>
    [Theory]
    [MemberData(nameof(Names))]
    public Task Probe_differs_from_its_base_only_as_named(string name)
    {
        var (probe, truth) = Probes[name];
        return WindowHeapProbeRecord.AssertDeltaAsync(nameof(WindowHeapProbeTests), name, probe, truth,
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
        WindowStorageBase.AssertAnswersAsPinned(nameof(WindowHeapProbeTests), name, probe, await WindowHeapProbeRecord.AnalyzeAsync(probe));
    }

    /// <summary>The names of the probes whose marked accesses are pinned.</summary>
    public static TheoryData<string> SiteNames() => new(Sites.Keys);

    /// <summary>The marked site has exactly the accesses the record names.</summary>
    /// <param name="name">The probe's name.</param>
    [Theory]
    [MemberData(nameof(SiteNames))]
    public async Task Marked_site_collected_what_the_record_names(string name)
    {
        var (marker, accesses) = Sites[name];

        var answer = await Probes[name].Probe.AnalyzeAsync(new ProbeInputs());

        Assert.Equal(accesses, answer.Accesses.Where(access => access.EndsWith(" " + marker, StringComparison.Ordinal)));
    }

    /// <summary>Checks the difference inventory, its counts by cause, and its agreement with the base and allowed additions.</summary>
    [Fact]
    public void Every_difference_names_a_probe_and_differs_from_its_truth()
    {
        HostedServiceProbe.AssertDifferences(Probes.ToDictionary(probe => probe.Key, probe => probe.Value.Truth, StringComparer.Ordinal),
                                            Differences);
        Assert.Equal(60, Differences.Count);
        Assert.Equal(4, Differences.Count(difference => difference.Value.Reason == FRESH_CONSTRUCTOR_MERGE));
        Assert.Equal(6, Differences.Count(difference => difference.Value.Reason == MERGED_WINDOW_PARAMETER));
        Assert.Equal(6, Differences.Count(difference => difference.Value.Reason == OPAQUE_SHIFTED_WINDOW));
        Assert.Equal(2, Differences.Count(difference => difference.Value.Reason == REF_CONSTRUCTOR_STORAGE));
        Assert.Equal(12, Differences.Count(difference => difference.Value.Reason == SHIFTED_WINDOW));
        Assert.Equal(1, Differences.Count(difference => difference.Value.Reason == SHIFTED_WINDOW_IN_A_FIELD));
        Assert.Equal(16, Differences.Count(difference => difference.Value.Reason == UNMODELLED_WINDOW));
        Assert.Equal(11, Differences.Count(difference => difference.Value.Reason == UNRESOLVED_SHIFTED_CONSTRUCTOR));
        Assert.Equal(2, Differences.Count(difference => difference.Value.Reason == WINDOW_IN_A_FIELD));

        foreach (var (name, difference) in Differences)
        {
            var truth = Probes[name].Truth;
            var before = WindowHeapProbeRecord.BaseFindings(nameof(WindowHeapProbeTests), name)
                                              .Select(WindowHeapProbeRecord.RenderedFinding);
            var allowed = (Added.GetValueOrDefault(name) ?? [])
                .Where(entry => entry.Disposition is WindowHeapProbeRecord.MERGED_OFFSETS or WindowHeapProbeRecord.UNMODELLED_CALL or
                                                    WindowHeapProbeRecord.FIELD_NAME)
                .Select(entry => WindowHeapProbeRecord.RenderedFinding(entry.Finding));

            Assert.Empty(difference.Answer.Except(truth, StringComparer.Ordinal)
                                          .Except(before, StringComparer.Ordinal)
                                          .Except(allowed, StringComparer.Ordinal));
            Assert.Empty(truth.Intersect(before, StringComparer.Ordinal).Except(difference.Answer, StringComparer.Ordinal));
        }
    }

    /// <summary>Every grid name identifies a route, producer and counterpart, or one of the seven boundary probes.</summary>
    [Fact]
    public void Every_axis_value_occurs()
    {
        string[] routes = ["returned-merged", "callee-merged", "opaque-read", "copy-into", "copy-from", "task-run",
                           "returned", "merged", "stored", "fill"];
        string[] producers = ["span", "span-at-1", "memory", "memory-at-1", "span-ctor", "memory-ctor", "memory-ctor-at-1",
                              "slice-at-1", "shifts", "conversion"];
        string[] counterparts = ["cell", "other", "outside", "before", "read"];
        string[] boundaries = ["returned-read-only-span-cell", "task-run-read-only-memory-cell", "ref-span-cell", "ref-slot-cell",
                               "cast-as-span-cell", "cast-memory-ctor-cell", "string-window-read"];
        var seenRoutes = new HashSet<string>(StringComparer.Ordinal);
        var seenProducers = new HashSet<string>(StringComparer.Ordinal);
        var seenCounterparts = new HashSet<string>(StringComparer.Ordinal);

        Assert.Equal(94, Probes.Count);
        Assert.Equal(28, Sites.Count);
        Assert.All(boundaries, name => Assert.Contains(name, Probes.Keys));
        foreach (var name in Probes.Keys.Except(boundaries, StringComparer.Ordinal))
        {
            // The merged return route is tried before the shorter return route.
            var route = routes.FirstOrDefault(route => name.StartsWith(route + "-", StringComparison.Ordinal));
            Assert.NotNull(route);
            var split = name.LastIndexOf('-');
            var producer = name[(route.Length + 1)..split];
            var counterpart = name[(split + 1)..];
            Assert.Contains(producer, producers);
            Assert.Contains(counterpart, counterparts);
            seenRoutes.Add(route);
            seenProducers.Add(producer);
            seenCounterparts.Add(counterpart);
        }

        Assert.Empty(routes.Except(seenRoutes, StringComparer.Ordinal));
        Assert.Empty(producers.Except(seenProducers, StringComparer.Ordinal));
        Assert.Empty(counterparts.Except(seenCounterparts, StringComparer.Ordinal));
    }
}
