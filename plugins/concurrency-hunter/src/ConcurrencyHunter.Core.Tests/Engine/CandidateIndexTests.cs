using System.Globalization;
using System.Text.Json;
using ConcurrencyHunter.Accesses;
using ConcurrencyHunter.Analysis;
using ConcurrencyHunter.Core.Tests.Fixtures;
using ConcurrencyHunter.Execution;
using ConcurrencyHunter.Heap;
using ConcurrencyHunter.Ir;
using ConcurrencyHunter.Providers;
using ConcurrencyHunter.Reporting;
using ConcurrencyHunter.Roots;
using Microsoft.CodeAnalysis;
using Xunit;
using static ConcurrencyHunter.Core.Tests.Engine.EngineFixture;

namespace ConcurrencyHunter.Core.Tests.Engine;

public sealed class CandidateIndexTests
{
    private const string SCOPE = "scope:Fixture";
    private const string EXECUTION = "root:a";
    private const string GROUP = "static|Fixture:Cache";

    [Fact]
    public void Accesses_on_two_regions_are_never_compared()
    {
        var accesses = new[] { Write("a", "Value"), Read("a", "Value"), Write("b", "Value") };

        var pairs = Enumerate(Heap(Static("a"), Static("b")), accesses);

        Assert.Equal([(0, 0), (0, 1), (1, 1), (2, 2)], Keys(pairs, accesses));
        Assert.All(pairs, pair => Assert.Equal(pair.First.Resource.RegionId, pair.Second.Resource.RegionId));
    }

    [Fact]
    public void Accesses_on_two_resources_of_one_region_are_never_compared()
    {
        var accesses = new[] { Write("a", "X"), Write("a", "Y") };

        Assert.Equal([(0, 0), (1, 1)], Keys(Enumerate(Heap(Static("a")), accesses), accesses));
    }

    /// <summary>A resource works its identities and their key out of its values on every read (issue 474): a copy that changes what they
    /// read gives its own, one that changes nothing they read gives the same, and two resources built from the same values are
    /// equal.</summary>
    [Fact]
    public void A_resource_works_out_its_identities_from_its_values_and_a_copy_gives_its_own()
    {
        var resource = Write("a", "X").Resource;
        var identity = resource.Identity;
        var numbers = new TextNumbers();
        var key = resource.KeyIn(numbers);

        Assert.Equal(identity, resource.Identity);
        Assert.Equal(identity, resource.StructuralIdentity);
        var cell = resource with { Selector = ElementSelector.Exact(3) };
        Assert.Equal($"{resource.StructuralIdentity}|[3]", cell.Identity);
        Assert.NotEqual(key, cell.KeyIn(numbers));
        Assert.Equal(key, cell.KeyIn(numbers).Structural);
        Assert.Equal(identity.Replace(SCOPE, "scope:Other", StringComparison.Ordinal), (resource with { Scope = "scope:Other" }).Identity);
        Assert.NotEqual(key, (resource with { Scope = "scope:Other" }).KeyIn(numbers));
        Assert.Equal(identity + "/Fixture:Inner.Y:Field",
                     (resource with { StructPath = [new MemberKey("Fixture:Inner", "Y", IrFieldKind.Field)] }).Identity);
        Assert.Equal(identity, (resource with { AccessPath = ["Z"] }).Identity);
        Assert.Equal(key, (resource with { AccessPath = ["Z"] }).KeyIn(numbers));
        // Built from the very values, the lists included, which the record compares by reference.
        var untouched = new AccessResource(resource.Assembly, resource.Scope, resource.Region, resource.AccessPath, resource.Member, resource.RegionId);
        Assert.Equal(untouched, resource);
        Assert.Equal(untouched.GetHashCode(), resource.GetHashCode());
        Assert.True(AccessResource.SameIdentity(untouched, resource));
    }

    [Fact]
    public void A_struct_whole_meets_each_field_below_it_and_is_named_by_the_longer_path()
    {
        var accesses = new[] { Struct("a", "s"), Struct("a", "s", "X"), Struct("a", "s", "Z"), Write("a", "t"), Struct("b", "s", "X") };
        var heap = Heap(Static("a"), Static("b"));

        var pairs = Enumerate(heap, accesses);
        var prefix = pairs.Where(pair => pair.First.Resource.Identity != pair.Second.Resource.Identity).ToArray();

        Assert.Equal([(0, 1), (0, 2)], Keys(prefix, accesses));
        Assert.All(prefix, pair => Assert.Equal(2, pair.Reported.AccessPath.Count));
        Assert.All(prefix, pair => Assert.Same(accesses[0], pair.First));
        Assert.Equal(Keys(pairs, accesses), ReferenceKeys(heap, accesses));
    }

    [Fact]
    public void A_struct_whole_meets_each_field_below_it_across_an_alias_group()
    {
        var accesses = new[] { Struct("open", "s", "X"), Struct("closed", "s"), Struct("closed", "s", "X"), Struct("closed", "s", "Z") };
        var heap = Heap(Static("open", GROUP, isOpen: true), Static("closed", GROUP));

        var pairs = Enumerate(heap, accesses).Where(pair => pair.Enumeration == PairEnumeration.OpenRegion).ToArray();

        Assert.Equal([(0, 1), (0, 2)], Keys(pairs, accesses));
        Assert.All(pairs, pair => Assert.Same(accesses[0], pair.First));
        Assert.All(pairs, pair => Assert.Equal(["s", "X"], pair.Reported.AccessPath));
        Assert.Equal(Keys(Enumerate(heap, accesses), accesses), ReferenceKeys(heap, accesses));
    }

    [Fact]
    public void Two_members_with_one_display_path_are_two_buckets()
    {
        var accesses = new[] { Write("a", "Value", declaring: "Fixture.Base"), Write("a", "Value", declaring: "Fixture.Derived") };

        var index = CandidateIndex.Build(accesses, Heap(Static("a")));

        Assert.Equal(accesses[0].Resource.AccessPath, accesses[1].Resource.AccessPath);
        Assert.Equal(2, index.Buckets);
        Assert.Equal(1, index.LargestBucket);
        Assert.Equal([(0, 0), (1, 1)], Keys(index.Pairs().ToArray(), accesses));
    }

    [Fact]
    public void Wildcard_bucket_meets_every_bucket_of_its_region_and_itself()
    {
        var accesses = new[] { Write("a", "X"), Write("a", "Y"), Wildcard("a"), Wildcard("a", "Other"), Write("b", "X"), Wildcard("b") };

        var index = CandidateIndex.Build(accesses, Heap(Static("a"), Static("b")));
        var wildcard = index.Pairs().Where(pair => pair.Enumeration == PairEnumeration.Wildcard).ToArray();

        Assert.Equal(5, index.Buckets);
        Assert.Equal([(0, 2), (0, 3), (1, 2), (1, 3), (2, 2), (2, 3), (3, 3), (4, 5), (5, 5)], Keys(wildcard, accesses));
        Assert.All(wildcard, pair => Assert.True(pair.First.Resource.IsWildcard));
        Assert.All(wildcard, pair => Assert.Equal(pair.First.Resource, pair.Reported));
    }

