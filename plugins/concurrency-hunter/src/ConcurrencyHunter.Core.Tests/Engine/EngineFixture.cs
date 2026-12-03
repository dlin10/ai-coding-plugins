using ConcurrencyHunter.Accesses;
using ConcurrencyHunter.Analysis;
using ConcurrencyHunter.CallGraph;
using ConcurrencyHunter.Core.Tests.Fixtures;
using ConcurrencyHunter.Execution;
using ConcurrencyHunter.Frontend;
using ConcurrencyHunter.Heap;
using ConcurrencyHunter.Ir;
using ConcurrencyHunter.Providers;
using ConcurrencyHunter.Providers.LibraryModels;
using ConcurrencyHunter.Roots;
using Microsoft.CodeAnalysis;
using Xunit;

namespace ConcurrencyHunter.Core.Tests.Engine;

public sealed record WholeProgramRun(string ScopeId, ReachabilityInput Input, ReachableSetResult Result, IReadOnlyList<string> LoweredMembers)
{
    public IReadOnlyDictionary<string, IReadOnlySet<string>> MetadataSupertypes { get; init; } =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
    public bool Reaches(string bodyId) => Result.ReachedBodies.ContainsKey(bodyId);

    public Construction Construction(string typeName) =>
        Assert.Single(Result.Constructions, construction => construction.TypeKey == $"Fixture:{typeName}");

    public IReadOnlyList<Construction> Constructions(string typeName) =>
        Result.Constructions.Where(construction => construction.TypeKey == $"Fixture:{typeName}").ToArray();

    public ExecutionRootDescriptor Root(string symbol) => Assert.Single(Input.Roots, root => root.Entry.Symbol == symbol);
}

public sealed record HeapRun(WholeProgramRun Program, HeapSolution Heap, SummaryCache Summaries)
{
    public IReadOnlyList<HeapRegion> Regions(string display) => Heap.Regions.Values.Where(region => region.Display == display).ToArray();

    public HeapRegion Region(string display) => Assert.Single(Regions(display));

    /// <summary>The displays of the regions a field of a region points to, ordered.</summary>
    public IReadOnlyList<string> Targets(HeapRegion region, string field) =>
        Heap.PointsTo(region.Identity, field).Select(id => Heap.Regions[id].Display).Order(StringComparer.Ordinal).ToArray();

    public IReadOnlyList<MethodInstance> Instances(string bodyId) => Heap.Instances.Values.Where(instance => instance.BodyId == bodyId).ToArray();

    public int Counter(string name) => Heap.Counters.GetValueOrDefault(name);
}

public sealed record ExecutionRun(HeapRun Heap, ExecutionAnalysis Analysis)
{
    public IReadOnlyList<ExecutionAccess> Accesses(string field, SummaryAccessKind kind) =>
        Analysis.ExecutionAccesses().Where(access => access.Access.Field.Name == field && access.Access.Kind == kind).ToArray();

    public RegionOwnership Ownership(string display) => Analysis.Ownership[Heap.Region(display).Identity];

    public int Counter(string name) => Analysis.Counters.GetValueOrDefault(name);
}

/// <summary>A full engine run of one scope: its executions, interprocedural accesses and pairs.</summary>
public sealed record EngineRun(ExecutionRun Execution, InterproceduralCollection Collection, PairAnalysis Pairs)
{
    public IReadOnlyList<Access> Accesses(string field) =>
        Collection.Accesses.Where(access => access.Resource.AccessPath.SequenceEqual([field])).ToArray();

    public IReadOnlyList<AccessPair> PairsOn(string field) =>
        Pairs.Pairs.Where(pair => pair.Resource.AccessPath.SequenceEqual([field])).ToArray();

    /// <summary>The one access of a member with an operation, construction-local accesses aside.</summary>
    public Access Single(string member, AccessOperation operation) =>
        Assert.Single(Of(member), access => access.Operation == operation);

    /// <summary>The accesses of a member that can pair: construction-local accesses aside.</summary>
    public IReadOnlyList<Access> Of(string member) =>
        Collection.Accesses.Where(access => access.Resource.Member.Name == member && !access.IsConstructionLocal).ToArray();

    public long Skipped(string reason) => Pairs.Skips.GetValueOrDefault(reason);

    public int Counter(string name) => Collection.Coverage.Counters.GetValueOrDefault(name, Collection.Coverage.Ordering.GetValueOrDefault(name));
}