    [Fact]
    public void Open_region_bucket_meets_each_closed_region_bucket_of_its_group()
    {
        var open = Write("open", "X") with { Uncertainties = ["merged"] };
        var accesses = new[] { open, Write("first", "X"), Write("second", "X"), Write("second", "Y"), Write("other", "X") };
        var heap = Heap(Static("open", GROUP, isOpen: true), Static("first", GROUP), Static("second", GROUP), Static("other"));

        var pairs = Enumerate(heap, accesses).Where(pair => pair.Enumeration == PairEnumeration.OpenRegion).ToArray();

        Assert.Equal([(0, 1), (0, 2)], Keys(pairs, accesses));
        Assert.All(pairs, pair => Assert.Same(open, pair.First));
        Assert.All(pairs, pair => Assert.Equal(pair.Second.Resource, pair.Reported));
        Assert.All(pairs, pair => Assert.Equal(["merged"], pair.Uncertainties));
    }

    [Fact]
    public void Open_region_wildcard_meets_closed_region_buckets_once()
    {
        var accesses = new[] { Wildcard("open"), Write("open", "X"), Write("first", "X"), Wildcard("first"), Write("second", "X"), Write("second", "Y") };
        var heap = Heap(Static("open", GROUP, isOpen: true), Static("first", GROUP), Static("second", GROUP));

        var pairs = Enumerate(heap, accesses);
        var openWildcard = pairs.Where(pair => pair.Enumeration == PairEnumeration.OpenRegion && ReferenceEquals(pair.First, accesses[0])).ToArray();

        Assert.Equal([(0, 2), (0, 3), (0, 4), (0, 5)], Keys(openWildcard, accesses));
        Assert.Equal(Keys(pairs, accesses), ReferenceKeys(heap, accesses));
    }

    [Fact]
    public void No_unordered_pair_is_produced_twice()
    {
        var accesses = new[] { Wildcard("open"), Write("open", "X"), Read("open", "X"), Write("closed", "X"), Wildcard("closed") };
        var heap = Heap(Static("open", GROUP, isOpen: true), Static("closed", GROUP));

        var keys = Keys(Enumerate(heap, accesses), accesses);

        Assert.Equal(keys.Distinct().Count(), keys.Count);
        Assert.Equal(accesses.Length * (accesses.Length + 1) / 2, keys.Count);
    }

    [Fact]
    public void Comparisons_equal_the_sum_of_the_three_enumerations()
    {
        var accesses = new[] { Wildcard("open"), Write("open", "X"), Write("closed", "X"), Read("closed", "X"), Write("closed", "Y"), Write("other", "X") };
        var heap = Heap(Static("open", GROUP, isOpen: true), Static("closed", GROUP), Static("other"));

        var analysis = InterproceduralPairing.Pair(accesses, Executions(), heap);
        var byEnumeration = Enumerate(heap, accesses).GroupBy(pair => pair.Enumeration).ToDictionary(group => group.Key, group => group.Count());

        Assert.Equal(3, byEnumeration.Count);
        Assert.Equal(byEnumeration.Values.Sum(), analysis.Comparisons);
        Assert.Equal(analysis.Comparisons, analysis.Skips.Values.Sum() + analysis.Suppressed + analysis.Candidates);
        Assert.Equal(analysis.Pairs.Count, analysis.Candidates);
    }

    [Fact]
    public async Task Cartesian_bound_is_n_times_n_plus_one_over_two_per_scope_and_summed()
    {
        Assert.Equal(6, InterproceduralPairing.Pair([Write("a", "X"), Write("b", "X"), Write("c", "X")], Executions(), Heap(Static("a"), Static("b"), Static("c"))).CartesianBound);
        Assert.Equal(0, InterproceduralPairing.Pair([], Executions(), Heap()).CartesianBound);
        Assert.Equal(1, InterproceduralPairing.Pair([Write("a", "X"), Write("a", "Y") with { IsConstructionLocal = true }], Executions(), Heap(Static("a"))).CartesianBound);

        var (result, scopes) = await AnalyzeTwoScopes();

        Assert.Equal(2, scopes.Count);
        foreach (var (accesses, analysis) in scopes)
            Assert.Equal(accesses * (accesses + 1) / 2, analysis.CartesianBound);
        var counts = result.Accesses.Where(access => !access.IsConstructionLocal).GroupBy(access => access.Resource.Scope).Select(group => group.Count()).ToArray();
        Assert.Equal(counts.Order(), scopes.Select(scope => scope.Accesses).Order());
        Assert.Equal(counts.Sum(count => count * (count + 1) / 2), result.Pairs.CartesianBound);
    }

    /// <summary>A scope's Cartesian bound past an int is the one pairing gives, whole: 65,536 reads, each on a region of its own, are compared
    /// each with itself only, and n(n+1)/2 over them is 2,147,516,416 (issue 499).</summary>
    [Fact]
    public void Cartesian_bound_past_an_int_is_given_whole()
    {
        var accesses = Enumerable.Range(0, 65_536).Select(at => Read($"r{at}", "X")).ToArray();

        var analysis = InterproceduralPairing.Pair(accesses, Executions(), Heap(accesses.Select(access => Static(access.Resource.RegionId!)).ToArray()));

        Assert.Equal(2_147_516_416L, analysis.CartesianBound);
        Assert.Equal(65_536, analysis.Comparisons);
    }

    [Fact]
    public void Comparisons_are_below_the_cartesian_bound_with_two_regions()
    {
        var accesses = new[] { Write("a", "X"), Write("a", "X", symbol: "S.Other"), Write("b", "X"), Write("b", "X", symbol: "S.Other") };

        var analysis = InterproceduralPairing.Pair(accesses, Executions(), Heap(Static("a"), Static("b")));

        Assert.Equal(10, analysis.CartesianBound);
        Assert.Equal(6, analysis.Comparisons);
        Assert.True(analysis.Comparisons < analysis.CartesianBound);
    }

    [Fact]
    public async Task Largest_bucket_is_the_maximum_over_scopes_and_buckets_are_counted()
    {
        var (result, scopes) = await AnalyzeTwoScopes();
        var analyses = scopes.Select(scope => scope.Analysis).ToArray();

        Assert.NotEqual(analyses[0].LargestBucket, analyses[1].LargestBucket);
        Assert.Equal(analyses.Max(analysis => analysis.LargestBucket), result.Pairs.LargestBucket);
        Assert.Equal(analyses.Sum(analysis => analysis.Buckets), result.Pairs.Buckets);
        Assert.Equal(analyses.Sum(analysis => analysis.Comparisons), result.Pairs.Comparisons);
        Assert.Equal(analyses.Sum(analysis => analysis.Candidates), result.Pairs.Candidates);
        Assert.Equal(analyses.Sum(analysis => analysis.Suppressed), result.Pairs.Suppressed);
        Assert.True(result.Pairs.Candidates <= result.Pairs.Comparisons);
        Assert.True(result.Pairs.Buckets > 0);
    }

    /// <summary>Counts of pairs past an int, as pairing gives them with no witness behind them, are summed over the scopes in 64 bits and
    /// written whole: the report's pairs and diagnostics lines, the run metadata's pair counts, and a finding's and a group's occurrence
    /// counts in findings.json (issue 499). The Cartesian bound is that of the first process scope of OrchardCore, 4,392,046 accesses.</summary>
    [Fact]
    public async Task Counts_of_pairs_past_an_int_are_summed_over_scopes_and_written_whole()
    {
        const long PAST_AN_INT = int.MaxValue + 2L;
        const long ORCHARD_BOUND = 4_392_046L * 4_392_047 / 2;
        var (result, scopes) = await AnalyzeTwoScopes(analysis => analysis with
        {
            Comparisons = analysis.Comparisons + PAST_AN_INT,
            Suppressed = analysis.Suppressed + PAST_AN_INT,
            Skips = new Dictionary<string, long>(analysis.Skips)
            {
                [InterproceduralPairing.SKIP_ORDERED] = analysis.Skips.GetValueOrDefault(InterproceduralPairing.SKIP_ORDERED) + PAST_AN_INT
            },
            CartesianBound = ORCHARD_BOUND,
            Candidates = analysis.Candidates + PAST_AN_INT,
            Assumed = new Dictionary<string, long> { [OrderingAssumptions.OBSERVERS] = PAST_AN_INT }
        });
        var analyses = scopes.Select(scope => scope.Analysis).ToArray();
        var pairs = result.Pairs;

        Assert.Equal(2, analyses.Length);
        Assert.Equal(analyses.Sum(analysis => analysis.Comparisons), pairs.Comparisons);
        Assert.True(pairs.Comparisons > 2L * int.MaxValue);
        Assert.Equal(2 * ORCHARD_BOUND, pairs.CartesianBound);
        Assert.Equal(analyses.Sum(analysis => analysis.Suppressed), pairs.Suppressed);
        Assert.Equal(analyses.Sum(analysis => analysis.Candidates), pairs.Candidates);
        Assert.Equal(analyses.Sum(analysis => analysis.Skips[InterproceduralPairing.SKIP_ORDERED]), pairs.Skips[InterproceduralPairing.SKIP_ORDERED]);
        Assert.Equal(2 * PAST_AN_INT, pairs.Assumed[OrderingAssumptions.OBSERVERS]);
        Assert.NotEmpty(result.Findings);

        var counted = result with
        {
            Findings = result.Findings.Select(finding => finding with { OccurrenceCount = PAST_AN_INT }).ToArray(),
            Groups = result.Groups.Select(group => group with { OccurrenceCount = PAST_AN_INT * group.FindingIds.Count }).ToArray()
        };
        var rendered = ReportRenderer.Render(ReportingTestData.CreateReport(counted));

        Assert.Contains($"- Pairs: comparisons {pairs.Comparisons} of a Cartesian bound {pairs.CartesianBound}; ", rendered.ReportMarkdown,
                        StringComparison.Ordinal);
        Assert.Contains($"candidates {pairs.Candidates}, suppressed {pairs.Suppressed}\n", rendered.ReportMarkdown, StringComparison.Ordinal);
        Assert.Contains($"- pairs ordered by happens-before: {pairs.Skips[InterproceduralPairing.SKIP_ORDERED]}\n", rendered.ReportMarkdown,
                        StringComparison.Ordinal);
        Assert.Contains($"- Candidate pairs: {pairs.Candidates}\n", rendered.ReportMarkdown, StringComparison.Ordinal);
        Assert.Contains($"{InterproceduralPairing.SKIP_ORDERED} {pairs.Skips[InterproceduralPairing.SKIP_ORDERED]}", rendered.ReportMarkdown,
                        StringComparison.Ordinal);
        using var metadata = JsonDocument.Parse(rendered.RunMetadataJson);
        var written = metadata.RootElement.GetProperty("pairs");
        Assert.Equal(pairs.Comparisons, written.GetProperty("comparisons").GetInt64());
        Assert.Equal(pairs.CartesianBound, written.GetProperty("cartesianBound").GetInt64());
        Assert.Equal(pairs.Candidates, written.GetProperty("candidates").GetInt64());
        Assert.Equal(pairs.Suppressed, written.GetProperty("suppressed").GetInt64());
        Assert.Equal(pairs.Skips[InterproceduralPairing.SKIP_ORDERED],
                     written.GetProperty("skips").GetProperty(InterproceduralPairing.SKIP_ORDERED).GetInt64());
        Assert.Equal(pairs.Skips[InterproceduralPairing.SKIP_ORDERED], metadata.RootElement.GetProperty("orderedPairs").GetInt64());
        using var findings = JsonDocument.Parse(rendered.FindingsJson);
        Assert.All(findings.RootElement.GetProperty("findings").EnumerateArray(),
                   finding => Assert.Equal(PAST_AN_INT, finding.GetProperty("occurrenceCount").GetInt64()));
        Assert.All(findings.RootElement.GetProperty("groups").EnumerateArray(),
                   group => Assert.True(group.GetProperty("occurrenceCount").GetInt64() >= PAST_AN_INT));
    }

    [Fact]
    public void Pair_set_equals_the_reference_loop()
    {
        var run = Analyze("""
            public sealed class Order { }
            public sealed class Invoice { }
            public sealed class Leaf { public object? Value; }
            public sealed class Chain { public Leaf Child { get; } = new(); public object? Value; }
            public static class Cache<T> { public static object? Last; }
            public static class Access
            {
                public static void Store<T>(object value) => Cache<T>.Last = value;
                public static object? Load<T>() => Cache<T>.Last;
            }
            public class CacheController(Chain chain) : ControllerBase
            {
                public void Post() { Access.Store<Order>(new object()); Access.Store<Invoice>(new object()); GC.KeepAlive(Access.Load<Order>()); }
                public void Deep() => chain.Child.Value = new object();
                public void Shallow() => chain.Value = new object();
            }
            """ + Startup("services.AddSingleton<Chain>();"), new AnalysisLimits(MaxAccessPathDepth: 1, MaxContextsPerMethod: 1));
        var heap = run.Execution.Heap.Heap;

        var reference = ReferencePair(run.Collection.Accesses, run.Execution.Analysis, heap);

        Assert.Contains(run.Pairs.Pairs, pair => pair.Resource.IsWildcard);
        Assert.Contains(run.Pairs.Pairs, pair => heap.Regions[pair.First.Resource.RegionId!].IsOpen);
        Assert.Equal(PairKeys(reference), PairKeys(run.Pairs));
        Assert.Equal(reference.Comparisons, run.Pairs.Comparisons);
        Assert.Equal(reference.Skips, run.Pairs.Skips);
        Assert.Equal(reference.Assumed, run.Pairs.Assumed);
        Assert.Equal(reference.Suppressed, run.Pairs.Suppressed);
    }