/// <summary>Runs the real pipeline on one source file the way the analyzer does: the DI index, both built-in providers, injection
/// bindings, the program index, the reachable set over a member provider that lowers each member once, summaries, the whole-program
/// heap, executions and ownership, then interprocedural accesses and pairs.</summary>
public static class EngineFixture
{
    public const string ROOT_DIRECTORY = @"C:\fixture";

    public const string Usings = """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.AspNetCore.Builder;
        using Microsoft.AspNetCore.Http;
        using Microsoft.AspNetCore.Mvc;
        using Microsoft.AspNetCore.Routing;
        using Microsoft.Extensions.DependencyInjection;
        using Microsoft.Extensions.Hosting;

        """;

    /// <summary>A <c>Startup.Configure</c> that registers and maps controllers, so controller roots exist, followed by the case's
    /// registrations. The startup execution walks <c>Configure</c> only when the registrations include a factory registration, such as
    /// <c>services.AddSingleton&lt;Marker&gt;(_ =&gt; new Marker())</c>; without one an access written there is never collected, and a
    /// test asserting it has no pair passes on nothing. Assert that the startup access exists before asserting about its pairs.</summary>
    /// <param name="registrations">Statements appended to the body of <c>Configure</c>.</param>
    public static string Startup(string registrations = "") => $$"""

        public static class Startup
        {
            public static void Configure(IServiceCollection services, IEndpointRouteBuilder app)
            {
                services.AddControllers();
                app.MapControllers();
                {{registrations}}
            }
        }
        """;

    /// <summary>Runs the engine over one source file as far as pairing. The solver never sees these pairs, so a test on them cannot
    /// fail when the solver is wrong; a solver-sensitive test asserts on the findings of <c>PhaseOneAnalyzer.AnalyzeAsync</c>, which runs
    /// the whole pipeline.</summary>
    /// <param name="source">The source file of the case.</param>
    /// <param name="limits">The analysis limits, or the defaults when null.</param>
    public static EngineRun Analyze(string source, AnalysisLimits? limits = null) => Analyze(Execute(source, limits));

    public static EngineRun AnalyzeScope(Solution solution, string scopeId, LibraryModels? libraryModels = null) =>
        Analyze(Execute(Solve(ReachScope(solution, scopeId, libraryModels))));

    /// <summary>Runs the engine over one source file as far as its interprocedural accesses, coverage and gaps, without pairing them.</summary>
    /// <param name="source">The source file of the case.</param>
    public static InterproceduralCollection Collect(string source) => Collect(Execute(source));

    /// <summary>Collects the interprocedural accesses, coverage and gaps of an execution model over the heap it was built on.</summary>
    /// <param name="execution">The execution model and its solved heap.</param>
    public static InterproceduralCollection Collect(ExecutionRun execution) =>
        InterproceduralAccesses.Collect(Input(execution), CancellationToken.None);

    /// <summary>What the collection of an execution model's accesses is given: the scope, the heap it was built on and the model.</summary>
    /// <param name="execution">The execution model and its solved heap.</param>
    public static InterproceduralInput Input(ExecutionRun execution) =>
        new(Scope(execution.Heap.Program, execution.Heap.Summaries), execution.Heap.Heap, execution.Analysis);

    /// <summary>Runs the engine over one source file and pairs the folded accesses, as the analysis does (ADR 0038): each access recorded
    /// once with its executions, where <see cref="Analyze(string, AnalysisLimits?)"/> pairs one access per execution. Each pairs a list of
    /// one kind, as pairing requires: a fixture that pairs accesses of its own builds them all folded, through <see cref="AccessFolding"/>,
    /// or all for one execution each, never both in one list, whose two numberings of executions could meet.</summary>
    /// <param name="source">The source file of the case.</param>
    public static EngineRun AnalyzeFolded(string source)
    {
        var execution = Execute(source);
        var collection = InterproceduralAccesses.Collect(Input(execution), CancellationToken.None);
        return new EngineRun(execution, collection, InterproceduralPairing.Pair(collection.Folded, execution.Analysis, execution.Heap.Heap));
    }

    private static EngineRun Analyze(ExecutionRun execution)
    {
        var collection = InterproceduralAccesses.Collect(Input(execution), CancellationToken.None);
        return new EngineRun(execution, collection, InterproceduralPairing.Pair(collection.Accesses, execution.Analysis, execution.Heap.Heap));
    }

    /// <summary>Solves the whole-program heap of one source file over its reachable set.</summary>
    public static HeapRun Solve(string source, AnalysisLimits? limits = null) => Solve(Reach(source), limits);