    /// <summary>The input of issue 494 in the index: one array that <c>registry</c> and <c>store</c> both hold, a read of its cell 0
    /// through each, and a wildcard on <c>registry</c>. The cell lies under both regions (ADR 0044), so the wildcard meets the read
    /// through <c>store</c> once, as the wildcard's pair, whichever access the fold met first.</summary>
    [Fact]
    public void A_wildcard_meets_a_cell_its_region_shares_whichever_access_the_fold_met_first()
    {
        var local = Cell("registry", "_cells", "alloc:cells");
        var wildcard = Wildcard("registry");
        var other = Cell("store", "Cells", "alloc:cells");
        var heap = Heap(Static("registry"), Static("store"));

        foreach (var order in new[] { new[] { local, wildcard, other }, [other, wildcard, local] })
        {
            var pairs = Enumerate(heap, order);
            var pair = Assert.Single(pairs, pair => Joins(pair, wildcard, other));
            Assert.Equal(PairEnumeration.Wildcard, pair.Enumeration);
            Assert.Same(wildcard, pair.First);
            Assert.Same(wildcard.Resource, pair.Reported);
            Assert.Equal(Keys(pairs, order), ReferenceKeys(heap, order));
        }
    }

    /// <summary>Where the wildcard's region is open and the cell lies under it and under a closed region of its group, the wildcard's
    /// pair with each access of the cell is given once, as the wildcard's, and not again across the alias group, in either order of
    /// the two reads.</summary>
    [Fact]
    public void An_open_region_s_wildcard_and_a_cell_under_its_region_are_one_pair_of_the_wildcard()
    {
        var local = Cell("open", "_cells", "alloc:cells");
        var other = Cell("closed", "_cells", "alloc:cells");
        var wildcard = Wildcard("open");
        var heap = Heap(Static("open", GROUP, isOpen: true), Static("closed", GROUP));

        foreach (var order in new[] { new[] { local, other, wildcard }, [other, local, wildcard] })
        {
            var pairs = Enumerate(heap, order);
            var keys = Keys(pairs, order);
            Assert.Equal(keys.Distinct().Count(), keys.Count);
            foreach (var read in new[] { local, other })
            {
                var pair = Assert.Single(pairs, pair => Joins(pair, wildcard, read));
                Assert.Equal(PairEnumeration.Wildcard, pair.Enumeration);
                Assert.Same(wildcard.Resource, pair.Reported);
            }

            Assert.Equal(keys, ReferenceKeys(heap, order));
        }
    }

    /// <summary>A bucket of an open region meets a bucket of a closed region of its group by every access that came through those
    /// regions, not by its first one: cell 0 of one array reached through an unrelated region and through the open region's field
    /// meets cell 0 of another array reached through the closed region's field of that name in either order of its two accesses,
    /// and so does a cell reached through two fields of the open region.</summary>
    [Fact]
    public void Buckets_of_an_open_and_a_closed_region_meet_by_every_access_that_came_through_them()
    {
        var throughOpen = Cell("open", "_cells", "alloc:first", AccessOperation.Write);
        var throughOther = Cell("other", "_cells", "alloc:first", AccessOperation.Write);
        var closed = Cell("closed", "_cells", "alloc:second", AccessOperation.Write);
        var heap = Heap(Static("open", GROUP, isOpen: true), Static("closed", GROUP), Static("other"));
        Access[] accesses = [throughOpen, throughOther, closed];

        foreach (var order in new[] { accesses, [throughOther, throughOpen, closed] })
        {
            var pairs = Enumerate(heap, order);
            var open = pairs.Where(pair => pair.Enumeration == PairEnumeration.OpenRegion).ToArray();
            Assert.Equal([(0, 2), (1, 2)], Keys(open, accesses));
            Assert.All(open, pair => Assert.Same(closed, pair.Second));
            Assert.Equal(Keys(pairs, order), ReferenceKeys(heap, order));
        }

        var throughAnotherField = Cell("open", "_spare", "alloc:first", AccessOperation.Write);
        foreach (var order in new[] { new[] { throughOpen, throughAnotherField, closed }, [throughAnotherField, throughOpen, closed] })
        {
            var pairs = Enumerate(heap, order);
            Assert.Equal(2, pairs.Count(pair => pair.Enumeration == PairEnumeration.OpenRegion));
            Assert.Equal(Keys(pairs, order), ReferenceKeys(heap, order));
        }
    }

    /// <summary>A scope with one array under three regions, an open region and a closed one of its group among them, a second array,
    /// both regions' wildcards and a field of each gives the same pairs, each once, with the same sides, names, uncertainties and
    /// enumerations, in every rotation of its accesses and its reverse. The cells are proven apart, so no pair crosses two cell buckets,
    /// whose sides the second point of issue 494 leaves to the order.</summary>
    [Fact]
    public void Pairs_are_given_once_and_alike_in_every_order_of_the_accesses()
    {
        var heap = Heap(Static("open", GROUP, isOpen: true), Static("closed", GROUP), Static("other"));
        Access[] accesses =
        [
            Cell("open", "_cells", "alloc:first"), Cell("closed", "_cells", "alloc:first", AccessOperation.Write), Cell("other", "_held", "alloc:first"),
            Cell("closed", "_cells", "alloc:first", cell: 1), Cell("closed", "_cells", "alloc:second", AccessOperation.Write),
            Wildcard("open"), Wildcard("closed"), Write("open", "Value"), Write("closed", "Value")
        ];
        var rotations = Enumerable.Range(0, accesses.Length).Select(shift => accesses.Skip(shift).Concat(accesses.Take(shift)).ToArray()).ToArray();

        var expected = Described(Enumerate(heap, accesses), accesses);
        foreach (var order in rotations.Concat(rotations.Select(rotation => rotation.Reverse().ToArray())))
        {
            var pairs = Enumerate(heap, order);
            var keys = Keys(pairs, accesses);
            Assert.Equal(keys.Distinct().Count(), keys.Count);
            Assert.Equal(expected, Described(pairs, accesses));
            Assert.Equal(expected, ReferenceDescribed(heap, order, accesses));
        }
    }

    /// <summary>Two arrays whose cell 0 each lies under both an open region and a closed region of its group, through a field of one
    /// name: the pair of the two buckets meets with either on the open side through the same two regions, and is given once with the
    /// bucket whose identity comes first on the open side, its uncertainties and the other side's name, in every order of the four
    /// accesses, as the reference gives it.</summary>
    [Fact]
    public void Two_buckets_under_both_sides_of_an_alias_group_are_oriented_by_their_identities()
    {
        var heap = Heap(Static("open", GROUP, isOpen: true), Static("closed", GROUP));
        Access[] accesses =
        [
            Cell("open", "Cells", "alloc:a") with { Uncertainties = ["a"] }, Cell("closed", "Cells", "alloc:a") with { Uncertainties = ["a"] },
            Cell("open", "Cells", "alloc:b", AccessOperation.Write) with { Uncertainties = ["b"] },
            Cell("closed", "Cells", "alloc:b", AccessOperation.Write) with { Uncertainties = ["b"] }
        ];
        List<string> expected = ["0->2 OpenRegion @2 [a]", "0->3 OpenRegion @3 [a]", "1->2 OpenRegion @2 [a]", "1->3 OpenRegion @3 [a]"];

        foreach (var order in Orders(accesses))
        {
            var across = Described(Enumerate(heap, order), accesses).Where(text => text.Contains("->", StringComparison.Ordinal)).ToList();
            Assert.Equal(expected, across);
            Assert.Equal(Described(Enumerate(heap, order), accesses), ReferenceDescribed(heap, order, accesses));
        }
    }

    /// <summary>A collection the heap does not resolve is one bucket of its holder's member, whatever path reached it: through two
    /// paths of an open region, of which only one is the path of a closed region's cell, the bucket meets that cell, in either order of
    /// the two paths; and where a closed region's bucket is reached by two root fields, an open region's wildcard that leaves out one of
    /// them still meets it by the other.</summary>
    [Fact]
    public void A_bucket_reached_by_two_paths_through_a_region_meets_by_each_path()
    {
        var heap = Heap(Static("open", GROUP, isOpen: true), Static("closed", GROUP));
        var left = Unresolved("open", ["Left", "Cells", "[0]"], ElementSelector.Exact(0));
        var right = Unresolved("open", ["Right", "Cells", "[0]"], ElementSelector.Exact(0));
        var closed = Unresolved("closed", ["Right", "Cells", "[0]"], ElementSelector.Exact(0));
        closed = closed with { Resource = closed.Resource with { CollectionId = "alloc:x" } };
        Access[] accesses = [left, right, closed];

        foreach (var order in new[] { accesses, [right, left, closed] })
        {
            var across = Described(Enumerate(heap, order), accesses).Where(text => text.Contains("->", StringComparison.Ordinal)).ToList();
            Assert.Equal(["0->2 OpenRegion @2 []", "1->2 OpenRegion @2 []"], across);
            Assert.Equal(Described(Enumerate(heap, order), accesses), ReferenceDescribed(heap, order, accesses));
        }

        var (leftField, rightField) = (HolderField("Left"), HolderField("Right"));
        var closedLeft = OnStorage(Unresolved("closed", ["Left", "Cells", "[0]"], ElementSelector.Exact(0)), leftField, HolderField("Cells"));
        var closedRight = OnStorage(Unresolved("closed", ["Right", "Cells", "[0]"], ElementSelector.Exact(0)), rightField, HolderField("Cells"));
        var wildcard = Wildcard("open") with
        {
            Resource = Wildcard("open").Resource with { WildcardExclusions = new HashSet<string>(StringComparer.Ordinal) { FieldSlot.Key(leftField) } }
        };
        Access[] excluded = [closedLeft, closedRight, wildcard];

        foreach (var order in new[] { excluded, [closedRight, closedLeft, wildcard] })
        {
            var index = CandidateIndex.Build(order, heap);
            var across = Described(index.Pairs(), excluded).Where(text => text.Contains("->", StringComparison.Ordinal)).ToList();
            Assert.Equal(["2->1 OpenRegion @1 []"], across);
            var block = Assert.Single(index.Blocks(), block => block.Kind == PairBlockKind.OpenRegion);
            Assert.False(block.Rejected);
            Assert.Equal(Described(index.Pairs(), excluded), ReferenceDescribed(heap, order, excluded));
        }
    }

    /// <summary>Resources of one open bucket that meet a closed region's resource by continuation, shorter and longer than it, one of
    /// them twice with equal keys: the block is named by one side whichever the index met first, the side the pair of resources whose
    /// keys come first names (here the shorter one's, so the closed side), as the reference names it, though the reference sees the
    /// resource of equal keys twice and the index once.</summary>
    [Fact]
    public void A_block_whose_resources_would_name_either_side_is_named_by_the_first_of_them()
    {
        var heap = Heap(Static("open", GROUP, isOpen: true), Static("closed", GROUP));
        var shorter = Unresolved("open", ["Cells"], null);
        var again = Unresolved("open", ["Cells"], null);
        var longer = Unresolved("open", ["Holders", "Nested", "Cells"], null);
        var closed = Unresolved("closed", ["Cells", "Value"], null);
        closed = closed with { Resource = closed.Resource with { StructPath = [new MemberKey("Fixture.Inner", "Value", IrFieldKind.Field)] } };
        Access[] accesses = [shorter, again, longer, closed];
        Assert.NotSame(shorter.Resource, again.Resource);

        foreach (var order in Orders(accesses))
        {
            var across = Described(Enumerate(heap, order), accesses).Where(text => text.Contains("->", StringComparison.Ordinal)).ToList();
            Assert.Equal(["0->3 OpenRegion @3 []", "1->3 OpenRegion @3 []", "2->3 OpenRegion @3 []"], across);
            Assert.Equal(Described(Enumerate(heap, order), accesses), ReferenceDescribed(heap, order, accesses));
        }
    }

    /// <summary>Two accesses of one cell bucket whose struct field below the cell has one name in two assemblies, of which only one
    /// continues a closed region's cell: the bucket meets that cell by the one whichever the index met first.</summary>
    [Fact]
    public void Resources_of_one_bucket_with_fields_of_two_assemblies_below_the_cell_are_judged_apart()
    {
        var heap = Heap(Static("open", GROUP, isOpen: true), Static("closed", GROUP));
        var cells = HolderField("Cells");
        var (first, second) = (SlotField("Library1", "Value"), SlotField("Library2", "Value"));
        var below = new MemberKey("Example.Slot", "Value", IrFieldKind.Field);
        var one = BelowCell(Cell("open", "Cells", "alloc:a"), cells, [first], [below]);
        var other = BelowCell(Cell("open", "Cells", "alloc:a"), cells, [second], [below]);
        var closed = BelowCell(Cell("closed", "Cells", "alloc:b", AccessOperation.Write), cells, [second, SlotField("Library2", "N")],
                               [below, new MemberKey("Example.Inner", "N", IrFieldKind.Field)]);
        Access[] accesses = [one, other, closed];

        foreach (var order in new[] { accesses, [other, one, closed] })
        {
            var across = Described(Enumerate(heap, order), accesses).Where(text => text.Contains("->", StringComparison.Ordinal)).ToList();
            Assert.Equal(["0->2 OpenRegion @2 []", "1->2 OpenRegion @2 []"], across);
            Assert.Equal(Described(Enumerate(heap, order), accesses), ReferenceDescribed(heap, order, accesses));
        }
    }