    public static HeapRun Solve(WholeProgramRun run, AnalysisLimits? limits = null)
    {
        var summaries = new SummaryCache(run.Result.Bodies, run.Input.Program, limits ?? AnalysisLimits.Default);
        return new HeapRun(run, WholeProgram.Solve(Scope(run, summaries), limits ?? AnalysisLimits.Default, CancellationToken.None), summaries);
    }

    /// <summary>Builds the executions, ownership and construction facts of one source file over its solved heap.</summary>
    public static ExecutionRun Execute(string source, AnalysisLimits? limits = null) => Execute(Solve(source, limits));

    public static ExecutionRun Execute(HeapRun heap) =>
        new(heap, ExecutionModel.Build(Scope(heap.Program, heap.Summaries), heap.Heap, CancellationToken.None));

    private static ScopeProgram Scope(WholeProgramRun run, SummaryCache summaries) =>
        new(run.ScopeId, run.Input.Roots, run.Result, summaries, run.Input.Program, run.Input.DiIndex, run.Input.InjectionBindings)
        {
            MetadataSupertypes = run.MetadataSupertypes
        };

    /// <summary>Builds the reachable set of one source file.</summary>
    public static WholeProgramRun Reach(string source) =>
        ReachScope(FixtureSolution.Create(("Case.cs", Usings + source)), "scope:Fixture");

    /// <summary>Builds the reachable set of a scope, lowering calls with <paramref name="libraryModels"/> where given and with the
    /// built-in models otherwise.</summary>
    public static WholeProgramRun ReachScope(Solution solution, string scopeId, LibraryModels? libraryModels = null, string? rootDirectory = null)
    {
        rootDirectory ??= ROOT_DIRECTORY;
        var compilations = solution.Projects.Select(project => project.GetCompilationAsync().GetAwaiter().GetResult()!).ToArray();
        var index = DiIndexBuilder.Build(scopeId, compilations, rootDirectory, CancellationToken.None);
        var context = new RootDiscoveryContext(scopeId, compilations, rootDirectory, index, CancellationToken.None);
        var roots = ProviderRegistry.BuiltIn.Providers.SelectMany(provider => provider.Discover(context).Roots).ToArray();
        var bindings = InjectionBindings.Discover(compilations, index, rootDirectory, CancellationToken.None);
        var program = ProgramIndexBuilder.Build(scopeId, compilations, rootDirectory, CancellationToken.None);

        var methods = new Dictionary<string, (IMethodSymbol Method, Compilation Compilation)>(StringComparer.Ordinal);
        foreach (var compilation in compilations)
        {
            foreach (var method in Types(compilation.Assembly.GlobalNamespace).SelectMany(type => type.GetMembers().OfType<IMethodSymbol>()))
                methods.TryAdd(IrLowering.RootBodyId(method), (method, compilation));
        }

        var lowered = new List<string>();
        var metadataSupertypes = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        IReadOnlyList<IrBody> Lower(string memberId)
        {
            Assert.DoesNotContain(memberId, lowered);
            lowered.Add(memberId);
            if (!methods.TryGetValue(memberId, out var member))
                return [];
            try
            {
                var result = libraryModels is null
                    ? IrLowering.Lower(member.Method, member.Compilation, rootDirectory, CancellationToken.None)
                    : IrLowering.Lower(member.Method, member.Compilation, rootDirectory, CancellationToken.None, libraryModels);
                foreach (var (type, supertypes) in result.MetadataSupertypes)
                    metadataSupertypes[type] = supertypes;
                return result.NestedBodies.Prepend(result.Body).ToArray();
            }
            catch (ArgumentException)
            {
                return [];
            }
        }

        var input = new ReachabilityInput(program, roots, index, bindings, Lower);
        var reachable = ReachableSet.Build(input);
        return new WholeProgramRun(scopeId, input, reachable, lowered) { MetadataSupertypes = metadataSupertypes };
    }