    /// <summary>Two paths of an open region to one unresolved collection that differ only in where a field name holds the character the
    /// text of a resource's lodging joins its path with: the bucket meets the closed region's cell by the path that is the cell's,
    /// in either order of the two.</summary>
    [Fact]
    public void Paths_that_join_to_one_text_are_two_ways_under_a_region()
    {
        var heap = Heap(Static("open", GROUP, isOpen: true), Static("closed", GROUP));
        var joined = Unresolved("open", ["Root", "Left\u001fRight", "Cells", "[0]"], ElementSelector.Exact(0));
        var split = Unresolved("open", ["Root", "Left", "Right", "Cells", "[0]"], ElementSelector.Exact(0));
        var closed = Unresolved("closed", ["Root", "Left", "Right", "Cells", "[0]"], ElementSelector.Exact(0));
        Access[] accesses = [joined, split, closed];

        foreach (var order in new[] { accesses, [split, joined, closed] })
        {
            var across = Described(Enumerate(heap, order), accesses).Where(text => text.Contains("->", StringComparison.Ordinal)).ToList();
            Assert.Equal(["0->2 OpenRegion @2 []", "1->2 OpenRegion @2 []"], across);
        }
    }

    /// <summary>Two buckets whose identities read as one text, a cell of a collection whose name ends like a struct field's path and a
    /// struct field below the cell of a collection of the shorter name, each under both the open and the closed region: the pair is
    /// oriented alike in every order of the four accesses.</summary>
    [Fact]
    public void Buckets_whose_identities_read_alike_are_oriented_alike_in_every_order()
    {
        var heap = Heap(Static("open", GROUP, isOpen: true), Static("closed", GROUP));
        var below = new MemberKey("Example.Slot", "Value", IrFieldKind.Field);
        Access LongName(string region) => Cell(region, "Cells", $"alloc:a/{below.Identity}") with { Uncertainties = ["a"] };
        Access Below(string region)
        {
            var access = Cell(region, "Cells", "alloc:a", AccessOperation.Write) with { Uncertainties = ["b"] };
            return access with { Resource = access.Resource with { AccessPath = [.. access.Resource.AccessPath, "Value"], StructPath = [below] } };
        }

        Access[] accesses = [LongName("open"), LongName("closed"), Below("open"), Below("closed")];
        Assert.Equal(accesses[0].Resource.Identity, accesses[2].Resource.Identity);
        Assert.Equal(0, AccessResource.IDENTITY_ORDER.Compare(accesses[0].Resource, accesses[2].Resource));
        Assert.True(AccessResource.PARTS_ORDER.Compare(accesses[2].Resource, accesses[0].Resource) < 0);

        // The field below the cell of "alloc:a" comes first by the collection part, so it is the open side, and as the longer path it
        // names the pair.
        var expected = Described(Enumerate(heap, accesses), accesses);
        Assert.Equal(["2->0 OpenRegion @2 [b]", "2->1 OpenRegion @2 [b]", "3->0 OpenRegion @3 [b]", "3->1 OpenRegion @3 [b]"],
                     expected.Where(text => text.Contains("->", StringComparison.Ordinal)));
        foreach (var order in Orders(accesses))
        {
            Assert.Equal(expected, Described(Enumerate(heap, order), accesses));
            Assert.Equal(expected, ReferenceDescribed(heap, order, accesses));
        }
    }

    /// <summary>The reference puts a bucket under the regions of its own accesses only, even where another bucket's identity reads as the
    /// same text: an open region's wildcard meets the cell under its region and not the struct field below another collection's cell
    /// under an unrelated closed region.</summary>
    [Fact]
    public void The_reference_puts_a_bucket_under_its_own_regions_whatever_its_identity_reads_as()
    {
        var heap = Heap(Static("open", GROUP, isOpen: true), Static("closed", "elsewhere"));
        var below = new MemberKey("Example.Slot", "Value", IrFieldKind.Field);
        var cell = Cell("open", "Cells", $"alloc:a/{below.Identity}");
        var field = Cell("closed", "Cells", "alloc:a");
        field = field with { Resource = field.Resource with { AccessPath = [.. field.Resource.AccessPath, "Value"], StructPath = [below] } };
        var wildcard = Wildcard("open");
        Access[] accesses = [cell, field, wildcard];

        Assert.Equal(accesses[0].Resource.Identity, accesses[1].Resource.Identity);
        Assert.Equal([(0, 0), (0, 2), (1, 1), (2, 2)], Keys(Enumerate(heap, accesses), accesses));
        Assert.Equal(Keys(Enumerate(heap, accesses), accesses), ReferenceKeys(heap, accesses));
    }

    /// <summary>Two wildcards of an open region leave out one field key, one in a set that compares keys ordinally and one in a set that
    /// ignores case, and a closed region's cell is reached through a field whose key differs from it only in case: a resource keeps its
    /// exclusions as an ordinal set, so neither wildcard leaves the cell out, the two are judged alike, and both meet the cell in either
    /// order, as the reference gives it.</summary>
    [Fact]
    public void Wildcards_whose_exclusions_compare_otherwise_are_judged_by_ordinal_keys()
    {
        var heap = Heap(Static("open", GROUP, isOpen: true), Static("closed", GROUP));
        var excluded = FieldSlot.Key(HolderField("target"));
        Access Excluding(IEqualityComparer<string> comparer)
        {
            var wildcard = Wildcard("open");
            return wildcard with { Resource = wildcard.Resource with { WildcardExclusions = new HashSet<string>(comparer) { excluded } } };
        }
        var (ordinal, ignoringCase) = (Excluding(StringComparer.Ordinal), Excluding(StringComparer.OrdinalIgnoreCase));
        var cell = OnStorage(Unresolved("closed", ["Target", "Cells", "[0]"], ElementSelector.Exact(0)), HolderField("Target"), HolderField("Cells"));
        Access[] accesses = [ordinal, ignoringCase, cell];
        Assert.False(ignoringCase.Resource.WildcardExclusions.Contains(FieldSlot.Key(HolderField("Target"))));

        foreach (var order in new[] { accesses, [ignoringCase, ordinal, cell] })
        {
            var index = CandidateIndex.Build(order, heap);
            var across = Described(index.Pairs(), accesses).Where(text => text.Contains("->", StringComparison.Ordinal)).ToList();
            Assert.Equal(["0->2 OpenRegion @2 []", "1->2 OpenRegion @2 []"], across);
            Assert.False(Assert.Single(index.Blocks(), block => block.Kind == PairBlockKind.OpenRegion).Rejected);
            Assert.Equal(Described(index.Pairs(), accesses), ReferenceDescribed(heap, order, accesses));
        }
    }

    private static CandidatePair[] Enumerate(HeapSolution heap, IReadOnlyList<Access> accesses) => CandidateIndex.Build(accesses, heap).Pairs().ToArray();

    /// <summary>Every order of a few accesses.</summary>
    /// <param name="accesses">The accesses.</param>
    private static IEnumerable<Access[]> Orders(IReadOnlyList<Access> accesses) =>
        accesses.Count <= 1
            ? [[.. accesses]]
            : Enumerable.Range(0, accesses.Count)
                        .SelectMany(at => Orders([.. accesses.Take(at), .. accesses.Skip(at + 1)]).Select(rest => (Access[])[accesses[at], .. rest]));

    /// <summary>A write through a path of a region to a member of <c>Fixture.Holder</c> whose collection the heap does not resolve: the
    /// region and the member are its identity, not the path.</summary>
    /// <param name="region">The region.</param>
    /// <param name="path">The path from the region.</param>
    /// <param name="selector">The cell, or null for the member's own storage.</param>
    private static Access Unresolved(string region, string[] path, ElementSelector? selector)
    {
        var access = Make(region, "Cells", AccessOperation.Write, "Fixture.Holder", "S.Unresolved");
        return access with { Resource = access.Resource with { AccessPath = path, Selector = selector } };
    }

    /// <summary>A field of <c>Fixture.Holder</c>.</summary>
    /// <param name="name">The field's name.</param>
    private static IrFieldRef HolderField(string name) => new("Fixture", "Fixture.Holder", name, IrFieldKind.Field, false, false, "int[]");

    /// <summary>A field of a struct <c>Example.Slot</c> declared in an assembly.</summary>
    /// <param name="assembly">The assembly.</param>
    /// <param name="name">The field's name.</param>
    private static IrFieldRef SlotField(string assembly, string name) => new(assembly, "Example.Slot", name, IrFieldKind.Field, false, false, "int");

    /// <summary>An access to a collection a root field and a holder field reach, as the analysis names its fields.</summary>
    /// <param name="access">The access to the cell.</param>
    /// <param name="root">The region's field the path starts with.</param>
    /// <param name="holder">The field that holds the collection.</param>
    private static Access OnStorage(Access access, IrFieldRef root, IrFieldRef holder) =>
        access with { Resource = access.Resource with { Storage = new StoragePath([root, holder], 2, access.Resource.Region, holder.Name) } };

    /// <summary>An access to struct fields below a cell, as the analysis names them.</summary>
    /// <param name="access">The access to the cell.</param>
    /// <param name="holder">The field that holds the collection.</param>
    /// <param name="fields">The struct fields below the cell, outermost first.</param>
    /// <param name="members">The same fields as the identity names them.</param>
    private static Access BelowCell(Access access, IrFieldRef holder, IrFieldRef[] fields, MemberKey[] members) =>
        access with
        {
            Resource = access.Resource with
            {
                AccessPath = [.. access.Resource.AccessPath, .. fields.Select(field => field.Name)],
                StructPath = members,
                Storage = new StoragePath([holder, .. fields], 1, access.Resource.Region, holder.Name)
            }
        };

    /// <summary>Whether a pair joins two accesses, either first.</summary>
    /// <param name="pair">The pair.</param>
    /// <param name="one">One access.</param>
    /// <param name="other">The other access.</param>
    private static bool Joins(CandidatePair pair, Access one, Access other) =>
        ReferenceEquals(pair.First, one) && ReferenceEquals(pair.Second, other) || ReferenceEquals(pair.First, other) && ReferenceEquals(pair.Second, one);

    /// <summary>Each pair as a text that does not read the order of the accesses: its sides by their places in a fixed list, unordered
    /// where the index orients the pair by position; the enumeration; the access whose resource names it, or <c>first</c> where it is
    /// named by its first side; and its uncertainties; sorted.</summary>
    /// <param name="pairs">The pairs.</param>
    /// <param name="accesses">The fixed list the places are taken in.</param>
    private static List<string> Described(IEnumerable<CandidatePair> pairs, IReadOnlyList<Access> accesses) =>
        pairs.Select(pair =>
              {
                  var (first, second) = (Position(accesses, pair.First), Position(accesses, pair.Second));
                  var sides = pair.ByPosition ? $"{Math.Min(first, second)}-{Math.Max(first, second)}" : $"{first}->{second}";
                  var named = pair.ReportsFirst
                      ? "first"
                      : Enumerable.Range(0, accesses.Count).Single(at => ReferenceEquals(accesses[at].Resource, pair.Reported)).ToString(CultureInfo.InvariantCulture);
                  return $"{sides} {pair.Enumeration} @{named} [{string.Join(";", pair.Uncertainties)}]";
              })
             .Order(StringComparer.Ordinal)
             .ToList();

    /// <summary>Each pair as the ordered positions of its two accesses, sorted.</summary>
    private static List<(int, int)> Keys(IEnumerable<CandidatePair> pairs, IReadOnlyList<Access> accesses) =>
        pairs.Select(pair => Key(Position(accesses, pair.First), Position(accesses, pair.Second))).Order().ToList();

    /// <summary>The pairs the reference admits over the accesses, each as the positions of its two accesses, in the order of its loop.</summary>
    /// <param name="heap">The heap.</param>
    /// <param name="accesses">The accesses, which also say which regions each bucket lies under.</param>
    private static List<(int, int)> ReferenceKeys(HeapSolution heap, IReadOnlyList<Access> accesses)
    {
        var keys = new List<(int, int)>();
        var through = Through(accesses);
        for (var i = 0; i < accesses.Count; i++)
        {
            for (var j = i; j < accesses.Count; j++)
            {
                if (ReferenceAdmits(accesses[i], accesses[j], heap, through) is not null)
                    keys.Add((i, j));
            }
        }

        return keys;
    }

    /// <summary>The pairs the reference admits over one order of the accesses, described as <see cref="Described"/> describes the
    /// index's: two accesses of one bucket unordered and named by their first side, every other pair with its sides as the rule orients
    /// them and the access whose resource names it.</summary>
    /// <param name="heap">The heap.</param>
    /// <param name="order">The accesses in the order the reference walks them.</param>
    /// <param name="accesses">The fixed list the places are taken in.</param>
    private static List<string> ReferenceDescribed(HeapSolution heap, IReadOnlyList<Access> order, IReadOnlyList<Access> accesses)
    {
        var described = new List<string>();
        var through = Through(order);
        for (var i = 0; i < order.Count; i++)
        {
            for (var j = i; j < order.Count; j++)
            {
                if (ReferenceAdmits(order[i], order[j], heap, through) is not { } admitted)
                    continue;
                var (first, second) = (Position(accesses, admitted.First), Position(accesses, admitted.Second));
                var oneBucket = AccessResource.SameIdentity(admitted.First.Resource, admitted.Second.Resource) ||
                                admitted.First.Resource.IsWildcard && admitted.Second.Resource.IsWildcard &&
                                admitted.First.Resource.RegionId == admitted.Second.Resource.RegionId;
                var sides = oneBucket ? $"{Math.Min(first, second)}-{Math.Max(first, second)}" : $"{first}->{second}";
                var named = oneBucket
                    ? "first"
                    : Enumerable.Range(0, accesses.Count).Single(at => ReferenceEquals(accesses[at].Resource, admitted.Reported)).ToString(CultureInfo.InvariantCulture);
                described.Add($"{sides} {admitted.Enumeration} @{named} [{string.Join(";", admitted.Uncertainties)}]");
            }
        }

        return described.Order(StringComparer.Ordinal).ToList();
    }

    private static (int, int) Key(int first, int second) => first <= second ? (first, second) : (second, first);

    private static int Position(IReadOnlyList<Access> accesses, Access access)
    {
        for (var index = 0; index < accesses.Count; index++)
        {
            if (ReferenceEquals(accesses[index], access))
                return index;
        }

        throw new InvalidOperationException("The access is not in the fixture.");
    }