    /// <summary>The pairing before the candidate index, kept as the tests' reference: every unordered pair of non-construction-local
    /// accesses is tested against the rule that admits it (one resource; one collection's cells; one region's storage continuing another's
    /// or a wildcard on either side; a wildcard and a resource whose bucket lies under its region; an open region and a closed region of
    /// its group, by the same rule or with a wildcard on either side), given the regions each bucket of the list lies under (ADR 0044),
    /// then compared as the index's <c>Consider</c> compares it. An access recorded once with its executions is paired as its
    /// executions' copies were before (ADR 0038), each a view of its own in collection order, the views of one execution in the order of
    /// their content (ADR 0042), as pairing orders the pairs it finds. That content order is the production one, so the reference cannot
    /// tell a wrong one: <c>PairContentTests</c> holds it to the fold's equality field by field, and the fixtures that turn on it name
    /// the sides, resources and witnesses they expect.</summary>
    /// <param name="accesses">The scope's accesses, all of one kind, as pairing requires: recorded once with their executions, or one per
    /// execution.</param>
    /// <param name="executions">The executions that say which accesses overlap and which are ordered.</param>
    /// <param name="heap">The heap whose regions say which are open and which group they are of.</param>
    internal static PairAnalysis ReferencePair(IReadOnlyList<Access> accesses, ExecutionAnalysis executions, HeapSolution heap)
    {
        var listed = new AccessExecutionList([accesses]).Where(access => !access.IsConstructionLocal).ToArray();
        var numbers = listed.Select(view => view.ExecutionId).Distinct(StringComparer.Ordinal)
                            .Select((execution, number) => (execution, number)).ToDictionary(item => item.execution, item => item.number, StringComparer.Ordinal);
        var candidates = listed.OrderBy(view => numbers[view.ExecutionId]).ThenBy(view => view, Comparer<Access>.Create(PairContent.CompareViews)).ToArray();
        var pairs = new List<AccessPair>();
        var skips = new SortedDictionary<string, long>(StringComparer.Ordinal);
        var assumed = new SortedDictionary<string, long>(StringComparer.Ordinal);
        var counted = 0L;
        var suppressed = 0L;
        var through = Through(candidates);
        for (var i = 0; i < candidates.Length; i++)
        {
            for (var j = i; j < candidates.Length; j++)
            {
                if (ReferenceAdmits(candidates[i], candidates[j], heap, through) is { } admitted)
                    Consider(admitted.First, admitted.Second, admitted.Reported, admitted.Uncertainties);
            }
        }

        return new PairAnalysis(pairs, counted, suppressed, skips) { CartesianBound = (long)candidates.Length * (candidates.Length + 1) / 2, Assumed = assumed };

        void Consider(Access first, Access second, AccessResource reported, IReadOnlyList<string> uncertainties)
        {
            counted++;
            IReadOnlySet<string> assumptions = new HashSet<string>();
            var skip = first.Operation == AccessOperation.Read && second.Operation == AccessOperation.Read ? InterproceduralPairing.SKIP_READ_READ
                : !first.Operation.Conflicts() && !second.Operation.Conflicts() ? InterproceduralPairing.SKIP_NO_CONFLICTING_OPERATION
                : first.Resource.Scope != second.Resource.Scope ||
                  first.ExecutionId == second.ExecutionId && InterproceduralPairing.IsHostedInstanceTransient(first, heap) &&
                  InterproceduralPairing.IsHostedInstanceTransient(second, heap)
                    ? InterproceduralPairing.SKIP_NO_OVERLAP
                : InterproceduralPairing.Skip(executions.Timing(first, second, out assumptions)) is { } timing ? timing
                : IsConfined(first) || IsConfined(second) ? InterproceduralPairing.SKIP_CONFINED
                : PathConditions.Contradict(first.Conditions, second.Conditions) ? InterproceduralPairing.SKIP_UNSATISFIABLE_PATH
                : InterproceduralPairing.IsDisjointIteration(first, second) ? InterproceduralPairing.SKIP_DISJOINT_ITERATION
                : first.IsFresh && second.IsFresh ? InterproceduralPairing.SKIP_FRESH_OBJECT
                : null;
            if (skip is not null)
            {
                skips[skip] = skips.GetValueOrDefault(skip) + 1;
                foreach (var assumption in assumptions)
                    assumed[assumption] = assumed.GetValueOrDefault(assumption) + 1;
                return;
            }

            var protection = PairProtection.Of(first, second);
            if (protection == PairProtection.SUFFICIENT)
            {
                suppressed++;
                return;
            }

            if (first.IsLibraryInternal && second.IsLibraryInternal)
            {
                skips[InterproceduralPairing.SKIP_LIBRARY_INTERNAL] = skips.GetValueOrDefault(InterproceduralPairing.SKIP_LIBRARY_INTERNAL) + 1;
                return;
            }

            pairs.Add(new AccessPair(first, second, protection) { Resource = reported, Uncertainties = uncertainties });
        }

        bool IsConfined(Access access) =>
            executions.Ownership.TryGetValue(access.IsReferenceAccess ? access.Resource.CollectionId ?? access.Resource.RegionId! : access.Resource.RegionId!, out var ownership) &&
            ownership.Kind == OwnershipKind.ThreadConfined;
    }

    /// <summary>For each resource of a list's accesses, the resources of every access of its bucket: of the accesses whose identity has
    /// its parts (<see cref="AccessResource.KeyIn"/>, the index's bucket key, not the joined text, which two buckets can share), or of its
    /// region's wildcards for a wildcard. Which regions a bucket lies under, and by which resources, is what the reference rule reads of
    /// it (<see cref="CandidateIndex.Meets(AccessResource, AccessResource, HeapSolution, Func{AccessResource, IReadOnlyList{AccessResource}})"/>).</summary>
    /// <param name="accesses">The accesses of one scope, each one or each a view of one execution.</param>
    internal static Func<AccessResource, IReadOnlyList<AccessResource>> Through(IEnumerable<Access> accesses)
    {
        var numbers = new TextNumbers();
        var buckets = new Dictionary<ResourceKey, List<AccessResource>>();
        var wildcards = new Dictionary<(string Scope, string? RegionId), List<AccessResource>>();
        foreach (var access in accesses)
            BucketOf(access.Resource).Add(access.Resource);
        return BucketOf;

        List<AccessResource> BucketOf(AccessResource resource)
        {
            List<AccessResource>? bucket;
            if (resource.IsWildcard)
            {
                if (!wildcards.TryGetValue((resource.Scope, resource.RegionId), out bucket))
                    wildcards.Add((resource.Scope, resource.RegionId), bucket = []);
            }
            else if (!buckets.TryGetValue(resource.KeyIn(numbers), out bucket))
                buckets.Add(resource.KeyIn(numbers), bucket = []);

            return bucket;
        }
    }

    /// <summary>Whether the reference admits two accesses, oriented and reported as the candidate index does, or null: the index's own
    /// rule of which resources meet, given the regions their buckets lie under
    /// (<see cref="CandidateIndex.Meets(AccessResource, AccessResource, HeapSolution, Func{AccessResource, IReadOnlyList{AccessResource}})"/>),
    /// asked of every pair. A pair within one bucket is reported on its earlier side; one of one execution has no earlier side, and the
    /// content of its two sides puts one first (ADR 0042).</summary>
    /// <param name="one">The earlier access of the all-pairs loop.</param>
    /// <param name="other">The later access.</param>
    /// <param name="heap">The heap whose regions say which are open and which group they are of.</param>
    /// <param name="through">The resources of every access of a resource's bucket in the reference's list (<see cref="Through"/>).</param>
    internal static ReferenceAdmission? ReferenceAdmits(Access one, Access other, HeapSolution heap,
                                                        Func<AccessResource, IReadOnlyList<AccessResource>> through)
    {
        if (CandidateIndex.Meets(one.Resource, other.Resource, heap, through) is not { } meeting)
            return null;
        var (first, second) = ReferenceEquals(meeting.First, one.Resource) ? (one, other) : (other, one);
        var reported = meeting.Reported;
        if (AccessResource.SameIdentity(one.Resource, other.Resource) && one.ExecutionId == other.ExecutionId &&
            PairContent.CompareViews(first, second) > 0)
            (first, second, reported) = (second, first, second.Resource);
        return new ReferenceAdmission(first, second, reported, meeting.Enumeration == PairEnumeration.OpenRegion ? first.Uncertainties : [],
                                      meeting.Enumeration);
    }

    /// <summary>A pair the reference admits, oriented and reported as the candidate index does.</summary>
    /// <param name="First">The pair's first access.</param>
    /// <param name="Second">The pair's other access.</param>
    /// <param name="Reported">The resource the pair is reported on.</param>
    /// <param name="Uncertainties">The uncertainties the pair carries.</param>
    /// <param name="Enumeration">The enumeration of the index the rule says gives the pair.</param>
    internal sealed record ReferenceAdmission(Access First, Access Second, AccessResource Reported, IReadOnlyList<string> Uncertainties,
                                              PairEnumeration Enumeration);

    private static IEnumerable<INamedTypeSymbol> Types(INamespaceSymbol @namespace) =>
        @namespace.GetTypeMembers().SelectMany(NestedAndSelf).Concat(@namespace.GetNamespaceMembers().SelectMany(Types));

    private static IEnumerable<INamedTypeSymbol> NestedAndSelf(INamedTypeSymbol type) =>
        new[] { type }.Concat(type.GetTypeMembers().SelectMany(NestedAndSelf));
}