    private static IReadOnlyList<string> PairKeys(PairAnalysis analysis) =>
        analysis.Pairs.Select(pair => $"{pair.First.InstanceId}#{pair.First.OperationId}|{pair.First.Resource.Identity}|{pair.First.Operation}" +
                                      $" <-> {pair.Second.InstanceId}#{pair.Second.OperationId}|{pair.Second.Resource.Identity}|{pair.Second.Operation}" +
                                      $" @ {pair.Resource.Identity} {pair.Protection} {string.Join(";", pair.Uncertainties)}")
                      .Order(StringComparer.Ordinal)
                      .ToArray();

    private static Access Write(string region, string member, string declaring = "Fixture.State", string symbol = "S.Write") =>
        Make(region, member, AccessOperation.Write, declaring, symbol);

    private static Access Read(string region, string member) => Make(region, member, AccessOperation.Read, "Fixture.State", "S.Read");

    /// <summary>An access to a cell of a collection a region's field holds: the collection is the cell's identity, whatever field
    /// reached it (ADR 0010).</summary>
    /// <param name="region">The region whose field holds the collection.</param>
    /// <param name="field">The field.</param>
    /// <param name="collection">The collection.</param>
    /// <param name="operation">The operation.</param>
    /// <param name="cell">The cell, proven.</param>
    private static Access Cell(string region, string field, string collection, AccessOperation operation = AccessOperation.Read, int cell = 0)
    {
        var access = Make(region, field, operation, "Fixture.State", "S.Cell");
        var selector = ElementSelector.Exact(cell);
        return access with { Resource = access.Resource with { AccessPath = [field, selector.Text], Selector = selector, CollectionId = collection } };
    }

    private static Access Wildcard(string region, string symbol = "S.Deep") =>
        new Access(new AccessResource("Fixture", SCOPE, region, [PathValue.WILDCARD], new MemberKey(PathValue.WILDCARD, PathValue.WILDCARD, IrFieldKind.Field),
                                      region, true),
                   AccessOperation.Write, ROOT, symbol, SPAN, [], [], [], [], []) { ExecutionId = EXECUTION };

    /// <summary>A write to a field of a struct the region keeps, with the path through every struct field below it (R1).</summary>
    /// <param name="region">The region keeping the struct.</param>
    /// <param name="field">The region's own field the struct is kept in.</param>
    /// <param name="below">The struct fields the path goes on through, outermost first.</param>
    private static Access Struct(string region, string field, params string[] below)
    {
        var access = Write(region, field);
        return access with
        {
            Resource = access.Resource with
            {
                AccessPath = [field, .. below],
                StructPath = below.Select(name => new MemberKey("Fixture.S", name, IrFieldKind.Field)).ToArray()
            }
        };
    }

    private static Access Make(string region, string member, AccessOperation operation, string declaring, string symbol) =>
        new Access(new AccessResource("Fixture", SCOPE, region, [member], new MemberKey(declaring, member, IrFieldKind.Field), region),
                   operation, ROOT, symbol, SPAN, [], [], [], [], []) { ExecutionId = EXECUTION };

    private static readonly InvocationPolicy POLICY = new(Multiplicity.Repeated, SelfOverlap.MayOverlap, SCOPE);
    private static readonly AccessRoot ROOT = new(EXECUTION, "S.Root", "root", "test", "test", POLICY, SCOPE);
    private static readonly Analysis.SourceSpan SPAN = new("Case.cs", 1, 1, 1, 2);

    private static HeapRegion Static(string identity, string? group = null, bool isOpen = false) =>
        new(identity, HeapRegionKind.Static, identity, null, "", group ?? identity, isOpen, false);

    private static HeapSolution Heap(params HeapRegion[] regions) =>
        new(regions.ToDictionary(region => region.Identity, StringComparer.Ordinal), new Dictionary<string, MethodInstance>(), [], [], [],
            new Dictionary<string, int>(), new HashSet<string>(), [], [], (_, _) => new HashSet<string>(), (_, _) => new HashSet<string>(),
            new Dictionary<string, string>(), (_, _) => "", _ => [], _ => new HashSet<string>());

    private static ExecutionAnalysis Executions() =>
        new([new ExecutionInstance(EXECUTION, ExecutionKind.Root, "root", POLICY, EXECUTION, null)], [], new Dictionary<string, RegionOwnership>(),
            new Dictionary<string, int>(), new HashSet<string>(), new HashSet<string>(), new Dictionary<string, IReadOnlySet<string>>(),
            new Dictionary<string, IReadOnlyList<ExecutionEntry>>());

    /// <summary>Two executable projects, each a scope: the first writes one static from three actions, the second from one; each scope's
    /// pairing is recorded with its non-construction-local access count.</summary>
    /// <param name="change">What a test makes of each scope's pairing before the analysis goes on with it; null for nothing.</param>
    private static async Task<(AnalysisResult Result, IReadOnlyList<(int Accesses, PairAnalysis Analysis)> Scopes)> AnalyzeTwoScopes(
        Func<PairAnalysis, PairAnalysis>? change = null)
    {
        const string startup = """
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Mvc;
            using Microsoft.AspNetCore.Routing;
            using Microsoft.Extensions.DependencyInjection;
            public static class State { public static int Value; public static int Other; }
            public static class Startup
            {
                public static void Configure(IServiceCollection services, IEndpointRouteBuilder app) { services.AddControllers(); app.MapControllers(); }
            }
            """;
        var solution = FixtureSolution.CreateProjects(
            new FixtureOptions
            {
                ProjectOutputKinds = new Dictionary<string, OutputKind> { ["First"] = OutputKind.ConsoleApplication, ["Second"] = OutputKind.ConsoleApplication }
            },
            ("First", "Program.cs", "System.Console.WriteLine();"),
            ("First", "Startup.cs", startup),
            ("First", "Controllers.cs", """
                public class OneController : Microsoft.AspNetCore.Mvc.ControllerBase { public void Post() { State.Value = 1; } }
                public class TwoController : Microsoft.AspNetCore.Mvc.ControllerBase { public void Post() { State.Value = 2; } }
                public class ThreeController : Microsoft.AspNetCore.Mvc.ControllerBase { public void Post() { State.Value = 3; State.Other = 3; } }
                """),
            ("Second", "Program.cs", "System.Console.WriteLine();"),
            ("Second", "Startup.cs", startup),
            ("Second", "Controllers.cs", "public class OneController : Microsoft.AspNetCore.Mvc.ControllerBase { public void Post() { State.Value = 1; } }"));

        var scopes = new List<(int, PairAnalysis)>();
        var result = await PhaseOneAnalyzer.AnalyzeAsync(solution, ROOT_DIRECTORY, ProviderRegistry.BuiltIn, (accesses, executions, heap) =>
        {
            var analysis = InterproceduralPairing.Pair(accesses, executions, heap);
            analysis = change?.Invoke(analysis) ?? analysis;
            scopes.Add((accesses.Count(access => !access.IsConstructionLocal), analysis));
            return analysis;
        }, CancellationToken.None);
        return (result, scopes);
    }
}
