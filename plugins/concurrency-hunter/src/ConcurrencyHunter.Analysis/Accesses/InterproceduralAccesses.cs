using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using ConcurrencyHunter.Analysis;
using ConcurrencyHunter.CallGraph;
using ConcurrencyHunter.Di;
using ConcurrencyHunter.Execution;
using ConcurrencyHunter.Heap;
using ConcurrencyHunter.Ir;
using ConcurrencyHunter.Roots;

namespace ConcurrencyHunter.Accesses;

public static class CoverageCounters
{
    public const string REACHABLE_BODIES = "reachable-bodies";
    public const string UNSUPPORTED_OPERATION = "unsupported-operation";
    public const string SCC_BUDGET_EXCEEDED = "scc-budget-exceeded";
    public const string OPAQUE_CALL = "opaque-call";
    public const string KNOWN_CALL = "known-call";
    public const string KNOWN_CALL_BUILT_IN = "known-call-built-in";
    public const string KNOWN_CALL_PROJECT = "known-call-project";
    public const string KNOWN_CALL_GENERATED = "known-call-generated";
    public const string GENERATED_IN_RUN = "generated-in-run";
    public const string PAIRS_REMOVED_GENERATED = "pairs-removed-generated";
    public const string OPAQUE_BY_PROJECT = "opaque-by-project";
    public const string OPAQUE_BY_BUILT_IN = "opaque-by-built-in";
    public const string MODEL_ENTRY_REJECTED = "model-entry-rejected";
    public const string OUT_OF_RANGE_CALL = "out-of-range-call";
    public const string DELEGATE_TO_OPAQUE = "delegate-to-opaque";
    public const string ELEMENT_OPERATION = "element-operation";
    public const string UNANALYSED_REGISTRATION = "unanalysed-registration";
    public const string NO_RECEIVER_OBJECT = "no-receiver-object";
    public const string MERGED_CONTEXT = "merged-context";
    public const string WILDCARD_ACCESS = "wildcard-access";
    public const string UNRESOLVED_LOCATOR = "unresolved-locator";
    public const string UNPROVEN_REFERENCE = "unproven-reference";
    public const string UNRESOLVED_BASE = "unresolved-base";
    public const string SEMANTIC_GAP = "semantic-gap";
}

/// <summary>What the execution model ordered and started, which the report shows on lines of their own: the distinct spawn sites
/// (all APIs), timer creation sites per kind, and join operations without proven identity.</summary>
public static class OrderingCounters
{
    public const string SPAWN_SITES = "spawn-sites";
    public const string UNPROVEN_JOINS = "unproven-joins";
    public const string TIMERS_DISABLED = "timers-disabled";
    public const string TIMERS_ONE_SHOT = "timers-one-shot";
    public const string TIMERS_PERIODIC = "timers-periodic";

    /// <summary>The timer counters, widest last: a creation site several scopes reach is counted in the widest kind any of them gives it.</summary>
    public static IReadOnlyList<string> TIMER_KINDS { get; } = [TIMERS_DISABLED, TIMERS_ONE_SHOT, TIMERS_PERIODIC];
}

/// <summary>The assumptions of ADR 0030 an ordered pair is counted under when its ordering holds only because the exceptional exit of a
/// blocking wait for a task is read as that task's completion (R5).</summary>
public static class OrderingAssumptions
{
    public const string THREAD_CONTEXT = "thread-context";
    public const string THREAD_POOL_ENTRY = "thread-pool-entry";
    public const string OBSERVERS = "observers";

    /// <summary>Every assumption, in the order a measurement lists them.</summary>
    public static IReadOnlyList<string> ALL { get; } = [OBSERVERS, THREAD_CONTEXT, THREAD_POOL_ENTRY];
}

/// <summary>One operation of one body: what makes a site the same site across scopes, so that a library site two executable scopes
/// reach is one site, not two.</summary>
/// <param name="BodyId">The body the operation is in.</param>
/// <param name="OperationId">The operation within that body.</param>
public sealed record OperationSite(string BodyId, int OperationId);

/// <summary>A spawn or async call site with the API it calls.</summary>
/// <param name="Site">The spawn or async call site.</param>
/// <param name="Api">The API the site calls.</param>
public sealed record SpawnSiteCoverage(OperationSite Site, string Api);

/// <summary>A timer creation site with the counter (<see cref="OrderingCounters.TIMER_KINDS"/>) of the widest kind it runs with.</summary>
/// <param name="Site">The timer creation site.</param>
/// <param name="Counter">The counter of the widest timer kind the site runs with.</param>
public sealed record TimerSiteCoverage(OperationSite Site, string Counter);

/// <summary>What a scope's analysis covered, over what the heap reaches only; <see cref="LoweredNotReached"/> and
/// <see cref="OutsideLoweredSet"/> are inventory, not counted against coverage.</summary>
/// <param name="ScopeId">The scope the coverage is of.</param>
/// <param name="Counters">The <see cref="CoverageCounters"/> values, by counter name.</param>
/// <param name="TopOpaqueCallees">The callees of the most opaque calls, with their call counts, most first.</param>
/// <param name="LoweredNotReached">The lowered bodies the heap does not reach.</param>
/// <param name="OutsideLoweredSet">The members the scope reaches outside the lowered set.</param>
public sealed record InterproceduralCoverage(string ScopeId, IReadOnlyDictionary<string, int> Counters,
                                             IReadOnlyList<(string Callee, int Count)> TopOpaqueCallees, IReadOnlyList<string> LoweredNotReached,
                                             IReadOnlyList<UnreachedMember> OutsideLoweredSet)
{
    /// <summary>The <see cref="OrderingCounters"/>, apart from the generic counters.</summary>
    public IReadOnlyDictionary<string, int> Ordering { get; init; } = new Dictionary<string, int>();

    /// <summary>The sites behind the ordering counters, by source, so that the report counts a site two scopes share once.</summary>
    public IReadOnlyList<SpawnSiteCoverage> SpawnSites { get; init; } = [];

    public IReadOnlyList<TimerSiteCoverage> TimerSites { get; init; } = [];
    public IReadOnlyList<OperationSite> UnprovenJoins { get; init; } = [];

    /// <summary>The scope's semantic gaps in materiality order (R4).</summary>
    public IReadOnlyList<SemanticGap> Gaps { get; init; } = [];
}

/// <summary>What a scope's collection found: every execution's run of each access, as an access of its own, and the coverage.</summary>
/// <param name="Accesses">Every run of the scope's accesses as an access of its own, in collection order (<see cref="AccessExecutionList"/>).</param>
/// <param name="Coverage">What the scope's analysis covered.</param>
public sealed record InterproceduralCollection(IReadOnlyList<Access> Accesses, InterproceduralCoverage Coverage)
{
    /// <summary>The scope's accesses, each recorded once with its runs (ADR 0038): what pairing, coverage and the counters read.
    /// <see cref="Accesses"/> where none were given.</summary>
    public IReadOnlyList<Access> Folded { get => field ?? Accesses; init; }

    /// <summary>The struct storage the unknown effects and model writes of the scope may put a value into, before an unknown effect on an
    /// object one execution owns is made a read: what the heap's walk of the same writes marks (<see cref="HeapSolution.UnseenFilledStorage"/>,
    /// R9).</summary>
    public IReadOnlySet<string> UnseenFilledStorage { get; init; } = new HashSet<string>(StringComparer.Ordinal);
}

public sealed record InterproceduralInput(ScopeProgram Scope, HeapSolution Heap, ExecutionAnalysis Executions)
{
    /// <summary>Whether the collection goes through an execution, by its id; <c>null</c> for every execution. An execution it refuses
    /// is not walked, so none of its accesses is collected.</summary>
    public Func<string, bool>? Collects { get; init; }

    /// <summary>How many workers walk the executions (ADR 0040): one walks them one after another on the calling thread; more walk
    /// them at once, and the accesses are folded in the executions' order all the same.</summary>
    public int Workers { get; init; } = 1;

    /// <summary>Whether one worker walks the executions on a worker thread as several would, rather than in the loop on the calling
    /// thread: a test compares the two (ADR 0040).</summary>
    internal bool ThroughWorkers { get; init; }

    /// <summary>Told, each time a worker makes an execution's entries, how many executions' entries the workers and the fold hold
    /// then: a test pins that it never passes the window (ADR 0040). Null for no one.</summary>
    internal Action<int>? EntryListsHeld { get; init; }

    /// <summary>Told, as the fold takes each walked execution, its id and what its collection counted (ADR 0041): a test reads the
    /// counters a diagnostic run reports. Null for no one.</summary>
    internal Action<string, CollectionCounters>? Counted { get; init; }

    /// <summary>Whether a visit goes through an access the execution has emitted under guards the visit's include, as every visit did
    /// before the rule of ADR 0041, rather than skipping it: a test compares the two.</summary>
    internal bool EmitsUnderRepeatedGuards { get; init; }
}

/// <summary>What the collection of one execution did, as the <c>execution:</c> checkpoint of a diagnostic run reports it (ADR 0041):
/// how far the walk went, how much of the emission repeated what the execution had emitted already, and where the time went.</summary>
internal sealed class CollectionCounters
{
    /// <summary>The execution's entries.</summary>
    internal int Entries { get; set; }

    /// <summary>The visits of the walk: one path from one entry to one state each.</summary>
    internal long Visits { get; set; }

    /// <summary>The distinct states the visits reach, counted only where the counters are read.</summary>
    internal long States { get; set; }

    /// <summary>The resources the emission went through, one for each access of each visit.</summary>
    internal long Rows { get; set; }

    /// <summary>The keys the emission looked up: a row once for each locality and call path.</summary>
    internal long Keys { get; set; }

    /// <summary>The lookups that found an access under guards the visit's include, which emit nothing.</summary>
    internal long Hits { get; set; }

    /// <summary>The accesses the emission made.</summary>
    internal long Emitted { get; set; }

    /// <summary>The accesses made that one under fewer guards replaced later.</summary>
    internal long Replaced { get; set; }

    /// <summary>The accesses of visits the rule of ADR 0041 skipped, one by one or all the path-free accesses of a visit at once:
    /// the execution had emitted each under guards the visit's include, and the emission reads the visit's path for its guards
    /// alone. An access that looks up no key is not counted.</summary>
    internal long Skipped { get; set; }

    /// <summary>The keys the skipped accesses would have looked up, every one a hit: with <see cref="Keys"/>, the lookups the
    /// emission made before the rule.</summary>
    internal long SkippedKeys { get; set; }

    /// <summary>The visits whose path-free accesses the rule skipped all at once, before any list of them was made.</summary>
    internal long SkippedVisits { get; set; }

    /// <summary>Those of <see cref="SkippedVisits"/> that had nothing else to emit: no access the emission reads the path for.</summary>
    internal long SkippedWhole { get; set; }

    /// <summary>The milliseconds of the walk from the entries, the hosts included.</summary>
    internal long WalkMs { get; set; }

    /// <summary>The milliseconds of the lock fixpoint.</summary>
    internal long LocksMs { get; set; }

    /// <summary>The milliseconds of the loads the stores depend on.</summary>
    internal long DependenciesMs { get; set; }

    /// <summary>The milliseconds of the emission.</summary>
    internal long EmitMs { get; set; }

    /// <summary>The lookups among <see cref="Hits"/> whose key held an access another instance of the same body made: the key names
    /// the body, so that instance names the access (ADR 0042, step 1). Counted only where the counters are read.</summary>
    internal long OtherInstanceHits { get; set; }

    /// <summary>The execution's accesses made on visits whose entry is a construction entry, counted only where the counters are
    /// read.</summary>
    internal long ConstructionCopies { get; set; }

    /// <summary>The folded accesses this execution was the first to make, counted by the fold where the counters are read.</summary>
    internal long Firsts { get; set; }

    /// <summary>Those of <see cref="Firsts"/> made on visits whose entry is a construction entry.</summary>
    internal long FirstsFromConstructions { get; set; }

    /// <summary>Those of <see cref="Firsts"/> made by an instance no folded access had before.</summary>
    internal long NewInstance { get; set; }

    /// <summary>Those of <see cref="Firsts"/> by a known instance on a region (the collection, or else the resource's region) no folded
    /// access touched before.</summary>
    internal long NewRegion { get; set; }

    /// <summary>Those of <see cref="Firsts"/> by a known instance on a known region, where that instance had no access at that
    /// operation on that resource before.</summary>
    internal long NewSite { get; set; }

    /// <summary>Those of <see cref="Firsts"/> where the instance had accesses at the operation on the resource before, of other
    /// kinds only.</summary>
    internal long NewOperation { get; set; }

    /// <summary>Those of <see cref="Firsts"/> whose guards differ from the first folded access of the same instance, operation,
    /// resource and kind.</summary>
    internal long NewGuards { get; set; }

    /// <summary>Those of <see cref="Firsts"/> with the first such access's guards and another held protection.</summary>
    internal long NewHeld { get; set; }

    /// <summary>Those of <see cref="Firsts"/> with its guards and held protection and the other construction-locality.</summary>
    internal long NewLocal { get; set; }

    /// <summary>Those of <see cref="Firsts"/> that differ from the first such access in something else: freshness, labels, the term.</summary>
    internal long NewOther { get; set; }

    /// <summary>Those of <see cref="Firsts"/> on a region of one invocation of a root (<see cref="WholeProgram.INVOCATION_SCOPE"/>),
    /// whatever made them new.</summary>
    internal long NewRootScoped { get; set; }

    /// <summary>How many accesses of the execution model (<see cref="ExecutionAnalysis.Accesses"/>) the execution runs, where the
    /// counters are read.</summary>
    internal long ModelAccesses { get; set; }

    /// <summary>The work of binding the execution's tails to the calls that started them: the callers' frames made, the starting calls
    /// read, the references resolved in a tail frame and the references it names places for, each once, and each place it names
    /// (<c>ExecutionCollector.TailFrame</c>).</summary>
    internal long TailFrameWork { get; set; }

    /// <summary>The counters as the tail of the <c>execution:</c> report line.</summary>
    internal string Line() =>
        $"entries={Entries} visits={Visits} states={States} rows={Rows} keys={Keys} hits={Hits} emitted={Emitted} replaced={Replaced} " +
        $"skipped={Skipped} skippedKeys={SkippedKeys} skippedVisits={SkippedVisits} skippedWhole={SkippedWhole} " +
        $"walkMs={WalkMs} locksMs={LocksMs} dependenciesMs={DependenciesMs} emitMs={EmitMs} " +
        $"otherInstanceHits={OtherInstanceHits} constructionCopies={ConstructionCopies} firsts={Firsts} " +
        $"firstsFromConstructions={FirstsFromConstructions} newInstance={NewInstance} newRegion={NewRegion} newSite={NewSite} " +
        $"newOperation={NewOperation} newGuards={NewGuards} newHeld={NewHeld} newLocal={NewLocal} newOther={NewOther} " +
        $"newRootScoped={NewRootScoped} modelAccesses={ModelAccesses} tailFrameWork={TailFrameWork}";
}

/// <summary>
/// Collects every access each execution runs, breadth-first from its entries over the heap's call edges, with whether the object it
/// touches is under construction there (the construction analysis of ADR 0017, ADR 0018), the locks it must hold (a must-dataflow over
/// its incoming edges), and the loads its stores depend on across calls and capture cells, so a lost update is one read-modify-write
/// access (R10).
/// </summary>
public static partial class InterproceduralAccesses
{
    private const int TOP_CALLEES = 20;
    private const string CONSTRUCTION_PROVIDER = "construction";

    /// <summary>The reason of the edge an enumeration runs an iterator's body by (ADR 0011).</summary>
    private const string ITERATOR_ENUMERATION = "iterator-enumeration";

    /// <summary>The environment variable a run sets to walk the executions on several workers (ADR 0040).</summary>
    private const string WORKERS_VARIABLE = "CH_ACCESS_WORKERS";

    /// <summary>How many workers a run asks for in <c>CH_ACCESS_WORKERS</c> (ADR 0040): one unless it names a larger number.</summary>
    public static int ConfiguredWorkers { get; } =
        int.TryParse(Environment.GetEnvironmentVariable(WORKERS_VARIABLE), out var workers) && workers > 1 ? workers : 1;

    /// <summary>Collects the accesses every execution of a scope runs, and what the scope's analysis covered.</summary>
    /// <param name="input">The scope, its solved heap and its executions.</param>
    /// <param name="cancellationToken">Cancels the collection at its next check, between executions or within one; the cancellation
    /// reports how many executions the collection got through and how many accesses it had.</param>
    // bounded: the same-named call delegates once per execution to a distinct collector; it never recurses into this method.
    public static InterproceduralCollection Collect(InterproceduralInput input, CancellationToken cancellationToken)
    {
        // Each access is recorded once with the runs of the executions that make it so (ADR 0038).
        var folding = new AccessFolding();
        var collected = 0;
        try
        {
            WorkCancellation.Check();
            var unproven = new HashSet<(string Body, int Operation)>();
            var folded = new HashSet<(string Body, int Operation)>();
            var unresolved = new HashSet<(string Body, int Operation)>();
            var filled = new HashSet<string>(StringComparer.Ordinal);
            var graph = new WalkGraph(input);
            var discoveries = Discoveries(input, graph);
            var holders = new Lazy<IReadOnlyDictionary<string, CollectionHolder>>(() => Holders(input));
            var slotFields = new Lazy<IReadOnlyDictionary<string, IrFieldRef>>(() => SlotFields(input));
            // One reach serves both searches for gaps and the collectors. Its walks run only in the searches, before the walk of the
            // executions and after the fold; a collector asks it only for starts and library fields, which write nothing of it (ADR 0040).
            var reach = new UnknownCalls.Reach(input.Scope, input.Heap);
            // The gaps come first: a lock whose identity is a gap's result is a check that gap decides on every access holding it (R6).
            var gaps = SemanticGaps.Find(input, reach: reach);
            // The census of ADR 0042 is counted only where the counters are read.
            var modelAccesses = DiagnosticCheckpoint.IsOn || input.Counted is not null ? ModelAccesses(input.Executions) : null;
            DiagnosticCheckpoint.Reach($"gaps:{input.Scope.ScopeId}", collect: true,
                                       () => [$"gaps={gaps.Count} regions={gaps.Sum(gap => (long)gap.Regions)} callSites={gaps.Sum(gap => (long)gap.CallSites)} " +
                                              $"executionAccesses={input.Executions.Accesses.Count} " +
                                              // Each access of the execution model with each execution that runs it: what the collection
                                              // will fold at the least, known before it starts (ADR 0041).
                                              $"executionAccessExecutions={input.Executions.Accesses.Sum(access => (long)access.Executions.Count)}",
                                              ModelAccessBuckets(input.Executions.Executions, modelAccesses!)]);
            var origins = new GapOrigins(input.Heap, gaps);
            // What an unresolved call may do is made where it stands, as its unknown effect (R1); a locator has none.
            var unknownCalls = UnknownCalls.Of(input.Scope, input.Heap).Where(call => !call.IsLocator)
                                           .GroupBy(call => call.Instance.Id, StringComparer.Ordinal)
                                           .ToDictionary(group => group.Key, group => (IReadOnlyList<UnknownCall>)group.ToArray(), StringComparer.Ordinal);
            var freshness = new HandedFreshness(input.Scope, input.Heap, input.Executions);
            var admission = input.Scope.Reachable.Admission;
            var libraryInternal = admission is null ? null : new LibraryInternalObjects(input.Heap, admission);
            var workHosts = WorkHosts(input, unknownCalls);
            // The collectors share one pool, on one worker or several: the accesses of every execution restate the same texts.
            var strings = new StringPool();
            // What binds a container object is the same in every execution that touches it (issue 443).
            var bindingEvidence = new ConcurrentDictionary<HeapRegion, IReadOnlyList<BindingEvidence>>(ReferenceEqualityComparer.Instance);
            // So are the resources an access names and the steps, labels and checks of its accesses (issue 454).
            var shares = new CollectorShares();
            var census = modelAccesses is null ? null : new FoldCensus(shares.Numbers, modelAccesses);
            var executionCheckpoint = $"execution:{input.Scope.ScopeId}";
            var executions = input.Executions.Executions;

            // The unknown enumeration of a library sequence enumerates it even where no body of its own runs there (R5), and an
            // execution running work without a body makes its unresolved call though it runs no body (question 145). An execution
            // the input's filter refuses is not walked. Whether it has entries is asked last, as the loop asks it.
            bool Walks(ExecutionInstance execution, Func<bool> entered) =>
                !input.Executions.IsInert(execution.Id) && (input.Collects is null || input.Collects(execution.Id)) &&
                (entered() ||
                 execution is { Kind: ExecutionKind.UnknownEnumeration, Subject: { } subject } && input.Heap.LibrarySequences.ContainsKey(subject) ||
                 workHosts.Contains(execution.Id));

            ExecutionCollector CollectorOf(ExecutionInstance execution, IReadOnlyList<ExecutionEntry> entries, CancellationToken token) =>
                new(input, execution, entries, graph, discoveries, holders, slotFields, origins, unknownCalls, reach, freshness, libraryInternal,
                    strings, bindingEvidence, shares, token);

            // The fold takes the executions in their order whatever walked them, so every access keeps its executions and positions.
            void Fold(int at, ExecutionCollector collector, IReadOnlyList<Access> accesses, long milliseconds)
            {
                folding.Add(accesses, at, census?.Firsts);
                unproven.UnionWith(collector.UnprovenReferences);
                folded.UnionWith(collector.FoldedReferences);
                unresolved.UnionWith(collector.UnresolvedBases);
                filled.UnionWith(collector.UnseenFilled);
                census?.Count(executions[at].Id, collector.Counters, collector.MadeFromConstructions);
                input.Counted?.Invoke(executions[at].Id, collector.Counters);
                DiagnosticCheckpoint.Reach(executionCheckpoint, collect: false,
                                           () => [$"n={at + 1}/{executions.Count} execution={executions[at].Id} accesses={accesses.Count} ms={milliseconds} " +
                                                  collector.Counters.Line()]);
            }

            if (input.Workers <= 1 && !input.ThroughWorkers)
            {
                for (var at = 0; at < executions.Count; at++)
                {
                    WorkCancellation.Check();
                    cancellationToken.ThrowIfCancellationRequested();
                    var execution = executions[at];
                    IReadOnlyList<ExecutionEntry>? entries = null;
                    if (Walks(execution, () => input.Executions.Entries.TryGetValue(execution.Id, out entries)))
                    {
                        var clock = Stopwatch.StartNew();
                        var collector = CollectorOf(execution, entries ?? [], cancellationToken);
                        var made = collector.Collect();
                        Fold(at, collector, made, clock.ElapsedMilliseconds);
                    }

                    collected++;
                }
            }
            else
            {
                // Only whether an execution is walked is decided ahead: its entries are made when a worker takes it, since the model
                // makes an entry list anew on every request and keeps none (ADR 0039), and they go when the fold has taken it.
                CollectOnWorkers(executions, Math.Max(1, input.Workers),
                                 execution => Walks(execution, () => input.Executions.Entries.ContainsKey(execution.Id)),
                                 execution => input.Executions.Entries.TryGetValue(execution.Id, out var entries) ? entries : [], CollectorOf, Fold,
                                 () => collected++, input.EntryListsHeld, cancellationToken);
            }

            var accesses = folding.Accesses();
            DiagnosticCheckpoint.Reach($"accesses-end:{input.Scope.ScopeId}", collect: true,
                                       () => [$"accesses={folding.Count} accessExecutions={folding.ExecutionCount} workers={input.Workers}"]);
            // The gaps are the same calls now; their materiality counts what the unknown executions of their delegates touched (R4).
            return new InterproceduralCollection(new AccessExecutionList([accesses]),
                                                 Coverage(input, accesses, unproven, folded, unresolved, SemanticGaps.Find(input, accesses, reach)))
            {
                Folded = accesses,
                UnseenFilledStorage = filled
            };
        }
        catch (OperationCanceledException error)
        {
            throw new EngineStageCancelledException("accesses", new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["executions"] = collected,
                ["accesses"] = folding.Count,
                ["accessExecutions"] = folding.ExecutionCount
            }, cancellationToken, error);
        }
    }

    /// <summary>The lower bounds of the buckets the census counts executions in by their accesses of the execution model.</summary>
    private static readonly long[] MODEL_ACCESS_BUCKETS = [0, 1, 1_000, 10_000, 100_000, 1_000_000];

    /// <summary>How many accesses of the execution model each execution runs, by execution id (ADR 0042, step 1): the model gives
    /// equal sets one object, so each distinct set is counted once with how many accesses have it.</summary>
    /// <param name="executions">The scope's execution model.</param>
    private static Dictionary<string, long> ModelAccesses(ExecutionAnalysis executions)
    {
        var accessesBySet = new Dictionary<ExecutionSet, long>(ReferenceEqualityComparer.Instance);
        foreach (var access in executions.Accesses)
        {
            WorkCancellation.Check();
            accessesBySet[access.Executions] = accessesBySet.GetValueOrDefault(access.Executions) + 1;
        }

        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (set, accesses) in accessesBySet)
        {
            WorkCancellation.Check();
            foreach (var execution in set.Unordered())
            {
                WorkCancellation.Check();
                counts[execution] = counts.GetValueOrDefault(execution) + accesses;
            }
        }

        return counts;
    }

    /// <summary>How many of the scope's executions run how many accesses of the execution model, by <see cref="MODEL_ACCESS_BUCKETS"/>:
    /// the line of the <c>gaps:</c> checkpoint that says, before collection, how many executions are heavy.</summary>
    /// <param name="executions">The scope's executions.</param>
    /// <param name="modelAccesses">The accesses of the model each execution runs (<see cref="ModelAccesses"/>).</param>
    private static string ModelAccessBuckets(IReadOnlyList<ExecutionInstance> executions, IReadOnlyDictionary<string, long> modelAccesses)
    {
        var counts = new long[MODEL_ACCESS_BUCKETS.Length];
        foreach (var execution in executions)
        {
            WorkCancellation.Check();
            var accesses = modelAccesses.GetValueOrDefault(execution.Id);
            counts[Array.FindLastIndex(MODEL_ACCESS_BUCKETS, bound => bound <= accesses)]++;
        }

        return $"modelAccessBuckets={string.Join(",", MODEL_ACCESS_BUCKETS.Select((bound, at) => $"{bound}:{counts[at]}"))}";
    }

    /// <summary>What the fold counts of each execution's new accesses for the census of ADR 0042, step 1: the folded accesses the
    /// execution is the first to make, and what made each of them new, against every access folded before it. Kept by the coordinator
    /// alone and only where the counters are read; nothing it holds reaches the collection.</summary>
    /// <param name="numbers">The scope's numbers, for an access's instance and resource key.</param>
    /// <param name="modelAccesses">The accesses of the execution model each execution runs (<see cref="ModelAccesses"/>).</param>
    internal sealed class FoldCensus(TextNumbers numbers, IReadOnlyDictionary<string, long> modelAccesses)
    {
        private readonly HashSet<string> _instances = new(StringComparer.Ordinal);
        private readonly HashSet<string> _regions = new(StringComparer.Ordinal);
        private readonly HashSet<(int Instance, int Operation, ResourceKey Resource)> _sites = [];
        private readonly Dictionary<SiteKind, Access> _firstOfKind = [];

        /// <summary>An instance's operation on a resource with what it does there: the first folded access of each is what a later new
        /// one is compared with.</summary>
        /// <param name="Instance">The number of the instance.</param>
        /// <param name="Operation">The operation.</param>
        /// <param name="Resource">The key of the resource (<see cref="AccessResource.KeyIn"/>).</param>
        /// <param name="Kind">What the access does to the resource.</param>
        private readonly record struct SiteKind(int Instance, int Operation, ResourceKey Resource, AccessOperation Kind);

        /// <summary>The accesses the fold of the current execution found new, in order; <see cref="Count"/> empties it.</summary>
        internal List<Access> Firsts { get; } = [];

        /// <summary>Counts the current execution's new accesses into its counters, each against every access the fold met before it,
        /// and the execution's accesses of the model.</summary>
        /// <param name="execution">The execution's id.</param>
        /// <param name="counters">The counters of its collection, which get the census.</param>
        /// <param name="fromConstructions">The accesses of the execution that visits from a construction entry made, by reference; null
        /// where they were not told apart.</param>
        internal void Count(string execution, CollectionCounters counters, IReadOnlySet<Access>? fromConstructions)
        {
            counters.Firsts = Firsts.Count;
            counters.ModelAccesses = modelAccesses.GetValueOrDefault(execution);
            foreach (var access in Firsts)
            {
                WorkCancellation.Check();
                if (fromConstructions?.Contains(access) == true)
                    counters.FirstsFromConstructions++;
                var resource = access.Resource;
                var region = resource.CollectionId ?? resource.RegionId ?? resource.Region;
                if (region.Contains(WholeProgram.INVOCATION_SCOPE, StringComparison.Ordinal))
                    counters.NewRootScoped++;
                var instance = numbers.Of(access.InstanceId);
                var key = resource.KeyIn(numbers);
                var site = (instance, access.OperationId, key);
                var kind = new SiteKind(instance, access.OperationId, key, access.Operation);
                if (!_instances.Contains(access.InstanceId))
                    counters.NewInstance++;
                else if (!_regions.Contains(region))
                    counters.NewRegion++;
                else if (!_sites.Contains(site))
                    counters.NewSite++;
                else if (!_firstOfKind.TryGetValue(kind, out var first))
                    counters.NewOperation++;
                else if (!first.Conditions.SequenceEqual(access.Conditions))
                    counters.NewGuards++;
                else if (!AccessFolding.AccessKey.SameProtections(first, access))
                    counters.NewHeld++;
                else if (first.IsConstructionLocal != access.IsConstructionLocal)
                    counters.NewLocal++;
                else
                    counters.NewOther++;
                _instances.Add(access.InstanceId);
                _regions.Add(region);
                _sites.Add(site);
                _firstOfKind.TryAdd(kind, access);
            }

            Firsts.Clear();
        }
    }

    /// <summary>What a worker leaves for the fold about one execution (ADR 0040).</summary>
    private sealed class WorkerSlot
    {
        /// <summary>Set once the worker is done with the execution, walked, skipped or failed.</summary>
        internal ManualResetEventSlim Done { get; } = new();

        /// <summary>The execution's collector, for what it learned besides its accesses; null when it was not walked.</summary>
        internal ExecutionCollector? Collector { get; set; }

        /// <summary>The execution's accesses, in the order its collector made them.</summary>
        internal IReadOnlyList<Access> Accesses { get; set; } = [];

        /// <summary>How long the walk took.</summary>
        internal long Milliseconds { get; set; }

        /// <summary>What the walk threw, if it failed.</summary>
        internal Exception? Error { get; set; }

        /// <summary>Whether the worker made the execution's entries, which the slot holds through its collector until the fold.</summary>
        internal bool HeldEntries { get; set; }
    }

    /// <summary>Walks the executions on several workers and folds each one's accesses in the executions' order (ADR 0040). The workers
    /// take the executions in order and run at most two executions each ahead of the fold. The fold, on the calling thread, waits for
    /// each execution in turn, so it sees the same accesses in the same order as one worker. An execution whose walk failed stops the
    /// collection when the fold reaches it: the workers are cancelled and joined, and its exception is thrown, so the failure reported
    /// is the earliest in collection order whatever the timing. An execution's entries are made when its worker takes it and held
    /// until the fold has taken it, so no more executions' entries are alive at once than the window lets workers take.</summary>
    /// <param name="executions">The scope's executions, in collection order.</param>
    /// <param name="workers">How many workers walk them: more than one, or one when a test asks for this path.</param>
    /// <param name="walks">Whether an execution is walked, decided ahead on the calling thread without making its entries.</param>
    /// <param name="entriesOf">An execution's entries, made on the worker that walks it.</param>
    /// <param name="collectorOf">A collector for an execution from its entries, cancelled by the token it is given.</param>
    /// <param name="fold">Folds a walked execution, by its index, with its collector and accesses and how long its walk took.</param>
    /// <param name="passed">Counts an execution the fold has passed, walked or not.</param>
    /// <param name="entryListsHeld">Told, each time a worker makes an execution's entries, how many executions' entries the workers and
    /// the fold hold then; null for no one.</param>
    /// <param name="cancellationToken">Cancels the collection, every worker with it.</param>
    private static void CollectOnWorkers(IReadOnlyList<ExecutionInstance> executions, int workers, Func<ExecutionInstance, bool> walks,
                                         Func<ExecutionInstance, IReadOnlyList<ExecutionEntry>> entriesOf,
                                         Func<ExecutionInstance, IReadOnlyList<ExecutionEntry>, CancellationToken, ExecutionCollector> collectorOf,
                                         Action<int, ExecutionCollector, IReadOnlyList<Access>, long> fold, Action passed,
                                         Action<int>? entryListsHeld, CancellationToken cancellationToken)
    {
        var count = executions.Count;
        var walked = new bool[count];
        var slots = new WorkerSlot?[count];
        for (var at = 0; at < count; at++)
        {
            WorkCancellation.Check();
            walked[at] = walks(executions[at]);
            slots[at] = new WorkerSlot();
        }

        var held = 0;

        // The stop follows the collection's token and the work's own, so a cancellation of either reaches a fold waiting on a worker.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, WorkCancellation.Token);
        using var window = new SemaphoreSlim(2 * workers);
        var next = -1;
        var threads = new Thread[workers];
        // bounded: starts one thread per worker.
        for (var at = 0; at < workers; at++)
        {
            threads[at] = new Thread(Work) { Name = $"ch-collect-{at + 1}", IsBackground = true };
            threads[at].Start();
        }

        try
        {
            for (var at = 0; at < count; at++)
            {
                WorkCancellation.Check();
                cancellationToken.ThrowIfCancellationRequested();
                var slot = slots[at]!;
                slot.Done.Wait(stop.Token);
                slots[at] = null;
                slot.Done.Dispose();
                if (slot.Error is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(slot.Error);
                if (slot.Collector is not null)
                    fold(at, slot.Collector, slot.Accesses, slot.Milliseconds);
                // The slot was the last to hold the collector, and with it the execution's entries.
                if (slot.HeldEntries)
                    Interlocked.Decrement(ref held);
                passed();
                window.Release();
            }
        }
        finally
        {
            stop.Cancel();
            // bounded: joins one thread per worker.
            foreach (var thread in threads)
                thread.Join();
            // bounded: disposes what the fold did not reach, at most one event per execution.
            foreach (var slot in slots)
                slot?.Done.Dispose();
        }

        // A worker takes the next execution once the window lets it, and runs in the collection's cancellation, linked to the stop.
        void Work()
        {
            using var frame = WorkCancellation.Enter(stop.Token);
            try
            {
                while (true)
                {
                    WorkCancellation.Check();
                    window.Wait(stop.Token);
                    var at = Interlocked.Increment(ref next);
                    if (at >= count)
                        return;
                    var slot = slots[at]!;
                    try
                    {
                        if (walked[at])
                        {
                            var clock = Stopwatch.StartNew();
                            var entries = entriesOf(executions[at]);
                            slot.HeldEntries = true;
                            entryListsHeld?.Invoke(Interlocked.Increment(ref held));
                            var collector = collectorOf(executions[at], entries, stop.Token);
                            slot.Accesses = collector.Collect();
                            slot.Collector = collector;
                            slot.Milliseconds = clock.ElapsedMilliseconds;
                        }
                    }
                    catch (Exception error)
                    {
                        slot.Error = error;
                    }
                    finally
                    {
                        slot.Done.Set();
                    }

                    // A walk the cancellation stopped ends the worker there: it has made its one check after the cancellation.
                    if (slot.Error is OperationCanceledException && stop.IsCancellationRequested)
                        return;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // The fold has stopped the workers: it is done, or it has an exception to throw.
            }
        }
    }

    /// <summary>The executions running work without a body: those whose work sites start one, and the unknown execution of a handed
    /// delegate without a body (question 145).</summary>
    /// <param name="input">The scope, its solved heap and its executions.</param>
    /// <param name="unknownCalls">The unresolved calls, by the instance making them.</param>
    private static HashSet<string> WorkHosts(InterproceduralInput input, IReadOnlyDictionary<string, IReadOnlyList<UnknownCall>> unknownCalls)
    {
        var work = unknownCalls.Values.SelectMany(calls => calls).Where(call => call.Work is not null).ToArray();
        var sites = work.Where(call => call.Work!.Kind != UnresolvedWorkKind.Handoff).Select(call => (call.Instance.Id, call.OperationId)).ToHashSet();
        return input.Executions.WorkSites.Where(pair => pair.Value.Overlaps(sites)).Select(pair => pair.Key)
                    .Concat(work.Where(call => call.Work!.Kind == UnresolvedWorkKind.Handoff)
                                .Select(call => ExecutionModel.UnknownDelegateCallId(call.Work!.DelegateRegion!)))
                    .ToHashSet(StringComparer.Ordinal);
    }

    private static InterproceduralCoverage Coverage(InterproceduralInput input, IReadOnlyList<Access> accesses,
                                                    IReadOnlySet<(string Body, int Operation)> unproven,
                                                    IReadOnlySet<(string Body, int Operation)> folded,
                                                    IReadOnlySet<(string Body, int Operation)> unresolved, IReadOnlyList<SemanticGap> gaps)
    {
        var heap = input.Heap;
        var summaries = heap.Instances.Values.GroupBy(instance => instance.BodyId, StringComparer.Ordinal)
                            .Select(group => group.First().Summary)
                            .ToArray();
        // A known call leaves the opaque list only here: it is counted apart and named nowhere as opaque (R1, R5).
        var opaque = summaries.SelectMany(summary => summary.OpaqueCalls.Where(call => !call.IsKnown).Select(call => (summary.BodyId, Call: call)))
                              .ToArray();
        var knownBuiltIn = summaries.Sum(summary => summary.OpaqueCalls.Count(call => call.IsKnown && call.Library?.Layer == IrModelLayer.BuiltIn));
        var knownProject = summaries.Sum(summary => summary.OpaqueCalls.Count(call => call.IsKnown && call.Library?.Layer == IrModelLayer.Project));
        var knownGenerated = summaries.Sum(summary => summary.OpaqueCalls.Count(call => call.IsKnown && call.Library?.Layer == IrModelLayer.Generated));
        var reachedMembers = input.Scope.Reachable.Members.Select(member => member.MemberId).ToHashSet(StringComparer.Ordinal);
        var memberOf = input.Scope.Program.Methods.SelectMany(method => method.NestedBodyIds.Select(nested => (Nested: nested, method.MethodId)))
                            .GroupBy(pair => pair.Nested, StringComparer.Ordinal)
                            .ToDictionary(group => group.Key, group => group.First().MethodId, StringComparer.Ordinal);
        // A supported factory registration's delegate runs as its region's construction, so it is not handed to an opaque call.
        var factorySites = input.Scope.DiIndex.Registrations
                                .Where(registration => registration is { IsSupported: true, Form: DiRegistrationForm.Factory, BodyId: not null, OperationId: not null })
                                .Select(registration => (registration.BodyId!, registration.OperationId!.Value))
                                .ToHashSet();
        var decided = DecidedCounts(input);
        var accessed = accesses.Select(access => (access.BodyId, access.OperationId)).ToHashSet();
        knownBuiltIn += decided.KnownBuiltIn;
        knownProject += decided.KnownProject;
        knownGenerated += decided.KnownGenerated;
        var counters = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [CoverageCounters.REACHABLE_BODIES] = heap.ReachableBodies.Count,
            [CoverageCounters.UNSUPPORTED_OPERATION] = input.Scope.Reachable.Bodies
                .Where(pair => heap.ReachableBodies.Contains(pair.Key))
                .Sum(pair => pair.Value.Blocks.SelectMany(block => block.Operations)
                                           .Count(operation => operation is IrUnknownOperation { Reason: "unsupported" })),
            [CoverageCounters.SCC_BUDGET_EXCEEDED] = heap.Counters.GetValueOrDefault(HeapCounters.SCC_BUDGET_EXCEEDED),
            [CoverageCounters.OPAQUE_CALL] = opaque.Length + decided.Opaque,
            [CoverageCounters.KNOWN_CALL] = knownBuiltIn + knownProject + knownGenerated,
            [CoverageCounters.KNOWN_CALL_BUILT_IN] = knownBuiltIn,
            [CoverageCounters.KNOWN_CALL_PROJECT] = knownProject,
            [CoverageCounters.KNOWN_CALL_GENERATED] = knownGenerated,
            // The run's generation and the pairs its models removed are known to whoever runs the scope, not to its collection.
            [CoverageCounters.GENERATED_IN_RUN] = 0,
            [CoverageCounters.PAIRS_REMOVED_GENERATED] = 0,
            [CoverageCounters.OPAQUE_BY_PROJECT] = opaque.Count(item => item.Call.Library is { DeclaredOpaque: true, Layer: IrModelLayer.Project }) + decided.OpaqueByProject,
            [CoverageCounters.OPAQUE_BY_BUILT_IN] = opaque.Count(item => item.Call.Library is { DeclaredOpaque: true, Layer: IrModelLayer.BuiltIn }) + decided.OpaqueByBuiltIn,
            [CoverageCounters.MODEL_ENTRY_REJECTED] = 0,
            [CoverageCounters.OUT_OF_RANGE_CALL] = opaque.Count(item => item.Call.Library is { InRange: false, DeclaredOpaque: false }) + decided.OutOfRange,
            // The delegates handed to opaque calls, not the calls: one creation passed to two calls is one delegate. A factory
            // `GetOrAdd` or `AddOrUpdate` runs where it is called is handed to no opaque call (R11).
            [CoverageCounters.DELEGATE_TO_OPAQUE] = opaque.Where(item => !factorySites.Contains((memberOf.GetValueOrDefault(item.BodyId) ?? item.BodyId, item.Call.OperationId)) &&
                                                                         !RunsFactories(item.Call.Collection))
                                                          .SelectMany(item => item.Call.Delegates.Select(delegateValue => (item.BodyId, delegateValue)))
                                                          .Distinct()
                                                          .Count(),
            // What a collection member puts into its collection is no element operation: this counts those on arrays alone.
            [CoverageCounters.ELEMENT_OPERATION] = summaries.Sum(summary => summary.Elements.Count(element => !element.IsCollection)) + decided.Element,
            // Unsupported registrations whose holding member the reachable set reaches.
            [CoverageCounters.UNANALYSED_REGISTRATION] = input.Scope.DiIndex.Registrations
                                                              .Count(registration => !registration.IsSupported && registration.BodyId is { } member &&
                                                                                     reachedMembers.Contains(member)),
            [CoverageCounters.UNRESOLVED_LOCATOR] = heap.UnresolvedLocators.Count,
            // A reference operation counts once one place it may reach is unproven, whatever else it reaches; one that reaches
            // nothing at all counts too. The read a read-modify-write through the reference folds into its write is that write's,
            // as is a read through any route folded into a write that depends on it (R1), and an element operation on a collection
            // no caller reads from a field is on no resource at all.
            [CoverageCounters.UNPROVEN_REFERENCE] = summaries.Sum(summary =>
                summary.ReferenceAccesses.Count(reference => unproven.Contains((summary.BodyId, reference.OperationId)) ||
                                                             !reference.IsCollectionElement &&
                                                             !summary.ReferenceAccesses.Any(store => store.ReadModifyWriteOf == reference.OperationId) &&
                                                             !folded.Contains((summary.BodyId, reference.OperationId)) &&
                                                             !accessed.Contains((summary.BodyId, reference.OperationId))) +
                summary.OpaqueCalls.Where(call => !call.IsKnown).Sum(call => call.Arguments.Count(argument => argument.References.Count != 0)) +
                // A known call's arguments are no reference but for a slice handed over ready whose storage nothing proves (R3, R5).
                summary.ArgumentEffects.Select(effect => effect.OperationId).Distinct().Count(operation => unproven.Contains((summary.BodyId, operation)))),
            // The operations, by body, that lost an access because its base resolved to no region (R6).
            [CoverageCounters.UNRESOLVED_BASE] = unresolved.Count,
            [CoverageCounters.NO_RECEIVER_OBJECT] = heap.Counters.GetValueOrDefault(HeapCounters.NO_RECEIVER_OBJECT),
            [CoverageCounters.MERGED_CONTEXT] = heap.Counters.GetValueOrDefault(HeapCounters.MERGED_CONTEXT),
            [CoverageCounters.WILDCARD_ACCESS] = accesses.Where(access => access.Resource.IsWildcard)
                                                         .Select(access => (access.BodyId, access.OperationId)).Distinct().Count(),
            [CoverageCounters.SEMANTIC_GAP] = gaps.Count
        };
        var ordering = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [OrderingCounters.SPAWN_SITES] = input.Executions.SpawnSites.Count,
            [OrderingCounters.UNPROVEN_JOINS] = input.Executions.UnprovenJoins.Count,
            [OrderingCounters.TIMERS_DISABLED] = input.Executions.Counters.GetValueOrDefault(OrderingCounters.TIMERS_DISABLED),
            [OrderingCounters.TIMERS_ONE_SHOT] = input.Executions.Counters.GetValueOrDefault(OrderingCounters.TIMERS_ONE_SHOT),
            [OrderingCounters.TIMERS_PERIODIC] = input.Executions.Counters.GetValueOrDefault(OrderingCounters.TIMERS_PERIODIC)
        };
        var topCallees = opaque.GroupBy(item => item.Call.Callee, StringComparer.Ordinal)
                               .Select(group => (Callee: group.Key, Count: group.Count()))
                               .OrderByDescending(item => item.Count)
                               .ThenBy(item => item.Callee, StringComparer.Ordinal)
                               .Take(TOP_CALLEES)
                               .ToArray();
        return new InterproceduralCoverage(input.Scope.ScopeId, counters, topCallees, heap.LoweredNotReached, input.Scope.Reachable.Unreached)
        {
            Ordering = ordering,
            SpawnSites = input.Executions.SpawnSites,
            TimerSites = input.Executions.TimerSites,
            UnprovenJoins = input.Executions.UnprovenJoins,
            Gaps = gaps
        };
    }

    /// <summary>
    /// What calls through an interface add to the counters, so that a decided call counts as its direct equivalent does (R4, R5): on an
    /// object a member of the table decides, as the opaque call a direct call of that member is; on an array's element, as the element
    /// operation the same code on the array is. An opaque call already counts once, and counts as an element operation instead where
    /// every object it is on is an array's element; a dispatch counts an opaque call where some object is decided as a member of the
    /// table, and an element operation where some is an array's element.
    /// </summary>
    /// <param name="input">The scope and solved heap whose interface calls are counted.</param>
    private static DecidedCount DecidedCounts(InterproceduralInput input)
    {
        var heap = input.Heap;
        var (opaque, element) = (0, 0);
        var (knownBuiltIn, knownProject, opaqueByProject, outOfRange) = (0, 0, 0, 0);
        var (knownGenerated, opaqueByBuiltIn) = (0, 0);
        foreach (var group in heap.Instances.Values.GroupBy(instance => instance.BodyId, StringComparer.Ordinal))
        {
            WorkCancellation.Check();
            var instances = group.ToArray();
            var summary = instances[0].Summary;
            foreach (var call in summary.OpaqueCalls.Where(call => !call.IsKnown && call.Implementations.Count != 0))
            {
                WorkCancellation.Check();
                var (table, elements, other) = Decided(call.Receivers, call.Implementations, null);
                if (!table && !other)
                    opaque--;
                if (elements)
                    element++;
            }

            foreach (var call in summary.Calls.Where(call => call.Implementations.Count != 0))
            {
                WorkCancellation.Check();
                var (table, elements, _) = Decided(call.Receivers, call.Implementations, call.Target);
                if (table)
                    opaque++;
                if (elements)
                    element++;
            }

            // Whether some object is decided as a member of the table, as an array's element, or otherwise — undecided, or a member of an
            // array that is no element.
            (bool Table, bool Elements, bool Other) Decided(IReadOnlySet<AbstractValue> receivers, IReadOnlyList<IrImplementation> implementations,
                                                            string? method)
            {
                var regions = instances.SelectMany(instance => receivers.SelectMany(value => heap.Resolve(instance.Id, value)))
                                       .Distinct(StringComparer.Ordinal)
                                       .ToArray();
                var (table, elements, other) = (false, false, regions.Length == 0);
                var (projectedBuiltIn, projectedProject, projectedOpaque, projectedOutOfRange) = (false, false, false, false);
                var (projectedGenerated, projectedBuiltInOpaque) = (false, false);
                foreach (var region in regions)
                {
                    WorkCancellation.Check();
                    var kind = CollectionObjects.KindOf(heap.Regions[region], input.Scope.Program, input.Scope.Summaries, method, summary.BodyId);
                    var implementation = implementations.FirstOrDefault(candidate => candidate.Kind == kind);
                    if (implementation?.Library is { } library)
                    {
                        if (library is { InRange: true, DeclaredOpaque: false })
                        {
                            if (library.Layer == IrModelLayer.Project) projectedProject = true;
                            else if (library.Layer == IrModelLayer.Generated) projectedGenerated = true;
                            else projectedBuiltIn = true;
                        }
                        else
                        {
                            other = true;
                            projectedOpaque |= library is { DeclaredOpaque: true, Layer: IrModelLayer.Project };
                            projectedBuiltInOpaque |= library is { DeclaredOpaque: true, Layer: IrModelLayer.BuiltIn };
                            projectedOutOfRange |= library is { InRange: false, DeclaredOpaque: false };
                        }
                        continue;
                    }
                    var member = CollectionObjects.Decision(implementations, kind)?.Member;
                    if (member is null)
                    {
                        // A dispatch to a body of the run's own counts as that call, and no unresolved object is counted here.
                        other |= method is null;
                    }
                    else if (!member.Member.StartsWith(ARRAY_MEMBER, StringComparison.Ordinal))
                        table = true;
                    else if (member is { KeyArgument: not null } && member.Member is $"{ARRAY_MEMBER}get_Item" or $"{ARRAY_MEMBER}set_Item")
                        elements = true;
                    else
                        other = true;
                }

                knownBuiltIn += projectedBuiltIn ? 1 : 0;
                knownProject += projectedProject ? 1 : 0;
                knownGenerated += projectedGenerated ? 1 : 0;
                opaqueByProject += projectedOpaque ? 1 : 0;
                opaqueByBuiltIn += projectedBuiltInOpaque ? 1 : 0;
                outOfRange += projectedOutOfRange ? 1 : 0;
                return (table, elements, other);
            }
        }

        return new DecidedCount(opaque, element, knownBuiltIn, knownProject, knownGenerated, opaqueByProject, opaqueByBuiltIn, outOfRange);
    }

    /// <summary>What calls through an interface add to the coverage counters (<see cref="DecidedCounts"/>).</summary>
    /// <param name="Opaque">The opaque calls a dispatch adds, or takes away where every object is decided another way.</param>
    /// <param name="Element">The element operations a dispatch on an array's element adds.</param>
    /// <param name="KnownBuiltIn">The known calls a built-in library model describes.</param>
    /// <param name="KnownProject">The known calls a project library model describes.</param>
    /// <param name="KnownGenerated">The known calls a generated library model describes.</param>
    /// <param name="OpaqueByProject">The opaque calls whose member a project model declares opaque.</param>
    /// <param name="OpaqueByBuiltIn">The opaque calls the built-in layer leaves opaque: a failed member of a census.</param>
    /// <param name="OutOfRange">The opaque calls of a member a built-in model describes at a version outside its range.</param>
    private readonly record struct DecidedCount(int Opaque, int Element, int KnownBuiltIn, int KnownProject, int KnownGenerated, int OpaqueByProject,
                                                int OpaqueByBuiltIn, int OutOfRange);

    /// <summary>What a path of the walk reaches: an instance and the segment of its body it runs. Whether an object is under construction
    /// there is the construction analysis's to say, not the path's (ADR 0018).</summary>
    /// <param name="Instance">The instance.</param>
    /// <param name="Segment">The segment of its body.</param>
    private sealed record State(string Instance, BodySegment Segment);

    private sealed record PathNode(State State, PathNode? Parent, CallEdge? Edge)
    {
        /// <summary>The hash of the whole path, worked out once: a visit is looked up by its path, which would otherwise be hashed
        /// from the root every time.</summary>
        private int _hash;

        /// <summary>The guards of the calls the path came through, kept with the path once its collector has bound them
        /// (<c>ExecutionCollector.PathGuards</c>); they are no part of what makes two paths equal.</summary>
        internal Guards? Guards { get; set; }

        public bool Equals(PathNode? other)
        {
            WorkCancellation.Check();
            return ReferenceEquals(this, other) || other is not null && State == other.State && Edge == other.Edge && Equals(Parent, other.Parent);
        }

        public override int GetHashCode() => _hash != 0 ? _hash : _hash = HashCode.Combine(State, Parent, Edge) | 1;
    }

    /// <summary>The guards that hold where an access runs, or along a path, with the numbers of the keys that tell them apart:
    /// some guards of their own first, then the guards they stand under. An access's are its own guards and then its visit's
    /// path's; a path's are the guards of the call that entered the visit and then its caller's path's. The numbers are kept
    /// for every one, since the emission compares them on every visit; the guards are listed only where an access is emitted
    /// under them.</summary>
    /// <param name="first">The guards that come first.</param>
    /// <param name="rest">The guards they stand under, null for none.</param>
    /// <param name="keys">The numbers of the keys of all the guards, as bits.</param>
    private sealed class Guards(IReadOnlyList<PathPredicate> first, Guards? rest, ulong[] keys)
    {
        private readonly IReadOnlyList<PathPredicate> _first = first;
        private readonly Guards? _rest = rest;
        private IReadOnlyList<PathPredicate>? _conditions;

        /// <summary>The numbers of the keys of the guards, as bits, by which the emission tells two paths of one body apart.</summary>
        internal ulong[] Keys { get; } = keys;

        /// <summary>The guards in order, the first ones first: one list for every access emitted under them.</summary>
        internal IReadOnlyList<PathPredicate> Conditions => _conditions ??= Listed();

        private IReadOnlyList<PathPredicate> Listed()
        {
            var count = 0;
            for (var guards = this; guards is not null; guards = guards._rest)
            {
                WorkCancellation.Check();
                count += guards._first.Count;
            }

            if (count == 0)
                return [];
            var conditions = new List<PathPredicate>(count);
            for (var guards = this; guards is not null; guards = guards._rest)
            {
                WorkCancellation.Check();
                conditions.AddRange(guards._first);
            }

            return conditions;
        }
    }

    /// <summary><see cref="Capacity"/> is the count the lock object was constructed with, when it is a constant.</summary>
    /// <param name="Display">How the report names the lock object.</param>
    /// <param name="SingleObjectId">The one object the lock is, when it is a single object.</param>
    /// <param name="Acquisition">The source span of the acquisition.</param>
    /// <param name="Capacity">The constant count the lock object was constructed with, if any.</param>
    private sealed record LockInfo(string Display, string? SingleObjectId, SourceSpan Acquisition, int? Capacity)
    {
        /// <summary>The semantic gaps whose result the lock object may be: its identity is then theirs to decide (R6).</summary>
        public IReadOnlyList<GapOrigin> Gaps { get; init; } = [];
    }

    /// <summary>A lock held at an access: what the lock object is, plus the mechanism, the mode and the acquisition site the state
    /// holds it from. The site tells one lock section from the next, which is what protection across a whole span needs (R2).</summary>
    /// <param name="Display">How the report names the lock object.</param>
    /// <param name="SingleObjectId">The one object the lock is, when it is a single object.</param>
    /// <param name="Acquisition">The source span of the acquisition.</param>
    /// <param name="Primitive">The synchronization mechanism the lock is held by.</param>
    /// <param name="Mode">The mode the lock is held in.</param>
    /// <param name="Site">The acquisition site the state holds the lock from.</param>
    /// <param name="IsExclusive">Whether the lock is held exclusively.</param>
    private sealed record HeldProtectionInfo(string Display, string? SingleObjectId, SourceSpan Acquisition,
                                             IrSynchronizationPrimitive Primitive, IrLockMode Mode, string Site, bool IsExclusive)
    {
        /// <summary>The lock object as the must-hold analysis keys it, which is what asking whether the holding ever broke between
        /// two operations needs.</summary>
        public string Key { get; init; } = "";

        /// <inheritdoc cref="LockInfo.Gaps"/>
        public IReadOnlyList<GapOrigin> Gaps { get; init; } = [];
    }

    /// <summary>What a body does to primitives it does not both enter and leave: <see cref="Opened"/> are the entries it hands to its
    /// caller, <see cref="Closed"/> the exits it makes of a scope its caller opened (ADR 0009). <see cref="Returned"/> are the
    /// entries a caller that does not await an async body gets: what is held wherever the body may hand control back, at each
    /// <c>await</c> and at its end, so an entry its tail makes after the first <c>await</c> is not among them (TD-060a).</summary>
    /// <param name="Opened">The entries the body hands to its caller.</param>
    /// <param name="Closed">The exits the body makes of a scope its caller opened.</param>
    /// <param name="Returned">The entries held wherever an async body may hand control back to a caller that does not await it.</param>
    private sealed record LiftedLocks(IReadOnlyList<HeldLock> Opened, IReadOnlyList<HeldLock> Closed, IReadOnlyList<HeldLock> Returned)
    {
        internal static LiftedLocks None { get; } = new([], [], []);

        /// <summary>The locks the body may let go on some path without ever taking them itself — its caller's, whether or not it
        /// lets them go on every path the way <see cref="Closed"/> needs (R8).</summary>
        public IReadOnlyList<LockObject> MayRelease { get; init; } = [];
    }

    /// <summary>An edge the walk follows from an instance: a call edge, or a construction edge from the operation that triggered a
    /// construction to one of its instances; <see cref="Constructed"/> is the object or type the construction builds.</summary>
    /// <param name="OperationId">The call or triggering operation the step leaves from.</param>
    /// <param name="Edge">The edge to the callee or construction instance.</param>
    /// <param name="Constructed">The region or static type the construction builds; <see langword="null"/> for a plain call.</param>
    private sealed record Step(int OperationId, CallEdge Edge, string? Constructed);

    /// <summary>The shortest, then smallest, path from a root's entry to an instance: the instances along it, root first.</summary>
    /// <param name="RootId">The root whose walk found the path.</param>
    /// <param name="Instances">The instances along the path, the root's entry first.</param>
    private sealed record Discovery(string RootId, IReadOnlyList<string> Instances);

    /// <summary>The edges of the walk (R5): a body's calls and construction triggers in operation order, the entry (operation
    /// <c>-1</c>) first, and a call's callee instances or a trigger's construction instances in ascending instance id.</summary>
    /// <param name="input">The scope and solved heap whose call edges, triggers and constructions make the graph.</param>
    private sealed class WalkGraph(InterproceduralInput input)
    {
        private readonly HeapSolution _heap = input.Heap;
        private readonly Dictionary<string, List<CallEdge>> _edgesByCaller = input.Heap.ExecutionEdges.GroupBy(edge => edge.CallerInstance, StringComparer.Ordinal)
                                                                                .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        private readonly Dictionary<string, RegionTrigger[]> _triggers = input.Heap.RegionTriggers.GroupBy(trigger => trigger.InstanceId, StringComparer.Ordinal)
                                                                            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        private readonly Dictionary<string, RegionConstruction> _constructions = input.Heap.Constructions.ToDictionary(construction => construction.RegionId,
                                                                                                                       StringComparer.Ordinal);
        private readonly Dictionary<string, string> _constructed = input.Heap.Constructions
                                                                        .SelectMany(construction => construction.ConstructorInstances
                                                                                        .Select(instance => (Instance: instance, construction.RegionId)))
                                                                        .GroupBy(item => item.Instance, StringComparer.Ordinal)
                                                                        .ToDictionary(group => group.Key, group => group.First().RegionId, StringComparer.Ordinal);
        private readonly Dictionary<string, TypeInitializerConstruction[]> _initializers =
            input.Heap.TypeInitializers.Where(initializer => !initializer.IsInert && input.Heap.Instances.ContainsKey(initializer.InstanceId))
                 .SelectMany(initializer => initializer.TriggeringInstances.Select(trigger => (Trigger: trigger, Initializer: initializer)))
                 .GroupBy(item => item.Trigger, StringComparer.Ordinal)
                 .ToDictionary(group => group.Key, group => group.Select(item => item.Initializer).ToArray(), StringComparer.Ordinal);
        /// <summary>Each instance's steps, by instance id. Collectors on several workers ask for them (ADR 0040), and a collector
        /// keeps the steps it took by reference, so every caller gets the one list kept.</summary>
        private readonly ConcurrentDictionary<string, IReadOnlyList<Step>> _steps = new(StringComparer.Ordinal);

        internal IReadOnlyList<Step> Of(MethodInstance instance)
        {
            if (_steps.TryGetValue(instance.Id, out var cached))
                return cached;

            var steps = new List<Step>();
            foreach (var edge in _edgesByCaller.GetValueOrDefault(instance.Id) ?? [])
            {
                WorkCancellation.Check();
                steps.Add(new Step(edge.OperationId, edge,
                                   edge.Reason == WholeProgram.CONSTRUCTION_REASON ? _constructed.GetValueOrDefault(edge.CalleeInstance) : null));
            }

            foreach (var trigger in _triggers.GetValueOrDefault(instance.Id) ?? [])
            {
                WorkCancellation.Check();
                foreach (var constructor in _constructions.GetValueOrDefault(trigger.RegionId)?.ConstructorInstances ?? [])
                {
                    WorkCancellation.Check();
                    steps.Add(new Step(trigger.OperationId, new CallEdge(instance.Id, trigger.OperationId, constructor, WholeProgram.CONSTRUCTION_REASON),
                                       trigger.RegionId));
                }
            }

            foreach (var initializer in _initializers.GetValueOrDefault(instance.Id) ?? [])
            {
                WorkCancellation.Check();
                var operation = FirstUse(instance, initializer.TypeKey);
                steps.Add(new Step(operation, new CallEdge(instance.Id, operation, initializer.InstanceId, WholeProgram.CONSTRUCTION_REASON),
                                   $"static:{initializer.TypeKey}"));
            }

            var ordered = steps.GroupBy(step => (step.OperationId, step.Edge.CalleeInstance))
                               .Select(group => group.OrderBy(step => step.Constructed is null ? 1 : 0).First())
                               .OrderBy(step => step.OperationId)
                               .ThenBy(step => step.Edge.CalleeInstance, StringComparer.Ordinal)
                               .ToArray();
            return _steps.GetOrAdd(instance.Id, ordered);
        }

        /// <summary>The first operation of an instance's body that uses a type's static member or constructor.</summary>
        /// <param name="instance">The instance whose body is searched.</param>
        /// <param name="typeKey">The type whose static member or constructor is looked for.</param>
        private int FirstUse(MethodInstance instance, string typeKey)
        {
            var summary = instance.Summary;
            var uses = summary.Accesses.Where(access => access.Field.IsStatic && _heap.StaticRegionOf(instance.Id, access.Field) == $"static:{typeKey}")
                              .Select(access => access.OperationId)
                              .Concat(summary.Calls.Where(call => call.Kind is IrCallKind.Static or IrCallKind.Constructor &&
                                                                  ContainingType(instance, call.TargetContainingTypeKey, call.Target) == typeKey)
                                             .Select(call => call.OperationId))
                              .Concat(summary.Delegates.Where(created => ContainingType(instance, created.TargetContainingTypeKey, created.Delegate.Target) == typeKey)
                                             .Select(created => created.OperationId));
            return uses.DefaultIfEmpty(-1).Min();
        }

        private string? ContainingType(MethodInstance instance, string? containingTypeKey, string target) =>
            containingTypeKey is not null
                ? ProgramIndex.Substitute(containingTypeKey, instance.Substitution)
                : input.Scope.Program.Method(target)?.ContainingTypeKey;
    }

    /// <summary>For every entry instance of a rootless execution (a construction), each root whose walk reaches it, over every edge and
    /// whatever execution the instance runs in (startup aside), with that root's shortest path, then the smallest sequence of
    /// (operation, instance); the roots in id order.</summary>
    /// <param name="input">The scope, heap and executions whose rootless entries are looked for.</param>
    /// <param name="graph">The walk's edges, followed breadth-first from each root.</param>
    private static Dictionary<string, List<Discovery>> Discoveries(InterproceduralInput input, WalkGraph graph)
    {
        var targets = input.Executions.Executions.Where(execution => !input.Executions.IsInert(execution.Id) &&
                                                                    execution.Kind is ExecutionKind.LazyConstruction or ExecutionKind.TypeInitializer)
                           .SelectMany(execution => input.Executions.Entries.GetValueOrDefault(execution.Id) ?? [])
                           .Where(entry => entry.Kind != ExecutionEntryKind.Root)
                           .Select(entry => entry.InstanceId)
                           .ToHashSet(StringComparer.Ordinal);
        var found = new Dictionary<string, List<Discovery>>(StringComparer.Ordinal);
        foreach (var (rootId, entry) in input.Heap.RootInstances.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            WorkCancellation.Check();
            var reached = new Dictionary<string, Discovery>(StringComparer.Ordinal) { [entry] = new Discovery(rootId, [entry]) };
            var pending = new Queue<string>([entry]);
            while (pending.TryDequeue(out var instanceId))
            {
                WorkCancellation.Check();
                if (!input.Heap.Instances.TryGetValue(instanceId, out var instance))
                    continue;
                var discovery = reached[instanceId];
                foreach (var step in graph.Of(instance))
                {
                    WorkCancellation.Check();
                    var callee = step.Edge.CalleeInstance;
                    if (reached.ContainsKey(callee) || IsStartupOnly(input, callee))
                        continue;
                    reached.Add(callee, new Discovery(rootId, [.. discovery.Instances, callee]));
                    pending.Enqueue(callee);
                }
            }

            foreach (var (instanceId, discovery) in reached)
            {
                WorkCancellation.Check();
                if (!targets.Contains(instanceId))
                    continue;
                if (!found.TryGetValue(instanceId, out var list))
                    found.Add(instanceId, list = []);
                list.Add(discovery);
            }
        }

        return found;
    }

    private static bool IsStartupOnly(InterproceduralInput input, string instanceId) =>
        input.Executions.InstanceExecutions.TryGetValue(instanceId, out var executions) && executions.Count == 1 && executions.Contains(ExecutionModel.STARTUP);

    /// <summary>A field that holds each collection some field of the solved heap points to: an instance field of an object of the
    /// run's own, the first by region and field order, and otherwise a static field or a field of an object from metadata, as the
    /// bodies that load and store it name it. A collection a known call is handed through a local, a parameter or the cells of
    /// another is still the one that field holds, and is read as such (R3); its identity is the collection itself, so which of its
    /// fields names it does not matter (ADR 0010). A field of a struct an object keeps holds it as the struct's storage there names it; a
    /// struct copy, no location, holds nothing as a resource (R1, R2). A capture cell names only a collection no field of an object or
    /// of a static storage holds (R4): the variable a body keeps it in does not rename it. A field of a struct kept at any depth below a
    /// region's slot is held at its whole slot path in that region.</summary>
    /// <param name="input">The scope and solved heap whose fields are searched.</param>
    private static IReadOnlyDictionary<string, CollectionHolder> Holders(InterproceduralInput input)
    {
        var holders = new Dictionary<string, CollectionHolder>(StringComparer.Ordinal);
        foreach (var (regionId, region) in input.Heap.Regions.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            WorkCancellation.Check();
            if (region.TypeKey is not { } key || input.Scope.Program.InstanceFieldsOf(key) is not { } fields || input.Heap.Located(regionId, "") is null)
                continue;
            foreach (var field in fields)
            {
                WorkCancellation.Check();
                foreach (var target in input.Heap.PointsTo(regionId, FieldSlot.Key(field)).Order(StringComparer.Ordinal))
                {
                    WorkCancellation.Check();
                    holders.TryAdd(target, new CollectionHolder(regionId, field, FieldSlot.Key(field)));
                }
            }
        }

        // A static storage and a library object have no fields the program index lists, only the slots the bodies fill.
        var named = input.Heap.Instances.Values.SelectMany(instance => instance.Summary.Accesses.Select(access => access.Field))
                         .GroupBy(FieldSlot.Key, StringComparer.Ordinal)
                         .ToDictionary(group => group.Key,
                                       group => group.OrderBy(field => field.ContainingTypeId, StringComparer.Ordinal).First(),
                                       StringComparer.Ordinal);
        foreach (var regionId in input.Heap.Regions.Keys.OrderBy(regionId => input.Heap.Regions[regionId].Kind == HeapRegionKind.Closure)
                                                        .ThenBy(regionId => regionId, StringComparer.Ordinal))
        {
            WorkCancellation.Check();
            foreach (var slot in input.Heap.FieldsOf(regionId).Order(StringComparer.Ordinal))
            {
                WorkCancellation.Check();
                // A slot path below the storage of a struct the region keeps is held by its last field there (R1).
                if (!named.TryGetValue(FieldSlot.Leaf(slot), out var field) || input.Heap.Located(regionId, "") is null)
                    continue;
                foreach (var target in input.Heap.PointsTo(regionId, slot).Order(StringComparer.Ordinal))
                {
                    WorkCancellation.Check();
                    holders.TryAdd(target, new CollectionHolder(regionId, field, slot));
                }
            }
        }

        return holders;
    }

    /// <summary>A field that holds a collection (<see cref="Holders"/>): the region holding it, the field, and the slot path the field is at in
    /// that region — the field's own slot, or the path through the structs the region keeps to it (R1).</summary>
    /// <param name="Parent">The region holding the field, or the storage of a struct holding it.</param>
    /// <param name="Field">The field.</param>
    /// <param name="Slot">The slot path of the field in <paramref name="Parent"/>.</param>
    private sealed record CollectionHolder(string Parent, IrFieldRef Field, string Slot)
    {
        /// <summary>What holds the field, as an access's base names it: the region, or the storage in it of the struct that declares the
        /// field, which an access resolves to that region with the whole path (R1).</summary>
        public AbstractValue Base =>
            Slot.LastIndexOf(FieldSlot.PATH_SEPARATOR) is var separator && separator < 0
                ? new RegionValue(Parent)
                : new StructPlaceValue(new RegionValue(Parent), Slot[..separator], DiIndex.TypeKey(Field.Assembly, Field.ContainingTypeId));
    }

    /// <summary>The field each slot key names, as the bodies that load, store or take the address of a field name it and as the types of
    /// the run's own declare it: what each slot of a struct storage's path in its holder is read back as (R1). Of several fields under one
    /// key, the first by declaring type wins.</summary>
    /// <param name="input">The scope whose bodies and types are searched.</param>
    private static IReadOnlyDictionary<string, IrFieldRef> SlotFields(InterproceduralInput input) =>
        input.Scope.Reachable.Bodies.Values.SelectMany(body => body.Blocks).SelectMany(block => block.Operations)
             .Select(operation => operation switch
             {
                 IrAddressFieldOperation address => address.Field,
                 IrLoadFieldOperation load => load.Field,
                 IrStoreFieldOperation store => store.Field,
                 _ => null
             })
             .OfType<IrFieldRef>()
             .Concat(input.Scope.Program.Types.SelectMany(type => type.InstanceFields))
             .GroupBy(FieldSlot.Key, StringComparer.Ordinal)
             .ToDictionary(group => group.Key, group => group.OrderBy(field => field.ContainingTypeId, StringComparer.Ordinal).First(),
                           StringComparer.Ordinal);

    /// <summary>Whether the argument with this ordinal is something the collection holds after the member ran: the value a member puts
    /// in and the key it files it under. What a member removes is not held, nor the value <c>TryUpdate</c> compares against, nor the
    /// argument <c>GetOrAdd</c> or <c>AddOrUpdate</c> hands its factory, nor a factory itself: what it makes is held, never it.</summary>
    private const string LINKED_LIST_NODE = "System.Collections.Generic.LinkedListNode`1";
    private const string LIST = "System.Collections.Generic.List`1.";
    private const string KEY_VALUE_PAIR = "System.Collections.Generic.KeyValuePair`2";
    private const string DICTIONARY_ENTRY = "System.Collections.DictionaryEntry.";

    /// <summary>The prefix of what an interface call is on an array (<see cref="IrImplementation"/>).</summary>
    private const string ARRAY_MEMBER = "System.Array.";

    internal static bool IsHeldArgument(IrCollectionCall? member, int ordinal) =>
        member is not null && !member.Factories.Contains(ordinal) &&
        member.Member[(member.Member.LastIndexOf('.') + 1)..] switch
        {
            "Add" or "TryAdd" or "Enqueue" or "Push" or "Insert" or "set_Item" or "AddFirst" or "AddLast" or "set_Value" => true,
            // The value put next to a node, never the node it is put next to.
            "AddBefore" or "AddAfter" => ordinal == 1,
            // A node created with its value holds it, and is a cell of the list it is added to (ADR 0010, phase 5b); a pair holds its
            // key and its value.
            "ctor" => member.Member.StartsWith(LINKED_LIST_NODE, StringComparison.Ordinal) ||
                      member.Member.StartsWith(KEY_VALUE_PAIR, StringComparison.Ordinal),
            // The key and the value; not the argument a generic overload hands its factory, nor the factory that updates.
            "GetOrAdd" or "AddOrUpdate" or "TryUpdate" => ordinal < 2,
            _ => false
        };

    /// <summary>Whether a member runs the delegates it is handed where it is called: every member of the table that takes one, which is
    /// <c>GetOrAdd</c> and <c>AddOrUpdate</c> of a <c>ConcurrentDictionary</c> (R11) and since phase 5c the delegate members of a
    /// <c>List</c> and <c>RemoveWhere</c> of a <c>HashSet</c> (ADR 0010).</summary>
    /// <param name="member">The collection member called, if any.</param>
    internal static bool RunsFactories(IrCollectionCall? member) => member is { Factories.Count: > 0 };

    /// <summary>The storage a held argument goes to: a dictionary files its key apart from its values, and every other held
    /// argument is a value in the cells (ADR 0010, phase 5b second run).</summary>
    /// <param name="member">The collection member the argument is handed to.</param>
    /// <param name="ordinal">The ordinal of the held argument.</param>
    internal static string HeldSlot(IrCollectionCall member, int ordinal) =>
        ordinal == member.KeyArgument && member.Member.Contains("Dictionary`2.", StringComparison.Ordinal) ||
        ordinal == 0 && member.Member.StartsWith(KEY_VALUE_PAIR, StringComparison.Ordinal)
            ? PathValue.KEYS
            : PathValue.ELEMENT;

    /// <summary>Whether a member hands out a value its collection holds: through its result, or through every <c>out</c> argument it
    /// fills. A node's value is the value of its list's cell; <c>GetOrAdd</c> and <c>AddOrUpdate</c> return what the cell holds
    /// once they ran (ADR 0010, phase 5b second run); a pair hands out its key and its value; <c>Find</c> and <c>FindLast</c> of a
    /// <c>List</c> one of its values (phase 5c), a <c>LinkedList</c>'s a node instead.</summary>
    /// <param name="member">The collection member called, if any.</param>
    internal static (bool Result, bool Out) HandsOutHeld(IrCollectionCall? member) =>
        member?.Member[(member.Member.LastIndexOf('.') + 1)..] switch
        {
            "get_Item" or "Peek" or "Dequeue" or "Pop" or "get_Value" or "get_Key" or "GetOrAdd" or "AddOrUpdate" => (true, false),
            "Find" or "FindLast" when member.Member.StartsWith(LIST, StringComparison.Ordinal) => (true, false),
            "TryGetValue" or "TryPeek" or "TryDequeue" or "TryPop" or "TryTake" or "Remove" or "TryRemove" or "Deconstruct" => (false, true),
            _ => (false, false)
        };

    /// <summary>The storage a member hands a held value out of, for its result or for the <c>out</c> parameter with this ordinal: a
    /// pair's key, and a <c>DictionaryEntry</c>'s, is in its key storage, and everything else any member hands out is in the cells.</summary>
    /// <param name="member">The collection member that hands the value out.</param>
    /// <param name="ordinal">The ordinal of the <c>out</c> parameter; <see langword="null"/> for the result.</param>
    internal static string HandedOutSlot(IrCollectionCall member, int? ordinal) =>
        (member.Member.StartsWith(KEY_VALUE_PAIR, StringComparison.Ordinal) || member.Member.StartsWith(DICTIONARY_ENTRY, StringComparison.Ordinal)) &&
        (member.Member.EndsWith(".get_Key", StringComparison.Ordinal) || member.Member.EndsWith(".Deconstruct", StringComparison.Ordinal) && ordinal == 0)
            ? PathValue.KEYS
            : PathValue.ELEMENT;

    /// <summary>Whether a region is a collection ADR 0010 models or an array, and whether it is a thread-safe one. A type of the
    /// run's own that derives from such a collection is one: the members it inherits are the collection's.</summary>
    /// <param name="heap">The solved heap the region is in.</param>
    /// <param name="program">The program index whose types give the region type's base types.</param>
    /// <param name="regionId">The region whose type is classified.</param>
    internal static (bool IsCollection, bool IsConcurrent) CollectionKindOf(HeapSolution heap, ProgramIndex program, string regionId)
    {
        WorkCancellation.Check();
        return CollectionKindOf(program, heap.Regions[regionId].TypeKey);
    }

    /// <summary>Whether objects of a type are a <c>Dictionary</c> or a <c>ConcurrentDictionary</c>, or a type of the run's own deriving
    /// from one: what they hold is keys and values apart.</summary>
    /// <param name="program">The program index whose types give the type's base types.</param>
    /// <param name="typeKey">The type classified, if any.</param>
    internal static bool IsDictionaryType(ProgramIndex program, string? typeKey)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        for (var key = typeKey; key is not null && visited.Add(key); key = program.Type(key)?.BaseTypeKey)
        {
            WorkCancellation.Check();
            if (FieldSlot.WithoutTypeArguments(key[(key.IndexOf(':') + 1)..]) is "System.Collections.Generic.Dictionary" or
                "System.Collections.Concurrent.ConcurrentDictionary")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether objects of a type are an array or a collection ADR 0010 models, which hold what their storages hold.</summary>
    /// <param name="program">The program index whose types give the type's base types.</param>
    /// <param name="typeKey">The type classified, if any.</param>
    internal static bool IsCollectionType(ProgramIndex program, string? typeKey) => CollectionKindOf(program, typeKey).IsCollection;

    internal static bool IsConcreteCollectionType(ProgramIndex program, string typeKey) => CollectionKindOf(program, typeKey, concreteOnly: true).IsCollection;

    private static (bool IsCollection, bool IsConcurrent) CollectionKindOf(ProgramIndex program, string? typeKey, bool concreteOnly = false)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        for (var key = typeKey; key is not null && visited.Add(key); key = program.Type(key)?.BaseTypeKey)
        {
            WorkCancellation.Check();
            if (key.EndsWith(']'))
                return (true, false);
            (bool IsCollection, bool IsConcurrent) kind = FieldSlot.WithoutTypeArguments(key[(key.IndexOf(':') + 1)..]) switch
            {
                "System.Collections.Generic.List" or "System.Collections.Generic.Dictionary" or "System.Collections.Generic.HashSet" or
                    "System.Collections.Generic.Queue" or "System.Collections.Generic.Stack" or "System.Collections.Generic.LinkedList" => (true, false),
                "System.Collections.Generic.LinkedListNode" when !concreteOnly => (true, false),
                // A pair holds a key and a value, and a live view of a dictionary what the dictionary holds; neither is any field's
                // resource, only a holder of objects (ADR 0010, phase 5b second run).
                "System.Collections.Generic.KeyValuePair" or "System.Collections.Generic.Dictionary.KeyCollection" or
                    "System.Collections.Generic.Dictionary.ValueCollection" when !concreteOnly => (true, false),
                "System.Collections.Concurrent.ConcurrentDictionary" or "System.Collections.Concurrent.ConcurrentQueue" or
                    "System.Collections.Concurrent.ConcurrentStack" or "System.Collections.Concurrent.ConcurrentBag" => (true, true),
                _ => (false, false)
            };
            if (kind.IsCollection)
                return kind;
        }

        return (false, false);
    }

    /// <summary>What the collectors of one scope share because it is the same in every execution (issue 454): the resources each
    /// access of an instance's summary names, and one copy of each code flow, label list and gap check list. Only the summary's
    /// accesses are keys: an unknown effect's accesses are made anew in each execution, and a scope cache would keep every copy.
    /// Collectors on several workers share it (ADR 0040), so each map is concurrent and caches a pure function of its key: a race
    /// computes a value twice and keeps one, and every caller uses the one kept.</summary>
    private sealed class CollectorShares
    {
        internal ConcurrentDictionary<MethodInstance, ConcurrentDictionary<SummaryAccess, IReadOnlyList<AccessResource>>> Resources { get; } =
            new(ReferenceEqualityComparer.Instance);

        internal ConcurrentDictionary<MethodInstance, ConcurrentDictionary<SummaryAccess, IReadOnlyList<AccessResource>>> ValueResources { get; } =
            new(ReferenceEqualityComparer.Instance);

        internal SequencePool<CodeFlowStep> Flows { get; } = new();
        internal SequencePool<string> Labels { get; } = new();
        internal SequencePool<GapCheck> GapChecks { get; } = new();
        internal SequencePool<DecidingCall> DecidingCalls { get; } = new();

        /// <summary>The numbers the emission's keys are made of, in place of the strings they stand for (issue 464).</summary>
        internal TextNumbers Numbers { get; } = new();

        /// <summary>The numbers of each instance's id and body, by the instance object.</summary>
        internal ConcurrentDictionary<MethodInstance, InstanceNumbers> Instances { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>What the emission asks of each region for every access on it, by region id: the same in every execution.</summary>
        internal ConcurrentDictionary<string, RegionFacts> Regions { get; } = new(StringComparer.Ordinal);

        /// <summary>The storage each region id an access names is located at (<see cref="HeapSolution.Located"/>), by region id.</summary>
        internal ConcurrentDictionary<string, (string Region, string Slot)?> Locations { get; } = new(StringComparer.Ordinal);

        /// <summary>The receiver a call step of a code flow names for each instance called: the display of the first of its receivers
        /// in ordinal order, null where it has none. It is the instance's and the heap's alone (issue 470).</summary>
        internal ConcurrentDictionary<MethodInstance, string?> FirstReceivers { get; } = new(ReferenceEqualityComparer.Instance);
    }

    /// <summary>The numbers of an instance's id and of its body (<see cref="TextNumbers"/>).</summary>
    /// <param name="Id">The number of the instance's id.</param>
    /// <param name="Body">The number of its body's id.</param>
    private readonly record struct InstanceNumbers(int Id, int Body);

    /// <summary>What the emission asks of a region for every access on it, looked up once (issue 464).</summary>
    /// <param name="Number">The number of the region's id (<see cref="TextNumbers"/>).</param>
    /// <param name="Region">The region.</param>
    /// <param name="Ownership">Its ownership, if the execution model decided one.</param>
    /// <param name="Published">Whether its construction publishes it.</param>
    private sealed record RegionFacts(int Number, HeapRegion Region, RegionOwnership? Ownership, bool Published);

    private sealed partial class ExecutionCollector(InterproceduralInput input, ExecutionInstance execution, IReadOnlyList<ExecutionEntry> entries,
                                            WalkGraph graph, IReadOnlyDictionary<string, List<Discovery>> discoveries,
                                            Lazy<IReadOnlyDictionary<string, CollectionHolder>> holders,
                                            Lazy<IReadOnlyDictionary<string, IrFieldRef>> slotFields, GapOrigins origins,
                                            IReadOnlyDictionary<string, IReadOnlyList<UnknownCall>> unknownCalls, UnknownCalls.Reach reach,
                                            HandedFreshness freshness, LibraryInternalObjects? libraryInternal, StringPool strings,
                                            ConcurrentDictionary<HeapRegion, IReadOnlyList<BindingEvidence>> bindingEvidence, CollectorShares shares,
                                            CancellationToken cancellationToken)
    {
        /// <summary>A resource-less stand-in for the field of a wildcard access: the wildcard resource names the region alone.</summary>
        private static readonly IrFieldRef WILDCARD_FIELD = new("", PathValue.WILDCARD, PathValue.WILDCARD, IrFieldKind.Field, false, false, "");

        private readonly HeapSolution _heap = input.Heap;
        private readonly TypeSafety _typeSafety = new(input.Scope.Program, input.Scope.MetadataSupertypes, input.Scope.Reachable.OpenWorldAssemblies);
        private readonly List<(ExecutionEntry Entry, PathNode Node)> _visits = [];
        private readonly Dictionary<string, (ExecutionEntry Entry, PathNode Node)> _firstPaths = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (ExecutionEntry Entry, PathNode Node)> _bodyPaths = new(StringComparer.Ordinal);
        private readonly Dictionary<string, IReadOnlyList<(IReadOnlyList<string> Symbols, AccessRoot Root)>> _callPaths = new(StringComparer.Ordinal);
        private readonly HashSet<CallEdge> _executionEdges = [];

        /// <summary>The frames a tail's binding reads (<see cref="TailFrame"/>), by their node: this execution's tails' starts, which
        /// its walk visits, and the frames of their callers, which it does not, so the calls those made are read from the walk graph
        /// rather than from this execution's edges.</summary>
        private readonly Dictionary<PathNode, TailFrame> _tailFrames = new(ReferenceEqualityComparer.Instance);

        /// <summary>Each caller's frame's node, by the execution that runs the caller's tail, the caller, the segment its call stands
        /// in and the execution it ran in (<see cref="CallerFrameNode"/>).</summary>
        private readonly Dictionary<(string? Tail, string Caller, BodySegment Segment, string RanIn), PathNode> _callerFrameNodes = [];

        /// <summary>What tail frames' references resolve to (<see cref="ResolveReferences"/>), each worked out once.</summary>
        private readonly ChainMemo<List<ResolvedReference>> _resolutions = new();

        /// <summary>The places tail frames' references name in a binding (<see cref="Places"/>), each worked out once.</summary>
        private readonly ChainMemo<List<BoundPlace>> _places = new();

        /// <summary>How many references a tail frame resolves apart, and names places for apart, those it is still working out
        /// included; past them a cell of a collection the frame got by value is the unknown cell (TD-043) and its places are more than
        /// a binding tells apart, so the work, the places and the depth of a chain that comes back to the frame stay bounded whatever
        /// the callers hand over.</summary>
        private const int MAX_FRAME_REFERENCES = 16;

        /// <summary>The same edges by caller and call operation, each list in the order the walk first followed its edges.</summary>
        private readonly Dictionary<(string Caller, int Operation), List<CallEdge>> _executionCalls = [];

        /// <summary>The steps of <see cref="WalkGraph"/> the walk took at least once.</summary>
        private readonly HashSet<Step> _takenSteps = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, IReadOnlyDictionary<int, IReadOnlyDictionary<string, HeldLock>>> _lockStates = new(StringComparer.Ordinal);
        private readonly Dictionary<PathNode, IReadOnlyDictionary<int, IReadOnlyDictionary<string, HeldLock>>?> _enumerationPathLocks = [];

        /// <summary>What each visit's caller hands it by reference or as a collection (<see cref="Binding"/>).</summary>
        private readonly Dictionary<PathNode, BindingSet?> _bindings = [];

        /// <summary>The guards of the visit <see cref="Conditions"/> was last asked about.</summary>
        private VisitGuards? _visitGuards;

        /// <summary>How many times the listing of a visit's accesses has read the visit's path: once for each collection handed over
        /// ready that <see cref="HeldCollections"/> resolved along it. A list made while this stands still is made from the instance
        /// and the heap alone, so it is the same on every visit of the instance (ADR 0041). A new place where the listing of a known
        /// call's effects or of an unknown effect reads the path must count here too.</summary>
        private long _pathReads;
        private readonly Dictionary<string, LockInfo> _locks = new(StringComparer.Ordinal);
        private readonly Dictionary<string, LiftedLocks> _lifted = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Instance, int Enumeration), EnumerationLocks?> _enumerationStates = [];
        private readonly HashSet<(string Instance, int Enumeration)> _enumerationInProgress = [];

        /// <summary>The <c>GetEnumerator</c> call of each enumeration of a body, by body id (<see cref="GetEnumerators"/>).</summary>
        private readonly Dictionary<string, Dictionary<int, IrCallOperation>> _getEnumerators = new(StringComparer.Ordinal);

        /// <summary>The reference operations, by body, with a place nothing proves among those they may reach (R3).</summary>
        internal HashSet<(string Body, int Operation)> UnprovenReferences { get; } = [];

        /// <summary>The reference loads, by body, folded into a write that depends on them: that write's, with no access of their
        /// own (R1).</summary>
        internal HashSet<(string Body, int Operation)> FoldedReferences { get; } = [];

        /// <summary>The operations, by body, that lost an access because its base resolved to no region (<see cref="IsUnresolvedBase"/>,
        /// R6).</summary>
        internal HashSet<(string Body, int Operation)> UnresolvedBases { get; } = [];

        private ReturnSummaries? _returnSummaries;

        /// <summary>The root every access of the execution reports, once worked out: it depends on the execution alone.</summary>
        private AccessRoot? _root;

        /// <summary>The descriptor of the root the execution starts from, once looked up for the code flow of its accesses.</summary>
        private ExecutionRootDescriptor? _rootDescriptor;

        private HashSet<string>? _writtenOutsideConstruction;
        private readonly HashSet<(string Region, string Field)> _constructingFields = [];
        private Dictionary<string, int>? _iterationParameters;
        private Dictionary<string, CallEdge[]>? _heapCalls;
        private Dictionary<string, CallEdge[]>? _constructorCalls;
        private readonly Dictionary<HeapRegion, string> _regionKeys = new(ReferenceEqualityComparer.Instance);

        /// <summary>The object or type each construction edge the walk followed builds.</summary>
        private readonly Dictionary<CallEdge, string> _constructedBy = [];

        /// <summary>Whether an object is under construction where this execution runs an operation of an instance, once asked, by the
        /// numbers of the instance and the object and the operation (issue 464).</summary>
        private readonly Dictionary<(int Instance, int Operation, int Region), ConstructionStatus> _constructions = [];

        /// <summary>The locks each operation of an instance holds where no enumeration along the path adds any, with the number of their
        /// key (<see cref="HeldLocks"/>): they depend on the instance and the operation alone once the locks are solved.</summary>
        private readonly Dictionary<string, Dictionary<int, HeldLocksAt>> _heldLocks = new(StringComparer.Ordinal);

        /// <summary>The number of each root a call path starts at, by the root object <see cref="CallPaths"/> keeps.</summary>
        private readonly Dictionary<AccessRoot, int> _rootNumbers = new(ReferenceEqualityComparer.Instance);

        /// <summary>What the visits of each unresolved call made of it (<see cref="UnknownEffectAccesses"/>).</summary>
        private readonly Dictionary<UnknownCall, UnknownEffects> _unknownEffects = new(ReferenceEqualityComparer.Instance);

        /// <summary>The resources of each access an instance's summary makes, by the access object (<see cref="Resources"/>): the
        /// scope's, since they depend on the heap and the instance alone (issue 454).</summary>
        private readonly ConcurrentDictionary<MethodInstance, ConcurrentDictionary<SummaryAccess, IReadOnlyList<AccessResource>>> _resources = shares.Resources;

        /// <summary>The resources of each access an unknown effect makes (<see cref="EffectResources"/>), and the identity of each
        /// resource either cache keeps (<see cref="IdentityOf"/>): this execution's, since its unknown effects make their accesses
        /// anew (issue 454).</summary>
        private readonly Dictionary<MethodInstance, Dictionary<SummaryAccess, IReadOnlyList<AccessResource>>> _effectResources =
            new(ReferenceEqualityComparer.Instance);

        /// <summary>The storage each access of an instance reads or writes as a value lives in (<see cref="ValueResources"/>).</summary>
        private readonly ConcurrentDictionary<MethodInstance, ConcurrentDictionary<SummaryAccess, IReadOnlyList<AccessResource>>> _valueResources = shares.ValueResources;
        private readonly Dictionary<AccessResource, ResourceKey> _identities = new(ReferenceEqualityComparer.Instance);

        /// <summary>The instances each call of each instance may run, as <see cref="Lifted"/> reads them off the walk's edges.</summary>
        private readonly Dictionary<MethodInstance, Dictionary<IrCallOperation, string[]>> _liftedCallees = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<string> _liftingInProgress = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<int, IrProvenance>> _provenance = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<(string Instance, int Operation)>> _returnLoads = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Instance, int Ordinal), HashSet<(string Instance, int Operation)>> _parameterLoads = [];
        private readonly Dictionary<(string Instance, int Ordinal), HashSet<(string Instance, int Operation)>> _refParameterLoads = [];
        /// <summary>The loads each capture cell holds a value of, by the closure and the cell's slot of it (R4).</summary>
        private readonly Dictionary<(string Closure, string Slot), HashSet<(string Instance, int Operation)>> _cellLoads = [];

        /// <summary>The visits that host what the unknown enumeration of an escaped library sequence does besides running bodies: each
        /// the creator of the sequence or of one it enumerates, true for the escaped sequence's own, whose visit makes the enumeration's
        /// effects (R5); every one makes the unresolved dispatches of its delegates there (R3). A host runs nothing of its body.
        /// A host is the node object its host step made, looked up by reference: paths compare by value, and the host of an instance is
        /// the path an ordinary visit of it without a parent is, which an entry into the instance makes and so does the visit that
        /// forgets where it came from. Looked up by value, that visit would be taken for the host and make nothing of the body it runs
        /// (issue #472).</summary>
        private readonly Dictionary<PathNode, bool> _hosts = new(ReferenceEqualityComparer.Instance);

        /// <summary>The visits among <see cref="_hosts"/> that host work without a body this execution runs: the instance that started it,
        /// whose locks at the starting operation do not hold over the work (question 145). Looked up by reference, as <see cref="_hosts"/>
        /// is.</summary>
        private readonly HashSet<PathNode> _workHosts = new(ReferenceEqualityComparer.Instance);

        private void CheckCancellation()
        {
            WorkCancellation.Check();
            cancellationToken.ThrowIfCancellationRequested();
        }

        /// <summary>What this collection counted, for the <c>execution:</c> checkpoint (ADR 0041).</summary>
        internal CollectionCounters Counters { get; } = new();

        /// <summary>The accesses <see cref="Collect"/> returned that visits from a construction entry made, by reference, where the
        /// counters are read; null otherwise. The fold's census reads it (ADR 0042).</summary>
        internal IReadOnlySet<Access>? MadeFromConstructions { get; private set; }

        /// <summary>Whether anyone reads <see cref="Counters"/>: a diagnostic run or a test. What costs more than adding one is counted
        /// only then.</summary>
        private readonly bool _countsAll = DiagnosticCheckpoint.IsOn || input.Counted is not null;

        internal IReadOnlyList<Access> Collect()
        {
            var started = Stopwatch.GetTimestamp();
            foreach (var entry in entries)
            {
                CheckCancellation();
                Visit(entry);
            }
            HostSequenceEnumeration();
            HostWork();
            var walked = Stopwatch.GetTimestamp();
            SolveLocks();
            var locked = Stopwatch.GetTimestamp();
            SolveDependencies();
            var solved = Stopwatch.GetTimestamp();
            var accesses = Emit();
            Counters.Entries = entries.Count;
            Counters.Visits = _visits.Count;
            if (_countsAll)
                Counters.States = _visits.Select(visit => visit.Node.State).Distinct().Count();
            Counters.WalkMs = (long)Stopwatch.GetElapsedTime(started, walked).TotalMilliseconds;
            Counters.LocksMs = (long)Stopwatch.GetElapsedTime(walked, locked).TotalMilliseconds;
            Counters.DependenciesMs = (long)Stopwatch.GetElapsedTime(locked, solved).TotalMilliseconds;
            Counters.EmitMs = (long)Stopwatch.GetElapsedTime(solved).TotalMilliseconds;
            return accesses;
        }

        private void HostSequenceEnumeration()
        {
            if (execution is not { Kind: ExecutionKind.UnknownEnumeration, Subject: { } subject } || !_heap.LibrarySequences.TryGetValue(subject, out var escaped))
                return;
            var creators = new[] { escaped.CreatorInstance }
                .Concat(unknownCalls.Values.SelectMany(calls => calls).Where(call => call.EnumeratedSequence == subject).Select(call => call.Instance.Id))
                .Distinct(StringComparer.Ordinal);
            foreach (var creator in creators.Where(_heap.Instances.ContainsKey))
            {
                CheckCancellation();
                var node = new PathNode(new State(creator, BodySegment.Whole), null, null);
                var entry = new ExecutionEntry(creator, ExecutionEntryKind.UnknownEnumeration, null);
                _visits.Add((entry, node));
                _firstPaths.TryAdd(creator, (entry, node));
                _bodyPaths.TryAdd(_heap.Instances[creator].BodyId, (entry, node));
                _hosts[node] = creator == escaped.CreatorInstance;
            }
        }

        /// <summary>Hosts the work without a body this execution runs: a visit of each instance that started such work, which runs nothing
        /// of its body here and makes the work's unresolved call (question 145).</summary>
        private void HostWork()
        {
            var starters = unknownCalls.Values.SelectMany(calls => calls).Where(call => call.Work is not null && Hosts(call))
                                       .Select(call => call.Instance.Id).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            foreach (var starter in starters.Where(_heap.Instances.ContainsKey))
            {
                CheckCancellation();
                var node = new PathNode(new State(starter, BodySegment.Whole), null, null);
                var entry = new ExecutionEntry(starter, execution.Kind == ExecutionKind.UnknownDelegateCall
                                                            ? ExecutionEntryKind.UnknownDelegateCall
                                                            : ExecutionEntryKind.Spawn, null);
                _visits.Add((entry, node));
                _firstPaths.TryAdd(starter, (entry, node));
                _bodyPaths.TryAdd(_heap.Instances[starter].BodyId, (entry, node));
                _hosts[node] = false;
                _workHosts.Add(node);
            }
        }

        /// <summary>Whether this execution makes an unresolved call that is not made where it stands: the unknown enumeration of the
        /// sequence the call names (R5), or the execution running the work without a body the call is (question 145).</summary>
        /// <param name="call">The unresolved call.</param>
        private bool Hosts(UnknownCall call) =>
            call.EnumeratedSequence is { } sequence
                ? sequence == execution.Subject
                : call.Work switch
                {
                    null => false,
                    { Kind: UnresolvedWorkKind.Handoff, DelegateRegion: var region } =>
                        execution.Kind == ExecutionKind.UnknownDelegateCall && region == execution.Subject,
                    _ => input.Executions.WorkSites.TryGetValue(execution.Id, out var sites) && sites.Contains((call.Instance.Id, call.OperationId))
                };

        /// <summary>Breadth-first over the walk's edges from one entry; a state is an instance with the segment of its body it runs,
        /// reached on at most <see cref="MAX_ACCESS_PATHS"/> paths of its own per entry, and on one more that forgets where it came from
        /// (TD-090). A construction edge into a construction of another execution is not followed. The first visit of an instance, and
        /// of a body, keeps its discovery path.</summary>
        /// <param name="entry">The entry the walk starts from.</param>
        private void Visit(ExecutionEntry entry)
        {
            var start = new State(entry.InstanceId, entry.Segment);
            var first = new PathNode(start, null, null);
            // A tail starts once, bound by every call that started its body (TailFrame).
            if (entry.Segment == BodySegment.Tail && input.Executions.TailStarts.TryGetValue((execution.Id, entry.InstanceId), out var tailStarts))
                _tailFrames.Add(first, new TailFrame(tailStarts.ToArray(), null));
            var visits = new Dictionary<State, int> { [start] = 1 };
            var pending = new Queue<PathNode>([first]);
            while (pending.TryDequeue(out var node))
            {
                CheckCancellation();
                if (!_heap.Instances.TryGetValue(node.State.Instance, out var instance))
                    continue;
                _visits.Add((entry, node));
                _firstPaths.TryAdd(node.State.Instance, (entry, node));
                _bodyPaths.TryAdd(instance.BodyId, (entry, node));

                foreach (var step in graph.Of(instance))
                {
                    CheckCancellation();
                    var edge = step.Edge;
                    if (input.Executions.Follow(instance, node.State.Segment, edge) is not { } segment)
                        continue;
                    if (step.Constructed is not null)
                    {
                        if (!input.Executions.InstanceExecutions.TryGetValue(edge.CalleeInstance, out var executions) ||
                            !executions.Contains(execution.Id))
                        {
                            continue;
                        }

                        _constructedBy.TryAdd(edge, step.Constructed);
                    }

                    // A step the walk took before has its edge recorded already: an instance's steps are one object each, with
                    // edges of their own.
                    if (_takenSteps.Add(step) && _executionEdges.Add(edge))
                    {
                        if (!_executionCalls.TryGetValue((edge.CallerInstance, edge.OperationId), out var calls))
                            _executionCalls.Add((edge.CallerInstance, edge.OperationId), calls = []);
                        calls.Add(edge);
                    }

                    var next = new State(edge.CalleeInstance, segment);
                    if (OnPath(node, next) && !Rebinds(node, edge, next))
                        continue;
                    var count = visits.GetValueOrDefault(next);
                    if (count < MAX_ACCESS_PATHS)
                    {
                        visits[next] = count + 1;
                        pending.Enqueue(new PathNode(next, node, edge));
                    }
                    else if (count == MAX_ACCESS_PATHS)
                    {
                        visits[next] = count + 1;
                        pending.Enqueue(new PathNode(next, null, null));
                    }
                }
            }
        }

        private const int MAX_ACCESS_PATHS = 16;

        /// <summary>The calls that started a tail, each with its starts, in an order no set or worker decides.</summary>
        /// <param name="starts">The starts.</param>
        private static IEnumerable<IGrouping<CallEdge, TailStart>> Ordered(IEnumerable<TailStart> starts) =>
            starts.GroupBy(tailStart => tailStart.Call)
                  .OrderBy(group => group.Key.CallerInstance, StringComparer.Ordinal)
                  .ThenBy(group => group.Key.OperationId)
                  .ThenBy(group => group.Key.Reason, StringComparer.Ordinal);

        /// <summary>The frame a node stands for in a tail's binding (<see cref="TailFrame"/>), or null for a node of this execution's
        /// walk that is no tail's start.</summary>
        /// <param name="node">The node.</param>
        private TailFrame? TailFrameOf(PathNode node) => _tailFrames.Count != 0 && _tailFrames.TryGetValue(node, out var frame) ? frame : null;

        /// <summary>The frame of the caller that made a call starting a tail, in the segment the call stands in and the execution it ran
        /// in: one node for all the calls that started the caller's own body, where its tail was started so, and a frame bound by nothing
        /// where the caller runs whole.</summary>
        /// <param name="start">The call's start.</param>
        private PathNode CallerFrameNode(TailStart start)
        {
            var caller = start.Call.CallerInstance;
            var key = (start.CallerTail, caller, start.CallerSegment, start.CallerExecution);
            if (_callerFrameNodes.TryGetValue(key, out var known))
                return known;
            var node = new PathNode(new State(caller, start.CallerSegment), null, null);
            var outer = start.CallerTail is { } tail && input.Executions.TailStarts.TryGetValue((tail, caller), out var starts) ? starts.ToArray() : [];
            _callerFrameNodes.Add(key, node);
            _tailFrames.Add(node, new TailFrame(outer, start.CallerExecution));
            Counters.TailFrameWork++;
            return node;
        }

        /// <summary>The calls that bind a frame's parameters, each with where its caller stands: a tail frame's every starting call
        /// under its caller's frame, worked out once; the call on the path's edge for any other visit (<see cref="BindingCall"/>).</summary>
        /// <param name="node">The visit or frame.</param>
        private IReadOnlyList<(MethodInstance Instance, PathNode Node, CallTransfer Call)> BindingCalls(PathNode node)
        {
            if (TailFrameOf(node) is not { } frame)
                return BindingCall(node) is { } bound ? [bound] : [];
            if (frame.Calls is { } known)
                return known;

            var calls = new List<(MethodInstance Instance, PathNode Node, CallTransfer Call)>();
            foreach (var group in Ordered(frame.Starts))
            {
                CheckCancellation();
                foreach (var start in group.DistinctBy(tailStart => (tailStart.CallerTail, tailStart.CallerSegment, tailStart.CallerExecution))
                                           .OrderBy(tailStart => tailStart.CallerSegment)
                                           .ThenBy(tailStart => tailStart.CallerTail, StringComparer.Ordinal)
                                           .ThenBy(tailStart => tailStart.CallerExecution, StringComparer.Ordinal))
                {
                    CheckCancellation();
                    Counters.TailFrameWork++;
                    // The call binds the frame as the call on a path's edge binds its visit, an iterator's creation included.
                    if (BindingCall(new PathNode(node.State, CallerFrameNode(start), group.Key)) is { } bound)
                        calls.Add(bound);
                }
            }

            return frame.Calls = calls;
        }

        /// <summary>The value a frame's parameter is bound to: the one value every call that binds the frame hands it, each bound where
        /// its caller stands; null where they disagree, where one hands no value, or while the chain comes back to it.</summary>
        /// <param name="node">The frame.</param>
        /// <param name="frame">Its <see cref="TailFrame"/>.</param>
        /// <param name="ordinal">The parameter.</param>
        /// <param name="depth">How many calls up an argument has already been followed.</param>
        private ValueTerm? ValueOf(PathNode node, TailFrame frame, int ordinal, int depth)
        {
            if (frame.Values.TryGetValue(ordinal, out var known))
                return known;
            frame.Values[ordinal] = null;
            ValueTerm? value = null;
            var text = (string?)null;
            var calls = BindingCalls(node);
            foreach (var (instance, caller, call) in calls)
            {
                CheckCancellation();
                if (call.Arguments.FirstOrDefault(argument => argument.ParameterOrdinal == ordinal)?.Term is not { } term)
                    return frame.Values[ordinal] = null;
                var bound = Bind(term, instance, caller, depth + 1);
                var boundText = bound.ToString();
                if (text is not null && !string.Equals(text, boundText, StringComparison.Ordinal))
                    return frame.Values[ordinal] = null;
                (value, text) = (bound, boundText);
            }

            return frame.Values[ordinal] = calls.Count == 0 ? null : value;
        }

        /// <summary>The guards that hold of a frame: those that hold of every call that binds it, a call's being its own guards where
        /// its caller stands and its caller's frame's, told apart as two paths' guards are (<see cref="ConditionKey"/>). A guard one
        /// call does not stand under holds of no frame those calls bind; a chain that comes back to the frame holds none.</summary>
        /// <param name="node">The frame.</param>
        /// <param name="frame">Its <see cref="TailFrame"/>.</param>
        private List<PathPredicate> GuardsOf(PathNode node, TailFrame frame)
        {
            CheckCancellation();
            if (frame.Guards is { } known)
                return known;
            frame.Guards = [];
            List<PathPredicate>? common = null;
            foreach (var (instance, caller, call) in BindingCalls(node))
            {
                CheckCancellation();
                var guards = Predicates(instance, call.Conditions, caller)
                                 .Concat(TailFrameOf(caller) is { } above ? GuardsOf(caller, above) : [])
                                 .ToList();
                if (common is null)
                {
                    common = guards;
                    continue;
                }
                var keys = guards.Select(ConditionKey).ToHashSet(StringComparer.Ordinal);
                common = common.Where(guard => keys.Contains(ConditionKey(guard))).ToList();
            }

            return frame.Guards = common ?? [];
        }

        /// <summary>The edges of one call a binding follows: those this execution's walk followed, or, in the frame of a caller that
        /// started a tail before this execution and in the frames of what it calls, the walk graph's, since none of them is walked here.</summary>
        /// <param name="instance">The calling instance.</param>
        /// <param name="node">Its frame.</param>
        /// <param name="operationId">The call operation.</param>
        private IReadOnlyList<CallEdge> FrameCalls(MethodInstance instance, PathNode node, int operationId) =>
            CallerFrameOf(node) is not null
                ? graph.Of(instance).Select(walkStep => walkStep.Edge).Where(edge => edge.OperationId == operationId).Distinct().ToArray()
                : ExecutionCalls(instance.Id, operationId);

        /// <summary>The frame of a caller that started a tail before this execution (<see cref="CallerFrameNode"/>) that a frame is, or
        /// is below as the frame of what that caller calls; null for a frame this execution's walk passed. A field such a frame read is
        /// settled or not where the caller ran (<see cref="TailFrame.Execution"/>), and the calls it made are the walk graph's.</summary>
        /// <param name="node">The frame.</param>
        private TailFrame? CallerFrameOf(PathNode node)
        {
            if (_callerFrameNodes.Count == 0)
                return null;
            for (var step = node; step is not null; step = step.Parent)
            {
                CheckCancellation();
                if (TailFrameOf(step) is { Execution: not null } frame)
                    return frame;
            }

            return null;
        }

        private static bool OnPath(PathNode node, State state)
        {
            for (var step = node; step is not null; step = step.Parent)
            {
                WorkCancellation.Check();
                if (step.State == state)
                    return true;
            }

            return false;
        }

        /// <summary>Whether a call into a state already on the path hands it places no visit of that state on the path was handed: a
        /// recursive call that swaps its ref arguments, or the collections it got by value, binds its references anew, and the accesses
        /// it makes through them are found only on a visit of its own (question 107). There are finitely many such bindings, so the
        /// path ends; a binding wider than the places it tells apart equals none, and the path budget (TD-090) ends that path.</summary>
        /// <param name="node">The visit making the call.</param>
        /// <param name="edge">The call.</param>
        /// <param name="next">The state it enters.</param>
        private bool Rebinds(PathNode node, CallEdge edge, State next)
        {
            if (Binding(new PathNode(next, node, edge)) is not { } binding)
                return false;
            for (var step = node; step is not null; step = step.Parent)
            {
                CheckCancellation();
                if (step.State == next && Binding(step) is { } other && binding.SameAs(other))
                    return false;
            }
            return true;
        }

        /// <summary>What a visit's caller hands it by reference or as a collection, each place named in the frame the path resolves it
        /// in; null for a visit handed none, or with no caller on its path. A tail frame is handed what any of its calls hands it
        /// (<see cref="TailFrame"/>).</summary>
        /// <param name="node">The visit.</param>
        private BindingSet? Binding(PathNode node)
        {
            var frame = TailFrameOf(node);
            if (frame is { HasBinding: true })
                return frame.Binding;
            if (frame is null && _bindings.TryGetValue(node, out var known))
                return known;
            var places = new HashSet<BoundArgument>();
            foreach (var (instance, caller, call) in BindingCalls(node))
            {
                CheckCancellation();
                foreach (var argument in call.Arguments)
                {
                    CheckCancellation();
                    foreach (var place in Places(argument.References, instance, caller))
                    {
                        CheckCancellation();
                        places.Add(new BoundArgument(argument.ParameterOrdinal, false, place));
                    }
                    // A collection handed over by value is the window the call cuts of what it comes from.
                    if (argument.Collection is { } collection)
                    {
                        foreach (var place in WindowPlaces(collection, null, instance, caller))
                        {
                            CheckCancellation();
                            places.Add(new BoundArgument(argument.ParameterOrdinal, true, place));
                        }
                    }
                }
            }

            var binding = places.Count == 0 ? null : new BindingSet(places);
            if (frame is not null)
                (frame.Binding, frame.HasBinding) = (binding, true);
            else
                _bindings.Add(node, binding);
            return binding;
        }

        /// <summary>The places a collection a call hands over is a window of, seen through that window: the places of what the call
        /// cuts it from, named once for every window cut of it, each folded with this call's cut (<see cref="BoundPlace.Through"/>).</summary>
        /// <param name="collection">The collection the call hands over.</param>
        /// <param name="cells">The cells of the window the callee names, in the window's coordinates; null for the window itself.</param>
        /// <param name="instance">The calling instance.</param>
        /// <param name="node">Its visit.</param>
        private IEnumerable<BoundPlace> WindowPlaces(ArgumentCollection collection, ElementSelector? cells, MethodInstance instance, PathNode node) =>
            Places([collection.Collection], instance, node).Select(place => place.Through(collection.Shift, collection.Length, cells));

        /// <summary>The places references name, followed up the path through the parameters they come in by, each as its storage and
        /// the cells of it in the storage's own coordinates, so that two chains of slices that cut the same cells name one place; a place
        /// a call hands back is named by the call, never resolved here. A tail frame names each reference's places once, and past the
        /// references and places it tells apart it names <see cref="BoundPlace.Widened"/>.</summary>
        /// <param name="targets">The references.</param>
        /// <param name="instance">The instance whose frame names them.</param>
        /// <param name="node">Its visit.</param>
        private IEnumerable<BoundPlace> Places(IEnumerable<ReferenceTarget> targets, MethodInstance instance, PathNode node)
        {
            CheckCancellation();
            var frame = TailFrameOf(node);
            foreach (var target in targets)
            {
                CheckCancellation();
                if (frame is null)
                {
                    foreach (var place in One(target))
                    {
                        CheckCancellation();
                        yield return place;
                    }
                    continue;
                }

                // A tail frame's places are worked out once for each reference, a chain that comes back to one naming none there
                // (ChainMemo); a frame asked past the references it keeps apart, or naming more places than it keeps apart, names more
                // than a binding tells apart.
                if (!frame.PlacesAsked.Contains(target) && frame.PlacesAsked.Count >= MAX_FRAME_REFERENCES)
                {
                    yield return BoundPlace.Widened;
                    continue;
                }
                frame.PlacesAsked.Add(target);
                var named = _places.Get(frame, target, () =>
                {
                    var list = One(target).Distinct().ToList();
                    Counters.TailFrameWork += 1 + list.Count;
                    return list.Count > MAX_FRAME_REFERENCES ? [BoundPlace.Widened] : list;
                }, [], out _);
                foreach (var place in named)
                {
                    CheckCancellation();
                    yield return place;
                }
            }

            IEnumerable<BoundPlace> One(ReferenceTarget target)
            {
                switch (target)
                {
                    // Two places of one holder are told apart by every struct field after the field or the cell (R1).
                    case ReferenceCell cell:
                        var bases = cell.Bases.SelectMany(value => _heap.Resolve(instance.Id, value)).Distinct().Order(StringComparer.Ordinal);
                        yield return new BoundPlace($"{FieldSlot.Key(cell.Field)}@{string.Join(",", bases)}" +
                                                    string.Concat(cell.StructPath.Select(field => $"{FieldSlot.PATH_SEPARATOR}{FieldSlot.Key(field)}")),
                                                    0, null, cell.Selector);
                        break;
                    case ReferenceParameter parameter when BindingCalls(node).Count != 0:
                        foreach (var bound in BindingCalls(node))
                        {
                            CheckCancellation();
                            foreach (var argument in bound.Call.Arguments.Where(argument => argument.ParameterOrdinal == parameter.Ordinal))
                            {
                                CheckCancellation();
                                foreach (var place in Places(argument.References, bound.Instance, bound.Node))
                                {
                                    CheckCancellation();
                                    yield return place;
                                }
                            }
                        }
                        break;
                    // A cell of a collection the body got by value is that cell of what the caller handed over, moved by the slice the
                    // caller cut, as ResolveReferences moves it.
                    case ReferenceParameterElement element when BindingCalls(node).Count != 0:
                        foreach (var bound in BindingCalls(node))
                        {
                            CheckCancellation();
                            foreach (var argument in bound.Call.Arguments.Where(argument => argument.ParameterOrdinal == element.Ordinal))
                            {
                                CheckCancellation();
                                if (argument.Collection is not { } collection)
                                    continue;
                                foreach (var place in WindowPlaces(collection, element.Selector, bound.Instance, bound.Node))
                                {
                                    CheckCancellation();
                                    yield return place;
                                }
                            }
                        }
                        break;
                    default:
                        yield return new BoundPlace($"{instance.Id}:{target}", 0, null, null);
                        break;
                }
            }
        }

        /// <summary>Whether an object is under construction where this execution runs an operation of an instance (ADR 0017, ADR 0018).</summary>
        /// <param name="instance">The instance making the operation.</param>
        /// <param name="operationId">The operation.</param>
        /// <param name="regionId">The object.</param>
        private ConstructionStatus Construction(MethodInstance instance, int operationId, string regionId) =>
            NumberedConstruction(instance, operationId, regionId, shares.Numbers.Of(regionId));

        /// <summary>Whether an object is under construction where this execution runs an operation of an instance, the object's number
        /// already looked up (ADR 0017, ADR 0018).</summary>
        /// <param name="instance">The instance making the operation.</param>
        /// <param name="operationId">The operation.</param>
        /// <param name="regionId">The object.</param>
        /// <param name="regionNumber">The number of the object's id (<see cref="TextNumbers"/>).</param>
        private ConstructionStatus NumberedConstruction(MethodInstance instance, int operationId, string regionId, int regionNumber)
        {
            CheckCancellation();
            var query = (NumberOf(instance).Id, operationId, regionNumber);
            if (!_constructions.TryGetValue(query, out var status))
                _constructions.Add(query, status = input.Executions.Construction(execution.Id, instance.Id, operationId, regionId, cancellationToken));
            return status;
        }

        /// <summary>The ways an access on a region is construction-local where this execution runs it: local where the region is under
        /// construction on some path and its construction does not publish it, not local where it is outside its construction on some
        /// path, where the execution's own walk reaches what the construction analysis does not, or where its construction publishes it.</summary>
        /// <param name="instance">The instance making the access.</param>
        /// <param name="operationId">The access's operation.</param>
        /// <param name="regionId">The region it touches.</param>
        private IEnumerable<bool> Localities(MethodInstance instance, int operationId, string regionId) =>
            LocalitiesOf(Construction(instance, operationId, regionId), input.Executions.PublishedObjects.Contains(regionId));

        /// <summary>The ways an access on a region is construction-local where this execution runs it
        /// (<see cref="Localities(MethodInstance, int, string)"/>), the region's facts already looked up.</summary>
        /// <param name="instance">The instance making the access.</param>
        /// <param name="operationId">The access's operation.</param>
        /// <param name="regionId">The region it touches.</param>
        /// <param name="facts">The region's facts (<see cref="Facts"/>).</param>
        private IEnumerable<bool> Localities(MethodInstance instance, int operationId, string regionId, RegionFacts facts) =>
            LocalitiesOf(NumberedConstruction(instance, operationId, regionId, facts.Number), facts.Published);

        /// <summary>The ways an access on a region is construction-local, given where the region stands in its construction.</summary>
        /// <param name="status">Whether the region is under construction where the access runs.</param>
        /// <param name="published">Whether its construction publishes it.</param>
        private static IEnumerable<bool> LocalitiesOf(ConstructionStatus status, bool published)
        {
            if (status.May && !published)
                yield return true;
            if (status.NotMust || !status.Reached || published)
                yield return false;
        }

        /// <summary>What the emission asks of a region for every access on it, looked up once for the scope (issue 464).</summary>
        /// <param name="regionId">The region's id.</param>
        private RegionFacts Facts(string regionId)
        {
            if (!shares.Regions.TryGetValue(regionId, out var facts))
            {
                facts = shares.Regions.GetOrAdd(regionId, new RegionFacts(shares.Numbers.Of(regionId), _heap.Regions[regionId],
                                                                          input.Executions.Ownership.GetValueOrDefault(regionId),
                                                                          input.Executions.PublishedObjects.Contains(regionId)));
            }

            return facts;
        }

        /// <summary>The region an access's region id is located in (<see cref="HeapSolution.Located"/>), looked up once for the
        /// scope.</summary>
        /// <param name="regionId">The region id.</param>
        private string? LocatedRegion(string regionId)
        {
            if (!shares.Locations.TryGetValue(regionId, out var located))
                located = shares.Locations.GetOrAdd(regionId, _heap.Located(regionId, string.Empty));
            return located?.Region;
        }

        /// <summary>The numbers of an instance's id and body (<see cref="TextNumbers"/>), worked out once for the scope.</summary>
        /// <param name="instance">The instance.</param>
        private InstanceNumbers NumberOf(MethodInstance instance)
        {
            if (!shares.Instances.TryGetValue(instance, out var numbers))
                numbers = shares.Instances.GetOrAdd(instance, new InstanceNumbers(shares.Numbers.Of(instance.Id), shares.Numbers.Of(instance.BodyId)));
            return numbers;
        }

        /// <summary>The number of the root a call path starts at (<see cref="TextNumbers"/>).</summary>
        /// <param name="root">A root <see cref="CallPaths"/> keeps.</param>
        private int NumberOf(AccessRoot root)
        {
            if (!_rootNumbers.TryGetValue(root, out var number))
                _rootNumbers.Add(root, number = shares.Numbers.Of(root.RootId));
            return number;
        }

        /// <summary>The member symbols of a body's discovery path in this execution, consecutive duplicates (a lambda in its member)
        /// folded; a construction that is an execution of its own has one path for each root whose walk triggers it, starting at
        /// that root.</summary>
        /// <param name="bodyId">The body whose discovery path is read.</param>
        private IReadOnlyList<(IReadOnlyList<string> Symbols, AccessRoot Root)> CallPaths(string bodyId)
        {
            if (_callPaths.TryGetValue(bodyId, out var cached))
                return cached;

            var (entry, node) = _bodyPaths[bodyId];
            var instances = new List<string>();
            for (var current = node; current is not null; current = current.Parent)
            {
                CheckCancellation();
                instances.Add(current.State.Instance);
            }
            instances.Reverse();

            var paths = new List<(IReadOnlyList<string> Symbols, AccessRoot Root)>();
            if (input.Executions.CallPathPrefixes.TryGetValue(execution.Id, out var prefix))
                paths.Add(([.. prefix, .. Symbols(instances)], Root()));
            else if (execution.RootId is null && entry.Kind != ExecutionEntryKind.Root && discoveries.TryGetValue(entry.InstanceId, out var found))
            {
                foreach (var discovery in found)
                {
                    CheckCancellation();
                    if (RootOf(discovery.RootId) is { } root)
                        paths.Add((Symbols([.. discovery.Instances.Take(discovery.Instances.Count - 1), .. instances]), root));
                }
            }

            if (paths.Count == 0)
                paths.Add((Symbols(instances), Root()));
            _callPaths.Add(bodyId, paths);
            return paths;
        }

        private List<string> Symbols(IEnumerable<string> instances)
        {
            var symbols = new List<string>();
            foreach (var symbol in instances.Select(instance => Symbol(_heap.Instances[instance])))
            {
                CheckCancellation();
                if (symbols.Count == 0 || symbols[^1] != symbol)
                    symbols.Add(symbol);
            }

            return symbols;
        }

        private IrProvenance? Provenance(string bodyId, int operationId)
        {
            if (!_provenance.TryGetValue(bodyId, out var operations))
            {
                operations = input.Scope.Reachable.Bodies.TryGetValue(bodyId, out var body)
                    ? body.Blocks.SelectMany(block => block.Operations).ToDictionary(operation => operation.Id, operation => operation.Provenance)
                    : [];
                _provenance.Add(bodyId, operations);
            }

            return operations.GetValueOrDefault(operationId);
        }

        private IEnumerable<string> VisitedInstances() => _firstPaths.Keys;

        /// <summary>The edges the walk followed from one call of one instance, in the order it first followed them.</summary>
        /// <param name="callerInstance">The calling instance.</param>
        /// <param name="operationId">The call operation.</param>
        private IReadOnlyList<CallEdge> ExecutionCalls(string callerInstance, int operationId) =>
            _executionCalls.TryGetValue((callerInstance, operationId), out var calls) ? calls : [];

        /// <summary>The locks each instance must hold on entry: none for an execution's entries, and otherwise the join of the
        /// states at every incoming call site, iterated from the top until nothing changes.</summary>
        private void SolveLocks()
        {
            var entryInstances = entries.Select(entry => entry.InstanceId).ToHashSet(StringComparer.Ordinal);
            var entryLocks = new Dictionary<string, Dictionary<string, HeldLock>>(StringComparer.Ordinal);
            foreach (var instance in entryInstances)
            {
                CheckCancellation();
                entryLocks[instance] = new Dictionary<string, HeldLock>(StringComparer.Ordinal);
            }

            var changed = true;
            var rounds = 0;
            var bounded = false;
            while (changed)
            {
                CheckCancellation();
                changed = false;
                foreach (var instanceId in VisitedInstances())
                {
                    CheckCancellation();
                    if (entryLocks.TryGetValue(instanceId, out var entry) && input.Scope.Reachable.Bodies.TryGetValue(_heap.Instances[instanceId].BodyId, out var body))
                        _lockStates[instanceId] = MustHeldLocks.Compute(body, operation => Effect(_heap.Instances[instanceId], operation), entry,
                                                                        cancellationToken).Operations;
                }

                if (bounded)
                    break;

                var incoming = new Dictionary<string, Dictionary<string, HeldLock>>(StringComparer.Ordinal);
                foreach (var edge in _executionEdges)
                {
                    CheckCancellation();
                    if (entryInstances.Contains(edge.CalleeInstance) || !_lockStates.TryGetValue(edge.CallerInstance, out var states) ||
                        !states.TryGetValue(edge.OperationId, out var atCall))
                    {
                        continue;
                    }

                    // Entering at the top of a body is depth one whatever the caller's nesting; everything else about the holding
                    // is weakened to what every incoming call site has, exactly as the paths inside one body are joined.
                    var atEntry = atCall.ToDictionary(pair => pair.Key, pair => pair.Value with { Depth = 1 }, StringComparer.Ordinal);
                    incoming[edge.CalleeInstance] = MustHeldLocks.Join(incoming.GetValueOrDefault(edge.CalleeInstance), atEntry)!;
                }

                foreach (var (instanceId, locks) in incoming)
                {
                    CheckCancellation();
                    if (!entryLocks.TryGetValue(instanceId, out var current) || !Same(current, locks))
                    {
                        entryLocks[instanceId] = locks;
                        changed = true;
                    }
                }

                // Each round weakens what an entry holds, so the states descend and this is a bound and not a policy; reaching it
                // would mean a state that does not settle, and a body whose entry nothing settles holds nothing.
                if (++rounds <= (VisitedInstances().Count() + 1) * ROUNDS_PER_INSTANCE)
                    continue;

                foreach (var instanceId in entryLocks.Keys.ToArray().Where(instanceId => !entryInstances.Contains(instanceId)))
                {
                    CheckCancellation();
                    entryLocks[instanceId] = new Dictionary<string, HeldLock>(StringComparer.Ordinal);
                }
                (bounded, changed) = (true, true);
            }
        }

        /// <summary>A lock's identity is the set of regions its value points to; every lock is released by value, so a release of a
        /// lock not held as such clears every held lock it may be. A call carries what its callee leaves open or closes on an object
        /// somebody else opened, which is what makes a wrapper transparent (ADR 0009).</summary>
        /// <param name="instance">The instance whose body the operation is in.</param>
        /// <param name="operation">The operation whose lock effect is read.</param>
        private LockEffect Effect(MethodInstance instance, IrOperation operation)
        {
            // Every solver of locks asks this once per operation it walks, so it is the check of each of them.
            CheckCancellation();
            if (operation is IrCallOperation call)
            {
                if (call.EnumerationRole != IrEnumerationRole.None)
                    return EnumerationEffect(instance, call);
                return Lifted(instance, call);
            }

            if (operation is not (IrAcquireOperation or IrReleaseOperation) ||
                instance.Summary.Locks.FirstOrDefault(candidate => candidate.OperationId == operation.Id) is not { } transfer)
            {
                return LockEffect.None;
            }

            var regions = transfer.Values.SelectMany(value => _heap.Resolve(instance.Id, value)).Distinct().Order(StringComparer.Ordinal).ToArray();
            // Two mechanisms on one object are independent, so the kind is part of what a release matches (TD-083).
            var key = $"{transfer.Primitive}:" +
                      (regions.Length != 0 ? "locks:" + string.Join(",", regions) : $"unresolved:{instance.Id}:{transfer.Origin}");
            if (transfer.IsAcquire && !_locks.ContainsKey(key))
            {
                var single = regions.Length == 1 && input.Executions.IsSingleObject(regions[0]) ? $"{input.Scope.ScopeId}|{regions[0]}" : null;
                var display = regions.Length == 0
                    ? $"lock on an unresolved object at {transfer.Provenance.Span.Path}:{transfer.Provenance.Span.StartLine} (identity unknown, not one object per process)"
                    : string.Join(", ", regions.Select(region => _heap.Regions[region].Display)) + (single is null ? " (not one object per process)" : "");
                _locks[key] = new LockInfo(display, single, transfer.Provenance.Span, Capacity(regions)) { Gaps = origins.Of(instance, transfer.Producers) };
            }

            return new LockEffect(transfer.IsAcquire ? LockEffectKind.Acquire : LockEffectKind.Release,
                                  new LockObject(key, key, null, IdentityUnknown: true)
                                  {
                                      Primitive = transfer.Primitive,
                                      Mode = transfer.Mode,
                                      Site = $"{instance.Id}:{operation.Id}",
                                      NamesObject = regions.Length != 0
                                  })
            {
                Permits = transfer.Permits
            };
        }

        private LockEffect EnumerationEffect(MethodInstance instance, IrCallOperation call)
        {
            if (call.EnumerationRole == IrEnumerationRole.GetEnumerator || call.EnumerationId is not int enumeration)
                return LockEffect.None;
            if (EnumerationState(instance, enumeration) is not { } flow)
                return LockEffect.None;

            var site = $"iterator:{instance.Id}:{enumeration}:";
            var held = call.EnumerationRole switch
            {
                IrEnumerationRole.Current => flow.Yield,
                IrEnumerationRole.Dispose => flow.Exit,
                _ => new Dictionary<string, HeldLock>(StringComparer.Ordinal)
            };
            return new LockEffect(LockEffectKind.IteratorState, null)
            {
                IteratorKeys = flow.Keys,
                IteratorSite = site,
                IteratorReleases = call.EnumerationRole == IrEnumerationRole.Dispose ? [.. flow.Releases, .. flow.ExitReleases] : flow.Releases,
                IteratorMayReleases = [.. flow.StepMay, .. flow.ExitMay],
                MayReleases = call.EnumerationRole == IrEnumerationRole.Dispose ? [.. flow.StepMay, .. flow.ExitMay] : flow.StepMay,
                IteratorLocks = held.ToDictionary(pair => pair.Key,
                                                  pair => pair.Value with { Lock = pair.Value.Lock with
                                                  {
                                                      Site = site + pair.Value.Lock.Site,
                                                      IsLifted = true,
                                                      IsIteratorCarry = true
                                                  } }, StringComparer.Ordinal)
            };
        }

        /// <summary>What enumerating an iterator does to locks (<see cref="EnumerationState"/>), over every iterator object the enumerated
        /// value may be (ADR 0011).</summary>
        /// <param name="Keys">The keys of every lock the iterator may hold at a step or at its end.</param>
        /// <param name="Yield">What it holds at every <c>yield return</c>.</param>
        /// <param name="Exit">What it holds when its enumeration ends.</param>
        /// <param name="Releases">The locks a step lets go on every path.</param>
        /// <param name="ExitReleases">The locks the end of the enumeration lets go on every path.</param>
        /// <param name="StepMay">The locks a step may let go.</param>
        /// <param name="ExitMay">The locks the end of the enumeration may let go.</param>
        private sealed record EnumerationLocks(IReadOnlySet<string> Keys, IReadOnlyDictionary<string, HeldLock> Yield,
                                               IReadOnlyDictionary<string, HeldLock> Exit, IReadOnlyList<LockObject> Releases,
                                               IReadOnlyList<LockObject> ExitReleases, IReadOnlyList<LockObject> StepMay,
                                               IReadOnlyList<LockObject> ExitMay);

        /// <summary>The <c>GetEnumerator</c> call of each enumeration of a body, by enumeration id: the first of its blocks in order holds,
        /// built once per body.</summary>
        /// <param name="bodyId">The id of the body, by which the calls are kept.</param>
        /// <param name="body">The body.</param>
        private Dictionary<int, IrCallOperation> GetEnumerators(string bodyId, IrBody body)
        {
            if (_getEnumerators.TryGetValue(bodyId, out var known))
                return known;

            var calls = new Dictionary<int, IrCallOperation>();
            foreach (var block in body.Blocks)
            {
                CheckCancellation();
                foreach (var operation in block.Operations)
                {
                    CheckCancellation();
                    if (operation is IrCallOperation { EnumerationRole: IrEnumerationRole.GetEnumerator, EnumerationId: int enumeration } call)
                        calls.TryAdd(enumeration, call);
                }
            }

            _getEnumerators.Add(bodyId, calls);
            return calls;
        }

        /// <summary>What enumerating one enumeration of an instance does to locks (<see cref="EnumerationState"/>), solved on a fresh stack
        /// (<see cref="FreshStack"/>).</summary>
        /// <param name="instance">The instance whose body enumerates.</param>
        /// <param name="enumeration">The enumeration's id in that body.</param>
        private EnumerationLocks? EnumerationStateOnFreshStack(MethodInstance instance, int enumeration) =>
            FreshStack.Run(() => EnumerationState(instance, enumeration));

        private EnumerationLocks? EnumerationState(MethodInstance instance, int enumeration)
        {
            // An iterator's lock effects are asked of the callee's operations in turn, so each descent enters here again.
            CheckCancellation();
            var key = (instance.Id, enumeration);
            if (_enumerationStates.TryGetValue(key, out var cached))
                return cached;
            // Solving the iterator's body asks for the lifts of what it calls, one level of the chain each time, so a deep chain goes
            // on on a fresh stack.
            if (FreshStack.IsShort && !_enumerationInProgress.Contains(key))
                return EnumerationStateOnFreshStack(instance, enumeration);
            if (!_enumerationInProgress.Add(key))
                return null;
            try
            {
                if (!input.Scope.Reachable.Bodies.TryGetValue(instance.BodyId, out var body) ||
                    !GetEnumerators(instance.BodyId, body).TryGetValue(enumeration, out var getEnumerator) ||
                    instance.Summary.OpaqueCalls.FirstOrDefault(call => call.OperationId == getEnumerator.Id) is not { } transfer)
                    return _enumerationStates[key] = null;

                var regions = transfer.Receivers.SelectMany(value => _heap.Resolve(instance.Id, value)).Distinct(StringComparer.Ordinal).ToArray();
                var objects = _heap.IteratorObjects.Where(iterator => regions.Contains(iterator.RegionId, StringComparer.Ordinal) &&
                                                _executionEdges.Contains(new CallEdge(instance.Id, getEnumerator.Id,
                                                                                      iterator.Creation.CalleeInstance, ITERATOR_ENUMERATION)))
                                               .ToArray();
                if (objects.Length == 0)
                    return _enumerationStates[key] = null;

                var keys = new HashSet<string>(StringComparer.Ordinal);
                var releases = new Dictionary<string, LockObject>(StringComparer.Ordinal);
                var exitReleases = new Dictionary<string, LockObject>(StringComparer.Ordinal);
                var stepMay = new Dictionary<string, LockObject>(StringComparer.Ordinal);
                var exitMay = new Dictionary<string, LockObject>(StringComparer.Ordinal);
                Dictionary<string, HeldLock>? atYield = null;
                Dictionary<string, HeldLock>? atExit = null;
                foreach (var iterator in objects)
                {
                    CheckCancellation();
                    var callee = _heap.Instances[iterator.Creation.CalleeInstance];
                    if (!input.Scope.Reachable.Bodies.TryGetValue(callee.BodyId, out var iteratorBody))
                        continue;
                    var state = MustHeldLocks.Compute(iteratorBody, operation => Effect(callee, operation), null, cancellationToken);
                    // An iterator closes a scope its enumerator opened exactly as a call closes its caller's (ADR 0009): an exit of a
                    // lock the body does not hold where it stands, carried only where the body lets it go on every path. An exit no
                    // `yield return` can follow runs only once the body has handed out its last element, so the enumeration lets go
                    // there and not before the loop body. An exit on some path only still lets the enumerator's lock go, on the same
                    // terms of which step it may run in, and a handler around the loop may be reached after it (ADR 0011).
                    foreach (var (operation, released) in MayLetGo(callee, iteratorBody, state))
                    {
                        CheckCancellation();
                        if (MustHeldLocks.Reaches(iteratorBody, operation.Id, candidate => candidate is IrYieldOperation, cancellationToken))
                            stepMay.TryAdd(released.Key, released);
                        else
                            exitMay.TryAdd(released.Key, released);
                    }
                    foreach (var operation in iteratorBody.Blocks.SelectMany(block => block.Operations))
                    {
                        CheckCancellation();
                        if (Effect(callee, operation) is not { Kind: LockEffectKind.Release, Lock: { } released } ||
                            !state.Operations.TryGetValue(operation.Id, out var before) || before.ContainsKey(released.Key))
                            continue;

                        if (!MustHeldLocks.ReleasesOnEveryPath(iteratorBody, candidate => Effect(callee, candidate), released.Key, cancellationToken))
                            continue;
                        if (MustHeldLocks.Reaches(iteratorBody, operation.Id, candidate => candidate is IrYieldOperation, cancellationToken))
                            releases.TryAdd(released.Key, released);
                        else
                            exitReleases.TryAdd(released.Key, released);
                    }
                    Dictionary<string, HeldLock>? oneYield = null;
                    foreach (var yield in iteratorBody.Blocks.SelectMany(block => block.Operations).OfType<IrYieldOperation>())
                    {
                        CheckCancellation();
                        if (!state.Operations.TryGetValue(yield.Id, out var held))
                            continue;
                        var holding = new Dictionary<string, HeldLock>(held, StringComparer.Ordinal);
                        keys.UnionWith(holding.Keys);
                        oneYield = MustHeldLocks.Join(oneYield, holding);
                    }
                    atYield = MustHeldLocks.Join(atYield, oneYield ?? new Dictionary<string, HeldLock>(StringComparer.Ordinal));
                    var exiting = new Dictionary<string, HeldLock>(state.AtExit, StringComparer.Ordinal);
                    var oneYieldOperation = iteratorBody.Blocks.SelectMany(block => block.Operations).OfType<IrYieldOperation>().ToArray();
                    var straightThrough = oneYieldOperation.Length == 1 &&
                                          !iteratorBody.Blocks.Any(block => block.ConditionalBranch is not null) &&
                                          !iteratorBody.Blocks.SelectMany(block => block.Operations)
                                               .OfType<IrUnknownOperation>().Any(operation => operation.OperationKind == "throw");
                    foreach (var (lockKey, held) in straightThrough
                                 ? oneYield ?? new Dictionary<string, HeldLock>(StringComparer.Ordinal)
                                 : new Dictionary<string, HeldLock>(StringComparer.Ordinal))
                    {
                        CheckCancellation();
                        if (!exiting.ContainsKey(lockKey) && !iteratorBody.Blocks.SelectMany(block => block.Operations)
                                .Any(operation => Effect(callee, operation) is { Kind: LockEffectKind.Release, Lock: { } released } &&
                                                  released.Key == lockKey))
                            exiting[lockKey] = held;
                    }
                    // The disposal also ends an enumeration left early, at a `yield return`, and runs only the `finally` around it:
                    // what the body does after that point never runs, so the loop's exit holds what both endings hold (ADR 0011).
                    if (EarlyExit(iteratorBody, state, operation => Effect(callee, operation), cancellationToken) is { } early)
                        exiting = MustHeldLocks.Join(exiting, early)!;
                    keys.UnionWith(exiting.Keys);
                    atExit = MustHeldLocks.Join(atExit, exiting);
                }

                if (objects.Length != regions.Length)
                {
                    atYield = new Dictionary<string, HeldLock>(StringComparer.Ordinal);
                    atExit = new Dictionary<string, HeldLock>(StringComparer.Ordinal);
                }
                return _enumerationStates[key] = new EnumerationLocks(keys, atYield ?? new Dictionary<string, HeldLock>(StringComparer.Ordinal),
                                                                      atExit ?? new Dictionary<string, HeldLock>(StringComparer.Ordinal),
                                                                      releases.Values.ToArray(), exitReleases.Values.ToArray(),
                                                                      stepMay.Values.ToArray(), exitMay.Values.ToArray());
            }
            finally
            {
                _enumerationInProgress.Remove(key);
            }
        }

        /// <summary>What an iterator holds when its enumeration is disposed while it stands at a <c>yield return</c>: what it holds
        /// there, less what every <c>finally</c> around that point lets go, over every such point. An entry such a <c>finally</c>
        /// makes is left out, which only ever holds less. Null for a body with no <c>yield return</c>, which always runs to its end
        /// before an element could end the loop.</summary>
        /// <param name="body">The iterator's body.</param>
        /// <param name="state">The body's must-held lock state.</param>
        /// <param name="effect">The lock effect of each operation of the body.</param>
        /// <param name="cancellationToken">Cancels the walk at its next block, <c>yield return</c>, <c>finally</c> or operation.</param>
        private static Dictionary<string, HeldLock>? EarlyExit(IrBody body, MustHeldState state, Func<IrOperation, LockEffect> effect,
                                                               CancellationToken cancellationToken)
        {
            Dictionary<string, HeldLock>? early = null;
            for (var ordinal = 0; ordinal < body.Blocks.Count; ordinal++)
            {
                WorkCancellation.Check();
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var yield in body.Blocks[ordinal].Operations.OfType<IrYieldOperation>())
                {
                    WorkCancellation.Check();
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!state.Operations.TryGetValue(yield.Id, out var held))
                        continue;
                    var left = new Dictionary<string, HeldLock>(held, StringComparer.Ordinal);
                    foreach (var @finally in body.Regions.Where(region => region.Kind == IrRegionKind.Finally))
                    {
                        WorkCancellation.Check();
                        cancellationToken.ThrowIfCancellationRequested();
                        if (body.Regions.FirstOrDefault(region => region.Parent == @finally.Parent && region.Kind == IrRegionKind.Try) is not
                                { } guarded || ordinal < guarded.FirstBlockOrdinal || ordinal > guarded.LastBlockOrdinal)
                            continue;
                        foreach (var operation in body.Blocks.Skip(@finally.FirstBlockOrdinal)
                                                     .Take(@finally.LastBlockOrdinal - @finally.FirstBlockOrdinal + 1)
                                                     .SelectMany(block => block.Operations))
                        {
                            WorkCancellation.Check();
                            cancellationToken.ThrowIfCancellationRequested();
                            if (effect(operation) is not { Kind: LockEffectKind.Release } release)
                                continue;
                            // As a release performed here would: an object not held as such may be any held monitor.
                            if (release.Lock is not { } released || !left.Remove(released.Key) && released.IdentityUnknown)
                                left.Clear();
                        }
                    }
                    early = MustHeldLocks.Join(early, left);
                }
            }

            return early;
        }

        /// <summary>What a call does to a primitive its callee does not enter and leave itself: entering one it leaves open is an
        /// entry here, and leaving one it never entered — the disposal of a scope its caller opened — is a release here. Only one
        /// such primitive is carried, and only when every callee the call may reach agrees on it (ADR 0009).</summary>
        /// <param name="instance">The calling instance.</param>
        /// <param name="call">The call whose callees carry the effect.</param>
        private LockEffect Lifted(MethodInstance instance, IrCallOperation call)
        {
            // The walk is over before any lock is solved, so what a call may run is read off its edges once.
            if (!_liftedCallees.TryGetValue(instance, out var calls))
                _liftedCallees.Add(instance, calls = new Dictionary<IrCallOperation, string[]>(ReferenceEqualityComparer.Instance));
            if (!calls.TryGetValue(call, out var callees))
            {
                var iteratorMember = _heap.IteratorMemberReceivers.ContainsKey((instance.Id, call.Id));
                callees = ExecutionCalls(instance.Id, call.Id).Where(edge => !iteratorMember || edge.Reason is not (ITERATOR_ENUMERATION or "delegate"))
                                                              .Select(edge => edge.CalleeInstance)
                                                              .Distinct(StringComparer.Ordinal)
                                                              .ToArray();
                calls.Add(call, callees);
            }

            if (callees.Length == 0)
                return LockEffect.None;

            var lifted = callees.Select(LiftedOf).ToArray();
            // What any callee may let go of its caller's is gone after the call, whichever callee runs.
            var mayRelease = lifted.SelectMany(item => item.MayRelease).DistinctBy(released => released.Key).ToArray();
            // A spawned async body hands control back at its first `await`, so its caller holds only what the body holds there.
            var entries = callees.Zip(lifted, (callee, item) => IsAsyncSpawn(call, callee) ? item.Returned : item.Opened).ToArray();
            if (Single(entries) is { } opened && CanExclude(opened))
            {
                // Every callee that may run hands over its own holding, so the entry keeps what is true of it on any of them.
                var holdings = entries.SelectMany(held => held).Where(held => held.Lock.Key == opened.Lock.Key).ToArray();
                return new LockEffect(LockEffectKind.Acquire, opened.Lock with { Site = $"{instance.Id}:{call.Id}", IsLifted = true })
                {
                    Carried = opened with
                    {
                        CrossesSuspension = holdings.Any(held => held.CrossesSuspension),
                        IsPaired = holdings.All(held => held.IsPaired)
                    },
                    MayReleases = mayRelease
                };
            }
            if (Single(lifted.Select(item => item.Closed)) is { } closed && CanExclude(closed))
                return new LockEffect(LockEffectKind.Release, closed.Lock) { Permits = closed.IsPaired ? 1 : null, MayReleases = mayRelease };

            return LockEffect.None with { MayReleases = mayRelease };

            // The one lock the call carries. A must-effect is what every callee does, so a callee that carries nothing out of
            // itself takes the proof away: a call that may run an implementation which acquires nothing holds nothing after it,
            // whatever its siblings acquire. Among the callees that do carry something, every one that names an object at all has
            // to name the same one; a context that named none carries the effect without saying which object it is on, and it is
            // no evidence either way about the object its siblings named.
            static HeldLock? Single(IEnumerable<IReadOnlyList<HeldLock>> perCallee)
            {
                var carried = perCallee.ToArray();
                if (carried.Length == 0 || carried.Any(locks => locks.Count == 0))
                    return null;

                var named = carried.SelectMany(locks => locks).Where(held => held.Lock.NamesObject).ToArray();
                return named.Length != 0 && named.Select(held => held.Lock.Key).Distinct(StringComparer.Ordinal).Count() == 1
                    ? named[0]
                    : null;
            }
        }

        /// <summary>Whether an entry can exclude anyone at all, which is what a call carries out of its callee: a
        /// <c>SemaphoreSlim</c> whose capacity nothing proves to be one gives the caller nothing, exactly as a type the analysis
        /// does not model gives it nothing (ADR 0009).</summary>
        /// <param name="held">The held lock the entry carries.</param>
        private bool CanExclude(HeldLock held) =>
            held.Lock.Primitive != IrSynchronizationPrimitive.SemaphoreSlim ||
            (_locks.TryGetValue(held.Lock.Key, out var info) && info.Capacity == 1);

        /// <summary>Whether a call starts its callee as a spawn: an async body, not an async iterator, whose result the caller does
        /// not await at once (TD-060a).</summary>
        /// <param name="call">The call that starts the callee.</param>
        /// <param name="calleeInstance">The callee instance the call may run.</param>
        private bool IsAsyncSpawn(IrCallOperation call, string calleeInstance) =>
            !call.IsAwaitedImmediately &&
            input.Scope.Reachable.Bodies.TryGetValue(_heap.Instances[calleeInstance].BodyId, out var body) &&
            body is { IsAsync: true, IsAsyncIterator: false };

        /// <summary>What an instance leaves open and what it closes without having opened it (<see cref="LiftedOf"/>), solved on a fresh
        /// stack (<see cref="FreshStack"/>).</summary>
        /// <param name="instanceId">The instance whose body is read.</param>
        private LiftedLocks LiftedOfOnFreshStack(string instanceId) => FreshStack.Run(() => LiftedOf(instanceId));

        /// <summary>What an instance leaves open and what it closes without having opened it, read from its own body alone.</summary>
        /// <param name="instanceId">The instance whose body is read.</param>
        private LiftedLocks LiftedOf(string instanceId)
        {
            // A callee's lifted locks are read off its own body's, so each descent into a callee enters here again.
            CheckCancellation();
            if (_lifted.TryGetValue(instanceId, out var known))
                return known;
            // Solving the body asks for the lifts of its callees, one level of the chain of calls each time, so a deep chain goes on on
            // a fresh stack, the whole body's solve with it.
            if (FreshStack.IsShort && !_liftingInProgress.Contains(instanceId))
                return LiftedOfOnFreshStack(instanceId);
            if (!_liftingInProgress.Add(instanceId))
                return LiftedLocks.None;

            var lifted = LiftedLocks.None;
            if (input.Scope.Reachable.Bodies.TryGetValue(_heap.Instances[instanceId].BodyId, out var body))
            {
                var state = MustHeldLocks.Compute(body, operation => Effect(_heap.Instances[instanceId], operation), null, cancellationToken);
                var candidates = body.Blocks.SelectMany(block => block.Operations)
                                     .Select(operation => (operation, Effect: Effect(_heap.Instances[instanceId], operation)))
                                     .Where(item => item.Effect is { Kind: LockEffectKind.Release, Lock: { } } &&
                                                    state.Operations.TryGetValue(item.operation.Id, out var held) &&
                                                    !held.ContainsKey(item.Effect.Lock!.Key))
                                     // An exit that gives back more permits than an entry takes is carried as such, so that the
                                     // caller whose scope it closes counts what came back and not merely that something did (R3).
                                     .Select(item => new HeldLock(1, item.Effect.Lock!, item.operation.Id) { IsPaired = item.Effect.Permits == 1 })
                                     .DistinctBy(held => held.Lock.Key)
                                     .ToArray();
                // A release somewhere in the body is a release on some path. What the caller's scope needs is a release on every
                // path, so each candidate is re-solved from a state that already holds it: it is carried back only where the body
                // ends holding it no longer, which is what a `Dispose` with a conditional release fails (R3, R4, ADR 0009).
                var closed = candidates.Where(held => MustHeldLocks.ReleasesOnEveryPath(
                                                          body, operation => Effect(_heap.Instances[instanceId], operation), held.Lock.Key,
                                                          cancellationToken))
                                       .ToArray();
                var returned = new Dictionary<string, HeldLock>(state.AtExit, StringComparer.Ordinal);
                foreach (var suspension in body.Blocks.SelectMany(block => block.Operations).Where(operation => operation is IIrSuspension))
                {
                    CheckCancellation();
                    if (state.Operations.TryGetValue(suspension.Id, out var held))
                        returned = MustHeldLocks.Join(returned, new Dictionary<string, HeldLock>(held, StringComparer.Ordinal))!;
                }
                lifted = new LiftedLocks(state.AtExit.Values.ToArray(), closed, returned.Values.ToArray())
                {
                    MayRelease = MayLetGo(_heap.Instances[instanceId], body, state).Select(item => item.Lock)
                                                                                   .DistinctBy(released => released.Key)
                                                                                   .ToArray()
                };
            }

            _liftingInProgress.Remove(instanceId);
            _lifted[instanceId] = lifted;
            return lifted;
        }

        /// <summary>The locks a body may let go without ever taking them itself, which can only be its caller's or its enumerator's:
        /// an exit where the body's own must-state does not hold the lock, and whatever a call or an enumeration in it may let go.
        /// An exit every path to which passes the body's own entry of that lock may be the exit of that entry: the exit of a
        /// <c>lock</c> statement stands behind the flag its lowering tests, which the must-state does not follow, and would
        /// otherwise read as an exit of somebody else's lock. An entry on another path than the exit is no such evidence, and
        /// neither is one a loop only reaches after the exit (R5). A semaphore that excludes nobody protects nobody, so letting it
        /// go takes nothing away (R8, ADR 0009).</summary>
        /// <param name="instance">The instance whose body is read.</param>
        /// <param name="body">The instance's body.</param>
        /// <param name="state">The body's own must-held lock state.</param>
        private IEnumerable<(IrOperation Operation, LockObject Lock)> MayLetGo(MethodInstance instance, IrBody body, MustHeldState state)
        {
            var effects = body.Blocks.SelectMany(block => block.Operations)
                              .Where(operation => state.Operations.ContainsKey(operation.Id))
                              .Select(operation => (Operation: operation, Effect: Effect(instance, operation)))
                              .ToArray();
            foreach (var (operation, effect) in effects)
            {
                CheckCancellation();
                var exits = effect is { Kind: LockEffectKind.Release, Lock: { } released } && !state.Operations[operation.Id].ContainsKey(released.Key)
                    ? [released]
                    : Array.Empty<LockObject>();
                foreach (var exit in exits.Concat(effect.IteratorReleases ?? []).Concat(effect.MayReleases ?? []))
                {
                    CheckCancellation();
                    if (MustHeldLocks.ReachesWithoutEntry(body, candidate => Effect(instance, candidate), exit.Key, operation.Id,
                                                          cancellationToken) &&
                        CanExclude(new HeldLock(1, exit, operation.Id)))
                        yield return (operation, exit);
                }
            }
        }

        /// <summary>The loads each return value, parameter, capture cell and store depends on, as sets that only grow over the
        /// execution's instances and edges, iterated until none changes.</summary>
        private void SolveDependencies()
        {
            var changed = true;
            while (changed)
            {
                CheckCancellation();
                changed = false;
                foreach (var instanceId in VisitedInstances())
                {
                    CheckCancellation();
                    var instance = _heap.Instances[instanceId];
                    var summary = instance.Summary;
                    foreach (var @return in summary.Returns)
                    {
                        CheckCancellation();
                        changed |= Grow(Get(_returnLoads, instanceId), Loads(instance, @return.Dependencies));
                    }

                    foreach (var parameter in summary.RefParameters)
                    {
                        CheckCancellation();
                        changed |= Grow(Get(_refParameterLoads, (instanceId, parameter.Ordinal)), Loads(instance, parameter.Dependencies));
                    }

                    foreach (var store in summary.CapturedStores)
                    {
                        CheckCancellation();
                        foreach (var cell in CellsOf(instance, store.Cell))
                        {
                            CheckCancellation();
                            changed |= Grow(Get(_cellLoads, cell), Loads(instance, store.Dependencies));
                        }
                    }

                    foreach (var variable in summary.Variables.Where(variable => variable.Cell is not null))
                    {
                        CheckCancellation();
                        foreach (var cell in CellsOf(instance, variable.Cell!))
                        {
                            CheckCancellation();
                            changed |= Grow(Get(_cellLoads, cell), Loads(instance, variable.Dependencies));
                        }
                    }

                    foreach (var call in summary.Calls)
                    {
                        CheckCancellation();
                        foreach (var edge in ExecutionCalls(instanceId, call.OperationId))
                        {
                            CheckCancellation();
                            foreach (var argument in call.Arguments)
                            {
                                CheckCancellation();
                                changed |= Grow(Get(_parameterLoads, (edge.CalleeInstance, argument.ParameterOrdinal)), Loads(instance, argument.Dependencies));
                            }
                        }
                    }
                }
            }
        }

        /// <summary>The places a capture cell is in for an instance: its slot of the closure of each run of the body declaring it (R4).</summary>
        /// <param name="instance">The instance reading or writing the cell.</param>
        /// <param name="cell">The capture cell.</param>
        private IEnumerable<(string Closure, string Slot)> CellsOf(MethodInstance instance, IrClosureCell cell) =>
            _heap.ClosuresOf(instance, cell).Select(closure => (closure, WholeProgram.ClosureSlot(cell)));

        private HashSet<(string Instance, int Operation)> Loads(MethodInstance instance, IEnumerable<ValueDependency> dependencies)
        {
            var loads = new HashSet<(string, int)>();
            foreach (var dependency in dependencies)
            {
                CheckCancellation();
                switch (dependency)
                {
                    case LoadDependency load:
                        loads.Add((instance.Id, load.OperationId));
                        break;
                    case ParameterDependency parameter:
                        loads.UnionWith(_parameterLoads.GetValueOrDefault((instance.Id, parameter.Ordinal)) ?? []);
                        break;
                    case CapturedDependency captured:
                        foreach (var cell in CellsOf(instance, captured.Cell))
                        {
                            CheckCancellation();
                            loads.UnionWith(_cellLoads.GetValueOrDefault(cell) ?? []);
                        }

                        break;
                    case CallDependency call:
                        foreach (var edge in ExecutionCalls(instance.Id, call.OperationId))
                        {
                            CheckCancellation();
                            loads.UnionWith(_returnLoads.GetValueOrDefault(edge.CalleeInstance) ?? []);
                        }

                        break;
                    case RefResultDependency result:
                        foreach (var edge in ExecutionCalls(instance.Id, result.OperationId))
                        {
                            CheckCancellation();
                            loads.UnionWith(_refParameterLoads.GetValueOrDefault((edge.CalleeInstance, result.Ordinal)) ?? []);
                        }

                        break;
                }
            }

            return loads;
        }

        /// <summary>
        /// A frame a tail's binding reads (<see cref="TailFrameOf"/>): the start of a tail this execution runs, or the frame of a caller
        /// that made a call starting a tail, or its own body, before this execution. It stands for every call that started its body at
        /// once, none of them on the path: a parameter names the places any of those calls handed over, each cut as that call cut it,
        /// a value only where every call hands the same, and a guard holds only where it holds of every call. What it binds is worked
        /// out once and kept, so the work grows with the calls, not with the chains of calls.
        /// </summary>
        /// <param name="starts">The calls that started the body.</param>
        /// <param name="execution">The execution a caller's frame ran in, where a field it read is asked whether it may have been under
        /// construction; null for a tail's start, which this execution walks.</param>
        private sealed class TailFrame(IReadOnlyList<TailStart> starts, string? execution)
        {
            internal IReadOnlyList<TailStart> Starts { get; } = starts;

            internal string? Execution { get; } = execution;

            /// <summary>The calls that bind the frame, each with its caller's frame, once they are worked out.</summary>
            internal List<(MethodInstance Instance, PathNode Node, CallTransfer Call)>? Calls { get; set; }

            /// <summary>The value each parameter is bound to, null where the calls disagree; one being worked out maps to null.</summary>
            internal Dictionary<int, ValueTerm?> Values { get; } = [];

            /// <summary>The guards that hold of every call, once worked out; empty while they are.</summary>
            internal List<PathPredicate>? Guards { get; set; }

            /// <summary>What the frame is handed by reference or as a collection (<see cref="Binding(PathNode)"/>).</summary>
            internal BindingSet? Binding { get; set; }

            /// <summary>Whether <see cref="Binding"/> is worked out.</summary>
            internal bool HasBinding { get; set; }

            /// <summary>Every reference the frame was asked to resolve, resolved, being resolved or resolved within a chain; past
            /// <see cref="MAX_FRAME_REFERENCES"/> of them a new one is the unknown cell.</summary>
            internal HashSet<ReferenceTarget> Asked { get; } = [];

            /// <summary>Every reference the frame was asked to name places for (<see cref="Places"/>); past
            /// <see cref="MAX_FRAME_REFERENCES"/> of them a new one names <see cref="BoundPlace.Widened"/>.</summary>
            internal HashSet<ReferenceTarget> PlacesAsked { get; } = [];
        }

        /// <summary>One place a binding names: <see cref="Storage"/> — a field of the objects its bases point to, with the struct fields
        /// below it, or a value of one instance's own — seen through the window the calls cut of it, which starts at
        /// <see cref="Start"/> of the storage for <see cref="Length"/> cells, and <see cref="Cells"/>, the cells named, in the storage's
        /// own coordinates. Two chains of slices that cut the same window are one place; <see cref="Widened"/> stands for more places
        /// than a binding tells apart, and for a window whose start is not known.</summary>
        /// <param name="Storage">The storage; null only for <see cref="Widened"/>.</param>
        /// <param name="Start">Where the window starts in the storage.</param>
        /// <param name="Length">How many cells the window has, null where that is not known.</param>
        /// <param name="Cells">The cells named, null for the window itself.</param>
        private readonly record struct BoundPlace(string? Storage, long Start, long? Length, ElementSelector? Cells)
        {
            /// <summary>More places than a binding tells apart: a binding that names it equals no other (<see cref="BindingSet"/>).</summary>
            internal static BoundPlace Widened => default;

            /// <summary>Whether this is <see cref="Widened"/>.</summary>
            internal bool IsWidened => Storage is null;

            /// <summary>The place as a callee sees it through a window a call cuts of it, the callee naming some cells of that window:
            /// the windows fold, start on start, so the result is in the storage's own coordinates; a cut whose start is not known
            /// is <see cref="Widened"/>.</summary>
            /// <param name="shift">Where the call's window starts in this place, null where that is not known.</param>
            /// <param name="length">How many cells the call's window has, null where that is not known.</param>
            /// <param name="cells">The cells the callee names, in the window's coordinates; null for the window itself.</param>
            internal BoundPlace Through(long? shift, long? length, ElementSelector? cells)
            {
                if (IsWidened || shift is not { } offset)
                    return Widened;
                var start = Start + offset;
                long? count = (length, Length) switch
                {
                    ({ } cut, { } whole) => Math.Min(cut, whole - offset),
                    ({ } cut, null) => cut,
                    (null, { } whole) => whole - offset,
                    _ => null
                };
                return new BoundPlace(Storage, start, count, cells?.InSlice(start, count));
            }
        }

        /// <summary>A place one argument hands its parameter.</summary>
        /// <param name="Ordinal">The parameter.</param>
        /// <param name="IsCollection">Whether the place is a collection handed over by value, rather than by reference.</param>
        /// <param name="Place">The place.</param>
        private readonly record struct BoundArgument(int Ordinal, bool IsCollection, BoundPlace Place);

        /// <summary>What a visit's caller hands it (<see cref="Binding"/>): the places its arguments hand each parameter, as a set.</summary>
        /// <param name="places">The places.</param>
        private sealed class BindingSet(HashSet<BoundArgument> places)
        {
            private readonly bool _widened = places.Any(place => place.Place.IsWidened);

            /// <summary>Whether two bindings hand the same places; one that names more places than it tells apart is the same as
            /// none, so a recursive call under it is walked again until the path budget ends it (TD-090).</summary>
            /// <param name="other">The other binding.</param>
            internal bool SameAs(BindingSet other) => !_widened && !other._widened && places.SetEquals(other.Places);

            private HashSet<BoundArgument> Places => places;
        }

        /// <summary>
        /// What tail frames' references resolve to or name, each worked out once, where a chain of frames may come back to a reference
        /// still being worked out. Such a reference gives the chain nothing there, since the reference names it all itself, so what is
        /// worked out below it lacks only what it names: that is kept for good only where no chain came back past it, and until the
        /// outermost reference a chain came back to is worked out it is reused as it stands, so each reference is worked out once per
        /// chain rather than once per way into it.
        /// </summary>
        /// <typeparam name="TValue">What a reference resolves to or names.</typeparam>
        private sealed class ChainMemo<TValue>
        {
            private readonly Dictionary<(TailFrame Frame, ReferenceTarget Target), TValue> _kept = [];
            private readonly Dictionary<(TailFrame Frame, ReferenceTarget Target), TValue> _inChain = [];
            private readonly List<(TailFrame Frame, ReferenceTarget Target)> _open = [];
            private int _chain = int.MaxValue;

            /// <summary>What a frame's reference resolves to or names: kept, reused within the chain being worked out, the value of a
            /// reference still being worked out where the chain comes back to it, or worked out now.</summary>
            /// <param name="frame">The frame.</param>
            /// <param name="target">The reference.</param>
            /// <param name="work">Works the value out, whole.</param>
            /// <param name="whileOpen">The value of a reference a chain comes back to.</param>
            /// <param name="cyclic">Whether the chain came back to the reference.</param>
            internal TValue Get(TailFrame frame, ReferenceTarget target, Func<TValue> work, TValue whileOpen, out bool cyclic)
            {
                cyclic = false;
                var key = (frame, target);
                if (_kept.TryGetValue(key, out var known) || _inChain.TryGetValue(key, out known))
                    return known;
                var open = _open.IndexOf(key);
                if (open >= 0)
                {
                    _chain = Math.Min(_chain, open);
                    cyclic = true;
                    return whileOpen;
                }

                _open.Add(key);
                var at = _open.Count - 1;
                TValue value;
                try
                {
                    value = work();
                }
                finally
                {
                    _open.RemoveAt(at);
                }

                if (_chain >= at)
                {
                    _kept[key] = value;
                    if (_chain == at)
                    {
                        _chain = int.MaxValue;
                        _inChain.Clear();
                    }
                }
                else
                {
                    _inChain[key] = value;
                }

                return value;
            }
        }

        /// <summary>One place a reference points to; a null <see cref="Cell"/> is a place nothing proves, which coverage counts and
        /// no access stands for (R3).</summary>
        /// <param name="Cell">The cell the reference reaches, or <see langword="null"/> for a place nothing proves.</param>
        /// <param name="Instance">The instance whose frame names the cell.</param>
        /// <param name="Node">The path of that frame.</param>
        private sealed record ResolvedReference(ReferenceCell? Cell, MethodInstance Instance, PathNode Node)
        {
            /// <summary>Whether a reference without a cell names no heap storage at all: a parameter its caller bound to a reference
            /// to a variable of its own, a copy (R2), rather than a place nothing proves.</summary>
            public bool IsLocal { get; init; }
        }

        /// <summary>Resolves references in their own frames, following the finite caller path and summarizing a cyclic descent.</summary>
        /// <param name="targets">The targets to resolve.</param>
        /// <param name="instance">The instance that names the targets.</param>
        /// <param name="node">Its bound caller path.</param>
        /// <param name="descent">The calls already on the current descent.</param>
        private IEnumerable<ResolvedReference> ResolveReferences(IEnumerable<ReferenceTarget> targets, MethodInstance instance,
                                                                  PathNode node, HashSet<(string Instance, int Operation)>? descent = null)
        {
            // Each descent into a caller or a callee enters here again, so this check is the one of every recursion below.
            CheckCancellation();
            descent ??= [];
            var unproven = new ResolvedReference(null, instance, node);
            var frame = TailFrameOf(node);
            foreach (var target in targets)
            {
                CheckCancellation();
                // Every way down names at least one place, or says that it names none: a reference is never lost silently. A parameter
                // its caller handed no place for was bound to a variable of the caller's own. A chain that comes back to a tail frame
                // the resolution is working out names what the frame's other calls hand over, there, and nothing here.
                var any = false;
                var (results, cyclic) = frame is null ? (Resolve(target), false) : FrameResolved(frame, target);
                foreach (var resolved in results)
                {
                    CheckCancellation();
                    any = true;
                    yield return resolved;
                }
                if (!any && !cyclic)
                    yield return target is ReferenceParameter && Callers().Count != 0 ? unproven with { IsLocal = true } : unproven;
            }

            // A tail frame resolves each reference once (ChainMemo); past the references it keeps apart, a cell of a collection it got
            // by value is the unknown cell of what any of its calls handed over, as a selector past its budget is unknown (TD-043).
            // Every reference it was asked counts, those it is still resolving included: a frame that calls itself with a window cut
            // further each time asks a new reference at every level, none resolved yet, and the unknown cell ends the chain as a
            // reference it comes back to.
            (IEnumerable<ResolvedReference> Results, bool Cyclic) FrameResolved(TailFrame tailFrame, ReferenceTarget target)
            {
                if (!tailFrame.Asked.Contains(target) && tailFrame.Asked.Count >= MAX_FRAME_REFERENCES && target is ReferenceParameterElement element)
                    target = UnknownCell(element);
                tailFrame.Asked.Add(target);
                var list = _resolutions.Get(tailFrame, target, () =>
                {
                    Counters.TailFrameWork++;
                    // Calls that hand over one place give it once: a frame's list is its distinct places, not one copy for each call
                    // and each chain of calls above it.
                    return Resolve(target).Distinct().ToList();
                }, [], out var cyclic);
                return (list, cyclic);
            }

            IEnumerable<ResolvedReference> Resolve(ReferenceTarget target)
            {
                switch (target)
                {
                    case ReferenceCell cell:
                        yield return new ResolvedReference(cell, instance, node);
                        break;
                    case ReferenceParameter parameter:
                        foreach (var bound in Callers())
                        {
                            CheckCancellation();
                            foreach (var argument in bound.Call.Arguments.Where(argument => argument.ParameterOrdinal == parameter.Ordinal))
                            {
                                CheckCancellation();
                                foreach (var resolved in ResolveReferences(argument.References, bound.Instance, bound.Node, descent))
                                {
                                    CheckCancellation();
                                    yield return resolved;
                                }
                            }
                        }
                        break;
                    // A cell of a collection the body got by value is that cell of the collection the caller handed over, moved by
                    // the slice the caller cut. The index is the callee's own value, so its expression is bound where it is written
                    // — which is what ties it to the guards of every caller over the value it came from (R1) — and crosses the call
                    // already bound.
                    case ReferenceParameterElement element when Callers().Count != 0:
                        var term = element.IsTermBound ? element.Term : element.Term is { } written ? Bind(written, instance, node) : null;
                        foreach (var (bound, argument) in Callers().SelectMany(bound => bound.Call.Arguments
                                                                                              .Where(argument => argument.ParameterOrdinal == element.Ordinal)
                                                                                              .Select(argument => (bound, argument))))
                        {
                            CheckCancellation();
                            var collection = argument.Collection;
                            var selector = collection is not null ? element.Selector.InSlice(collection.Shift, collection.Length) : ElementSelector.Unknown;
                            // An offset the caller computes is bound where the call stands, as the callee's index is where it is
                            // written (TD-092).
                            var shifted = term is null ? null
                                : collection?.Shift is { } shift ? shift == 0 ? term : BindSum(term, new ConstantTerm(shift, term.Width, term.Signed))
                                : collection?.Offset is { } offset && offset.Width == term.Width && offset.Signed == term.Signed
                                    ? BindSum(term, Bind(offset, bound.Instance, bound.Node))
                                    : null;
                            var outer = collection?.Collection switch
                            {
                                ReferenceCell cell => selector == ElementSelector.Unknown && shifted is null ? UnknownCell(cell)
                                    : (ReferenceTarget)(cell with { Selector = selector, SelectorTerm = shifted, IsTermBound = true }),
                                ReferenceParameterElement parameter => selector == ElementSelector.Unknown && shifted is null ? UnknownCell(parameter)
                                    : parameter with { Selector = selector, Term = shifted, IsTermBound = true },
                                ReferenceCallCollection call => call,
                                _ => ReferenceUnproven.Instance
                            };
                            foreach (var resolved in ResolveReferences([outer], bound.Instance, bound.Node, descent))
                            {
                                CheckCancellation();
                                yield return resolved;
                            }
                        }
                        break;
                    // A cell of a collection a call returned is in the storage the callee's returns name; which cell is unknown,
                    // since nothing but those returns says how that storage is cut (R3, R4).
                    case ReferenceCallCollection returned:
                        foreach (var edge in FrameCalls(instance, node, returned.OperationId))
                        {
                            CheckCancellation();
                            var callee = _heap.Instances[edge.CalleeInstance];
                            var calleeNode = new PathNode(new State(callee.Id, node.State.Segment), node, edge);
                            foreach (var resolved in Descend(returned.OperationId, callee, calleeNode, ReturnKind.Collection))
                            {
                                CheckCancellation();
                                yield return resolved.Cell is { } cell
                                    ? resolved with { Cell = UnknownCell(cell) with { IsOnCollection = true } }
                                    : resolved;
                            }
                        }
                        break;
                    case ReferenceCall reference:
                        var receiverFromCall = instance.Summary.Calls.FirstOrDefault(call => call.OperationId == reference.OperationId)?
                            .Receivers.Any(value => value is CallResultValue or AwaitResultValue) == true;
                        foreach (var edge in FrameCalls(instance, node, reference.OperationId))
                        {
                            CheckCancellation();
                            var callee = _heap.Instances[edge.CalleeInstance];
                            var calleeNode = new PathNode(new State(callee.Id, node.State.Segment), node, edge);
                            foreach (var resolved in Descend(reference.OperationId, callee, calleeNode, ReturnKind.Reference))
                            {
                                CheckCancellation();
                                yield return receiverFromCall && resolved.Cell is { IsOnCollection: true } cell
                                    ? resolved with { Cell = UnknownCell(cell, keepTerm: true) }
                                    : resolved;
                            }
                        }
                        break;
                }
            }

            IEnumerable<ResolvedReference> Descend(int operation, MethodInstance callee, PathNode calleeNode, ReturnKind kind)
            {
                CheckCancellation();
                var summaries = _returnSummaries ??= new ReturnSummaries(_heap, _executionEdges, cancellationToken);
                var key = (instance.Id, operation);
                if (!descent.Add(key))
                {
                    foreach (var item in summaries.Of(callee.Id, kind))
                    {
                        CheckCancellation();
                        switch (item)
                        {
                            case ReturnParam parameter:
                                foreach (var resolved in ResolveReferences([new ReferenceParameter(parameter.Ordinal)], callee, calleeNode, descent))
                                {
                                    CheckCancellation();
                                    yield return resolved;
                                }
                                break;
                            case ReturnParamCollection parameter:
                                foreach (var resolved in ResolveReferences([parameter.Element], callee, calleeNode, descent))
                                {
                                    CheckCancellation();
                                    yield return resolved;
                                }
                                break;
                            case ReturnCell cell:
                                var owner = _heap.Instances[cell.Instance];
                                // The cell stays in the frame that wrote it, not the frame where the cycle closes.
                                var ownerNode = calleeNode;
                                while (ownerNode.Parent is { } parent && ownerNode.State.Instance != owner.Id)
                                {
                                    CheckCancellation();
                                    ownerNode = parent;
                                }
                                if (ownerNode.State.Instance != owner.Id)
                                    ownerNode = new PathNode(new State(owner.Id, node.State.Segment), calleeNode, null);
                                yield return new ResolvedReference(cell.Cell, owner, ownerNode);
                                break;
                            case ReturnUnproven:
                                yield return unproven;
                                break;
                        }
                    }
                    yield break;
                }
                try
                {
                    var returned = kind == ReturnKind.Reference ? callee.Summary.ReferenceReturns : callee.Summary.CollectionReturns;
                    foreach (var resolved in ResolveReferences(returned, callee, calleeNode, descent))
                    {
                        CheckCancellation();
                        yield return resolved;
                    }
                }
                finally
                {
                    descent.Remove(key);
                }
            }

            IReadOnlyList<(MethodInstance Instance, PathNode Node, CallTransfer Call)> Callers() => BindingCalls(node);
        }

        /// <summary>An access a visit makes, with the frame that names it: the visit's own, or a caller's for a reference resolved
        /// there.</summary>
        /// <param name="Access">The access.</param>
        /// <param name="Source">The instance whose frame names the access.</param>
        /// <param name="SourceNode">The path of that frame.</param>
        /// <param name="IsReference">Whether the access is made through a reference.</param>
        /// <param name="IsStable">Whether the access is the same object on every visit, the summary's own or one this collector keeps,
        /// so that its resources are worked out once; one made anew for the visit is worked out again.</param>
        /// <param name="IsUnseenWrite">Whether the visit comes from an unknown effect or a model effect, whose write kind is kept before ownership downgrades.</param>
        /// <param name="IsPathFree">Whether the access is one of the visit's path-free accesses, which the emission reads the visit's
        /// path for the guards of and nothing else, and which are decided together (ADR 0041): an access of the summary with no
        /// selector term, or one of a list made without reading the path.</param>
        private readonly record struct VisitAccess(SummaryAccess Access, MethodInstance Source, PathNode SourceNode, bool IsReference,
                                                   bool IsStable, bool IsUnseenWrite = false, bool IsPathFree = false);

        /// <summary>What the emission tells accesses apart by, besides their guards. The strings are their numbers
        /// (<see cref="TextNumbers"/>): equal numbers are equal strings, so the key tells apart what the strings do, and a lookup
        /// hashes no string (issue 464).</summary>
        /// <param name="Body">The number of the body making the access.</param>
        /// <param name="Operation">The access's operation.</param>
        /// <param name="Resource">The key of the identity of the resource it touches (<see cref="AccessResource.KeyIn"/>).</param>
        /// <param name="Kind">What it does to the resource.</param>
        /// <param name="Local">Whether it is construction-local.</param>
        /// <param name="Held">The number of the protections it holds, as one key.</param>
        /// <param name="Root">The number of the root its call path starts at.</param>
        /// <param name="Term">The number of the expression naming its cell.</param>
        /// <param name="Fresh">Whether this observation reaches a fresh object's own field.</param>
        /// <param name="LibraryInternal">Whether a library body touches a library-internal object.</param>
        private readonly record struct EmittedKey(int Body, int Operation, ResourceKey Resource, AccessOperation Kind, bool Local, int Held, int Root,
                                                  int Term, bool Fresh, bool LibraryInternal);

        /// <summary>The locks an operation holds, with the number of the key the emission tells their protections apart by.</summary>
        /// <param name="Held">The locks.</param>
        /// <param name="Key">The number of their key (<see cref="HeldKey"/>).</param>
        private sealed record HeldLocksAt(IReadOnlyList<HeldProtectionInfo> Held, int Key);

        /// <summary>What the stores of the visited instances say of one access of an instance on one resource (R1): the reads that
        /// feed it, whether it is a read folded into a write, and whether a compare-and-swap checks the cell against it. One entry
        /// answers all three, so the emission looks once (issue 464).</summary>
        private sealed class Feed
        {
            /// <summary>The instances and operations of the reads that feed the write, in the order found; null for none.</summary>
            internal List<(string Instance, int Operation)>? Sources { get; set; }

            /// <summary>Whether the access is a read folded into a write of the very resource.</summary>
            internal bool Dropped { get; set; }

            /// <summary>Whether a compare-and-swap of the write checks the cell against what its reads produced.</summary>
            internal bool Verified { get; set; }
        }

        /// <summary>An access the emission keeps for its key, with the numbers of its guards' keys, as bits.</summary>
        /// <param name="Conditions">The numbers of its guards' keys.</param>
        /// <param name="Access">The access.</param>
        private sealed record KeptAccess(ulong[] Conditions, Access Access);

        /// <summary>The guards one access of an instance was emitted under in this execution, on the visits whose path the emission
        /// read for its guards alone (ADR 0041).</summary>
        private sealed class EmittedGuards
        {
            /// <summary>The sets of guards, each as the numbers of its guards' keys; none includes another.</summary>
            internal List<ulong[]> Sets { get; } = [];

            /// <summary>How many keys the emission looks up for the access on such a visit: the same on each of them.</summary>
            internal int Keys { get; set; }
        }

        /// <summary>What this execution has emitted for one instance (ADR 0041): the guards of each access that is one object on
        /// every visit, and what the visits of each segment of its body emitted together.</summary>
        private sealed class EmittedInstance
        {
            /// <summary>The guards each access was emitted under, by the access object.</summary>
            internal Dictionary<SummaryAccess, EmittedGuards> Accesses { get; } = new(ReferenceEqualityComparer.Instance);

            /// <summary>What the visits of each segment emitted together; an instance runs few segments.</summary>
            internal List<EmittedState> States { get; } = [];

            /// <summary>What the visits of a segment emitted together, null before the first of them.</summary>
            /// <param name="segment">The segment.</param>
            internal EmittedState? StateOf(BodySegment segment)
            {
                // bounded: the segments of one body.
                foreach (var state in States)
                {
                    if (state.Segment == segment)
                        return state;
                }

                return null;
            }
        }

        /// <summary>The guards of one list of own guards on a visit.</summary>
        /// <param name="Own">The list of own guards as the summary keeps it, which every access of one block shares.</param>
        /// <param name="Keys">The numbers of the keys of those guards bound along the visit's path and of the path's guards.</param>
        private readonly record struct OwnGuards(IReadOnlyList<SummaryPredicate> Own, ulong[] Keys);

        /// <summary>What the visits of one state, an instance with a segment of its body, emitted together in this execution
        /// (ADR 0041). A visit's path-free accesses are the summary's accesses without a selector term and the accesses of every
        /// list made without reading the path. Which lists those are is seen on the first visit and is the same on every other,
        /// since a list made without the path is made from the instance and the heap alone.</summary>
        /// <param name="segment">The segment of the instance's body.</param>
        /// <param name="pathFreeEffects">The operations of the known calls whose effects were listed without reading the path.</param>
        /// <param name="pathFreeCalls">The unresolved calls whose unknown effect was listed without reading the path.</param>
        /// <param name="readsPathForEffects">Whether the effects of some known call were listed by reading the path.</param>
        private sealed class EmittedState(BodySegment segment, HashSet<int> pathFreeEffects, HashSet<UnknownCall> pathFreeCalls,
                                          bool readsPathForEffects)
        {
            internal BodySegment Segment { get; } = segment;

            internal HashSet<int> PathFreeEffects { get; } = pathFreeEffects;

            internal HashSet<UnknownCall> PathFreeCalls { get; } = pathFreeCalls;

            internal bool ReadsPathForEffects { get; } = readsPathForEffects;

            /// <summary>For each visit that emitted its path-free accesses, unless a later one under fewer guards took its place:
            /// the guards of each list of own guards that an access of them got as far as. A visit whose guards include all of one
            /// finds every key of every path-free access taken.</summary>
            internal List<OwnGuards[]> Guards { get; } = [];

            /// <summary>How many of the path-free accesses look up a key on a visit: the same on every visit.</summary>
            internal int Accesses { get; set; }

            /// <summary>How many keys they look up.</summary>
            internal long Keys { get; set; }
        }

        private IReadOnlyList<Access> Emit()
        {
            // By the numbers of the instance and the resource, and the operation: the reads feeding each write; the loads folded into
            // one, only the load of the instance that feeds the write, since another instance of that body still reads; and the stores
            // whose compare-and-swap checks the cell against what the value it writes was read from. That, and not the name of the
            // member called, is what makes the sequence around it as atomic as the call itself (R1).
            var feeds = new Dictionary<(int Instance, int Operation, ResourceKey Resource), Feed>();
            // The reference loads folded into a write: the place nothing proves among theirs is the write's to count, as it is for
            // `r += 1` (R1, R3).
            var foldedReferences = new HashSet<(string Instance, int Operation)>();
            var visits = _visits.ToLookup(visit => visit.Node.State.Instance, visit => visit.Node, StringComparer.Ordinal);
            var referenceResources = new Dictionary<(string Instance, int Operation), IReadOnlyList<AccessResource>>();
            var standing = new Dictionary<string, IReadOnlyList<SummaryAccess>>(StringComparer.Ordinal);
            foreach (var instanceId in VisitedInstances())
            {
                CheckCancellation();
                var instance = _heap.Instances[instanceId];
                // A write through a reference is fed by its reads as a field write is, at every place the reference resolves to. One
                // that reads its place itself already is a read-modify-write, and is still fed by any other read of that place: an
                // `old` read before `r += old` is folded into it too, and its span starts there (R1). A member of the table no field
                // of its body names is fed by the checks of its body as the same member on the field is (ADR 0010).
                var stores = instance.Summary.Accesses
                                     .Concat(Standing(instance))
                                     .Where(access => access.Kind == SummaryAccessKind.Store)
                                     .Select(store => (store.OperationId, store.Dependencies, store.ComparandLoad, store.IsCompound,
                                                       Resources: Resources(instance, store)))
                                     .Concat(instance.Summary.ReferenceAccesses
                                                     .Where(access => access.Kind == SummaryAccessKind.Store)
                                                     .Select(store => (store.OperationId, store.Dependencies, ComparandLoad: (int?)null,
                                                                       IsCompound: false, Resources: ReferenceResources(instance, store))));
                foreach (var store in stores)
                {
                    CheckCancellation();
                    var loads = Loads(instance, store.Dependencies);
                    // The comparand has to be the value those reads produced, not a value computed from them: a swap that checks
                    // `old + 2` checks a number nobody ever observed in the cell (R1).
                    var observed = store.ComparandLoad is { } checkedLoad &&
                                   loads.Count != 0 &&
                                   loads.All(load => load.Operation == checkedLoad &&
                                                     string.Equals(load.Instance, instanceId, StringComparison.Ordinal));
                    foreach (var resource in store.Resources)
                    {
                        CheckCancellation();
                        var identity = IdentityOf(resource);
                        if (observed)
                            FeedOf(instance, store.OperationId, identity).Verified = true;

                        foreach (var (loadInstanceId, loadOperation) in loads.OrderBy(load => load.Instance, StringComparer.Ordinal).ThenBy(load => load.Operation))
                        {
                            CheckCancellation();
                            var loadInstance = _heap.Instances[loadInstanceId];
                            // A compound operation reaches over the whole collection: its check may read the structure while its
                            // change writes a cell, so the two meet on the collection rather than on one resource (ADR 0010). A read
                            // is matched by the resource it reaches, whatever route it took there: a field, or any reference to it.
                            var loadReferences = loadInstance.Summary.ReferenceAccesses
                                                             .Where(access => access.OperationId == loadOperation && access.Kind == SummaryAccessKind.Load)
                                                             .ToArray();
                            var reads = loadInstance.Summary.Accesses
                                                    .Concat(Standing(loadInstance))
                                                    .Where(access => access.OperationId == loadOperation && access.Kind == SummaryAccessKind.Load)
                                                    .SelectMany(load => Resources(loadInstance, load))
                                                    .Concat(loadReferences.SelectMany(load => ReferenceResources(loadInstance, load)))
                                                    .Where(candidate => IdentityOf(candidate) is var key &&
                                                                        (key == identity || store.IsCompound && key.Structural == identity.Structural))
                                                    .ToArray();
                            if (reads.Length == 0)
                                continue;

                            var feed = FeedOf(instance, store.OperationId, identity);
                            var list = feed.Sources ??= [];
                            if (!list.Contains((loadInstanceId, loadOperation)))
                                list.Add((loadInstanceId, loadOperation));
                            // Only a read of the very resource the change is on is folded into it; a check of another resource
                            // stays an access of its own.
                            if (reads.Any(candidate => IdentityOf(candidate) == identity))
                            {
                                FeedOf(loadInstance, loadOperation, identity).Dropped = true;
                                if (loadReferences.Length != 0)
                                {
                                    foldedReferences.Add((loadInstance.Id, loadOperation));
                                    FoldedReferences.Add((loadInstance.BodyId, loadOperation));
                                }
                            }
                        }
                    }
                }
            }

            var accesses = new List<Access>();
            // An access that a path under fewer guards replaces leaves the list at the end, in one pass, keeping the order of the rest:
            // finding and removing each one as it is replaced would cost the whole list every time.
            var replaced = new HashSet<Access>(ReferenceEqualityComparer.Instance);
            // The accesses made on visits from a construction entry, for the census where the counters are read (ADR 0042).
            var fromConstructions = _countsAll ? new HashSet<Access>(ReferenceEqualityComparer.Instance) : null;
            var seen = new Dictionary<EmittedKey, List<KeptAccess>>();
            // The guards the accesses of an instance were emitted under on the visits whose path the emission read for those guards
            // alone: a later such visit whose guards include them finds every key of those accesses taken, and skips them before it
            // lists them or reads their resources (ADR 0041). A new place that reads the path for an access must take that access
            // out of the path-free ones below.
            var emittedUnder = input.EmitsUnderRepeatedGuards
                ? null
                : new Dictionary<MethodInstance, EmittedInstance>(ReferenceEqualityComparer.Instance);
            foreach (var (entry, node) in _visits)
            {
                CheckCancellation();
                var instance = _heap.Instances[node.State.Instance];
                var hosted = _hosts.TryGetValue(node, out var enumerates);
                // A host runs nothing of its body and holds what no other visit of its instance does, so the rule leaves it alone.
                EmittedInstance? emittedHere = null;
                var isRuled = emittedUnder is not null && !hosted;
                if (isRuled)
                    emittedUnder!.TryGetValue(instance, out emittedHere);
                // What the enumerations along the path hold is the same for every access the visit makes.
                (bool Known, IReadOnlyDictionary<int, IReadOnlyDictionary<string, HeldLock>>? Locks) pathLocks = default;
                // The visit's path-free accesses are decided together, before any list of them is made. An earlier visit of this
                // state emitted them, each under the guards of its list of own guards; where this visit's guards include those of
                // every such list, each key of each of them holds an access under guards this visit's include. The lists are the
                // ones whose accesses got as far as their guards then, and get as far now, so their guards and the path's locks are
                // asked here only earlier than they would be.
                var emittedState = emittedHere?.StateOf(node.State.Segment);
                var skipsPathFree = false;
                if (emittedState is not null)
                {
                    foreach (var emitted in emittedState.Guards)
                    {
                        CheckCancellation();
                        if (!Includes(instance, node, emitted))
                            continue;
                        // Accesses that look up no key emit nothing whatever the path holds.
                        if (emitted.Length != 0)
                            pathLocks = (true, EnumerationPathLocks(node));
                        skipsPathFree = pathLocks.Locks is null;
                        break;
                    }
                }

                if (skipsPathFree)
                {
                    Counters.Skipped += emittedState!.Accesses;
                    Counters.SkippedKeys += emittedState.Keys;
                    Counters.SkippedVisits++;
                }

                // What this visit learns of its state where it emits its path-free accesses itself.
                HashSet<int>? pathFreeEffects = null;
                HashSet<UnknownCall>? pathFreeCalls = null;
                var readsPathForEffects = false;
                List<OwnGuards>? visitGuards = null;
                var pathFreeAccesses = 0;
                var pathFreeKeys = 0L;
                var emittedAny = false;
                // Outputs with no visible body write their target whole, independently of argument and unknown effects (R9).
                foreach (var copy in instance.Summary.StructCopies.Where(copy => copy.IsUnseenOutput && !hosted &&
                             input.Executions.Runs(instance.BodyId, node.State.Segment, copy.OperationId)))
                {
                    CheckCancellation();
                    foreach (var target in copy.Targets.SelectMany(value => _heap.Resolve(instance.Id, value)).Distinct(StringComparer.Ordinal))
                    {
                        CheckCancellation();
                        if (_heap.Regions[target].Kind is not (HeapRegionKind.StructStorage or HeapRegionKind.StructCopy))
                            continue;
                        foreach (var slot in UnseenWrites.OutputSlots(input.Scope.Program, _heap.Regions[target].TypeKey))
                        {
                            CheckCancellation();
                            UnseenFilled.Add(_heap.StorageIdentity(target, slot));
                        }
                    }
                }
                var direct = instance.Summary.Accesses
                    .Where(access => !hosted && !(skipsPathFree && access.SelectorTerm is null) &&
                                     input.Executions.Runs(instance.BodyId, node.State.Segment, access.OperationId))
                    .Select(access => new VisitAccess(access, instance, node, IsReference: false, IsStable: true,
                                                      IsPathFree: isRuled && access.SelectorTerm is null));
                var references = new List<VisitAccess>();
                foreach (var access in instance.Summary.ReferenceAccesses
                             .Where(access => !hosted && input.Executions.Runs(instance.BodyId, node.State.Segment, access.OperationId) &&
                                              !instance.Summary.ReferenceAccesses.Any(store => store.ReadModifyWriteOf == access.OperationId)))
                {
                    CheckCancellation();
                    foreach (var target in ResolveReferences(access.Targets, instance, node))
                    {
                        CheckCancellation();
                        if (target.Cell is null)
                        {
                            if (!access.IsCollectionElement && !foldedReferences.Contains((instance.Id, access.OperationId)))
                                UnprovenReferences.Add((instance.BodyId, access.OperationId));
                            if (IsUnresolvedBase(instance, access.OperationId, [], isCopy: target.IsLocal, isFresh: false,
                                                 isOnUnheldCollection: access.IsCollectionElement))
                                UnresolvedBases.Add((instance.BodyId, access.OperationId));
                            continue;
                        }

                        references.Add(new VisitAccess(ReferenceAccess(access, target), target.Instance, target.Node, IsReference: true, IsStable: false));
                    }
                }
                // A known call's effects are reads and writes of the fields they reach, made where the call stands (R3); the unknown
                // enumeration of an escaped library sequence makes what enumerating it makes, where the call that created it stands (R5).
                // Where every known call's effects are path-free and skipped, none is listed; what the listing writes besides
                // accesses it wrote on the visit that emitted them.
                var effects = hosted
                    ? enumerates ? [SequenceEnumeration(instance)] : []
                    : skipsPathFree && !emittedState!.ReadsPathForEffects ? []
                    : instance.Summary.ArgumentEffects
                              .Concat(instance.Summary.OpaqueCalls.SelectMany(call => CollectionObjects.LibraryCalls(call,
                                  value => _heap.Resolve(instance.Id, value), region => ObjectKind(region)))
                                  .Concat(instance.Summary.Calls.SelectMany(call => CollectionObjects.LibraryCalls(call,
                                      value => _heap.Resolve(instance.Id, value), region => ObjectKind(region, call.Target, instance.BodyId))))
                                  .SelectMany(call => CollectionObjects.LibraryEffects(call, call.HeldLocks)))
                              .Where(effect => !effect.IsDeferred && input.Executions.Runs(instance.BodyId, node.State.Segment, effect.OperationId))
                              .ToArray();
                // A known call's effect on a value that resolves to no region makes no access at all (R6). A slice is cut from the storage
                // a field holds, or it is a reference nothing proves into a collection no field holds.
                foreach (var effect in effects.Where(effect => effect.Values.Count != 0 &&
                                                               !effect.Values.Any(value => _heap.Resolve(instance.Id, value).Count != 0)))
                {
                    CheckCancellation();
                    if (Handed(instance, effect.ValueId) is { WouldBeAccessed: true } handed &&
                        IsUnresolvedBase(instance, effect.OperationId, [], handed.IsCopy, isFresh: false, isOnUnheldCollection: effect.IsSlice))
                        UnresolvedBases.Add((instance.BodyId, effect.OperationId));
                }

                // The effects of one known call are listed together. A list is path-free when making it read nothing of the path
                // and none of its accesses has a term to bind along it.
                var deepReads = new List<VisitAccess>();
                foreach (var call in effects.SelectMany(effect => Expanded(effect, instance, new HashSet<string>(StringComparer.Ordinal)))
                                            .GroupBy(effect => effect.OperationId))
                {
                    CheckCancellation();
                    if (skipsPathFree && emittedState!.PathFreeEffects.Contains(call.Key))
                        continue;
                    var pathReads = _pathReads;
                    var listed = WithoutReadsOfWrittenFields(
                        call.SelectMany(effect => effect.Kind switch
                            {
                                IrLibraryEffectKind.DeepRead => DeepReadAccesses(effect, instance, node),
                                IrLibraryEffectKind.Enumerate when effect.Member is not null => StandingMemberAccesses(effect, instance),
                                IrLibraryEffectKind.Enumerate => EnumerationAccesses(effect, instance, node),
                                IrLibraryEffectKind.WriteArgument => ArgumentWriteAccesses(effect, instance),
                                IrLibraryEffectKind.WriteCells => CellWriteAccesses(effect, instance, node),
                                _ => throw new System.Diagnostics.UnreachableException($"Unknown effect kind {effect.Kind}.")
                            })
                            .ToArray()).ToArray();
                    var isPathFree = isRuled && pathReads == _pathReads && Array.TrueForAll(listed, access => access.SelectorTerm is null);
                    if (isPathFree)
                        (pathFreeEffects ??= []).Add(call.Key);
                    else
                        readsPathForEffects = true;
                    foreach (var access in listed)
                    {
                        CheckCancellation();
                        deepReads.Add(new VisitAccess(access, instance, node, IsReference: false, IsStable: false, IsUnseenWrite: true, isPathFree));
                    }
                }

                // An unresolved call's unknown effect is a read and a write of every field it reaches, made where the call stands (R1).
                var unknownEffects = new List<VisitAccess>();
                foreach (var call in unknownCalls.GetValueOrDefault(instance.Id) ?? [])
                {
                    CheckCancellation();
                    if (!(hosted
                              ? Hosts(call)
                              : call.EnumeratedSequence is null && call.Work is null &&
                                input.Executions.Runs(instance.BodyId, node.State.Segment, call.OperationId)))
                    {
                        continue;
                    }

                    if (skipsPathFree && emittedState!.PathFreeCalls.Contains(call))
                        continue;
                    var pathReads = _pathReads;
                    var listed = UnknownEffectAccesses(call, instance, node);
                    var isPathFree = isRuled && pathReads == _pathReads && listed.All(access => access.SelectorTerm is null);
                    if (isPathFree)
                        (pathFreeCalls ??= new HashSet<UnknownCall>(ReferenceEqualityComparer.Instance)).Add(call);
                    foreach (var access in listed)
                    {
                        CheckCancellation();
                        unknownEffects.Add(new VisitAccess(access, instance, node, IsReference: false, IsStable: true, IsUnseenWrite: true, isPathFree));
                    }
                }

                foreach (var (access, source, sourceNode, isReference, isStable, isUnseenWrite, inPathFree) in
                         direct.Concat(references).Concat(deepReads).Concat(unknownEffects))
                {
                    CheckCancellation();
                    emittedAny = true;
                    var term = access.SelectorTerm is { } selectorTerm ? isReference ? selectorTerm : Bind(selectorTerm, source, sourceNode) : null;
                    var selector = term is ConstantTerm constant ? ElementSelector.Exact(constant.Value) : access.Selector;
                    // The guards an access runs under are the same on every resource it touches.
                    Guards? guards = null;
                    // An access that is one object on every visit and has no term to bind is also decided on its own, where the
                    // visit's path-free accesses were not skipped together: the emission reads the visit's path for the guards of
                    // such an access alone, the visit being no host and no enumeration on its path adding locks (ADR 0041). An access
                    // emitted before had a resource that got as far as its guards, and has one on this visit too, so its guards and
                    // the path's locks are asked here only earlier than they would be.
                    var isOneObject = isRuled && isStable && access.SelectorTerm is null;
                    if (isOneObject && emittedHere is not null && emittedHere.Accesses.TryGetValue(access, out var emittedBefore))
                    {
                        guards = Conditions(instance, access, node);
                        if (!pathLocks.Known)
                            pathLocks = (true, EnumerationPathLocks(node));
                        var visitKeys = guards.Keys;
                        if (pathLocks.Locks is null && emittedBefore.Sets.Exists(other => Bits.Covers(visitKeys, other)))
                        {
                            Counters.Skipped++;
                            Counters.SkippedKeys += emittedBefore.Keys;
                            if (inPathFree)
                            {
                                pathFreeAccesses++;
                                pathFreeKeys += emittedBefore.Keys;
                                Note(ref visitGuards, access.Conditions, visitKeys);
                            }

                            continue;
                        }
                    }

                    var accessKeys = 0;
                    // A stable unseen write is an unknown effect's access, kept for this execution alone (issue 454).
                    var resources = !isStable ? ResourcesOf(source, access)
                                    : isUnseenWrite ? EffectResources(source, access)
                                    : Resources(source, access);
                    if (resources.Count == 0 && !UnresolvedBases.Contains((instance.BodyId, access.OperationId)) &&
                        IsUnresolvedBase(instance, access.OperationId, BaseRegions(source, access), isCopy: false, access.IsFresh, isOnUnheldCollection: false))
                        UnresolvedBases.Add((instance.BodyId, access.OperationId));
                    foreach (var original in resources)
                    {
                        CheckCancellation();
                        Counters.Rows++;
                        var identity = isStable ? IdentityOf(original) : original.KeyIn(shares.Numbers);
                        var feed = feeds.GetValueOrDefault((NumberOf(instance).Id, access.OperationId, identity));
                        if (access.Kind == SummaryAccessKind.Load && feed is { Dropped: true })
                            continue;
                        if (access.InterfaceReceiver is { } receiver && original.Storage is { } loaded &&
                            FoldsIntoInterfaceCall(receiver, loaded.Region, loaded.Slot, instance.BodyId))
                            continue;

                        // The cell a term binds keeps the fields of the struct it holds after it (R1).
                        var resource = selector == access.Selector || original.Selector is null || original.Storage is not { } storage ? original
                            : Resource(original.RegionId!, storage, original.IsWildcard, selector, original.CollectionId);
                        var sources = feed?.Sources;
                        var isFresh = Fresh(access, source, isReference, isUnseenWrite) &&
                                      (sources is null || sources.All(load => FreshLoad(load.Instance, load.Operation)));
                        var operation = isReference && access.ReadModifyWriteOf is not null
                            ? AccessOperation.ReadModifyWrite
                            : Operation(access, sources is { Count: > 0 }, feed is { Verified: true });
                        var unseenWrite = operation is not (AccessOperation.Read or AccessOperation.AtomicRead) &&
                            (isUnseenWrite ||
                             instance.Summary.StructCopies.Any(copy => copy.IsUnseenOutput && copy.OperationId == access.OperationId))
                            ? operation : (AccessOperation?)null;
                        // An unresolved call neither changes nor keeps an object of one execution: there its unknown effect only reads,
                        // and the decision is the region's own, so a shared object it reaches still gets the whole effect (R1, R2). Where
                        // it cannot assign a readonly field of the object, its walk made the access a read already (UnseenWrites).
                        if (operation.IsUnknownEffect() &&
                            input.Executions.Ownership.GetValueOrDefault(resource.CollectionId ?? resource.RegionId!)?.Kind is OwnershipKind.Owned
                                                                                                                                  or OwnershipKind.ThreadConfined)
                            operation = operation == AccessOperation.AtomicUnknownEffect ? AccessOperation.AtomicRead : AccessOperation.Read;
                        // Two paths of one body under different guards are two accesses, whatever they touch: keeping one path's
                        // guards for both would let them decide a pair the other path is part of (R1, R8). A path under every guard
                        // of another and more adds nothing, since each pair it may be part of the other may be part of too.
                        guards ??= Conditions(instance, access, node);
                        var conditionKeys = guards.Keys;
                        var termNumber = shares.Numbers.Of(term?.ToString() ?? string.Empty);
                        var regionId = isReference ? resource.CollectionId ?? resource.RegionId! : resource.RegionId!;
                        var regionFacts = Facts(regionId);
                        // Contexts of one body that hold the same protection give one access; a context holding less stays, so the pair
                        // an occurrence keeps can be the least protected one (R5).
                        // A write through a reference that reads it first spans that read, which stands in this very body, and every
                        // other read that feeds it; only a section held over all of them protects it (R2).
                        if (!pathLocks.Known)
                            pathLocks = (true, EnumerationPathLocks(node));
                        // Work without a body runs after its starter goes on: what the starter holds where it starts it holds nothing over it.
                        // Which object is held is not the whole protection: one context may hold it for reading and another for
                        // writing, or hold it over a suspension that keeps nobody out, and those are not one access (R5).
                        var (held, heldNumber) = _workHosts.Contains(node)
                            ? NoLocksHeld()
                            : HeldOverSpan(instance.Id, access.OperationId, operation, pathLocks.Locks,
                                           isReference && access.ReadModifyWriteOf is int read ? [(instance.Id, read), .. sources ?? []] : sources);
                        var region = regionFacts.Region;
                        var touched = resource.CollectionId ?? LocatedRegion(resource.RegionId!);
                        var isLibraryInternal = input.Scope.Reachable.Admission?.IsLibraryBody(instance.BodyId) == true &&
                                                touched is not null && libraryInternal?.IsInternal(touched) == true;
                        var ownership = regionFacts.Ownership;
                        var resourceKey = ReferenceEquals(resource, original) ? identity : resource.KeyIn(shares.Numbers);
                        var bodyNumber = NumberOf(instance).Body;
                        // An access may be construction-local on one path and not on another (ADR 0018), and a construction triggered by
                        // several roots gives one access per root, so each root pair is an occurrence (R5).
                        foreach (var (local, (callPath, pathRoot)) in Localities(instance, access.OperationId, regionId, regionFacts)
                                                                          .SelectMany(local => CallPaths(instance.BodyId).Select(path => (local, path))))
                        {
                            CheckCancellation();
                            var key = new EmittedKey(bodyNumber, access.OperationId, resourceKey, operation, local, heldNumber, NumberOf(pathRoot),
                                                     termNumber, isFresh, isLibraryInternal);
                            if (!seen.TryGetValue(key, out var kept))
                                seen[key] = kept = [];
                            Counters.Keys++;
                            accessKeys++;
                            if (kept.Find(other => Bits.Covers(conditionKeys, other.Conditions)) is { } covering)
                            {
                                Counters.Hits++;
                                // The key names the body, so an access another instance of it made stands for this one (ADR 0042);
                                // only a run whose counters are read compares the instances.
                                if (_countsAll && !string.Equals(covering.Access.InstanceId, instance.Id, StringComparison.Ordinal))
                                    Counters.OtherInstanceHits++;
                                continue;
                            }

                            Counters.Emitted++;
                            for (var index = kept.Count - 1; index >= 0; index--)
                            {
                                CheckCancellation();
                                if (!Bits.Covers(kept[index].Conditions, conditionKeys))
                                    continue;
                                replaced.Add(kept[index].Access);
                                kept.RemoveAt(index);
                            }

                            var emitted = new Access(
                                resource,
                                operation,
                                Root(),
                                Symbol(instance),
                                access.Provenance.Span,
                                held.Select(info => info.Display).Order(StringComparer.Ordinal).ToArray(),
                                held.Select(info => info.SingleObjectId).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                                BindingEvidenceOf(region),
                                CodeFlow(entry, node, held, $"{operation.ToWireName()} {access.Field.ContainingType}.{access.Field.Name}", access.Provenance.Span),
                                Uncertainties(instance, region, access, resource, guards.Conditions))
                            {
                                // One object can be held by more than one mechanism at once, and the two are independent, so the
                                // holdings of an object are a list and never one entry that the last mechanism wins (TD-083). An
                                // access holding no object keeps the one empty map (issue 454).
                                HeldProtections = !held.Any(info => info.SingleObjectId is not null)
                                    ? ReadOnlyDictionary<string, IReadOnlyList<HeldProtection>>.Empty
                                    : held.Where(info => info.SingleObjectId is not null)
                                          .GroupBy(info => info.SingleObjectId!, StringComparer.Ordinal)
                                          .ToDictionary(group => group.Key,
                                                        group => (IReadOnlyList<HeldProtection>)group
                                                                 .Select(info => new HeldProtection(info.Primitive, info.Mode, info.IsExclusive))
                                                                 .Distinct()
                                                                 .ToArray(),
                                                        StringComparer.Ordinal),
                                UnseenWriteOperation = unseenWrite,
                                WritesWholeStruct = unseenWrite is not null && StructStorage.IsWholeStorage(access.Field),
                                ExecutionId = execution.Id,
                                Ownership = ownership?.Kind ?? OwnershipKind.Unknown,
                                OwnershipEvidence = ownership?.Evidence ?? [],
                                IsConstructionLocal = local,
                                IsReferenceAccess = isReference,
                                ReadSources = (sources ?? []).Select(load => ReadSourceOf(load, access.Field)).ToArray(),
                                BodyId = instance.BodyId,
                                OperationId = access.OperationId,
                                InstanceId = instance.Id,
                                CallPath = callPath,
                                SpawnSites = input.Executions.SpawnSitesOf(execution.Id, callPath),
                                PathRoot = pathRoot,
                                Conditions = guards.Conditions,
                                IsIterationIndexed = access.SelectorParameter is { } ordinal &&
                                                     IterationParameters.GetValueOrDefault(instance.BodyId, -1) == ordinal &&
                                                     (access.SelectorWidth ?? ITERATION_WIDTH) >= ITERATION_WIDTH,
                                IsFresh = isFresh,
                                IsLibraryInternal = isLibraryInternal,
                                // Values of independent executions are independent unknowns, whatever they are called in the
                                // body they come from (TD-092).
                                SelectorTerm = term,
                                GapChecks = shares.GapChecks.Get(
                                    held.SelectMany(info => info.Gaps)
                                        .Distinct()
                                        .Select(gap => new GapCheck(gap.Callee, gap.Kind, GapComponents.PROTECTION,
                                                                    "the identity of a lock one side holds may be its result"))
                                        .Concat(operation.IsUnknownEffect() && origins.AtSite(instance.BodyId, access.OperationId) is { } decided
                                                    ? new[] { new GapCheck(decided.Callee, decided.Kind, GapComponents.OPERATION,
                                                                           "one side is its unknown effect, which may read and write the resource or leave it alone") }
                                                    : Array.Empty<GapCheck>())),
                                DecidingCalls = shares.DecidingCalls.Get(
                                    held.SelectMany(info => info.Gaps).Distinct()
                                        .Select(gap => new DecidingCall(new GapCheck(gap.Callee, gap.Kind, GapComponents.PROTECTION,
                                                                                  "the identity of a lock one side holds may be its result"), gap.Call))
                                        .Concat(operation.IsUnknownEffect() && origins.AtSite(instance.BodyId, access.OperationId) is { } decidedCall
                                                    ? new[] { new DecidingCall(new GapCheck(decidedCall.Callee, decidedCall.Kind, GapComponents.OPERATION,
                                                                                          "one side is its unknown effect, which may read and write the resource or leave it alone"), decidedCall.Call) }
                                                    : Array.Empty<DecidingCall>()))
                            };
                            kept.Add(new KeptAccess(conditionKeys, emitted));
                            accesses.Add(emitted);
                            if (fromConstructions is not null && entry.Kind == ExecutionEntryKind.Construction)
                                fromConstructions.Add(emitted);
                        }
                    }

                    // Every key of the access now holds an access under these guards or under fewer, and keeps one: an access leaves
                    // its key only for one under fewer guards. A set that includes these guards says nothing they do not.
                    if (isOneObject && guards is not null && pathLocks.Locks is null)
                    {
                        if (emittedHere is null)
                            emittedUnder!.Add(instance, emittedHere = new EmittedInstance());
                        if (!emittedHere.Accesses.TryGetValue(access, out var emittedNow))
                            emittedHere.Accesses.Add(access, emittedNow = new EmittedGuards());
                        var visitKeys = guards.Keys;
                        emittedNow.Sets.RemoveAll(other => Bits.Covers(other, visitKeys));
                        emittedNow.Sets.Add(visitKeys);
                        emittedNow.Keys = accessKeys;
                    }

                    if (inPathFree && guards is not null)
                    {
                        pathFreeAccesses++;
                        pathFreeKeys += accessKeys;
                        Note(ref visitGuards, access.Conditions, guards.Keys);
                    }
                }

                if (skipsPathFree && !emittedAny)
                    Counters.SkippedWhole++;
                // The visit emitted its path-free accesses itself: what it saw of its state holds on every visit of the state, and
                // its guards say which later visits add nothing, unless an enumeration on its path added locks.
                if (isRuled && !skipsPathFree)
                {
                    if (emittedHere is null)
                        emittedUnder!.Add(instance, emittedHere = new EmittedInstance());
                    if (emittedState is null)
                    {
                        emittedHere.States.Add(emittedState = new EmittedState(node.State.Segment, pathFreeEffects ?? [],
                            pathFreeCalls ?? new HashSet<UnknownCall>(ReferenceEqualityComparer.Instance), readsPathForEffects));
                    }

                    if (pathLocks.Locks is null)
                    {
                        var emitted = visitGuards?.ToArray() ?? [];
                        emittedState.Guards.RemoveAll(other => IncludesAll(other, emitted));
                        emittedState.Guards.Add(emitted);
                        emittedState.Accesses = pathFreeAccesses;
                        emittedState.Keys = pathFreeKeys;
                    }
                }
            }

            Counters.Replaced = replaced.Count;
            var result = replaced.Count == 0 ? accesses : accesses.Where(access => !replaced.Contains(access)).ToList();
            if (fromConstructions is not null)
            {
                fromConstructions.ExceptWith(replaced);
                Counters.ConstructionCopies = fromConstructions.Count;
                MadeFromConstructions = fromConstructions;
            }

            return result;

            // The entry of one access of an instance on one resource, made on its first mention.
            Feed FeedOf(MethodInstance instance, int operation, ResourceKey resource)
            {
                var key = (NumberOf(instance).Id, operation, resource);
                if (!feeds.TryGetValue(key, out var feed))
                    feeds.Add(key, feed = new Feed());
                return feed;
            }

            bool Fresh(SummaryAccess access, MethodInstance source, bool reference, bool effect) =>
                access.IsFresh || !reference && !effect && !access.IsOnCollection && !access.IsCompound &&
                freshness.IsFresh(source.Id, access.HandedSlot);

            bool FreshLoad(string instanceId, int operation)
            {
                var source = _heap.Instances[instanceId];
                var loads = source.Summary.Accesses.Where(access => access.OperationId == operation && access.Kind == SummaryAccessKind.Load).ToArray();
                return loads.Length != 0 && !source.Summary.ReferenceAccesses.Any(access => access.OperationId == operation) &&
                       loads.All(access => Fresh(access, source, reference: false, effect: false));
            }

            // The accesses of the members of the table an instance calls on a receiver no field of its body names, which depend on the
            // heap and not on the path that reached the instance.
            IReadOnlyList<SummaryAccess> Standing(MethodInstance instance)
            {
                if (!standing.TryGetValue(instance.Id, out var found))
                {
                    standing.Add(instance.Id, found = instance.Summary.ArgumentEffects.Where(effect => effect.Member is not null)
                                                              .SelectMany(effect => StandingMemberAccesses(effect, instance))
                                                              .ToArray());
                }

                return found;
            }

            // The resources a reference access reaches, at every place it resolves to on every visit of its instance: the places the
            // emission gives it, so a read and a write meet there however each got to it (R1).
            IReadOnlyList<AccessResource> ReferenceResources(MethodInstance instance, SummaryReferenceAccess access)
            {
                if (referenceResources.TryGetValue((instance.Id, access.OperationId), out var cached))
                    return cached;

                var resources = new List<AccessResource>();
                var identities = new HashSet<ResourceKey>();
                foreach (var node in visits[instance.Id].Where(node => input.Executions.Runs(instance.BodyId, node.State.Segment, access.OperationId)))
                {
                    CheckCancellation();
                    foreach (var target in ResolveReferences(access.Targets, instance, node))
                    {
                        CheckCancellation();
                        if (target.Cell is null)
                            continue;
                        foreach (var resource in ResourcesOf(target.Instance, ReferenceAccess(access, target)))
                        {
                            CheckCancellation();
                            // Not IdentityOf: a duplicate is dropped here, and that cache would keep it for the whole execution.
                            if (identities.Add(resource.KeyIn(shares.Numbers)))
                                resources.Add(resource);
                        }
                    }
                }

                referenceResources.Add((instance.Id, access.OperationId), resources);
                return resources;
            }
        }

        /// <summary>Whether a visit's guards include the guards an earlier visit of its state emitted its path-free accesses under:
        /// those of every list of own guards, each list bound along this visit's path (ADR 0041).</summary>
        /// <param name="instance">The instance visited.</param>
        /// <param name="node">The visit.</param>
        /// <param name="emitted">The guards of each list of own guards on the earlier visit.</param>
        private bool Includes(MethodInstance instance, PathNode node, OwnGuards[] emitted)
        {
            foreach (var (own, keys) in emitted)
            {
                CheckCancellation();
                if (!Bits.Covers(GuardsOf(instance, own, node).Keys, keys))
                    return false;
            }

            return true;
        }

        /// <summary>Whether the guards one visit emitted under include those another did, list of own guards for list: the first
        /// then says nothing the second does not. The visits of one state get as far as the guards of the same lists in the same
        /// order.</summary>
        /// <param name="guards">The guards of the first visit.</param>
        /// <param name="included">The guards of the second.</param>
        private static bool IncludesAll(OwnGuards[] guards, OwnGuards[] included)
        {
            if (guards.Length != included.Length)
                return false;
            for (var index = 0; index < guards.Length; index++)
            {
                WorkCancellation.Check();
                if (!ReferenceEquals(guards[index].Own, included[index].Own) || !Bits.Covers(guards[index].Keys, included[index].Keys))
                    return false;
            }

            return true;
        }

        /// <summary>Notes the guards a visit's path-free accesses with one list of own guards run under, once for the list.</summary>
        /// <param name="noted">The lists noted on the visit so far, made on the first.</param>
        /// <param name="own">The list of own guards.</param>
        /// <param name="keys">The numbers of the keys of the guards its accesses run under on the visit.</param>
        private static void Note(ref List<OwnGuards>? noted, IReadOnlyList<SummaryPredicate> own, ulong[] keys)
        {
            noted ??= [];
            // bounded: the lists of own guards of one body, one for each of its blocks at the most.
            foreach (var other in noted)
            {
                if (ReferenceEquals(other.Own, own))
                    return;
            }

            noted.Add(new OwnGuards(own, keys));
        }

        /// <summary>A reference access at one place it resolves to, as an access of that cell. A reference's term is bound where the
        /// cell was named, and never again below. A place below a struct field is the last field on the storage of the struct declaring
        /// it, which names the holder with the whole path (<see cref="ReferenceCell.Leaf"/>, R1); a cell the struct stands in is the one
        /// the reference names.</summary>
        /// <param name="access">The reference operation whose location was resolved.</param>
        /// <param name="target">The cell and frame that operation reaches.</param>
        private SummaryAccess ReferenceAccess(SummaryReferenceAccess access, ResolvedReference target)
        {
            var cell = target.Cell!;
            var (field, bases) = cell.Leaf();
            return new SummaryAccess(access.OperationId, access.Kind, field, bases, access.Provenance, access.HeldLocks,
                                     access.ReadModifyWriteOf, new HashSet<AbstractValue>(), access.Dependencies)
            {
                Selector = cell.Selector,
                SelectorTerm = cell.SelectorTerm is { } named && !cell.IsTermBound
                    ? Bind(named, target.Instance, target.Node)
                    : cell.SelectorTerm,
                IsOnCollection = cell.IsOnCollection && cell.StructPath.Count == 0,
                Conditions = access.Conditions
            };
        }

        /// <summary>
        /// Whether an access dropped for want of a region is the unresolved-base counter's (R6): an access whose base should name heap
        /// storage — an object reference or a place — and resolves to no region, whatever its form. It is, unless its base is a struct
        /// copy — a value held by value, or storage a copy holds, which is no location (<see cref="StructStorage"/>, R2) — it is
        /// construction-local, it is fresh, or it is on a collection no field holds (TD-043); nothing else decides it. Its callers are
        /// every place an access is dropped for want of a region: <see cref="Emit"/> for a field, element, reference, known-call or
        /// unknown-effect access it names no resource for, for a reference it resolves to no place before making its access, and for a
        /// known call's effect on a value that resolves to no region; and, from <see cref="UnknownEffectAccesses"/>,
        /// <see cref="HasUnresolvedOperand"/> for an unknown effect's receiver or argument that resolves to no region.
        /// </summary>
        /// <param name="instance">The instance making the access, at whose operation construction is asked.</param>
        /// <param name="operationId">The access's operation.</param>
        /// <param name="regions">The regions its base resolves to without naming a resource, none where it resolves to no region.</param>
        /// <param name="isCopy">Whether the caller knows the base is a struct copy: a value type handed by value, or a reference its
        /// caller bound to a variable of its own.</param>
        /// <param name="isFresh">Whether the access is on a fresh object (R12).</param>
        /// <param name="isOnUnheldCollection">Whether the access is on a collection no field holds, or a slice of one.</param>
        private bool IsUnresolvedBase(MethodInstance instance, int operationId, IEnumerable<string> regions, bool isCopy, bool isFresh,
                                      bool isOnUnheldCollection)
        {
            if (isCopy || isFresh || isOnUnheldCollection)
                return false;
            foreach (var region in regions)
            {
                CheckCancellation();
                if (_heap.Located(region, "") is not { } storage ||
                    storage.Slot.Split(FieldSlot.PATH_SEPARATOR)[0] == PathValue.ELEMENT && !holders.Value.ContainsKey(storage.Region) ||
                    Localities(instance, operationId, region).Contains(true))
                    return false;
            }

            return true;
        }

        /// <summary>The regions an access's base resolves to before any is a resource: a static field's storage, or what each base
        /// points to.</summary>
        /// <param name="instance">The instance whose context resolves the bases.</param>
        /// <param name="access">The access.</param>
        private IEnumerable<string> BaseRegions(MethodInstance instance, SummaryAccess access) =>
            access.Field.IsStatic
                ? [_heap.StaticRegionOf(instance.Id, access.Field)]
                : access.Bases.SelectMany(@base => _heap.Resolve(instance.Id, @base is PathValue { IsWildcard: true } path ? path.Base : @base))
                        .Distinct(StringComparer.Ordinal);

        /// <summary>Whether a receiver or an argument an unknown effect starts from resolves to no region, so that the effect makes no
        /// access through it, and the access is the unresolved-base counter's (<see cref="IsUnresolvedBase"/>, R6). An array the call
        /// creates for its arguments is no operand: each of its elements is one, judged by its own value and static type
        /// (<see cref="CreatedElement"/>, TD-124), so the operation counts once whichever of them resolves to no region.</summary>
        /// <param name="call">The unresolved call.</param>
        /// <param name="instance">The instance the call stands in.</param>
        private bool HasUnresolvedOperand(UnknownCall call, MethodInstance instance)
        {
            var operation = CallOperation(instance, call.OperationId);
            var operands = call.Arguments.SelectMany(argument => argument.CreatedElements is { } elements
                                   ? elements.Select(element => (element.Values, Handed: (Func<HandedValue>)(() => Handed(instance, element.ObjectTypeKey, element.IsReference)),
                                                                 IsFresh: false))
                                   : [(argument.Values, Handed: () => Handed(instance, operation?.ArgumentAt(argument.ParameterOrdinal)), argument.IsFresh)])
                               .Prepend((Values: call.Receivers, Handed: () => Handed(instance, operation?.ReceiverValue), IsFresh: false));
            return operands.Any(operand => operand.Values.Count != 0 &&
                                           !operand.Values.Any(value => _heap.Resolve(instance.Id, value).Count != 0) &&
                                           operand.Handed() is { WouldBeAccessed: true } handed &&
                                           IsUnresolvedBase(instance, call.OperationId, [], handed.IsCopy, operand.IsFresh, isOnUnheldCollection: false));
        }

        /// <summary>What a value handed to a call is by its static type (R6).</summary>
        /// <param name="WouldBeAccessed">Whether an effect on it makes an access where it resolves: an object of a mutable type, or a
        /// copy, an effect on whose fields is an access to no location. An immutable object has nothing an effect touches, and a
        /// reference to storage is a place the reference route resolves.</param>
        /// <param name="IsCopy">Whether it is a value type held by value: a copy (<see cref="StructStorage"/>, R2).</param>
        private readonly record struct HandedValue(bool WouldBeAccessed, bool IsCopy);

        /// <summary>What a value of an instance's body handed to a call is, as its static type says; a value the body does not name is
        /// taken for an object.</summary>
        /// <param name="instance">The instance, whose substitution closes a type parameter.</param>
        /// <param name="valueId">The IR value handed, or null where no one value is.</param>
        private HandedValue Handed(MethodInstance instance, int? valueId)
        {
            CheckCancellation();
            if (valueId is not int id || !input.Scope.Reachable.Bodies.TryGetValue(instance.BodyId, out var body) ||
                (id < body.Values.Count && body.Values[id].Id == id ? body.Values[id] : body.Values.FirstOrDefault(value => value.Id == id)) is not { } value)
                return new HandedValue(WouldBeAccessed: true, IsCopy: false);
            return Handed(instance, value.ObjectTypeKey, value.IsReference);
        }

        /// <summary>What a value handed to a call is, by the static type its body gives it: the one rule <see cref="Handed(MethodInstance,
        /// int?)"/> applies to an operand of the call and <see cref="HasUnresolvedOperand"/> to an element of an array the call creates
        /// (<see cref="CreatedElement"/>).</summary>
        /// <param name="instance">The instance, whose substitution closes a type parameter.</param>
        /// <param name="objectTypeKey">The value's <see cref="IrValue.ObjectTypeKey"/>, null for a value type.</param>
        /// <param name="isReference">The value's <see cref="IrValue.IsReference"/>.</param>
        private HandedValue Handed(MethodInstance instance, string? objectTypeKey, bool isReference)
        {
            if (objectTypeKey is not { } key)
                return new HandedValue(WouldBeAccessed: !isReference, IsCopy: !isReference);
            var type = ProgramIndex.Substitute(key, instance.Substitution);
            return input.Scope.Program.Type(type) is { IsValueType: true }
                ? new HandedValue(WouldBeAccessed: true, IsCopy: true)
                : new HandedValue(WouldBeAccessed: !input.Scope.Program.ImmutableTypeKeys.Contains(type), IsCopy: false);
        }

        /// <summary>The call operations of each body, by body id, then by operation id (<see cref="CallOperation"/>).</summary>
        private readonly Dictionary<string, Dictionary<int, IrCallOperation>> _callOperations = new(StringComparer.Ordinal);

        /// <summary>The call operation of an instance's body, null where the operation is no call. A body's calls are indexed once,
        /// the first of each id in the order of its blocks.</summary>
        /// <param name="instance">The instance.</param>
        /// <param name="operationId">The operation.</param>
        private IrCallOperation? CallOperation(MethodInstance instance, int operationId)
        {
            if (!input.Scope.Reachable.Bodies.TryGetValue(instance.BodyId, out var body))
                return null;
            if (!_callOperations.TryGetValue(instance.BodyId, out var calls))
            {
                calls = [];
                foreach (var block in body.Blocks)
                {
                    CheckCancellation();
                    foreach (var operation in block.Operations)
                    {
                        CheckCancellation();
                        if (operation is IrCallOperation call)
                            calls.TryAdd(call.Id, call);
                    }
                }

                _callOperations.Add(instance.BodyId, calls);
            }

            return calls.GetValueOrDefault(operationId);
        }

        /// <summary>
        /// The unknown effect of an unresolved call (R1): one unknown-effect access of every field, collection structure and cell it
        /// reaches from the receivers it may see and from every argument, an array created for the call by its elements, walked as a
        /// deep read walks them and made where the call stands, under its locks and guards. A library object's own state is no
        /// resource, and a delegate it is handed runs its own body rather than lending the call what it captures.
        /// </summary>
        /// <param name="call">The unresolved call.</param>
        /// <param name="instance">The instance the call stands in.</param>
        /// <param name="node">The visit, whose path names the storage of a collection handed over ready.</param>
        private IEnumerable<SummaryAccess> UnknownEffectAccesses(UnknownCall call, MethodInstance instance, PathNode node)
        {
            // The path reaches the effect only through the holdings HeldCollections names for what the call is handed ready: the reads
            // of each start are worked out once for each list of them a visit names, and the accesses once for each choice of those.
            if (!_unknownEffects.TryGetValue(call, out var known))
                _unknownEffects.Add(call, known = new UnknownEffects());
            if (!UnresolvedBases.Contains((instance.BodyId, call.OperationId)) && HasUnresolvedOperand(call, instance))
                UnresolvedBases.Add((instance.BodyId, call.OperationId));
            var starts = new List<(HashSet<string> Fresh, StartReads Reads)>();
            foreach (var start in reach.Starts(call, freshness))
            {
                CheckCancellation();
                var effect = new SummaryArgumentEffect(IrLibraryEffectKind.DeepRead, call.OperationId, start.Values, start.Collection, false,
                                                       call.Provenance!, [])
                {
                    Conditions = call.Conditions
                };
                // Only the fields of the objects a fresh start holds are fields of fresh objects;
                // what those fields point to is reached through them.
                var fresh = start.IsFresh
                    ? start.Values.SelectMany(value => _heap.Resolve(instance.Id, value)).ToHashSet(StringComparer.Ordinal)
                    : [];
                var objects = effect.Values.SelectMany(value => _heap.Resolve(instance.Id, value)).ToHashSet(StringComparer.Ordinal);
                var held = HeldCollections(effect, instance, node, objects).ToArray();
                if (known.Starts.Count == starts.Count)
                    known.Starts.Add([]);
                var reads = known.Starts[starts.Count].FirstOrDefault(candidate => candidate.Held.SequenceEqual(held));
                if (reads is null)
                    known.Starts[starts.Count].Add(reads = new StartReads(held, DeepReadAccesses(effect, instance, objects, held, unknownEffect: true,
                                                                                                start.DeclaringTypeKey, UnseenWrites.OfGap(call.Kind))));
                starts.Add((fresh, reads));
            }

            if (known.Effects.FirstOrDefault(candidate => candidate.Reads.SequenceEqual(starts.Select(item => item.Reads),
                                                                                        ReferenceEqualityComparer.Instance)) is { } made)
                return made.Accesses;

            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            var accesses = new List<SummaryAccess>();
            foreach (var (fresh, reads) in starts)
            {
                CheckCancellation();
                foreach (var found in reads.Reads)
                {
                    CheckCancellation();
                    var access = found is { IsOnCollection: false, Selector: null, Bases.Count: 1 } &&
                                 found.Bases.Single() is RegionValue region && fresh.Contains(region.RegionId)
                        ? found with { IsFresh = true }
                        : found;
                    var key = $"{FieldSlot.Key(access.Field)}|{string.Join(",", access.Bases)}|{access.Selector?.Text}|{access.IsOnCollection}|" +
                              string.Join(",", (access.CollectionRegions ?? new HashSet<string>()).Order(StringComparer.Ordinal));
                    // The same field reached another way is not reached as a fresh object's, and keeps pairing.
                    if (!seen.TryGetValue(key, out var index))
                    {
                        seen.Add(key, accesses.Count);
                        accesses.Add(access);
                    }
                    else if (accesses[index].IsFresh && !access.IsFresh)
                        accesses[index] = access;
                }
            }

            known.Effects.Add(new UnknownEffect([.. starts.Select(item => item.Reads)], accesses));
            return accesses;
        }

        /// <summary>What the visits of one unresolved call made of it (<see cref="UnknownEffectAccesses"/>).</summary>
        private sealed class UnknownEffects
        {
            /// <summary>For each start of the call, in order, the reads made for each list of holdings a visit named there.</summary>
            internal List<List<StartReads>> Starts { get; } = [];

            /// <summary>The accesses made for each choice of those reads over all the starts.</summary>
            internal List<UnknownEffect> Effects { get; } = [];
        }

        /// <summary>The reads one start of an unresolved call makes with the holdings a visit named for what it is handed ready.</summary>
        /// <param name="Held">The holdings the visit named.</param>
        /// <param name="Reads">The reads the start makes with them.</param>
        private sealed record StartReads(Holding[] Held, IReadOnlyList<SummaryAccess> Reads);

        /// <summary>The accesses of an unresolved call made from one <see cref="StartReads"/> of each of its starts.</summary>
        /// <param name="Reads">The reads of each start, in order.</param>
        /// <param name="Accesses">The accesses made from them.</param>
        private sealed record UnknownEffect(StartReads[] Reads, List<SummaryAccess> Accesses);

        /// <summary>
        /// The reads a deep read makes (R3), each as an ordinary load based on the region it touches. An object of a source type is
        /// read field by field, its own and its source bases', and every object those fields reach in turn, each object once; a struct
        /// a field keeps is read field by field through its storage, one level deeper, each field with the holder's whole path (R1);
        /// fields past the summaries' depth are one wildcard read of the object that holds them. A collection or an array is read
        /// where it is held: its structure and every cell, as atomically as its own enumeration, and then the objects in its
        /// cells; a collection in those cells is read the same way, and a collection type of the run's own also has its own
        /// fields read. A slice handed over ready is the cells of the storage it is cut from, and a slice nothing proves any storage of
        /// is counted and reads nothing. An object of another type from metadata is one wildcard read; an immutable one, none.
        /// No getter, converter or <c>ToString</c> runs: only fields are read. An unknown effect walks the same way with its own kind
        /// of access, and without a wildcard on a library object, whose own state is no resource (R1). Where it cannot write a slot — storage
        /// readonly in the object it touches, which only reflection writes — its access there is a read (<see cref="UnseenWrites"/>); a
        /// struct's storage it starts from is written whole; each slot holding a <c>Nullable</c> it may write is recorded in
        /// <see cref="UnseenFilled"/>, as the heap's walk of the same effect marks it (R9).
        /// </summary>
        /// <param name="read">The effect to expand.</param>
        /// <param name="instance">The instance making the call.</param>
        /// <param name="node">The execution path at the effect.</param>
        /// <param name="unknownEffect">Whether the effect is an unresolved call.</param>
        /// <param name="declaringTypeKey">The state visible through a restricted receiver.</param>
        private IReadOnlyList<SummaryAccess> DeepReadAccesses(SummaryArgumentEffect read, MethodInstance instance, PathNode node,
                                                              bool unknownEffect = false, string? declaringTypeKey = null)
        {
            CheckCancellation();
            var objects = read.Values.SelectMany(value => _heap.Resolve(instance.Id, value)).ToHashSet(StringComparer.Ordinal);
            return DeepReadAccesses(read, instance, objects, HeldCollections(read, instance, node, objects).ToArray(), unknownEffect,
                                    declaringTypeKey);
        }

        /// <summary>The reads of a deep read (<see cref="DeepReadAccesses(SummaryArgumentEffect, MethodInstance, PathNode, bool, string?)"/>)
        /// from the objects its values are and the storages a visit named for what it is handed ready, which is all it takes of the
        /// path.</summary>
        /// <param name="read">The effect to expand.</param>
        /// <param name="instance">The instance making the call.</param>
        /// <param name="objects">The regions the effect's values point to.</param>
        /// <param name="holdings">The storages of the collections the effect is handed ready (<see cref="HeldCollections"/>).</param>
        /// <param name="unknownEffect">Whether the effect is an unresolved call.</param>
        /// <param name="declaringTypeKey">The state visible through a restricted receiver.</param>
        /// <param name="unseen">The unseen write an unresolved call's unknown effect is: reflection, or any other.</param>
        private IReadOnlyList<SummaryAccess> DeepReadAccesses(SummaryArgumentEffect read, MethodInstance instance, HashSet<string> objects,
                                                              Holding[] holdings, bool unknownEffect, string? declaringTypeKey,
                                                              UnseenWriteKind unseen = UnseenWriteKind.UnknownEffect)
        {
            var kind = unknownEffect ? SummaryAccessKind.UnknownEffect : SummaryAccessKind.Load;
            var program = input.Scope.Program;
            var accesses = new List<SummaryAccess>();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            // A region waiting to be read, with the field that holds it where it is a collection: a collection in the cells of another
            // is named by the field the outer one was reached by, its identity being the collection itself (ADR 0010). A struct's storage
            // is readonly where the first field of its path is readonly in the object holding it (UnseenWrites.IsOwnReadonly).
            var pending = new Queue<(string Region, int Depth, (AbstractValue Parent, IrFieldRef Field)? Holder, bool Readonly)>();
            var held = new HashSet<string>(StringComparer.Ordinal);
            // The collections whose structure and cells are already read, under the cells a slice cuts.
            var structureRead = new HashSet<string>(StringComparer.Ordinal);

            // An unknown effect writes a slot only where the rule lets it, and reads it elsewhere; each slot holding a Nullable it may write
            // may hold a value afterwards (R9).
            SummaryAccessKind KindAt(bool isReadonly) =>
                unknownEffect && !UnseenWrites.MayWrite(unseen, isReadonly) ? SummaryAccessKind.Load : kind;
            void Filled(string regionId, string? typeKey, string slot, bool isReadonly)
            {
                if (!unknownEffect || !UnseenWrites.MayWrite(unseen, isReadonly))
                    return;
                foreach (var presence in UnseenWrites.PresenceSlots(program, typeKey, slot))
                {
                    CheckCancellation();
                    UnseenFilled.Add(_heap.StorageIdentity(regionId, presence));
                }
            }

            foreach (var (parent, field, collections, cells) in holdings)
            {
                CheckCancellation();
                held.UnionWith(collections);
                structureRead.UnionWith(collections);
                accesses.AddRange(CollectionReads(read, new RegionValue(parent), field, collections, cells, withStructure: !read.IsSlice, kind));
                foreach (var collection in collections)
                {
                    CheckCancellation();
                    pending.Enqueue((collection, 0, (new RegionValue(parent), field), false));
                }
            }

            if (IsUnprovenSlice(read, held, objects))
            {
                UnprovenReferences.Add((instance.BodyId, read.OperationId));
                return accesses;
            }

            // A collection no field holds is no resource of its own; the objects in it, and the fields of a type of the run's own
            // deriving from it, still are. A struct's storage handed over is written whole.
            foreach (var region in objects.Where(region => !held.Contains(region) && (!read.IsSlice || CollectionKind(region).IsCollection))
                                          .Order(StringComparer.Ordinal))
            {
                CheckCancellation();
                var isReadonly = _heap.Regions[region].Kind == HeapRegionKind.StructStorage && OwnReadonlyRoot(region);
                if (_heap.Regions[region].Kind == HeapRegionKind.StructStorage && unknownEffect && UnseenWrites.MayWrite(unseen, isReadonly))
                {
                    UnseenFilled.Add(_heap.StorageIdentity(region, ""));
                    if (_heap.Regions[region].TypeKey is { } structType)
                        accesses.Add(Access(read, KindAt(isReadonly), StructStorage.WholeStorage(structType), new RegionValue(region)));
                }
                pending.Enqueue((region, 0, null, isReadonly));
            }

            while (pending.TryDequeue(out var item))
            {
                CheckCancellation();
                var (regionId, depth, holder, isReadonly) = item;
                if (!visited.Add(regionId))
                    continue;
                var isObject = _heap.Regions[regionId].Kind != HeapRegionKind.StructStorage;
                var fields = _heap.Regions[regionId].TypeKey is { } key ? program.InstanceFieldsOf(key) : null;
                // An object of the run's own also has the state its library bases give it, as far as the program names it (R1).
                var receiverType = depth == 0 && holder is null && objects.Contains(regionId) ? declaringTypeKey : null;
                if (unknownEffect)
                    fields = UnseenWrites.FieldsOf(program, _heap.Regions[regionId].TypeKey, reach.LibraryFieldsOf(regionId), receiverType);
                foreach (var kept in _heap.PointsTo(regionId, PathValue.KEPT))
                {
                    CheckCancellation();
                    pending.Enqueue((kept, depth + 1, null, false));
                }
                if (CollectionKind(regionId).IsCollection)
                {
                    // A collection reached through a field or the cells of a held one is read as its holder's is; one handed over
                    // otherwise, by a field that holds it, where one does.
                    var by = holder ?? (holders.Value.TryGetValue(regionId, out var found) ? (found.Base, found.Field) : null);
                    if (by is { } named && structureRead.Add(regionId))
                        accesses.AddRange(CollectionReads(read, named.Parent, named.Field, [regionId], ElementSelector.Unknown, withStructure: true, kind));
                    Filled(regionId, UnseenWrites.ElementTypeKey(_heap.Regions[regionId].TypeKey), PathValue.ELEMENT, isReadonly: false);
                    foreach (var element in HeldBy(regionId))
                    {
                        CheckCancellation();
                        pending.Enqueue((element, depth + 1, by, false));
                    }
                    // A library collection has no state of its own that is a resource; a type of the run's own deriving from one
                    // has its own fields.
                    if (fields is null)
                        continue;
                }

                if (_heap.Regions[regionId].TypeKey is { } typeKey && program.ImmutableTypeKeys.Contains(typeKey))
                    continue;
                // An unknown effect runs no delegate it is handed: the delegate's own body is what reaches what it captures (ADR 0011).
                if (unknownEffect && _heap.Regions[regionId].Kind == HeapRegionKind.Delegate)
                    continue;
                // A field readonly in the object it is the first field of, and everything below it, only reflection writes (R1).
                bool IsReadonly(IrFieldRef field) => isReadonly || isObject && UnseenWrites.IsOwnReadonly(program, _heap.Regions[regionId].TypeKey, field);
                var pastBound = UnseenWrites.IsPastBound(depth, input.Scope.Summaries.Limits);
                if (fields is null || pastBound)
                {
                    // Past what fields name the read loses its precision and not its reach: the objects the region points to are
                    // read in turn. A library object's own state is no resource, so an unknown effect has no wildcard on it and only
                    // reaches what the heap knows it holds (R1). The wildcard over a struct's readonly storage only reads it.
                    if (fields is not null || !unknownEffect)
                    {
                        var excluded = (fields ?? []).Where(field => unknownEffect && !UnseenWrites.MayWrite(unseen, IsReadonly(field))).ToArray();
                        var wildcardKind = isObject && fields is { Count: > 0 } && excluded.Length == fields.Count
                            ? SummaryAccessKind.Load : KindAt(isReadonly);
                        accesses.Add(Access(read, wildcardKind, WILDCARD_FIELD,
                                            new PathValue(new RegionValue(regionId), [PathValue.WILDCARD])) with
                        {
                            WildcardExclusions = wildcardKind == SummaryAccessKind.UnknownEffect
                                ? excluded.Select(FieldSlot.Key).ToHashSet(StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal)
                        });
                        if (wildcardKind == SummaryAccessKind.UnknownEffect)
                            accesses.AddRange(excluded.Select(field => Access(read, SummaryAccessKind.Load, field, new RegionValue(regionId))));
                    }
                    foreach (var field in fields ?? [])
                    {
                        CheckCancellation();
                        Filled(regionId, field.FieldTypeKey, FieldSlot.Key(field), IsReadonly(field));
                    }
                    foreach (var target in _heap.FieldsOf(regionId).SelectMany(slot => _heap.PointsTo(regionId, slot))
                                                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
                    {
                        CheckCancellation();
                        pending.Enqueue((target, depth + 1, null, false));
                    }
                    continue;
                }

                foreach (var field in fields)
                {
                    CheckCancellation();
                    Filled(regionId, field.FieldTypeKey, FieldSlot.Key(field), IsReadonly(field));
                    // A struct the object keeps is part of it: its fields are read through its storage, each with the whole path, one
                    // level deeper, and what they hold is reached as the object's own fields' is (R1).
                    if (StructFields(field).Count != 0 &&
                        _heap.Resolve(instance.Id, new StructPlaceValue(new RegionValue(regionId), FieldSlot.Key(field), field.FieldTypeKey!)) is
                            { Count: > 0 } storages)
                    {
                        foreach (var storage in storages.Order(StringComparer.Ordinal))
                        {
                            CheckCancellation();
                            pending.Enqueue((storage, depth + 1, null, IsReadonly(field)));
                        }
                        continue;
                    }

                    accesses.Add(Access(read, KindAt(IsReadonly(field)), field, new RegionValue(regionId)));
                    foreach (var target in _heap.PointsTo(regionId, FieldSlot.Key(field)).Order(StringComparer.Ordinal))
                    {
                        CheckCancellation();
                        pending.Enqueue((target, depth + 1, (new RegionValue(regionId), field), false));
                    }
                }
            }

            return accesses;
        }

        /// <summary>Whether the first field of a struct's storage's path is readonly in the object holding it
        /// (<see cref="UnseenWrites.IsOwnReadonly"/>); a cell is no field.</summary>
        /// <param name="storage">The struct's storage.</param>
        private bool OwnReadonlyRoot(string storage) =>
            _heap.Located(storage, "") is { } located && _heap.Regions[located.Region].TypeKey is { } typeKey &&
            (UnseenWrites.FieldsOf(input.Scope.Program, typeKey, reach.LibraryFieldsOf(located.Region)) ?? [])
                .FirstOrDefault(field => FieldSlot.Key(field) == FieldSlot.Root(located.Slot)) is { } first &&
            UnseenWrites.IsOwnReadonly(input.Scope.Program, typeKey, first);

        /// <summary>The struct storage the unknown effects and model writes of this execution may put a value into: each slot holding a
        /// <c>Nullable</c> they may write, by <see cref="HeapSolution.StorageIdentity"/>, before an unknown effect on an object one
        /// execution owns is made a read (R9). The heap marks the same storage by its own walk (<see cref="HeapSolution.UnseenFilledStorage"/>).</summary>
        internal HashSet<string> UnseenFilled { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The reads a <c>foreach</c> makes of what it enumerates where no collection member models it (ADR 0010): the structure and
        /// every cell of each collection or array the value may be, read where a field holds it and as atomically as its own
        /// enumeration, and nothing those cells hold, which only the loop's body reads. A slice is the cells of the storage it is cut
        /// from, and one nothing proves any storage of is counted and reads nothing, as a known call's is.
        /// </summary>
        /// <param name="read">The enumeration effect.</param>
        /// <param name="instance">The instance making the enumeration.</param>
        /// <param name="node">The visit, whose path the storage of a collection handed over ready is resolved along.</param>
        private IReadOnlyList<SummaryAccess> EnumerationAccesses(SummaryArgumentEffect read, MethodInstance instance, PathNode node)
        {
            var accesses = new List<SummaryAccess>();
            var objects = read.Values.SelectMany(value => _heap.Resolve(instance.Id, value)).ToHashSet(StringComparer.Ordinal);
            var held = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (parent, field, collections, cells) in HeldCollections(read, instance, node, objects))
            {
                CheckCancellation();
                held.UnionWith(collections);
                accesses.AddRange(CollectionReads(read, new RegionValue(parent), field, collections, cells, withStructure: !read.IsSlice));
            }

            if (IsUnprovenSlice(read, held, objects))
            {
                UnprovenReferences.Add((instance.BodyId, read.OperationId));
                return accesses;
            }

            // A collection the value does not name by where it came from is still read by a field that holds it, as a deep read's is;
            // a live view is read where its dictionary is held.
            foreach (var collection in objects.Where(region => CollectionKind(region).IsCollection).SelectMany(StandsFor)
                                              .Where(region => !held.Contains(region)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                CheckCancellation();
                if (holders.Value.TryGetValue(collection, out var holder))
                    accesses.AddRange(CollectionReads(read, holder.Base, holder.Field, [collection], ElementSelector.Unknown, withStructure: true));
            }

            return accesses;
        }

        /// <summary>The writes a model's <c>writes-cells</c> makes: every cell of each collection or array it is handed, where a field holds
        /// it, as an enumeration reads them (<see cref="EnumerationAccesses"/>). Each cell of each array it may be that holds a
        /// <c>Nullable</c>, and each one below the struct a cell holds, may hold a value afterwards (R9, <see cref="UnseenWrites"/>).</summary>
        /// <param name="write">The model's write.</param>
        /// <param name="instance">The instance making the call.</param>
        /// <param name="node">The visit, whose path the storage of a collection handed over ready is resolved along.</param>
        private IReadOnlyList<SummaryAccess> CellWriteAccesses(SummaryArgumentEffect write, MethodInstance instance, PathNode node)
        {
            if (UnseenWrites.MayWrite(UnseenWriteKind.ModelCells, isOwnReadonly: false))
            {
                foreach (var region in write.Values.SelectMany(value => _heap.Resolve(instance.Id, value)))
                {
                    CheckCancellation();
                    foreach (var presence in UnseenWrites.PresenceSlots(input.Scope.Program, UnseenWrites.ElementTypeKey(_heap.Regions[region].TypeKey),
                                                                        PathValue.ELEMENT))
                    {
                        CheckCancellation();
                        UnseenFilled.Add(_heap.StorageIdentity(region, presence));
                    }
                }
            }

            return EnumerationAccesses(write, instance, node).Where(access => access.Selector is not null)
                .Select(access => access with { Kind = SummaryAccessKind.Store, Selector = ElementSelector.Unknown, Atomic = null, IsCompound = false })
                .ToArray();
        }

        /// <summary>The accesses a member of the table makes when no field of its body names the receiver: its own effects on the
        /// structure and on the cell its key names — every cell where it names none — of each collection the objects it may be are or
        /// stand for in the heap, the list a node was added to or the dictionary a view is of, named by the field holding that
        /// collection. A change that depends on a read of the same collection in its body is the compound operation it is on the field
        /// (ADR 0010, phase 5b second and third runs).</summary>
        /// <param name="call">The effect of the member call.</param>
        /// <param name="instance">The instance making the call.</param>
        /// <remarks>A call through an interface is, on each object, the member that object's kind implements it with, and nothing on an
        /// object it does not decide: that object keeps the call's unknown effect instead (ADR 0010, amendment of the phase 5b third
        /// run).</remarks>
        private IEnumerable<SummaryAccess> StandingMemberAccesses(SummaryArgumentEffect call, MethodInstance instance)
        {
            foreach (var (collection, member) in StandingTargets(call, instance))
            {
                CheckCancellation();
                if (!holders.Value.TryGetValue(collection, out var holder))
                    continue;

                // A read the change depends on is one compound operation with it where it is on this very collection, however each got
                // to it: two parameters handed one dictionary are one dictionary. The sequence is contained by one cell only where every
                // such read is that cell (ADR 0010).
                var memberChecks = IsChange(member.Structure) || IsChange(member.Element)
                    ? call.MemberChecks.Where(check => CheckedCollections(instance, check.OperationId).Contains(collection)).ToArray()
                    : [];
                var cell = member.KeyArgument is null ? null : call.MemberSelector;
                var onCell = cell is { } named && memberChecks.All(check => check.Selector?.IsProvenSameAs(named) == true);
                var onElement = memberChecks.Length != 0 && onCell && IsChange(member.Element);
                var onStructure = memberChecks.Length != 0 && !onElement;
                var dependencies = memberChecks.Select(check => (ValueDependency)new LoadDependency(check.OperationId)).ToHashSet();
                // An element of an array read and then written is a read-modify-write, as the same code on the array directly is, never
                // the compound operation two members of a collection are: its write is fed by every read its value depends on, and its
                // index names the cell as an element access's does, bound where the call stands.
                var element = member.Member.StartsWith(ARRAY_MEMBER, StringComparison.Ordinal);
                foreach (var (effect, selector, compound) in new[]
                         {
                             (member.Structure, (ElementSelector?)null, onStructure),
                             (member.Element, cell ?? ElementSelector.Unknown, onElement)
                         })
                {
                    CheckCancellation();
                    if (effect == IrCollectionEffect.None)
                        continue;
                    var indexed = element && selector is not null && cell is not null;
                    yield return Access(call, effect == IrCollectionEffect.Read ? SummaryAccessKind.Load : SummaryAccessKind.Store, holder.Field,
                                        holder.Base) with
                    {
                        IsOnCollection = true,
                        CollectionRegions = new HashSet<string>(StringComparer.Ordinal) { collection },
                        Selector = selector,
                        SelectorTerm = indexed ? call.MemberSelectorTerm : null,
                        SelectorParameter = indexed ? call.MemberSelectorParameter : null,
                        SelectorWidth = indexed ? call.MemberSelectorWidth : null,
                        IsCompound = compound && !element,
                        Dependencies = element && effect != IrCollectionEffect.Read ? [.. dependencies, .. call.MemberValueDependencies]
                            : compound ? dependencies
                            : new HashSet<ValueDependency>(),
                        Atomic = member.IsAtomic
                            ? effect switch
                            {
                                IrCollectionEffect.Read => IrAtomicEffect.Read,
                                IrCollectionEffect.Write => IrAtomicEffect.Write,
                                _ => IrAtomicEffect.ReadModifyWrite
                            }
                            : null
                    };
                }
            }
        }

        private static bool IsChange(IrCollectionEffect effect) => effect is IrCollectionEffect.Write or IrCollectionEffect.ReadWrite;

        private static bool IsRead(IrCollectionEffect effect) => effect is IrCollectionEffect.Read or IrCollectionEffect.ReadWrite;

        /// <summary>The collections a standing member acts on, each with the member it is there: its own, or for a call through an interface
        /// the member each object's kind decides it as, on no object whose type of the run's own implements it (ADR 0010).</summary>
        /// <param name="call">The effect of the member call.</param>
        /// <param name="instance">The instance making the call.</param>
        private IEnumerable<(string Collection, IrCollectionCall Member)> StandingTargets(SummaryArgumentEffect call, MethodInstance instance) =>
            call.Values.SelectMany(value => _heap.Resolve(instance.Id, value))
                .Distinct(StringComparer.Ordinal)
                .SelectMany(region =>
                {
                    CheckCancellation();
                    return (call.Implementations.Count == 0
                               ? call.Member
                               : CollectionObjects.Decision(call.Implementations, ObjectKind(region, call.InterfaceMethod, instance.BodyId))?.Member) is { } decided
                               ? StandsFor(region).Select(collection => (Collection: collection, Member: decided))
                               : [];
                })
                .Where(target => CollectionKind(target.Collection).IsCollection)
                .Distinct()
                .OrderBy(target => target.Collection, StringComparer.Ordinal);

        private readonly Dictionary<(string Instance, int Operation), IReadOnlySet<string>> _checkedCollections = [];

        /// <summary>The collections a read of an instance's body is on: those its accesses on collections are, whether the body names the
        /// collection by a field or the heap names it. A call through an interface reads only the collections of the objects whose member
        /// reads them: on an object whose own body implements the member, or whose member reads nothing, it is no read at all.</summary>
        /// <param name="instance">The instance whose body makes the read.</param>
        /// <param name="operationId">The read operation.</param>
        private IReadOnlySet<string> CheckedCollections(MethodInstance instance, int operationId)
        {
            if (_checkedCollections.TryGetValue((instance.Id, operationId), out var cached))
                return cached;

            var collections = new HashSet<string>(StringComparer.Ordinal);
            foreach (var access in instance.Summary.Accesses.Where(access => access.OperationId == operationId && access.IsOnCollection))
            {
                CheckCancellation();
                collections.UnionWith(Resources(instance, access).Select(resource => resource.CollectionId).OfType<string>());
            }
            foreach (var effect in instance.Summary.ArgumentEffects.Where(effect => effect.OperationId == operationId && effect.Member is not null))
            {
                CheckCancellation();
                collections.UnionWith(StandingTargets(effect, instance).Where(target => IsRead(target.Member.Structure) || IsRead(target.Member.Element))
                                                                       .Select(target => target.Collection));
            }
            _checkedCollections.Add((instance.Id, operationId), collections);
            return collections;
        }

        /// <summary>The collections a value names by where it came from, each with the field that holds it, the object holding that
        /// field and the cells of it the value covers. A slice is every storage it may be cut from; any other value, the collections
        /// and arrays among what that field holds.</summary>
        /// <param name="read">The effect whose value is handed over.</param>
        /// <param name="instance">The instance making the call.</param>
        /// <param name="node">The visit, whose path the storage of a collection handed over ready is resolved along.</param>
        /// <param name="objects">The regions the effect's values point to.</param>
        private IEnumerable<Holding> HeldCollections(SummaryArgumentEffect read, MethodInstance instance, PathNode node, IReadOnlySet<string> objects)
        {
            if (read.Collection is not { } argument || !read.IsSlice && !objects.Any(region => CollectionKind(region).IsCollection))
                yield break;

            // The slice this call cuts is applied where the collection came in, so a caller's slice composes with it rather than
            // taking its place.
            var target = argument.Collection is ReferenceParameterElement incoming
                ? incoming with { Selector = incoming.Selector.InSlice(argument.Shift, argument.Length) }
                : argument.Collection;
            // A cell is resolved in the frame that names it; anything else is followed along the visit's path.
            if (target is not ReferenceCell)
                _pathReads++;
            foreach (var resolved in ResolveReferences([target], instance, node))
            {
                CheckCancellation();
                if (resolved.Cell is not { } storage)
                    continue;
                var cells = storage.Selector ?? ElementSelector.Unknown.InSlice(argument.Shift, argument.Length);
                // A static field has no object that holds it: its storage is the static region of its type.
                var parents = storage.Field.IsStatic
                    ? [_heap.StaticRegionOf(resolved.Instance.Id, storage.Field)]
                    : storage.Bases.SelectMany(@base => _heap.Resolve(resolved.Instance.Id, @base)).Distinct(StringComparer.Ordinal)
                             .Order(StringComparer.Ordinal).ToArray();
                foreach (var parent in parents)
                {
                    CheckCancellation();
                    var collections = _heap.PointsTo(parent, FieldSlot.Key(storage.Field))
                                           .Where(region => read.IsSlice || CollectionKind(region).IsCollection)
                                           .SelectMany(StandsFor)
                                           .Distinct(StringComparer.Ordinal)
                                           .ToArray();
                    if (collections.Length != 0)
                        yield return new Holding(parent, storage.Field, collections, cells);
                }
            }
        }

        /// <summary>A field that holds collections a value is handed in (<see cref="HeldCollections"/>). Two are alike when all four parts
        /// are, the collections one by one.</summary>
        /// <param name="Parent">The object holding the field, or the static storage of its type.</param>
        /// <param name="Field">The field.</param>
        /// <param name="Collections">The collections the field holds, in order.</param>
        /// <param name="Cells">The cells of them the value covers.</param>
        private sealed record Holding(string Parent, IrFieldRef Field, string[] Collections, ElementSelector Cells)
        {
            public bool Equals(Holding? other) =>
                other is not null && Parent == other.Parent && Field == other.Field && Collections.SequenceEqual(other.Collections) &&
                Cells == other.Cells;

            public override int GetHashCode() => HashCode.Combine(Parent, Field, Cells);
        }

        /// <summary>Whether a slice is of storage nothing proves. One whose storage the value does not name is cut from the arrays
        /// it may be, and those are still read where a field holds them; only a slice of storage no field holds is a reference
        /// nothing proves.</summary>
        /// <param name="read">The effect whose value may be a slice.</param>
        /// <param name="held">The collections a field was found to hold for the value.</param>
        /// <param name="objects">The regions the effect's values point to.</param>
        private bool IsUnprovenSlice(SummaryArgumentEffect read, IReadOnlySet<string> held, IReadOnlySet<string> objects) =>
            read.IsSlice && held.Count == 0 && !objects.Any(region => CollectionKind(region).IsCollection && holders.Value.ContainsKey(region));

        /// <summary>The reads of collections a field of <paramref name="parent"/> holds: the structure and the cells of each, atomic
        /// for a thread-safe collection, whose enumeration is atomic, and ordinary for any other (ADR 0010).</summary>
        /// <param name="read">The effect the reads are made for.</param>
        /// <param name="parent">The object holding the field, the static storage of its type, or the storage of a struct holding it.</param>
        /// <param name="field">The field that holds the collections.</param>
        /// <param name="collections">The collections read.</param>
        /// <param name="cells">The cells of them read.</param>
        /// <param name="withStructure">Whether the structure is read as well as the cells.</param>
        /// <param name="access">The kind of access the reads are made as.</param>
        private IEnumerable<SummaryAccess> CollectionReads(SummaryArgumentEffect read, AbstractValue parent, IrFieldRef field,
                                                           IReadOnlyList<string> collections, ElementSelector cells, bool withStructure,
                                                           SummaryAccessKind access = SummaryAccessKind.Load)
        {
            foreach (var kind in collections.GroupBy(collection => CollectionKind(collection).IsConcurrent))
            {
                CheckCancellation();
                // An unknown effect on a thread-safe collection is as atomic as the collection's own members (R1, ADR 0010).
                var structure = Access(read, access, field, parent) with
                {
                    IsOnCollection = true,
                    Atomic = kind.Key ? access == SummaryAccessKind.UnknownEffect ? IrAtomicEffect.Write : IrAtomicEffect.Read : null,
                    CollectionRegions = kind.ToHashSet(StringComparer.Ordinal)
                };
                if (withStructure)
                    yield return structure;
                yield return structure with { Selector = cells };
            }
        }

        /// <summary>
        /// The writes an argument write makes (R3): every field of the objects the argument may be, one level deep, since the call
        /// may set any of them and nothing below. A sequence of such objects, handed to a parameter that takes one, has its objects
        /// written and not itself: the call reads the sequence deep, but changes neither its structure nor its cells, nor any field
        /// of a sequence type of the run's own. Known metadata fields use the same field source as source fields
        /// (<see cref="UnseenWrites.FieldsOf"/>); without known fields an object is one wildcard write; an immutable one, none.
        /// A model writes what it says it writes, readonly fields included: each slot
        /// holding a <c>Nullable</c> at or below a field it writes may hold a value afterwards (R9, <see cref="UnseenWrites"/>).
        /// </summary>
        /// <param name="write">The argument write effect.</param>
        /// <param name="instance">The instance making the call.</param>
        private IReadOnlyList<SummaryAccess> ArgumentWriteAccesses(SummaryArgumentEffect write, MethodInstance instance)
        {
            var program = input.Scope.Program;
            // What the parameter takes decides, not the type of what it is given: an entity is written itself, even when it is a
            // collection type of the run's own, and a sequence of entities has its entities written and not itself; a library sequence
            // has what it yields written. The heap marks by the same rule (UnseenWrites.ModelArgumentTargets).
            var targets = new SortedSet<string>(UnseenWrites.ModelArgumentTargets(program, write.Values.SelectMany(value => _heap.Resolve(instance.Id, value)),
                                                                                   write.IsSequence, SolvedView),
                                                StringComparer.Ordinal);

            var accesses = new List<SummaryAccess>();
            foreach (var regionId in targets)
            {
                CheckCancellation();
                if (_heap.Regions[regionId].TypeKey is { } typeKey && input.Scope.Program.ImmutableTypeKeys.Contains(typeKey))
                    continue;
                if (UnseenWrites.FieldsOf(program, _heap.Regions[regionId].TypeKey, reach.LibraryFieldsOf(regionId)) is not { } fields)
                {
                    accesses.Add(Access(write, SummaryAccessKind.Store, WILDCARD_FIELD, new PathValue(new RegionValue(regionId), [PathValue.WILDCARD])));
                    continue;
                }

                accesses.AddRange(fields.Select(field => Access(write, SummaryAccessKind.Store, field, new RegionValue(regionId))));
                if (!UnseenWrites.MayWrite(UnseenWriteKind.ModelArgument, isOwnReadonly: false))
                    continue;
                foreach (var presence in fields.SelectMany(field => UnseenWrites.PresenceSlots(program, field.FieldTypeKey, FieldSlot.Key(field))))
                {
                    CheckCancellation();
                    UnseenFilled.Add(_heap.StorageIdentity(regionId, presence));
                }
            }

            return accesses;
        }

        /// <summary>
        /// What an effect on a library sequence or a grouping is, where the effect stands and under its locks (R5). Enumerating a
        /// library sequence — a <c>foreach</c>, a copy, a known call reading it deep or naming its elements — makes the effects of the call
        /// that returned it on that call's arguments, enumerating its sources among them, and enumerates the sources of one a model's value
        /// built; a deep read or an argument write applies to what it yields, a grouping's key included. The object itself is no resource.
        /// </summary>
        /// <summary>The enumeration an unknown enumeration makes of the escaped sequence it is of, at the call that created it, holding
        /// no lock and under no guard, as an execution nothing orders (R5).</summary>
        /// <param name="creator">The instance whose call created the escaped sequence.</param>
        private SummaryArgumentEffect SequenceEnumeration(MethodInstance creator)
        {
            var sequence = _heap.LibrarySequences[execution.Subject!];
            var call = creator.Summary.OpaqueCalls.First(candidate => candidate.OperationId == sequence.CreatorOperation);
            return new SummaryArgumentEffect(IrLibraryEffectKind.Enumerate, sequence.CreatorOperation,
                                             new HashSet<AbstractValue> { new RegionValue(sequence.RegionId) }, null, false, call.Provenance!, []);
        }

        private IEnumerable<SummaryArgumentEffect> Expanded(SummaryArgumentEffect effect, MethodInstance instance, HashSet<string> visited)
        {
            CheckCancellation();
            switch (effect.Kind)
            {
                // An argument write writes what a library sequence it is handed yields by its own rule (UnseenWrites.ModelArgumentTargets).
                case IrLibraryEffectKind.WriteCells:
                case IrLibraryEffectKind.WriteArgument:
                    return [effect];
                case IrLibraryEffectKind.DeepRead:
                case IrLibraryEffectKind.Enumerate:
                    break;
                default:
                    throw new System.Diagnostics.UnreachableException($"Unknown effect kind {effect.Kind}.");
            }
            if (_heap.LibrarySequences.Count == 0 || effect.Member is not null)
                return [effect];
            var regions = effect.Values.SelectMany(value => _heap.Resolve(instance.Id, value)).ToHashSet(StringComparer.Ordinal);
            var sequences = regions.Where(_heap.LibrarySequences.ContainsKey).Order(StringComparer.Ordinal).ToArray();
            if (sequences.Length == 0)
                return [effect];

            var expanded = new List<SummaryArgumentEffect>();
            var others = regions.Except(sequences, StringComparer.Ordinal).ToArray();
            if (others.Length != 0)
                expanded.Add(effect with { Values = RegionValues(others), Collection = null });
            foreach (var region in sequences.Where(visited.Add))
            {
                CheckCancellation();
                var sequence = _heap.LibrarySequences[region];
                if (effect.Kind == IrLibraryEffectKind.DeepRead)
                    expanded.AddRange(Expanded(effect with { Values = RegionValues(sequence.Yields.Concat(sequence.Keys)), Collection = null, IsSlice = false,
                                                             IsSequence = false },
                                               instance, visited));

                if (sequence.IsGrouping)
                    continue;
                // What the call that returned it does to its arguments happens here, and so does the enumeration of what its delegates
                // returned, which no argument effect names; a sequence a value built enumerates its sources.
                IEnumerable<SummaryArgumentEffect> made = sequence.IsResult && _heap.Instances.TryGetValue(sequence.CreatorInstance, out var creator)
                    ? creator.Summary.ArgumentEffects.Where(deferred => deferred.IsDeferred && deferred.OperationId == sequence.CreatorOperation)
                             .Select(deferred => deferred with
                             {
                                 Values = RegionValues(deferred.Values.SelectMany(value => _heap.Resolve(creator.Id, value))),
                                 Collection = null,
                                 IsSlice = false
                             })
                             .Concat(sequence.ReturnedSources.Count == 0
                                 ? []
                                 : [effect with { Kind = IrLibraryEffectKind.Enumerate, Values = RegionValues(sequence.ReturnedSources), Collection = null, IsSlice = false }])
                    : sequence.Sources.Count == 0
                        ? []
                        : [effect with { Kind = IrLibraryEffectKind.Enumerate, Values = RegionValues(sequence.Sources), Collection = null, IsSlice = false }];
                foreach (var effectOfCall in made)
                {
                    CheckCancellation();
                    var here = effectOfCall with
                    {
                        OperationId = effect.OperationId,
                        Provenance = effect.Provenance,
                        HeldLocks = effect.HeldLocks,
                        Conditions = effect.Conditions,
                        IsDeferred = false
                    };
                    expanded.AddRange(Expanded(here, instance, visited));
                }
            }

            return expanded;

            static IReadOnlySet<AbstractValue> RegionValues(IEnumerable<string> regions) =>
                regions.Distinct(StringComparer.Ordinal).Select(region => (AbstractValue)new RegionValue(region)).ToHashSet();
        }

        /// <summary>The accesses of one known call without its reads of a field it also writes on the same object: the write meets
        /// every access the read would, under the same rule, so the read would only report the same conflict twice.</summary>
        /// <param name="accesses">The accesses of one known call.</param>
        private static IEnumerable<SummaryAccess> WithoutReadsOfWrittenFields(IReadOnlyList<SummaryAccess> accesses)
        {
            var written = accesses.Where(access => access.Kind == SummaryAccessKind.Store)
                                  .Select(access => (FieldSlot.Key(access.Field), access.Bases.Single(), access.Selector))
                                  .ToHashSet();
            return accesses.Where(access => access.Kind == SummaryAccessKind.Store ||
                                            !written.Contains((FieldSlot.Key(access.Field), access.Bases.Single(), access.Selector)));
        }

        private static SummaryAccess Load(SummaryArgumentEffect read, IrFieldRef field, AbstractValue @base) =>
            Access(read, SummaryAccessKind.Load, field, @base);

        private static SummaryAccess Access(SummaryArgumentEffect effect, SummaryAccessKind kind, IrFieldRef field, AbstractValue @base) =>
            new(effect.OperationId, kind, field, new HashSet<AbstractValue> { @base }, effect.Provenance, effect.HeldLocks, null,
                new HashSet<AbstractValue>(), new HashSet<ValueDependency>())
            {
                Conditions = effect.Conditions
            };

        /// <summary>The solved heap as <see cref="UnseenWrites.ModelArgumentTargets{TRegion}"/> asks of it.</summary>
        private RegionView<string> SolvedView => _solvedView ??= new RegionView<string>(
            region => _heap.LibrarySequences.TryGetValue(region, out var sequence) ? sequence.Yields : null,
            region => CollectionKind(region).IsCollection,
            region => _heap.Regions[region].TypeKey,
            HeldBy,
            region => _heap.FieldsOf(region),
            (region, slot) => _heap.PointsTo(region, slot),
            region => _heap.Regions[region].Kind == HeapRegionKind.Delegate);

        private RegionView<string>? _solvedView;

        /// <summary>The objects a collection or an array may hold: what the heap holds in its cells and, for a dictionary, its keys (ADR
        /// 0010, phase 5b second run).</summary>
        /// <param name="collection">The collection or array region.</param>
        private IEnumerable<string> HeldBy(string collection) =>
            _heap.PointsTo(collection, PathValue.ELEMENT)
                 .Concat(_heap.PointsTo(collection, PathValue.KEYS))
                 .Distinct(StringComparer.Ordinal)
                 .Order(StringComparer.Ordinal);

        /// <summary>Whether a region is a collection ADR 0010 models or an array, and whether it is a thread-safe one. A type of the
        /// run's own that derives from such a collection is one: the members it inherits are the collection's.</summary>
        /// <param name="regionId">The region whose type is classified.</param>
        private (bool IsCollection, bool IsConcurrent) CollectionKind(string regionId) => CollectionKindOf(_heap, input.Scope.Program, regionId);

        /// <summary>What a region is to a call through an interface (<see cref="CollectionObjects"/>).</summary>
        /// <param name="regionId">The region classified.</param>
        /// <param name="interfaceMethod">The interface method called, if any.</param>
        /// <param name="origin">The calling body.</param>
        private string? ObjectKind(string regionId, string? interfaceMethod = null, string? origin = null) =>
            CollectionObjects.KindOf(_heap.Regions[regionId], input.Scope.Program, input.Scope.Summaries, interfaceMethod, origin);

        /// <summary>Whether the load of a field only an interface call reads folds into that call on this object: every object the field
        /// holds is decided as a member of the table, as a direct call of that member on the field has no load of its own. An array keeps
        /// it, as the same code on the array directly does, and so does an object the call does not decide (R4, R5). A field of a struct
        /// the object keeps holds what the object's slot through the whole path does (R1).</summary>
        /// <param name="receiver">The interface call's implementations and method.</param>
        /// <param name="regionId">The object whose field is loaded, as the heap keeps the field.</param>
        /// <param name="slot">The field's slot of that object: the path through every struct field before it.</param>
        /// <param name="origin">The calling body.</param>
        private bool FoldsIntoInterfaceCall((IReadOnlyList<IrImplementation> Implementations, string Method) receiver, string regionId, string slot, string origin)
        {
            var held = _heap.PointsTo(regionId, slot).ToArray();
            return held.Length != 0 &&
                   held.All(target => CollectionObjects.Decision(receiver.Implementations, ObjectKind(target, receiver.Method, origin)) is { } decided &&
                                      !decided.Member.Member.StartsWith(ARRAY_MEMBER, StringComparison.Ordinal));
        }

        /// <summary>What an access does to its cell. An atomic mark decides it (TD-082), with two exceptions: a read-modify-write is
        /// only atomic when one operation performs the whole of it, so a store fed by loads stays an ordinary read-modify-write
        /// however atomic the operation that performs it is, and a change decided by an earlier read of the same collection is a
        /// compound operation however atomic each of its steps is (ADR 0010). What a single call does atomically and what a
        /// sequence of them does are two questions: <c>Interlocked.Exchange</c> given a value an earlier read produced writes
        /// atomically and still loses every update made between that read and it. A compare-and-swap is the exception that shows
        /// the rule — it is handed the value that read saw and writes only where the cell still holds it, so the sequence is as
        /// atomic as the call — but only where it verifies that read, which is a fact about the comparand it was handed and never
        /// about the member's name. A compare-and-swap given another read of the cell as its comparand checks a value nobody
        /// built anything from, and the sequence loses updates like any other (R1).</summary>
        /// <param name="access">The access whose operation is decided.</param>
        /// <param name="isReadModifyWrite">Whether loads feed the access.</param>
        /// <param name="verifiesItsRead">Whether a compare-and-swap's comparand is the value those loads produced.</param>
        private static AccessOperation Operation(SummaryAccess access, bool isReadModifyWrite, bool verifiesItsRead) =>
            (access.Atomic, access.Kind) switch
        {
            // A write of the atomicity the resource's own members have: atomic only on a thread-safe collection (R1, ADR 0010).
            (_, SummaryAccessKind.UnknownEffect) => access.Atomic is null ? AccessOperation.UnknownEffect : AccessOperation.AtomicUnknownEffect,
            _ when access.IsCompound => AccessOperation.CompoundOperation,
            (IrAtomicEffect.Read, _) => AccessOperation.AtomicRead,
            (IrAtomicEffect.CompareAndSwap, _) when !isReadModifyWrite || verifiesItsRead => AccessOperation.AtomicReadModifyWrite,
            (IrAtomicEffect.ReadModifyWrite, _) when !isReadModifyWrite => AccessOperation.AtomicReadModifyWrite,
            (IrAtomicEffect.Write, _) when !isReadModifyWrite => AccessOperation.AtomicWrite,
            (_, SummaryAccessKind.Load) => AccessOperation.Read,
            _ => isReadModifyWrite ? AccessOperation.ReadModifyWrite : AccessOperation.Write
        };

        /// <summary>A read folded into a write. One through a reference, or a member of the table no field of its body names, names no
        /// field of its own: it reads the field the write is on, which is what folded it (R1, ADR 0010).</summary>
        /// <param name="load">The instance and operation of the folded read.</param>
        /// <param name="written">The field the write is on.</param>
        private ReadSource ReadSourceOf((string Instance, int Operation) load, IrFieldRef written)
        {
            var instance = _heap.Instances[load.Instance];
            var access = instance.Summary.Accesses.FirstOrDefault(candidate => candidate.OperationId == load.Operation);
            var field = access?.Field ?? written;
            var span = access?.Provenance.Span ??
                       instance.Summary.ReferenceAccesses.FirstOrDefault(candidate => candidate.OperationId == load.Operation)?.Provenance.Span ??
                       instance.Summary.ArgumentEffects.First(candidate => candidate.OperationId == load.Operation && candidate.Member is not null)
                               .Provenance.Span;
            var (entry, node) = _firstPaths[load.Instance];
            var held = HeldLocks(instance.Id, load.Operation);
            return new ReadSource(Symbol(instance), span, CodeFlow(entry, node, held, $"read {field.ContainingType}.{field.Name}", span));
        }

        /// <summary>What protects an operation that spans a read and the write depending on it: only a lock section that covers the
        /// whole span, so a lock around the write alone protects nothing, and two sections, one around the read and one around the
        /// write, protect nothing either (R2). Every other operation is protected by what is held where it stands.</summary>
        /// <param name="node">The visit whose path of enumerations is followed.</param>
        private IReadOnlyDictionary<int, IReadOnlyDictionary<string, HeldLock>>? EnumerationPathLocks(PathNode node)
        {
            // The path of enumerations is followed up through its parents, each of which enters here again.
            CheckCancellation();
            if (_enumerationPathLocks.TryGetValue(node, out var cached))
                return cached;
            if (node is not { Edge: { } edge, Parent: { } parent } ||
                !_heap.Instances.TryGetValue(edge.CallerInstance, out var caller) ||
                !_heap.Instances.TryGetValue(node.State.Instance, out var callee))
                return _enumerationPathLocks[node] = null;

            var parentLocks = EnumerationPathLocks(parent);
            var explicitEnumeration = _heap.IteratorMemberReceivers.ContainsKey((caller.Id, edge.OperationId)) &&
                                      edge.Reason is (ITERATOR_ENUMERATION or "delegate") &&
                                      input.Scope.Reachable.Bodies.TryGetValue(caller.BodyId, out var callerBody) &&
                                      callerBody.Blocks.SelectMany(block => block.Operations).OfType<IrCallOperation>()
                                          .Any(call => call.Id == edge.OperationId && call.EnumerationRole == IrEnumerationRole.None);
            if (!explicitEnumeration && parentLocks is null)
                return _enumerationPathLocks[node] = null;

            var states = parentLocks ?? _lockStates.GetValueOrDefault(caller.Id);
            if (states is null || !states.TryGetValue(edge.OperationId, out var atCall) ||
                !input.Scope.Reachable.Bodies.TryGetValue(callee.BodyId, out var body))
                return _enumerationPathLocks[node] = null;
            return _enumerationPathLocks[node] = MustHeldLocks.Compute(body, operation => Effect(callee, operation), atCall, cancellationToken).Operations;
        }

        /// <summary>The locks an access holds over its whole span, with the number of their key: at the operation, and for a
        /// read-modify-write or compound operation fed by reads, only those held from each read on (R2).</summary>
        /// <param name="instanceId">The instance making the access.</param>
        /// <param name="operationId">The access's operation.</param>
        /// <param name="operation">What the access does.</param>
        /// <param name="pathLocks">The locks the enumerations along the path hold, if any.</param>
        /// <param name="sources">The reads that feed it, if any.</param>
        private HeldLocksAt HeldOverSpan(string instanceId, int operationId, AccessOperation operation,
                                         IReadOnlyDictionary<int, IReadOnlyDictionary<string, HeldLock>>? pathLocks,
                                         IReadOnlyList<(string Instance, int Operation)>? sources)
        {
            var held = HeldLocksWithKey(instanceId, operationId, pathLocks);
            if (operation is not (AccessOperation.ReadModifyWrite or AccessOperation.CompoundOperation) || sources is not { Count: > 0 })
                return held;

            var spanned = held.Held.Where(protection => sources.All(source => Spans(protection, instanceId, operationId, source, pathLocks))).ToArray();
            return new HeldLocksAt(spanned, HeldKey(spanned));
        }

        /// <summary>The locks work without a body holds where its starter starts it: none.</summary>
        private HeldLocksAt NoLocksHeld() => new([], HeldKey([]));

        /// <summary>The number of the key the emission tells protections apart by: which object is held, by which primitive, in which
        /// mode, and whether it keeps anyone out (R5).</summary>
        /// <param name="held">The protections.</param>
        private int HeldKey(IReadOnlyList<HeldProtectionInfo> held) =>
            shares.Numbers.Of(string.Join("|", held.Select(info => $"{info.Display}/{info.Primitive}/{info.Mode}/{info.IsExclusive}")
                                                   .Order(StringComparer.Ordinal)));

        /// <summary>The locks an operation of an instance holds (<see cref="HeldLocks"/>) with the number of their key, kept for each
        /// operation where no enumeration along the path adds locks: the locks are solved before the emission, so they depend on the
        /// instance and the operation alone (issue 464).</summary>
        /// <param name="instanceId">The instance.</param>
        /// <param name="operationId">The operation.</param>
        /// <param name="pathLocks">The locks the enumerations along the path hold, if any.</param>
        private HeldLocksAt HeldLocksWithKey(string instanceId, int operationId,
                                             IReadOnlyDictionary<int, IReadOnlyDictionary<string, HeldLock>>? pathLocks)
        {
            if (pathLocks is not null)
            {
                var held = HeldLocks(instanceId, operationId, pathLocks);
                return new HeldLocksAt(held, HeldKey(held));
            }

            if (!_heldLocks.TryGetValue(instanceId, out var byOperation))
                _heldLocks.Add(instanceId, byOperation = []);
            if (!byOperation.TryGetValue(operationId, out var found))
            {
                var held = HeldLocks(instanceId, operationId);
                byOperation.Add(operationId, found = new HeldLocksAt(held, HeldKey(held)));
            }

            return found;
        }

        /// <summary>Whether one holding covers the span from a read to the write that depends on it: the same section at both ends,
        /// and, where both ends stand in one body, a holding that was never let go in between. A section is named by the acquisition
        /// it comes from, and one acquisition inside a loop is a new section on every iteration, so the name alone would call a read
        /// of one iteration and a write of the next one protected by one section (R2).</summary>
        /// <param name="protection">The holding at the write.</param>
        /// <param name="instanceId">The instance making the write.</param>
        /// <param name="operationId">The write operation.</param>
        /// <param name="source">The instance and operation of the read.</param>
        /// <param name="pathLocks">The locks the enumerations along the path hold, if any.</param>
        private bool Spans(HeldProtectionInfo protection, string instanceId, int operationId, (string Instance, int Operation) source,
                           IReadOnlyDictionary<int, IReadOnlyDictionary<string, HeldLock>>? pathLocks)
        {
            if (!HeldLocks(source.Instance, source.Operation, source.Instance == instanceId ? pathLocks : null)
                     .Any(other => other.Site == protection.Site))
                return false;

            var instance = _heap.Instances[instanceId];
            return !string.Equals(source.Instance, instanceId, StringComparison.Ordinal) ||
                   !input.Scope.Reachable.Bodies.TryGetValue(instance.BodyId, out var body) ||
                   MustHeldLocks.HoldsBetween(body, operation => Effect(instance, operation), protection.Key,
                                              source.Operation, operationId, cancellationToken);
        }

        private IReadOnlyList<HeldProtectionInfo> HeldLocks(string instanceId, int operationId,
                                                            IReadOnlyDictionary<int, IReadOnlyDictionary<string, HeldLock>>? pathLocks = null) =>
            (pathLocks ?? _lockStates.GetValueOrDefault(instanceId)) is { } states && states.TryGetValue(operationId, out var held)
                // A scope a call opened is protection only where the exit is proven too: nothing else says it ever closes.
                ? held.Values.Where(lockHeld => !lockHeld.Lock.IsLifted || lockHeld.IsReleasedOnAllPaths || lockHeld.Lock.IsIteratorCarry)
                      .Select(lockHeld => _locks.TryGetValue(lockHeld.Lock.Key, out var info)
                                         ? new HeldProtectionInfo(info.Display, info.SingleObjectId, info.Acquisition,
                                                                  lockHeld.Lock.Primitive, lockHeld.Lock.Mode, lockHeld.Lock.Site,
                                                                  Excludes(lockHeld, info)) { Key = lockHeld.Lock.Key, Gaps = info.Gaps }
                                         : null)
                      .OfType<HeldProtectionInfo>()
                      .ToArray()
                : [];

        /// <summary>Whether one holding excludes anyone at all. A primitive owned by the thread that took it holds nothing over a
        /// suspension point, because the continuation may resume on another thread; a <c>SemaphoreSlim</c> is a mutex only at a
        /// capacity proven to be one, released on every path, and given back one permit for one (TD-083).</summary>
        /// <param name="held">The holding.</param>
        /// <param name="info">The lock object held, with its constant capacity.</param>
        private static bool Excludes(HeldLock held, LockInfo info) => held.Lock.IsIteratorCarry && !held.IsReleasedOnAllPaths
            ? false : held.Lock.Primitive switch
        {
            IrSynchronizationPrimitive.SemaphoreSlim => info.Capacity == 1 && held.IsReleasedOnAllPaths && held.IsPaired,
            _ => !held.CrossesSuspension
        };

        /// <summary>The predicates that hold where an access runs, with each subject named as far as it is proven (TD-090). A
        /// field read gets one canonical identity across executions only when everything is proven at once: its region is one
        /// object per process, the field cannot change after construction, nothing writes it outside the construction of that
        /// region, and the read happens once that construction is over. Anything less is this execution's own value, which no
        /// other execution shares, so it can never take a pair away. Each comes with its <see cref="ConditionKey"/>, by which the
        /// emission tells two paths of one body apart.</summary>
        /// <param name="instance">The instance that makes the access.</param>
        /// <param name="access">The access whose own guards come first.</param>
        /// <param name="node">The visit whose path carries the guards of the calls it came through.</param>
        private Guards Conditions(MethodInstance instance, SummaryAccess access, PathNode node) => GuardsOf(instance, access.Conditions, node);

        /// <summary>The predicates that hold where the accesses with one list of own guards run on a visit (<see cref="Conditions"/>).</summary>
        /// <param name="instance">The instance that makes the accesses.</param>
        /// <param name="ownGuards">Their own guards, as the summary states them.</param>
        /// <param name="node">The visit whose path carries the guards of the calls it came through.</param>
        private Guards GuardsOf(MethodInstance instance, IReadOnlyList<SummaryPredicate> ownGuards, PathNode node)
        {
            // Accesses of one visit with the same guards of their own, as every access of one unresolved call has, share all of them.
            if (_visitGuards is { } current && ReferenceEquals(current.Node, node) && current.ByOwn.TryGetValue(ownGuards, out var known))
                return known;

            var own = Predicates(instance, ownGuards, node);
            // The guards of the path are the same for every access the visit makes, so they are bound once for its node; an access
            // with no guards of its own runs under exactly those.
            if (_visitGuards is not { } visit || !ReferenceEquals(visit.Node, node))
                _visitGuards = visit = new VisitGuards(node, PathGuards(node));

            var guards = visit.Path;
            if (own.Count != 0)
            {
                var keys = (ulong[])visit.Path.Keys.Clone();
                foreach (var condition in own)
                {
                    CheckCancellation();
                    Bits.Add(ref keys, ConditionNumber(condition));
                }
                guards = new Guards(own, visit.Path, keys);
            }

            visit.ByOwn.Add(ownGuards, guards);
            return guards;
        }

        /// <summary>The number of a guard's <see cref="ConditionKey"/> in this collector, given the first time it is met.</summary>
        /// <param name="condition">The guard.</param>
        private int ConditionNumber(PathPredicate condition)
        {
            var key = ConditionKey(condition);
            if (!_conditionNumbers.TryGetValue(key, out var number))
                _conditionNumbers.Add(key, number = _conditionNumbers.Count);
            return number;
        }

        private readonly Dictionary<string, int> _conditionNumbers = new(StringComparer.Ordinal);

        /// <summary>The guards of one visit (<see cref="Conditions"/>): those of the calls its path came through, and all the guards of each
        /// list of an access's own guards met there.</summary>
        /// <param name="node">The visit.</param>
        /// <param name="path">The guards of the calls its path came through.</param>
        private sealed class VisitGuards(PathNode node, Guards path)
        {
            internal PathNode Node { get; } = node;
            internal Guards Path { get; } = path;
            internal Dictionary<IReadOnlyList<SummaryPredicate>, Guards> ByOwn { get; } = new(ReferenceEqualityComparer.Instance);
        }

        /// <summary>What tells one guard from another when two paths are compared.</summary>
        /// <param name="condition">The guard.</param>
        private static string ConditionKey(PathPredicate condition) =>
            $"{condition.Subject}/{condition.SubjectTerm}/{condition.Relation}/{condition.Value}/{condition.Width}/{condition.Signed}";

        /// <summary>The guards of a path with no call on it.</summary>
        private readonly Guards _noGuards = new([], null, Bits.EMPTY);

        /// <summary>The guards of the calls a path came through, each bound where its caller stands, from the visit up. Each visit
        /// carries one path to its accesses; once the path budget is spent, the visit starts at the merge and carries no guards
        /// from above it. A path's guards are its caller's path's and those of the call that entered it: the guards of each call are
        /// bound once and kept with its path's node, so a visit binds the guards of that one call. They are numbered in the order
        /// the path lists them: the visit's first, then its caller's. A tail's start carries the guards that hold of every call that
        /// started its body (<see cref="GuardsOf"/>).</summary>
        /// <param name="node">The visit whose path is read.</param>
        private Guards PathGuards(PathNode node)
        {
            // The calls of the path whose guards are not bound yet, from the visit up to the first path that has its own.
            var entered = new List<(PathNode Step, List<PathPredicate> Guards)>();
            var guards = _noGuards;
            var step = node;
            var found = false;
            for (; step is { Edge: not null, Parent: { } caller }; step = caller)
            {
                CheckCancellation();
                if (step.Guards is { } known)
                {
                    (guards, found) = (known, true);
                    break;
                }

                Enter(step, CallGuards(step));
            }
            // A tail's start stands under the guards that hold of every call that started its body (TailFrame).
            if (!found && step.Guards is { } startGuards)
                guards = startGuards;
            else if (!found && TailFrameOf(step) is { Execution: null } start)
                Enter(step, GuardsOf(step, start));

            for (var index = entered.Count - 1; index >= 0; index--)
            {
                CheckCancellation();
                var (entry, bound) = entered[index];
                var keys = guards.Keys;
                if (bound.Count != 0)
                {
                    keys = (ulong[])keys.Clone();
                    foreach (var condition in bound)
                    {
                        CheckCancellation();
                        Bits.Add(ref keys, ConditionNumber(condition));
                    }
                }

                entry.Guards = guards = new Guards(bound, guards, keys);
            }

            return guards;

            void Enter(PathNode entry, List<PathPredicate> bound)
            {
                foreach (var condition in bound)
                {
                    CheckCancellation();
                    ConditionNumber(condition);
                }

                entered.Add((entry, bound));
            }
        }

        /// <summary>The guards of the call that entered a visit, bound where its caller stands.</summary>
        /// <param name="step">The visit, which a call entered.</param>
        private List<PathPredicate> CallGuards(PathNode step)
        {
            var conditions = new List<PathPredicate>();
            var edge = step.Edge!;
            var caller = step.Parent!;
            if (_heap.Instances.TryGetValue(edge.CallerInstance, out var callerInstance) &&
                callerInstance.Summary.Calls.FirstOrDefault(call => call.OperationId == edge.OperationId) is { } transfer)
            {
                conditions.AddRange(Predicates(callerInstance, transfer.Conditions, caller));
            }
            // A factory runs where its `GetOrAdd` or `AddOrUpdate` stands, under that call's guards (R11).
            else if (callerInstance?.Summary.OpaqueCalls.FirstOrDefault(call => call.OperationId == edge.OperationId) is { } factoryCall &&
                     RunsFactories(factoryCall.Collection))
            {
                conditions.AddRange(Predicates(callerInstance, factoryCall.Conditions, caller));
            }

            // An iterator's body runs with the arguments its creation bound, so the guards that call stood under hold of those
            // values wherever it is enumerated — and so do the guards of the call its creator was reached by, where that call
            // is not on this path already (R1, ADR 0011).
            if (edge.Reason == ITERATOR_ENUMERATION && BindingCall(step) is { } created)
            {
                conditions.AddRange(Predicates(created.Instance, created.Call.Conditions, created.Node));
                if (created.Node is { Edge: { } creatorEdge, Parent: { } creatorCaller } && !Ancestors(caller).Contains(created.Node) &&
                    _heap.Instances.TryGetValue(creatorEdge.CallerInstance, out var creatorCallerInstance) &&
                    creatorCallerInstance.Summary.Calls.FirstOrDefault(call => call.OperationId == creatorEdge.OperationId) is { } creatorCall)
                {
                    conditions.AddRange(Predicates(creatorCallerInstance, creatorCall.Conditions, creatorCaller));
                }
            }

            return conditions;

            IEnumerable<PathNode> Ancestors(PathNode from)
            {
                for (var step = from; step is not null; step = step.Parent)
                {
                    CheckCancellation();
                    yield return step;
                }
            }
        }

        /// <summary>The predicates of one body, with each subject named as the execution names it.</summary>
        /// <param name="instance">The instance whose body states the predicates.</param>
        /// <param name="predicates">The predicates as the body's summary states them.</param>
        /// <param name="node">The visit the instance's values are bound along.</param>
        private IReadOnlyList<PathPredicate> Predicates(MethodInstance instance, IReadOnlyList<SummaryPredicate> predicates, PathNode node)
        {
            var conditions = new List<PathPredicate>();
            // A caller's frame outside this execution's walk read its fields where it ran (CallerFrameOf).
            var ranIn = predicates.Count != 0 ? CallerFrameOf(node)?.Execution : null;
            foreach (var condition in predicates)
            {
                CheckCancellation();
                var subject = condition switch
                {
                    { Relation: PathRelation.Unsupported } => "",
                    { SubjectLoad: { } load } when Canonical(instance, load, ranIn) is { } canonical => canonical,
                    { SubjectLoad: { } load } => Local(instance, $"{instance.BodyId}#{load}"),
                    { SubjectValue: { } value } => Local(instance, $"{instance.BodyId}:{value}"),
                    _ => ""
                };
                ValueTerm? subjectTerm = null;
                // The subject is bound exactly as an index read from the same value is, canonical or not: a readonly field its
                // construction sets to a constant is that constant in the guard as much as in the cell (R1).
                if (condition.SubjectValue is { } subjectValue)
                {
                    var bound = Bind(new VariableTerm(condition.SubjectLoad is { } load
                                                           ? $"{instance.BodyId}#{load}"
                                                           : $"{instance.BodyId}:{subjectValue}", condition.Width, condition.Signed), instance, node);
                    if (bound is VariableTerm variable)
                        subject = variable.Identity;
                    else
                    {
                        subject = "";
                        subjectTerm = bound;
                    }
                }
                conditions.Add(new PathPredicate(strings.Get(subject), condition.Relation, condition.Value, condition.Text)
                {
                    Width = condition.Width,
                    Signed = condition.Signed,
                    SubjectTerm = subjectTerm
                });
            }

            return conditions;
        }

        /// <summary>
        /// The term with every value in it named by the execution it belongs to, so that one body read by two executions states
        /// two unknowns and never one (TD-092). The name is the one a predicate over that same value gets, which is what ties a
        /// guard to the cell it decides: without it the solver is handed <c>i &lt; 5</c>, <c>j &gt;= 5</c> and <c>i == j</c> over
        /// three unrelated unknowns and can prove nothing, although the three together are unsatisfiable.
        /// </summary>
        /// <param name="term">The term to bind.</param>
        /// <param name="instance">The instance whose body the term is written in.</param>
        /// <param name="node">The visit the instance's values are bound along.</param>
        /// <param name="depth">How many calls up an argument has already been followed.</param>
        private ValueTerm Bind(ValueTerm term, MethodInstance instance, PathNode node, int depth = 0)
        {
            CheckCancellation();
            return term switch
            {
                VariableTerm variable => BindVariable(variable, instance, node, depth),
                SumTerm sum => BindSum(Bind(sum.Left, instance, node, depth), Bind(sum.Right, instance, node, depth)),
                ConvertTerm convert => convert with { Operand = Bind(convert.Operand, instance, node, depth) },
                _ => term
            };
        }

        private static ValueTerm BindSum(ValueTerm left, ValueTerm right) =>
            left is ConstantTerm one && right is ConstantTerm two && one.Width == two.Width && one.Signed == two.Signed
                ? new ConstantTerm(Wrapped(unchecked(one.Value + two.Value), one.Width, one.Signed), one.Width, one.Signed)
                : new SumTerm(left, right);

        /// <summary>A number as a value of <paramref name="width"/> bits holds it: its low bits, read with the type's sign. A sum of
        /// two constants wraps in the type it is computed in, exactly as <see cref="SumTerm"/> does for the solver, so the cell it
        /// names is the one the program indexes and never a number no value of that type can be (TD-094).</summary>
        /// <param name="value">The number to wrap.</param>
        /// <param name="width">The bit width of the type.</param>
        /// <param name="signed">Whether the type is signed.</param>
        private static long Wrapped(long value, int width, bool signed)
        {
            if (width >= 64)
                return value;
            var bits = value & ((1L << width) - 1);
            return signed && bits >= 1L << (width - 1) ? bits - (1L << width) : bits;
        }

        private const int MAX_ARGUMENT_DEPTH = 4;

        private ValueTerm BindVariable(VariableTerm variable, MethodInstance instance, PathNode node, int depth)
        {
            if (variable.Identity.StartsWith($"{instance.BodyId}#", StringComparison.Ordinal) &&
                int.TryParse(variable.Identity[(instance.BodyId.Length + 1)..], out var load))
            {
                // A caller's frame outside this execution's walk read the field where it ran, which may have been inside a construction
                // this execution does not see: the load is settled only as that execution says (CallerFrameOf).
                if (CallerFrameOf(node) is { } frame)
                    return variable with { Identity = Canonical(instance, load, frame.Execution) ?? Local(instance, variable.Identity) };
                if (depth < MAX_ARGUMENT_DEPTH && ConstructedField(instance, load, node, depth) is { } constructed)
                    return constructed;
                return variable with { Identity = Canonical(instance, load) ?? Local(instance, variable.Identity) };
            }

            if (depth < MAX_ARGUMENT_DEPTH &&
                input.Scope.Reachable.Bodies.TryGetValue(instance.BodyId, out var body) &&
                body.Parameters.FirstOrDefault(parameter => variable.Identity == $"{instance.BodyId}:{parameter.Value}") is
                    { RefKind: IrRefKind.None } parameter)
            {
                // A tail frame's parameter is the value every call that started its body hands it, or its own where they disagree.
                if (TailFrameOf(node) is { } frame)
                    return ValueOf(node, frame, parameter.Ordinal, depth) ?? variable with { Identity = Local(instance, variable.Identity) };
                if (BindingCall(node) is { } bound &&
                    bound.Call.Arguments.FirstOrDefault(argument => argument.ParameterOrdinal == parameter.Ordinal)?.Term is { } argumentTerm)
                    return Bind(argumentTerm, bound.Instance, bound.Node, depth + 1);
            }

            return variable with { Identity = Local(instance, variable.Identity) };
        }

        /// <summary>
        /// The call that bound the parameters of the instance a path has entered, with where its caller stands. That is the call on
        /// the path's edge, except for an iterator's body entered by an enumeration: its arguments were bound when the iterator was
        /// created, so the call that created it binds them (ADR 0011). An enumeration of a value that may be one of several
        /// iterators the body was created by binds nothing, since no one creation is proven. A creation in another body than the
        /// enumeration's stands outside this path, so the values of that body are its own from there on. A tail frame is bound by all
        /// the calls that started its body (<see cref="BindingCalls"/>).
        /// </summary>
        /// <param name="node">The path node of the entered instance.</param>
        private (MethodInstance Instance, PathNode Node, CallTransfer Call)? BindingCall(PathNode node)
        {
            if (node is not { Edge: { } edge, Parent: { } caller } || !_heap.Instances.TryGetValue(edge.CallerInstance, out var callerInstance))
                return null;
            if (edge.Reason != ITERATOR_ENUMERATION)
                return callerInstance.Summary.Calls.FirstOrDefault(call => call.OperationId == edge.OperationId) is { } call
                    ? (callerInstance, caller, call)
                    : null;

            // A consumer other than a `foreach` is handed the iterator as an argument (R5).
            var consumer = callerInstance.Summary.OpaqueCalls.FirstOrDefault(call => call.OperationId == edge.OperationId);
            var transfer = callerInstance.Summary.Calls.FirstOrDefault(call => call.OperationId == edge.OperationId);
            var regions = (consumer is not null
                               ? consumer.Receivers.Concat(consumer.Arguments.SelectMany(argument => argument.Values))
                               : transfer?.Receivers ?? (IReadOnlySet<AbstractValue>)new HashSet<AbstractValue>())
                          .SelectMany(value => _heap.Resolve(callerInstance.Id, value)).ToHashSet(StringComparer.Ordinal);
            var creations = _heap.IteratorObjects.Where(iterator => regions.Contains(iterator.RegionId) &&
                                                                    iterator.Creation.CalleeInstance == edge.CalleeInstance)
                                                 .Select(iterator => iterator.Creation)
                                                 .Distinct()
                                                 .ToArray();
            if (creations is not [var creation] || !_heap.Instances.TryGetValue(creation.CallerInstance, out var creator) ||
                creator.Summary.Calls.FirstOrDefault(call => call.OperationId == creation.OperationId) is not { } creating)
                return null;

            return (creator, CreatorNode(creator.Id, caller, node), creating);
        }

        /// <summary>
        /// Where the body that created an iterator stands on the path that enumerates it: the node the path already passed it at,
        /// or, for a creator one of those bodies called on its own, that call's node under it. Either is where the creator's
        /// parameters are bound to what the root passed (R1, R2). A creator reached neither way, or by more than one call of one
        /// body, stands outside the path, and its values are its own from there on.
        /// </summary>
        /// <param name="creatorId">The instance that created the iterator.</param>
        /// <param name="enumerating">The node the enumeration's caller stands at, from which the path is searched upward.</param>
        /// <param name="node">The node of the iterator's body, whose interval and segment a new node takes.</param>
        private PathNode CreatorNode(string creatorId, PathNode enumerating, PathNode node)
        {
            for (var step = enumerating; step is not null; step = step.Parent)
            {
                CheckCancellation();
                if (step.State.Instance == creatorId)
                    return step;
                var calls = _executionEdges.Where(edge =>
                                           {
                                               CheckCancellation();
                                               return edge.CallerInstance == step.State.Instance && edge.CalleeInstance == creatorId &&
                                                      edge.Reason != ITERATOR_ENUMERATION;
                                           })
                                           .ToArray();
                if (calls is [var call])
                    return new PathNode(new State(creatorId, node.State.Segment), step, call);
                if (calls.Length > 1)
                    break;
            }

            return new PathNode(new State(creatorId, node.State.Segment), null, null);
        }

        private ValueTerm? ConstructedField(MethodInstance instance, int loadId, PathNode node, int depth)
        {
            if (instance.Summary.Accesses.FirstOrDefault(access => access.OperationId == loadId &&
                                                          access.Kind == SummaryAccessKind.Load) is not { } load ||
                !MayBeSettled(load.Field))
                return null;

            var resources = ValueResources(instance, load);
            if (resources.Count != 1 || resources[0] is not { RegionId: { } region, Storage: { } path } || !IsSettled(path, byType: true))
                return null;

            var construction = (region, FieldSlot.Path(path.Fields));
            if (!_constructingFields.Add(construction))
                return null;

            try
            {
                return ConstructedFieldValue(path, region, node, depth);
            }
            finally
            {
                _constructingFields.Remove(construction);
            }
        }

        /// <summary>The value every construction of a region stores into the storage a readonly load reads, where each stores one that
        /// stands for the same value: the stores of the constructor on that region through the same path of fields (R1).</summary>
        /// <param name="path">The fields the load goes through from the region.</param>
        /// <param name="region">The region the load reads.</param>
        /// <param name="node">The visit of the load.</param>
        /// <param name="depth">How many calls up an argument has already been followed.</param>
        private ValueTerm? ConstructedFieldValue(StoragePath path, string region, PathNode node, int depth)
        {
            var terms = new List<ValueTerm>();
            var slots = FieldSlot.Path(path.Fields);
            foreach (var (constructor, constructorNode) in ConstructorPaths(region, node))
            {
                CheckCancellation();
                var stores = constructor.Summary.Accesses.Where(access => access.Kind == SummaryAccessKind.Store &&
                                                                  ValueResources(constructor, access).Any(resource => resource.RegionId == region &&
                                                                                                                 resource.Storage is { } written &&
                                                                                                                 FieldSlot.Path(written.Fields) == slots))
                                                       .ToArray();
                if (stores.Length != 1 || stores[0].StoredTerm is not { } stored ||
                    !ConstructorExpression(stored, constructor))
                    return null;
                terms.Add(Bind(stored, constructor, constructorNode, depth));
            }

            return terms.Count != 0 && terms.All(term => term == terms[0]) ? terms[0] : null;
        }

        private bool ConstructorExpression(ValueTerm term, MethodInstance instance)
        {
            CheckCancellation();
            return term switch
            {
                ConstantTerm => true,
                SumTerm sum => ConstructorExpression(sum.Left, instance) && ConstructorExpression(sum.Right, instance),
                ConvertTerm convert => ConstructorExpression(convert.Operand, instance),
                VariableTerm variable when input.Scope.Reachable.Bodies.TryGetValue(instance.BodyId, out var body) &&
                                           body.Parameters.Any(parameter => parameter.RefKind == IrRefKind.None &&
                                                                            variable.Identity == $"{instance.BodyId}:{parameter.Value}") => true,
                VariableTerm variable when variable.Identity.StartsWith($"{instance.BodyId}#", StringComparison.Ordinal) &&
                                           int.TryParse(variable.Identity[(instance.BodyId.Length + 1)..], out var load) =>
                    instance.Summary.Accesses.Any(access => access.OperationId == load && MayBeSettled(access.Field) &&
                                                            (ValueResources(instance, access) is { Count: > 0 } resources
                                                                ? resources.All(resource => resource.Storage is { } path && IsSettled(path, byType: true))
                                                                : IsSettled(new StoragePath([access.Field], 0, "", ""), byType: true))),
                _ => false
            };
        }

        /// <summary>Whether what a load of a field reads may be settled once construction ends, before its resources are worked out: the
        /// field is readonly, declared in a readonly struct, or a field of a struct, whose storage the holder's readonly field may be.</summary>
        /// <param name="field">The field loaded.</param>
        private bool MayBeSettled(IrFieldRef field) =>
            field.IsReadOnly || field.IsContainingTypeReadOnly ||
            input.Scope.Program.Type(DiIndex.TypeKey(field.Assembly, field.ContainingTypeId)) is { IsValueType: true };

        /// <summary>Whether storage reached through <paramref name="path"/> is settled once its construction ends (R1): the path's first
        /// field, the holder's own, is readonly — or, <paramref name="byType"/>, declared in a readonly struct — so every struct field below
        /// it is readonly with it, and nothing outside a constructor writes a field of the path or one below its last, which a write of
        /// the whole struct replaces. A readonly field below a struct field the holder can replace whole is not settled.</summary>
        /// <param name="path">The fields the access goes through from its region.</param>
        /// <param name="byType">Whether a field a readonly struct declares counts as readonly.</param>
        private bool IsSettled(StoragePath path, bool byType) =>
            path.Fields is [var first, ..] && (first.IsReadOnly || byType && first.IsContainingTypeReadOnly) &&
            !path.Fields.Concat(FieldsBelow(path.Fields[^1], 0)).Any(field => WrittenOutsideConstruction.Contains(FieldSlot.Key(field)));

        /// <summary>The fields of the struct a field holds, and of every struct below them, as deep as the access path bound reaches: what a
        /// write of the whole field writes (R1). None for a field of any other type.</summary>
        /// <param name="field">The field.</param>
        /// <param name="depth">How many struct fields lie above it already.</param>
        private IEnumerable<IrFieldRef> FieldsBelow(IrFieldRef field, int depth)
        {
            CheckCancellation();
            return depth < input.Scope.Summaries.Limits.MaxAccessPathDepth && StructFields(field) is { Count: > 0 } fields
                    ? fields.SelectMany(below => FieldsBelow(below, depth + 1).Prepend(below))
                    : [];
        }

        /// <summary>The instance fields of the struct of the run's own a field holds inline, empty for a field of any other type.</summary>
        /// <param name="field">The field.</param>
        private IReadOnlyList<IrFieldRef> StructFields(IrFieldRef field) =>
            field.FieldTypeKey is { } typeKey && input.Scope.Program.Type(typeKey) is { IsValueType: true, IsSource: true }
                ? input.Scope.Program.InstanceFieldsOf(typeKey) ?? []
                : [];

        private IEnumerable<(MethodInstance Constructor, PathNode Node)> ConstructorPaths(string region, PathNode node)
        {
            var producer = node.Edge is { } callEdge && node.Parent is { } caller &&
                           _heap.Instances.TryGetValue(callEdge.CallerInstance, out var callerInstance)
                ? callerInstance.Summary.Calls.FirstOrDefault(call => call.OperationId == callEdge.OperationId)?
                    .Receivers.OfType<CallResultValue>().Select(value => value.OperationId).ToArray()
                : null;
            if (producer is { Length: > 0 } && node.Parent is { } parent)
            {
                foreach (var sliceEdge in HeapCalls(parent.State.Instance).Where(edge => producer.Contains(edge.OperationId)))
                {
                    CheckCancellation();
                    var sliceNode = new PathNode(new State(sliceEdge.CalleeInstance, node.State.Segment), parent, sliceEdge);
                    foreach (var constructorEdge in HeapCalls(sliceEdge.CalleeInstance).Where(edge => _heap.Instances[edge.CalleeInstance].Receivers.Contains(region) &&
                                                                                                       IsConstructor(_heap.Instances[edge.CalleeInstance].BodyId)))
                    {
                        CheckCancellation();
                        yield return (_heap.Instances[constructorEdge.CalleeInstance],
                                      new PathNode(new State(constructorEdge.CalleeInstance, node.State.Segment),
                                                   sliceNode, constructorEdge));
                    }
                }
                yield break;
            }

            foreach (var edge in ConstructorCalls(region))
            {
                CheckCancellation();
                var callerNode = new PathNode(new State(edge.CallerInstance, node.State.Segment), null, null);
                yield return (_heap.Instances[edge.CalleeInstance],
                              new PathNode(new State(edge.CalleeInstance, node.State.Segment), callerNode, edge));
            }
        }

        /// <summary>The heap's call edges out of an instance, in the heap's edge order.</summary>
        /// <param name="callerInstance">The calling instance.</param>
        private IReadOnlyList<CallEdge> HeapCalls(string callerInstance) =>
            (_heapCalls ??= _heap.Edges.GroupBy(edge => edge.CallerInstance, StringComparer.Ordinal)
                                 .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal))
            .TryGetValue(callerInstance, out var calls) ? calls : [];

        /// <summary>The heap's call edges into a constructor whose receivers hold a region, in the heap's edge order.</summary>
        /// <param name="region">The region the constructor may build.</param>
        private IReadOnlyList<CallEdge> ConstructorCalls(string region) =>
            (_constructorCalls ??= _heap.Edges.Where(edge => IsConstructor(_heap.Instances[edge.CalleeInstance].BodyId))
                                        .SelectMany(edge => _heap.Instances[edge.CalleeInstance].Receivers.Select(receiver => (Receiver: receiver, Edge: edge)))
                                        .GroupBy(item => item.Receiver, StringComparer.Ordinal)
                                        .ToDictionary(group => group.Key, group => group.Select(item => item.Edge).ToArray(), StringComparer.Ordinal))
            .TryGetValue(region, out var calls) ? calls : [];

        /// <summary>What one execution's own value is called, wherever the query names it.</summary>
        /// <param name="instance">The instance the value belongs to.</param>
        /// <param name="value">The value as the body names it.</param>
        private static string Local(MethodInstance instance, string value)
        {
            WorkCancellation.Check();
            return Local(instance.Id, value);
        }

        private static string Local(string instanceId, string value) => $"local|{instanceId}|{value}";

        /// <summary>The identity of the value a field load reads, when every execution that reads it reads the same one: never while its
        /// object may be under construction there.</summary>
        /// <param name="instance">The instance making the load.</param>
        /// <param name="loadOperationId">The load operation.</param>
        /// <param name="ranIn">The execution the load ran in, for the frame of a caller that started a tail before this execution
        /// (<see cref="CallerFrameOf"/>); null for this execution.</param>
        private string? Canonical(MethodInstance instance, int loadOperationId, string? ranIn = null)
        {
            if (instance.Summary.Accesses.FirstOrDefault(candidate => candidate.OperationId == loadOperationId &&
                                                                      candidate.Kind == SummaryAccessKind.Load) is not { } load ||
                !MayBeSettled(load.Field))
            {
                return null;
            }

            // A field of a struct the object keeps is settled where the object's own field holding it is (R1).
            var resources = ValueResources(instance, load);
            if (resources.Count != 1 || resources[0] is not { RegionId: { } regionId, Storage: { } path } || !IsSettled(path, byType: false))
                return null;
            // A read while the object may still be being built sees a field the construction has not finished writing.
            var construction = ranIn is null || ranIn == execution.Id
                ? Construction(instance, loadOperationId, regionId)
                : input.Executions.Construction(ranIn, instance.Id, loadOperationId, regionId, cancellationToken);
            if (construction.May)
                return null;

            return _heap.Regions[regionId].Kind == HeapRegionKind.Static || input.Executions.IsSingleObject(regionId)
                ? $"{PathPredicate.CANONICAL}{resources[0].Identity}"
                : null;
        }

        /// <summary>The field slots something writes outside a constructor, which are the ones a reader cannot take for
        /// settled however the field is declared. A write of a whole struct writes every field below it (R1).</summary>
        private HashSet<string> WrittenOutsideConstruction =>
            _writtenOutsideConstruction ??= _heap.Instances.Values
                .SelectMany(instance => instance.Summary.Accesses
                                                .Where(access => access.Kind == SummaryAccessKind.Store && !IsConstructor(instance.BodyId))
                                                .SelectMany(access => FieldsBelow(access.Field, 0).Prepend(access.Field).Select(FieldSlot.Key)))
                .ToHashSet(StringComparer.Ordinal);

        private static bool IsConstructor(string bodyId) =>
            bodyId.Contains(".#ctor", StringComparison.Ordinal) || bodyId.Contains(".#cctor", StringComparison.Ordinal);

        /// <summary>How many bits an iteration number of a parallel loop needs to stay one number: <c>Parallel.For</c> counts
        /// with an <c>int</c>, and the indexed <c>ForEach</c> numbers the elements of a source whose count is one, so an index
        /// that keeps 32 bits keeps every iteration apart and a narrower one folds them onto each other (TD-068).</summary>
        private const int ITERATION_WIDTH = 32;

        /// <summary>How many rounds each visited instance is allowed before the entry states are taken as unsettled: one round can
        /// weaken a holding by its mode, its suspension, its proof of release and its site, and one more carries the weakening on
        /// to the next instance.</summary>
        private const int ROUNDS_PER_INSTANCE = 8;

        /// <summary>Whether two entry states hold the same locks with the same properties: a holding that changed only by its mode
        /// or by losing its proof of release still has to travel to everything the instance calls.</summary>
        /// <param name="left">One entry state.</param>
        /// <param name="right">The other entry state.</param>
        private static bool Same(Dictionary<string, HeldLock> left, Dictionary<string, HeldLock> right) =>
            left.Count == right.Count &&
            left.All(pair => right.TryGetValue(pair.Key, out var other) && other == pair.Value);

        /// <summary>The bodies a parallel loop runs, with the parameter it binds the iteration number to: the counter of
        /// <c>Parallel.For</c> and the index of the indexed <c>Parallel.ForEach</c> overload. The element the plain overload
        /// passes is not one, because the source it comes from may hold the same element twice (TD-068).</summary>
        private Dictionary<string, int> IterationParameters =>
            _iterationParameters ??= _heap.Instances.Values
                .SelectMany(instance => instance.Summary.Spawns)
                .Where(spawn => spawn.Kind is IrSpawnKind.ParallelFor or IrSpawnKind.ParallelForEach)
                .SelectMany(spawn => spawn.Work.SelectMany(work => work.Values).OfType<DelegateCreationValue>()
                                          .Select(work => (work.Target, Ordinal: IterationParameter(spawn.Kind, work.Target))))
                .Where(work => work.Ordinal is not null)
                .GroupBy(work => work.Target, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First().Ordinal!.Value, StringComparer.Ordinal);

        private int? IterationParameter(IrSpawnKind kind, string bodyId)
        {
            if (!input.Scope.Reachable.Bodies.TryGetValue(bodyId, out var body))
                return null;
            var ordinal = kind == IrSpawnKind.ParallelFor ? 0 : 2;
            return body.Parameters.FirstOrDefault(parameter => parameter.Ordinal == ordinal) is { } parameter &&
                   parameter.Type is "int" or "long" or "System.Int32" or "System.Int64"
                ? ordinal
                : null;
        }

        /// <summary>How the collection a field holds compares the keys of its cells: what each object the field points to was
        /// constructed with, taken at its weakest. A keyed collection this scope never constructs may compare keys any way at all,
        /// so nothing about its keys is proven (ADR 0010).</summary>
        /// <param name="regionId">The object holding the field, or the storage of the struct holding it as the heap keeps it.</param>
        /// <param name="slot">The field's slot of that region: the path through every struct field before it.</param>
        /// <param name="field">The field that holds the collection.</param>
        private IrKeyEquality Equality(string regionId, string slot, IrFieldRef field)
        {
            if (!field.Type.Contains("Dictionary<", StringComparison.Ordinal))
                return IrKeyEquality.Value;

            var equalities = _heap.PointsTo(regionId, slot)
                                  .Select(target =>
                                  {
                                      CheckCancellation();
                                      return _heap.Regions.TryGetValue(target, out var region) ? Allocation(region)?.KeyEquality : null;
                                  })
                                  .ToArray();
            return equalities.Length != 0 && equalities.All(equality => equality is not null)
                ? equalities.Max(equality => equality!.Value)
                : IrKeyEquality.Unknown;
        }

        /// <summary>The <c>new</c> a region was created by, when the body that holds it is at hand.</summary>
        /// <param name="region">The region whose allocation site is looked up.</param>
        private IrAllocateOperation? Allocation(HeapRegion region)
        {
            CheckCancellation();
            return region is { SiteBodyId: { } bodyId, SiteOperationId: { } operationId } && input.Scope.Reachable.Bodies.TryGetValue(bodyId, out var body)
                ? body.Blocks.SelectMany(block => block.Operations).OfType<IrAllocateOperation>().FirstOrDefault(allocate => allocate.Id == operationId)
                : null;
        }

        /// <summary>The count the one object a lock resolves to was constructed with, read from its allocation site.</summary>
        /// <param name="regions">The regions the lock resolves to.</param>
        private int? Capacity(IReadOnlyList<string> regions) =>
            regions.Count == 1 && _heap.Regions.TryGetValue(regions[0], out var region) &&
            region is { SiteBodyId: { } bodyId, SiteOperationId: { } operationId } &&
            input.Scope.Reachable.Bodies.TryGetValue(bodyId, out var body)
                ? body.Blocks.SelectMany(block => block.Operations).OfType<IrAllocateOperation>()
                      .FirstOrDefault(allocate => allocate.Id == operationId)?.SynchronizationCapacity
                : null;

        /// <summary>The steps reaching an access: the root the execution starts from, the construction its entry runs, each call of
        /// the visit's path from the entry down, the locks held, and the access. A call names the first receiver of the instance it
        /// calls. The lists are made at their final size: every access emitted gets a code flow of its own, and a deep path would
        /// grow them step by step (issue 470).</summary>
        /// <param name="entry">The entry the visit's walk started from.</param>
        /// <param name="node">The visit, whose path the calls are read from.</param>
        /// <param name="held">The locks held over the access.</param>
        /// <param name="accessText">What the access does, as its step says it.</param>
        /// <param name="accessSource">The access's source span, which a step without a span of its own takes.</param>
        private IReadOnlyList<CodeFlowStep> CodeFlow(ExecutionEntry entry, PathNode node, IReadOnlyList<HeldProtectionInfo> held, string accessText,
                                                     SourceSpan accessSource)
        {
            var depth = 0;
            for (var current = node; current.Edge is not null; current = current.Parent!)
            {
                CheckCancellation();
                depth++;
            }

            var steps = new List<CodeFlowStep>(depth + held.Count + 3);
            var entryInstance = _heap.Instances[entry.InstanceId];
            steps.Add(execution.RootId is not null
                ? new CodeFlowStep("root", strings.Get($"{RootDescriptor().Entry.Display} starts"), RootDescriptor().Entry.Source)
                : new CodeFlowStep("root", strings.Get($"{execution.Display} starts"), BodySource(entryInstance.BodyId) ?? accessSource));
            if (!input.Executions.IsInert(execution.Id) && entry.Kind is ExecutionEntryKind.Construction or ExecutionEntryKind.TypeInitializer)
            {
                var subject = entry.IntervalObject is { } interval && _heap.Regions.TryGetValue(interval, out var region) ? region.Display : entryInstance.BodyId;
                steps.Add(new CodeFlowStep("construction", strings.Get($"constructs {subject}"), BodySource(entryInstance.BodyId) ?? accessSource));
            }

            var path = new PathNode[depth];
            for (var current = node; current.Edge is not null; current = current.Parent!)
            {
                CheckCancellation();
                path[--depth] = current;
            }

            foreach (var step in path)
            {
                CheckCancellation();
                var caller = _heap.Instances[step.Edge!.CallerInstance];
                var callee = _heap.Instances[step.Edge.CalleeInstance];
                var calleeSymbol = input.Scope.Reachable.Bodies.TryGetValue(callee.BodyId, out var calleeBody) ? calleeBody.MethodSymbol : callee.BodyId;
                if (step.Edge.Reason == WholeProgram.CONSTRUCTION_REASON && _constructedBy.TryGetValue(step.Edge, out var constructed))
                {
                    var subject = _heap.Regions.TryGetValue(constructed, out var constructedRegion) ? constructedRegion.Display : constructed;
                    steps.Add(new CodeFlowStep("construction", strings.Get($"constructs {subject} in {calleeSymbol}"),
                                               Provenance(caller.BodyId, step.Edge.OperationId)?.Span ?? BodySource(callee.BodyId) ?? accessSource));
                    continue;
                }

                var receiver = FirstReceiver(callee);
                steps.Add(new CodeFlowStep("call", strings.Get(receiver is null ? $"calls {calleeSymbol}" : $"calls {calleeSymbol} on {receiver}"),
                                           Provenance(caller.BodyId, step.Edge.OperationId)?.Span ?? accessSource));
            }

            steps.AddRange(held.OrderBy(info => info.Acquisition.Path, StringComparer.Ordinal).ThenBy(info => info.Acquisition.StartLine)
                               .Select(info => new CodeFlowStep("acquire", strings.Get($"acquires {info.Display}"), info.Acquisition)));
            steps.Add(new CodeFlowStep("access", strings.Get(accessText), accessSource));
            return shares.Flows.Get(steps);
        }

        /// <summary>The receiver a call step names: the display of the first of the called instance's receivers in ordinal order, null
        /// where it has none. It is found by one pass without sorting them, once for the scope (issue 470).</summary>
        /// <param name="callee">The instance called.</param>
        private string? FirstReceiver(MethodInstance callee)
        {
            if (shares.FirstReceivers.TryGetValue(callee, out var known))
                return known;
            string? first = null;
            foreach (var region in callee.Receivers)
            {
                CheckCancellation();
                if (first is null || string.CompareOrdinal(region, first) < 0)
                    first = region;
            }

            return shares.FirstReceivers.GetOrAdd(callee, first is null ? null : _heap.Regions[first].Display);
        }

        private SourceSpan? BodySource(string bodyId) =>
            input.Scope.Reachable.Bodies.TryGetValue(bodyId, out var body)
                ? body.Blocks.SelectMany(block => block.Operations).FirstOrDefault()?.Provenance.Span
                : null;

        /// <summary>The descriptor of the root the execution starts from; the execution has one.</summary>
        private ExecutionRootDescriptor RootDescriptor() =>
            _rootDescriptor ??= input.Scope.Roots.First(candidate => candidate.StableRootId == execution.RootId);

        /// <summary>The access's root: the root of its execution tree; a construction or type-initializer execution described as one; or
        /// <c>startup</c> for a tree startup starts. It is the execution's, so it is worked out once.</summary>
        private AccessRoot Root() => _root ??= TreeRoot();

        /// <summary>The root of the execution's tree, as <see cref="Root"/> reports it.</summary>
        private AccessRoot TreeRoot()
        {
            var top = execution.TreeRootId;
            if (top == ExecutionModel.STARTUP)
                return new AccessRoot(ExecutionModel.STARTUP, ExecutionModel.STARTUP, ExecutionModel.STARTUP, CONSTRUCTION_PROVIDER, ExecutionModel.STARTUP,
                                      new InvocationPolicy(Multiplicity.AtMostOnce, SelfOverlap.Serialized, ""), input.Scope.ScopeId);
            if (RootOf(top) is { } root)
                return root;

            var described = input.Executions.Executions.FirstOrDefault(candidate => candidate.Id == top) ?? execution;
            return new AccessRoot(described.Id, described.Display, described.Display, CONSTRUCTION_PROVIDER,
                                  described.Kind == ExecutionKind.TypeInitializer ? "type-initializer" :
                                  described.Kind == ExecutionKind.UnknownEnumeration ? "unknown-enumeration" :
                                  described.Kind == ExecutionKind.UnknownDelegateCall ? "unknown-delegate-call" : "construction", described.Policy,
                                  input.Scope.ScopeId);
        }

        private AccessRoot? RootOf(string rootId) =>
            input.Scope.Roots.FirstOrDefault(root => root.StableRootId == rootId) is { } root
                ? new AccessRoot(root.StableRootId, root.Entry.Symbol, root.Entry.Display, root.ProviderId, root.RootKind, root.InvocationPolicy,
                                 input.Scope.ScopeId, root.InstanceBindings.ReceiverType, root.InstanceBindings.ReceiverTypeKey)
                : null;

        private string Symbol(MethodInstance instance) =>
            input.Scope.Reachable.Bodies.TryGetValue(instance.BodyId, out var body) ? body.OwnerSymbol : instance.BodyId;

        private string MethodSymbol(string bodyId) =>
            input.Scope.Reachable.Bodies.TryGetValue(bodyId, out var body) ? body.MethodSymbol : bodyId;

        /// <summary>A merged context of the accessing instance, or of the region's creation, and an unresolved registration that may
        /// change a container object's binding.</summary>
        /// <param name="instance">The instance making the access.</param>
        /// <param name="region">The region the access touches.</param>
        /// <param name="access">The access.</param>
        /// <param name="resource">The resource the access touches.</param>
        /// <param name="conditions">The guards the access runs under.</param>
        private IReadOnlyList<string> Uncertainties(MethodInstance instance, HeapRegion region, SummaryAccess access, AccessResource resource,
                                                    IReadOnlyList<PathPredicate> conditions)
        {
            var uncertainties = new List<string>();
            // A guard the analysis cannot read is abstracted away rather than dropped, and says so on the finding (TD-095).
            uncertainties.AddRange(conditions.Where(condition => !condition.IsSupported)
                                             .Select(condition => strings.Get(PathConditions.UnsupportedUncertainty(condition.Text)))
                                             .Distinct(StringComparer.Ordinal));
            // A comparer the analysis cannot read leaves the cell unknown; the candidate stays, with the reason recorded.
            if (access.Selector is not null && access.Selector != ElementSelector.Unknown && resource.Selector == ElementSelector.Unknown)
                uncertainties.Add(ConflictFindings.KEY_EQUALITY_UNCERTAINTY);
            if (instance.IsMerged)
                uncertainties.Add(ConflictFindings.MergedContextUncertainty(MethodSymbol(instance.BodyId)));
            else if (region.IsMerged || region.IsOpen)
                uncertainties.Add(ConflictFindings.MergedContextUncertainty(region.SiteBodyId is { } site ? MethodSymbol(site) : MethodSymbol(instance.BodyId)));
            if (region.Kind == HeapRegionKind.Di)
                uncertainties.AddRange(input.Scope.DiIndex.UnresolvedUncertainties);

            uncertainties.AddRange(_heap.RegionUncertainties.GetValueOrDefault(region.Identity) ?? []);
            return shares.Labels.Get(uncertainties);
        }

        /// <summary>What binds a container object's region: the injected members that hold its service, then its registrations. It is
        /// the same for every access to the region, so it is worked out on the first and kept for the scope (issue 443).</summary>
        /// <param name="region">The container object's region.</param>
        private IReadOnlyList<BindingEvidence> BindingEvidenceOf(HeapRegion region)
        {
            if (region.Kind != HeapRegionKind.Di)
                return [];
            return bindingEvidence.TryGetValue(region, out var evidence) ? evidence : bindingEvidence.GetOrAdd(region, BindingEvidenceScan(region));
        }

        /// <summary>What binds a container object's region, read off every injection binding and registration of the scope
        /// (<see cref="BindingEvidenceOf"/>).</summary>
        /// <param name="region">The container object's region.</param>
        private BindingEvidence[] BindingEvidenceScan(HeapRegion region)
        {
            var serviceKey = region.Identity.Split('|')[1];
            var members = input.Scope.InjectionBindings
                               .SelectMany(type => type.Bindings)
                               .Where(binding => binding.Resolution.Binding is { } bound && bound.ServiceTypeKey == serviceKey &&
                                                 bound.ImplementationTypeKey == region.TypeKey)
                               .SelectMany(binding => binding.Evidence);
            var registrations = input.Scope.DiIndex.Registrations
                                     .Where(registration => registration.IsSupported && registration.ImplementationTypeKey == region.TypeKey &&
                                                            (registration.ServiceTypeKey == serviceKey ||
                                                             serviceKey == DiIndex.HOSTED_SERVICE_KEY && registration.IsHostedService))
                                     .Select(registration => new BindingEvidence("registration",
                                                                                 $"{registration.Method} registers {registration.ServiceType ?? registration.ImplementationType}",
                                                                                 registration.Source));
            return members.Concat(registrations).Distinct().ToArray();
        }

        /// <summary>The resources an access touches (<see cref="ResourcesOf"/>), which depend on the heap and the access alone: worked out
        /// once for each access object of each instance. An access made anew on every visit goes to <see cref="ResourcesOf"/> instead,
        /// which keeps nothing.</summary>
        /// <param name="instance">The instance that makes the access, whose context resolves its bases.</param>
        /// <param name="access">The access whose resources are named.</param>
        private IReadOnlyList<AccessResource> Resources(MethodInstance instance, SummaryAccess access) =>
            Cached(_resources, instance, access, copies: false);

        /// <summary>The resources an unknown effect's access touches (<see cref="ResourcesOf"/>), worked out once for each access
        /// object in this execution: its accesses are made anew in each execution, so the scope's <see cref="Resources"/> would keep
        /// every execution's copy (issue 454).</summary>
        /// <param name="instance">The instance that makes the access, whose context resolves its bases.</param>
        /// <param name="access">The unknown effect's access whose resources are named.</param>
        private IReadOnlyList<AccessResource> EffectResources(MethodInstance instance, SummaryAccess access) =>
            Cached(_effectResources, instance, access, copies: false);

        /// <summary>The storage a load reads or a store writes as a value lives in, for the readers that ask what a field holds — a readonly
        /// field's construction, a guard's canonical subject — rather than where an access is: a struct copy is the value it is, with the
        /// path through its own fields, where <see cref="Resources"/> names no location (R2). Worked out once for each access object.</summary>
        /// <param name="instance">The instance that makes the access, whose context resolves its bases.</param>
        /// <param name="access">The access whose storage is named.</param>
        private IReadOnlyList<AccessResource> ValueResources(MethodInstance instance, SummaryAccess access) =>
            Cached(_valueResources, instance, access, copies: true);

        /// <summary>The resources of an access kept in a cache, worked out on its first request (<see cref="ResourcesOf"/>).</summary>
        /// <param name="cache">The cache, by instance and access object.</param>
        /// <param name="instance">The instance that makes the access.</param>
        /// <param name="access">The access whose resources are named.</param>
        /// <param name="copies">Whether a struct copy stands as the value it is.</param>
        private IReadOnlyList<AccessResource> Cached(ConcurrentDictionary<MethodInstance, ConcurrentDictionary<SummaryAccess, IReadOnlyList<AccessResource>>> cache,
                                                     MethodInstance instance, SummaryAccess access, bool copies)
        {
            if (!cache.TryGetValue(instance, out var byAccess))
                byAccess = cache.GetOrAdd(instance, new ConcurrentDictionary<SummaryAccess, IReadOnlyList<AccessResource>>(ReferenceEqualityComparer.Instance));
            return byAccess.TryGetValue(access, out var resources) ? resources : byAccess.GetOrAdd(access, ResourcesOf(instance, access, copies));
        }

        /// <summary>The resources of an access kept in a cache of this collector alone, worked out on its first request
        /// (<see cref="ResourcesOf"/>): one thread asks it, so plain dictionaries do.</summary>
        /// <param name="cache">The cache, by instance and access object.</param>
        /// <param name="instance">The instance that makes the access.</param>
        /// <param name="access">The access whose resources are named.</param>
        /// <param name="copies">Whether a struct copy stands as the value it is.</param>
        private IReadOnlyList<AccessResource> Cached(Dictionary<MethodInstance, Dictionary<SummaryAccess, IReadOnlyList<AccessResource>>> cache,
                                                     MethodInstance instance, SummaryAccess access, bool copies)
        {
            if (!cache.TryGetValue(instance, out var byAccess))
                cache.Add(instance, byAccess = new Dictionary<SummaryAccess, IReadOnlyList<AccessResource>>(ReferenceEqualityComparer.Instance));
            if (!byAccess.TryGetValue(access, out var resources))
                byAccess.Add(access, resources = ResourcesOf(instance, access, copies));
            return resources;
        }

        /// <summary>The key of the identity of a resource a cache keeps (<see cref="AccessResource.KeyIn"/>), which every visit of its
        /// access asks for again.</summary>
        /// <param name="resource">A resource <see cref="Resources"/> or <see cref="EffectResources"/> returned, or one the emission keeps
        /// for the references of an instance.</param>
        private ResourceKey IdentityOf(AccessResource resource)
        {
            if (!_identities.TryGetValue(resource, out var identity))
                _identities.Add(resource, identity = resource.KeyIn(shares.Numbers));
            return identity;
        }

        /// <summary>
        /// The resources an access touches: a static field's storage, or the field of each region its base points to, or the wildcard
        /// resource of each region a wildcard path starts from. A field of a struct kept in heap storage is its holder's resource with the
        /// path through every struct field, a cell's selector right after the collection's field, and a struct copy is none
        /// (<see cref="Place"/>, R1, R2). Every resource of an access is named here and in <see cref="Resource"/>: the field, element and
        /// known-call accesses of a visit and its unknown effects (<see cref="Emit"/>, through <see cref="Resources"/>), each place a
        /// reference resolves to (<see cref="ReferenceAccess"/>), the reads that feed a write, and, through <see cref="ValueResources"/>,
        /// the construction of a readonly field (<see cref="ConstructedField"/>, <see cref="ConstructedFieldValue"/>, the loads of a
        /// constructor's expression) and a guard's canonical subject (<see cref="Canonical"/>). Every field of the path takes this
        /// instance's type substitution, so a visible access and an unseen write name the same closed generic storage.
        /// </summary>
        /// <param name="instance">The instance that makes the access, whose context resolves its bases.</param>
        /// <param name="access">The access whose resources are named.</param>
        /// <param name="copies">Whether a struct copy stands as the value it is, for a reader that asks what a field of it holds rather than
        /// where an access is (<see cref="ValueResources"/>).</param>
        private IReadOnlyList<AccessResource> ResourcesOf(MethodInstance instance, SummaryAccess access, bool copies = false)
        {
            var resources = new List<AccessResource>();
            var identities = new HashSet<ResourceKey>();
            var limit = input.Scope.Summaries.Limits.MaxAccessPathDepth;

            void Add(string regionId, bool wildcard)
            {
                CheckCancellation();
                if (Place(regionId, access, copies) is not { } place)
                    return;
                var path = place.Path with
                {
                    Fields = place.Path.Fields.Select(field => field with
                    {
                        ContainingTypeIdentity = field.ContainingTypeIdentity is { } type ? ProgramIndex.Substitute(type, instance.Substitution) : null,
                        FieldTypeKey = field.FieldTypeKey is { } held ? ProgramIndex.Substitute(held, instance.Substitution) : null
                    }).ToArray()
                };
                // The depth bound of the path counts every struct field it goes through (TD-042).
                foreach (var collection in place.Collections)
                {
                    CheckCancellation();
                    var resource = Resource(place.RegionId, path, wildcard || path.Fields.Count > limit, place.Selector, collection) with
                    {
                        WildcardExclusions = access.WildcardExclusions
                    };
                    if (identities.Add(resource.KeyIn(shares.Numbers)))
                        resources.Add(resource);
                }
            }

            if (access.Field.IsStatic)
            {
                Add(_heap.StaticRegionOf(instance.Id, access.Field), false);
                return resources;
            }

            foreach (var @base in access.Bases)
            {
                CheckCancellation();
                var (value, wildcard) = @base is PathValue { IsWildcard: true } path ? (path.Base, true) : (@base, false);
                foreach (var region in _heap.Resolve(instance.Id, value).Order(StringComparer.Ordinal))
                {
                    CheckCancellation();
                    if (access.Field.Name != PathValue.WILDCARD && _heap.Regions.TryGetValue(region, out var candidate) &&
                        _typeSafety.CannotBe(candidate, DiIndex.TypeKey(access.Field.Assembly, access.Field.ContainingTypeId)))
                        continue;
                    Add(region, wildcard);
                }
            }

            return resources;
        }

        /// <summary>Where an access on a region stands, as its resource names it (R1, R2): the region and the access's field for an object, a
        /// static storage or a box; for a struct's storage, the storage's holder with the path through every struct field to the access's
        /// field, and for a storage in a cell of a collection, the object holding the collection with the cell after that collection's field.
        /// Nothing for a field of a struct copy or of a storage a copy holds, which are no location, unless <paramref name="copies"/> — a
        /// collection such a field holds is an object of its own, whose accesses stay; for a storage whose holder's type cannot declare the
        /// path's first field; nor for one in a cell of a collection no field holds (TD-043).</summary>
        /// <param name="regionId">A region the access's base resolves to.</param>
        /// <param name="access">The access.</param>
        /// <param name="copies">Whether a struct copy stands as the value it is, with the path through its own fields.</param>
        private AccessPlace? Place(string regionId, SummaryAccess access, bool copies)
        {
            var whole = StructStorage.IsWholeStorage(access.Field);
            // A collection a field of a copy holds is an object of its own, and an access on it or its cells is one on that object.
            if (_heap.Located(regionId, "", copies || access.IsOnCollection) is not { } storage)
                return null;
            var located = (Region: storage.Region, Slot: FieldSlot.Join(storage.Slot, whole ? "" : FieldSlot.Key(access.Field)));
            if (storage.Slot.Length == 0)
            {
                return new AccessPlace(regionId, new StoragePath([access.Field], access.IsOnCollection ? 1 : 0, located.Region, located.Slot),
                                       access.IsOnCollection ? access.Selector : null,
                                       access.IsOnCollection ? CollectionsOf(located.Region, located.Slot, access) : [null]);
            }

            var prefix = storage.Slot.Split(FieldSlot.PATH_SEPARATOR);
            var inCell = prefix[0] == PathValue.ELEMENT;
            var fields = new List<IrFieldRef>();
            var holder = located.Region;
            var segments = prefix;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            // The struct is in a cell of what the holder region is: the resource is that collection's, named by a field holding it on the
            // outermost holder — through the struct's storage that field is in, and through the cell that storage is in in turn (R1).
            while (segments[0] == PathValue.ELEMENT)
            {
                CheckCancellation();
                if (!seen.Add(holder) || !holders.Value.TryGetValue(holder, out var holding) ||
                    _heap.Located(holding.Parent, holding.Slot) is not { } parent)
                    return null;
                fields.InsertRange(0, segments.Skip(1).Select(SlotField));
                (holder, segments) = (parent.Region, parent.Slot.Split(FieldSlot.PATH_SEPARATOR));
            }

            if (!inCell && SlotField(prefix[0]) is var first &&
                _typeSafety.CannotBe(_heap.Regions[holder], DiIndex.TypeKey(first.Assembly, first.ContainingTypeId)))
                return null;

            fields.InsertRange(0, segments.Select(SlotField));
            // The fields of the struct below the cell it stands in follow that cell.
            var cell = inCell ? fields.Count - (prefix.Length - 1) : 0;
            if (!whole)
                fields.Add(access.Field);
            var path = new StoragePath(fields, access.IsOnCollection ? fields.Count : cell, located.Region, located.Slot);
            // A cell the access works on is its own; one its struct stands in is the one the body names, or any.
            return access.IsOnCollection ? new AccessPlace(holder, path, access.Selector, CollectionsOf(located.Region, located.Slot, access))
                : inCell ? new AccessPlace(holder, path, access.Selector ?? ElementSelector.Unknown, [located.Region])
                : new AccessPlace(holder, path, null, [null]);
        }

        /// <summary>Where an access on a region stands (<see cref="Place"/>).</summary>
        /// <param name="RegionId">The region the resource is on.</param>
        /// <param name="Path">The fields it goes through from there.</param>
        /// <param name="Selector">The cell it is in, null where it is in none.</param>
        /// <param name="Collections">The collections that cell is of, a null for a collection nothing names, or one null where there is no
        /// cell.</param>
        private sealed record AccessPlace(string RegionId, StoragePath Path, ElementSelector? Selector, IReadOnlyList<string?> Collections);

        /// <summary>The field a slot key names, as the bodies name it: what a slot of a struct storage's path is read back as.</summary>
        /// <param name="slot">The slot key.</param>
        private IrFieldRef SlotField(string slot) =>
            slotFields.Value.TryGetValue(slot, out var field)
                ? field
                : new IrFieldRef(slot[..Math.Max(slot.IndexOf(':'), 0)], FieldSlot.DeclaringTypeKey(slot)[(slot.IndexOf(':') + 1)..],
                                 FieldSlot.Name(slot), IrFieldKind.Field, false, false, "");

        /// <summary>
        /// The collections an access on a collection may work on: what the field of that object holds, which is the collection
        /// itself and not the name it was reached by. It is read from the field's slot and not from the values of this one
        /// access, so every access of that field on that object answers it alike. A field that may hold several collections is
        /// an access on each of them, exactly as a base that may point to several objects is an access on each: an ambiguity is
        /// not a proof that two accesses touch different collections, and naming such a field after itself would leave it unable
        /// to meet a field that names one of them (ADR 0010). A collection the analysis cannot name at all leaves the field as
        /// the only identity there is.
        /// </summary>
        /// <param name="regionId">The object whose field the access is on, or the holder of the struct whose field it is.</param>
        /// <param name="slot">The field's slot of that region: the path through every struct field before it (R1).</param>
        /// <param name="access">The access.</param>
        private IReadOnlyList<string?> CollectionsOf(string regionId, string slot, SummaryAccess access)
        {
            if (!access.IsOnCollection)
                return [null];

            // A known call's read names its collections, which may be held in the cells of the one the field holds. A node a list
            // was handed is a cell of that list, and a live view of a dictionary is that dictionary, whichever field holds it (ADR
            // 0010, phase 5b).
            var targets = (access.CollectionRegions?.ToArray() ?? _heap.PointsTo(regionId, slot).ToArray())
                          .SelectMany(StandsFor)
                          .Distinct(StringComparer.Ordinal)
                          .ToArray();
            return targets.Length == 0 ? [null] : targets.Order(StringComparer.Ordinal).Select(target => (string?)target).ToArray();
        }

        /// <summary>The collections a region stands for as the heap holds them: the lists a <c>LinkedListNode</c> created on its own was
        /// handed to, and the dictionary a live view is of; any other region stands for itself.</summary>
        /// <param name="target">The region.</param>
        private IEnumerable<string> StandsFor(string target)
        {
            // The heap is frozen once solved, so what a region stands for is asked of it once.
            if (_standsFor.TryGetValue(target, out var known))
                return known;
            string[] collections = _heap.PointsTo(target, PathValue.NODE_LIST).Concat(_heap.PointsTo(target, PathValue.VIEWED))
                                        .Where(collection => collection != target).Distinct(StringComparer.Ordinal).ToArray();
            return _standsFor[target] = collections.Length > 0 ? collections : [target];
        }

        /// <summary>What each region stands for, as <see cref="StandsFor"/> answered it.</summary>
        private readonly Dictionary<string, string[]> _standsFor = new(StringComparer.Ordinal);

        /// <summary>The resource an access names on a region through the fields of <paramref name="path"/> (R1): its path is every field's
        /// name, the cell's selector right after the field holding the collection, and its identity carries the field it is named by and
        /// every struct field after that one or after the cell. A box's whole storage is the box with the empty path (R3).</summary>
        /// <param name="regionId">The region the resource is on.</param>
        /// <param name="path">The fields the access goes through from the region.</param>
        /// <param name="wildcard">Whether the path collapsed into the region's wildcard resource (TD-042).</param>
        /// <param name="selector">The cell the access is in, as the body names it; null where it is in none.</param>
        /// <param name="collectionId">The collection the cell is of, where the analysis names it (ADR 0010).</param>
        private AccessResource Resource(string regionId, StoragePath path, bool wildcard, ElementSelector? selector, string? collectionId = null)
        {
            var region = _heap.Regions[regionId];
            var member = path.Member;
            if (path.Cell != 0)
                selector = selector?.UnderEquality(Equality(path.Region, path.Slot, member));
            if (wildcard)
            {
                return new AccessResource(DeclaringAssembly(region.TypeKey) ?? member.Assembly, input.Scope.ScopeId, region.Display, [PathValue.WILDCARD],
                                          new MemberKey(PathValue.WILDCARD, PathValue.WILDCARD, IrFieldKind.Field), regionId, true)
                {
                    RegionKey = RegionKey(region),
                    Storage = path
                };
            }

            // A cell is the collection's own path with the cell appended, so the collection and its cells read as one family; the fields of
            // a struct the cell holds go on after it.
            var names = path.Fields.Where(field => !StructStorage.IsWholeStorage(field)).Select(field => field.Name).ToList();
            if (selector is not null && path.Cell != 0)
                names.Insert(path.Cell, selector.Text);
            return new AccessResource(member.Assembly, input.Scope.ScopeId, region.Display, names, MemberKey.Of(member), regionId)
            {
                RegionKey = RegionKey(region),
                Selector = selector,
                CollectionId = collectionId,
                StructPath = path.Below.Select(MemberKey.Of).ToArray(),
                Storage = path
            };
        }

        /// <summary>A region's context-free identity (R6), which depends on the region alone: worked out once for each.</summary>
        /// <param name="region">The region whose reporting identity is needed.</param>
        private string RegionKey(HeapRegion region)
        {
            if (!_regionKeys.TryGetValue(region, out var key))
                _regionKeys.Add(region, key = ContextFreeKey(region));
            return key;
        }

        /// <summary>A region's context-free identity (R6): a registration's keys, lifetime and number; an allocation's or delegate
        /// creation's body and site ordinal; a static's declaring type; a receiver's type. Other kinds have context-free identities.</summary>
        /// <param name="region">The region whose reporting identity is needed.</param>
        private string ContextFreeKey(HeapRegion region)
        {
            if (region.ModelCreationKey is { } key)
                return key;
            switch (region.Kind)
            {
                case HeapRegionKind.Di:
                {
                    var parts = region.Identity.Split('|');
                    var registration = $"{parts[0]}|{parts[1]}|{parts[2]}";
                    return parts[2].Contains('#', StringComparison.Ordinal) ? registration : $"{registration}#1";
                }
                case HeapRegionKind.Allocation when region.SiteBodyId is { } body:
                    return $"alloc|{body}#{region.TypeKey}#{SiteOrdinal(body, region.SiteOperationId, operation => operation is IrAllocateOperation)}";
                case HeapRegionKind.Delegate when region.SiteBodyId is { } body:
                    return $"delegate|{body}#{SiteOrdinal(body, region.SiteOperationId, operation => operation is IrCreateDelegateOperation)}";
                case HeapRegionKind.Closure when region.SiteBodyId is { } body:
                    return $"closure|{body}";
                case HeapRegionKind.Static:
                    return $"static|{region.TypeKey}";
                case HeapRegionKind.Receiver:
                    return $"receiver|{region.TypeKey}";
                default:
                    return region.ContextFreeIdentity ?? region.Identity;
            }
        }

        /// <summary>The 1-based position of each site of a body among its sites of one kind in source order, by body id and kind
        /// (<see cref="SiteOrdinal"/>).</summary>
        private readonly Dictionary<(string Body, Func<IrOperation, bool> IsSite), Dictionary<int, int>> _siteOrdinals = [];

        /// <summary>The 1-based position of a site among its body's sites of the same kind in source order, or the operation id
        /// (prefixed) for a site that is no such operation. A body's sites of one kind are ordered once.</summary>
        /// <param name="bodyId">The body the site is in.</param>
        /// <param name="operationId">The site's operation, if any.</param>
        /// <param name="isSite">Whether an operation is a site of the same kind.</param>
        private string SiteOrdinal(string bodyId, int? operationId, Func<IrOperation, bool> isSite)
        {
            if (!input.Scope.Reachable.Bodies.TryGetValue(bodyId, out var body))
                return $"op{operationId}";
            if (!_siteOrdinals.TryGetValue((bodyId, isSite), out var ordinals))
            {
                var sites = body.Blocks.SelectMany(block => block.Operations).Where(isSite)
                                .OrderBy(operation => operation.Provenance.Span.StartLine)
                                .ThenBy(operation => operation.Provenance.Span.StartColumn)
                                .ThenBy(operation => operation.Id)
                                .Select(operation => operation.Id)
                                .ToList();
                ordinals = [];
                for (var index = 0; index < sites.Count; index++)
                {
                    CheckCancellation();
                    ordinals.TryAdd(sites[index], index + 1);
                }

                _siteOrdinals.Add((bodyId, isSite), ordinals);
            }

            return operationId is { } id && ordinals.TryGetValue(id, out var ordinal)
                ? ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : $"op{operationId}";
        }

        private static string? DeclaringAssembly(string? typeKey)
        {
            if (typeKey is null)
                return null;
            var colon = typeKey.IndexOf(':');
            var bracket = typeKey.IndexOf('<');
            return colon > 0 && (bracket < 0 || colon < bracket) ? typeKey[..colon] : null;
        }

        private static HashSet<(string, int)> Get<TKey>(Dictionary<TKey, HashSet<(string, int)>> map, TKey key) where TKey : notnull
        {
            if (!map.TryGetValue(key, out var set))
                map.Add(key, set = []);
            return set;
        }

        private bool Grow(HashSet<(string, int)> target, IEnumerable<(string, int)> values)
        {
            var changed = false;
            foreach (var value in values)
            {
                CheckCancellation();
                changed |= target.Add(value);
            }

            return changed;
        }
    }
}

/// <summary>
/// Pairs accesses on one resource of one scope that may run at the same time: never read/read, never a pair neither of whose sides
/// is a conflicting operation (TD-072), never construction-local, never on a
/// thread-confined region, only across executions that overlap, never
/// where the happens-before graph orders the two accesses — both as <see cref="ExecutionAnalysis.Timing"/> decides, per run of its
/// creator on a tree-confined region — and never two accesses to fresh objects (R12). The candidates come from <see cref="CandidateIndex"/>, each unordered
/// pair once.
/// </summary>
public static class InterproceduralPairing
{
    public const string SKIP_READ_READ = "read-read";
    public const string SKIP_NO_CONFLICTING_OPERATION = "no-conflicting-operation";
    public const string SKIP_NO_OVERLAP = "no-overlap";
    public const string SKIP_CONFINED = "confined";
    public const string SKIP_ORDERED = "ordered";
    public const string SKIP_UNSATISFIABLE_PATH = "unsatisfiable-path";
    public const string SKIP_DISJOINT_ITERATION = "disjoint-iteration";
    public const string SKIP_FRESH_OBJECT = "fresh-object";
    public const string SKIP_LIBRARY_INTERNAL = "library-internal";

    private static readonly IReadOnlySet<string> NoAssumptions = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>The fewest seconds between two <c>pairing-progress</c> checkpoints of one pairing.</summary>
    private const int PROGRESS_SECONDS = 60;

    /// <summary>When and where pairing writes its <c>pairing-progress</c> lines (#486): a line at most once an interval, looked for after
    /// each candidate pair and before each question about a pair of executions, so that a run stopped in one long candidate still shows
    /// how far pairing got and what it holds. Pairing has none where diagnostics are off, and then neither counts for it nor reads a
    /// clock.</summary>
    /// <param name="interval">The least time between two lines.</param>
    /// <param name="report">Writes one line: the checkpoint's name and its details.</param>
    internal sealed class PairingProgress(TimeSpan interval, Action<string, IReadOnlyList<string>> report)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        /// <summary>The lines of a diagnostic run, once a minute into its checkpoints; null where diagnostics are off.</summary>
        internal static PairingProgress? OfDiagnostics() =>
            DiagnosticCheckpoint.IsOn
                ? new PairingProgress(TimeSpan.FromSeconds(PROGRESS_SECONDS),
                                      (name, details) => DiagnosticCheckpoint.Reach(name, collect: false, () => details))
                : null;

        /// <summary>Whether a line is due: the interval has passed since the last one, or since pairing began.</summary>
        internal bool Due => _clock.Elapsed >= interval;

        /// <summary>Writes a line and starts the interval anew.</summary>
        /// <param name="name">The checkpoint, with the scope.</param>
        /// <param name="details">What the line says.</param>
        internal void Report(string name, IReadOnlyList<string> details)
        {
            report(name, details);
            _clock.Restart();
        }
    }

    /// <summary>
    /// The candidate pairs of a scope's accesses (ADR 0038). An access recorded once with its executions is compared once with each
    /// access it meets: what the pair filters read of the two accesses is decided for the pair, and only whether two executions may run
    /// at once, whether a hosted transient is one object and whether two iterations are disjoint is asked of pairs of executions. The pair
    /// stands when some pair of executions passes. Each pair of the two sides' variants gives a witness, the first pair of its executions
    /// in collection order that passes, and the witnesses of one pair of path roots and one orientation are one candidate, which keeps
    /// every one of them (ADR 0042): what a gap decides, the solver's one query and the finding's score read them all. The counters count
    /// pairs of accesses: a skipped pair once, under the reason of its first pair of executions, and a pair that stands once for each
    /// candidate it gives.
    /// </summary>
    /// <param name="accesses">The scope's accesses, all of one kind: recorded once with their executions, or each built for one execution
    /// alone. A list of both kinds is no scope's: the fold numbers the executions of the first, pairing those of the second, and two such
    /// numberings can give two executions one number.</param>
    /// <param name="executions">The scope's executions, which decide the timing.</param>
    /// <param name="heap">The scope's heap, whose regions the index and the hosted-transient rule read.</param>
    public static PairAnalysis Pair(IReadOnlyList<Access> accesses, ExecutionAnalysis executions, HeapSolution heap) =>
        Pair(accesses, executions, heap, StringComparer.Ordinal, PairingProgress.OfDiagnostics());

    /// <summary>The candidate pairs of a scope's accesses, with the candidate index enumerating its buckets in the order a comparer gives
    /// their keys (<see cref="CandidateIndex.Build(IReadOnlyList{Access}, HeapSolution, IComparer{string})"/>): a test's way to show that
    /// nothing <see cref="Pair(IReadOnlyList{Access}, ExecutionAnalysis, HeapSolution)"/> gives reads that order.</summary>
    /// <param name="accesses">The scope's accesses, all of one kind: recorded once with their executions, or each built for one execution
    /// alone (<see cref="Pair(IReadOnlyList{Access}, ExecutionAnalysis, HeapSolution)"/>).</param>
    /// <param name="executions">The scope's executions, which decide the timing.</param>
    /// <param name="heap">The scope's heap, whose regions the index and the hosted-transient rule read.</param>
    /// <param name="bucketOrder">The order of the index's bucket keys.</param>
    /// <param name="progress">Where the <c>pairing-progress</c> lines go, or null for none.</param>
    internal static PairAnalysis Pair(IReadOnlyList<Access> accesses, ExecutionAnalysis executions, HeapSolution heap, IComparer<string> bucketOrder,
                                      PairingProgress? progress = null)
    {
        var candidates = accesses.Where(access => !access.IsConstructionLocal).ToArray();
        var found = new List<(AccessPair Pair, WitnessOrder Order)>();
        // Every count is 64-bit: a scope's pairs of accesses outnumber an int (issue 499).
        var skips = new SortedDictionary<string, long>(StringComparer.Ordinal);
        var assumed = new SortedDictionary<string, long>(StringComparer.Ordinal);
        var counted = 0L;
        var suppressed = 0L;
        // The candidates numbered so far: every witness of one carries its number (ADR 0042).
        var numbered = 0L;
        var sides = new Dictionary<Access, PairingSide>(ReferenceEqualityComparer.Instance);
        // The views the found pairs hold, numbered as pairing first keeps them and placed in collection order once it is done.
        var kept = new KeptViews();
        // An access built for one execution alone is numbered by its execution, in the order the list first names it, as a folded
        // access's executions are by theirs.
        var executionNumbers = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var at = 0; at < candidates.Length; at++)
        {
            WorkCancellation.Check();
            if (candidates[at].Executions.Count == 0)
                executionNumbers.TryAdd(candidates[at].ExecutionId, executionNumbers.Count);
            sides.TryAdd(candidates[at], new PairingSide(candidates[at], at, executionNumbers.GetValueOrDefault(candidates[at].ExecutionId), kept));
        }
        // What the stage holds and does, for a run that has not reached it before: the accesses on entry, and at the end the pairs,
        // the pairs of executions asked and what their timing did on the happens-before graph and its replays.
        var scope = candidates.Length == 0 ? string.Empty : candidates[0].Resource.Scope;
        var timingCounters = executions.TimingCounters;
        var timingBefore = timingCounters?.Copy();
        var executionPairs = 0L;
        DiagnosticCheckpoint.Reach($"pairing:{scope}", collect: true,
                                   () => [$"accesses={accesses.Count} candidates={candidates.Length} " +
                                          $"accessExecutions={candidates.Sum(access => (long)access.ExecutionCount)}"]);
        var index = CandidateIndex.Build(candidates, heap, bucketOrder);
        if (DiagnosticCheckpoint.IsOn)
            PairingCensus.Write(scope, candidates, index, access => sides[access].VariantCount, executions);

        void Count(string skip, IReadOnlySet<string> assumptions)
        {
            skips[skip] = skips.GetValueOrDefault(skip) + 1;
            // bounded: the at most three assumptions of a pair the timing ordered; every other pair has none.
            foreach (var assumption in assumptions)
                assumed[assumption] = assumed.GetValueOrDefault(assumption) + 1;
        }

        ExecutionPairs? current = null;

        void Consider(CandidatePair candidate)
        {
            counted++;
            var (one, other) = (candidate.First, candidate.Second);
            var early = one.Operation == AccessOperation.Read && other.Operation == AccessOperation.Read ? SKIP_READ_READ
                : !one.Operation.Conflicts() && !other.Operation.Conflicts() ? SKIP_NO_CONFLICTING_OPERATION
                : one.Resource.Scope != other.Resource.Scope ? SKIP_NO_OVERLAP
                : null;
            if (early is not null)
            {
                Count(early, NoAssumptions);
                return;
            }

            var middle = IsConfined(one) || IsConfined(other) ? SKIP_CONFINED
                : PathConditions.Contradict(one.Conditions, other.Conditions) ? SKIP_UNSATISFIABLE_PATH
                : null;
            // Two invocations touch two fresh objects, and the accesses of one invocation follow one another (R12).
            var last = one.IsFresh && other.IsFresh ? SKIP_FRESH_OBJECT : null;
            var pair = current = new ExecutionPairs(sides[one], sides[other], candidate.ByPosition);
            var (firstOne, firstOther) = pair.FirstExecutions();
            var firstSkip = Reason(pair.Asked(firstOne, firstOther), middle, last, out var firstAssumptions);
            // The pair's own confinement, conditions or freshness skips every pair of executions that the executions do not.
            if (middle is not null || last is not null)
            {
                Count(firstSkip!, firstAssumptions);
                return;
            }

            // Only a sufficient protection or two library-internal sides are left: one pair of executions that passes is enough.
            var protection = PairProtection.Of(one, other);
            var once = protection == PairProtection.SUFFICIENT || one.IsLibraryInternal && other.IsLibraryInternal;
            var witnesses = pair.Witnesses(taken => taken == (firstOne, firstOther)
                                                        ? firstSkip is null
                                                        : Reason(pair.Asked(taken.One, taken.Other), null, null, out _) is null, once,
                                           candidate.ReportsFirst && !ReferenceEquals(one.Resource, other.Resource),
                                           progress is null ? null : CheckProgress);
            if (witnesses.Count == 0)
            {
                Count(firstSkip!, firstAssumptions);
                return;
            }

            if (protection == PairProtection.SUFFICIENT)
            {
                suppressed++;
                return;
            }

            if (one.IsLibraryInternal && other.IsLibraryInternal)
            {
                Count(SKIP_LIBRARY_INTERNAL, NoAssumptions);
                return;
            }

            // The witnesses of one pair of path roots and one orientation are one candidate, which keeps every one of them (ADR 0042). A
            // pair that stands is counted once for each candidate it gives, so every comparison is still a skip, a suppression or a
            // candidate.
            var numbers = new Dictionary<CandidateKey, long>();
            foreach (var (taken, key) in witnesses)
            {
                WorkCancellation.Check();
                if (!numbers.TryGetValue(key, out var number))
                    numbers.Add(key, number = numbered++);
                var (first, second, order) = pair.Kept(taken);
                found.Add((new AccessPair(first, second, protection)
                           {
                               Resource = candidate.ReportsFirst ? first.Resource : candidate.Reported,
                               Uncertainties = candidate.Uncertainties,
                               Candidate = number
                           }, order));
                pair.Moved();
                CheckProgress();
            }

            counted += numbers.Count - 1;
        }

        string? Reason((Access First, Access Second) views, string? middle, string? last, out IReadOnlySet<string> assumptions)
        {
            executionPairs++;
            return Decide(views, middle, last, executions, heap, out assumptions);
        }

        bool IsConfined(Access access) =>
            executions.Ownership.TryGetValue(access.IsReferenceAccess
                                                 ? access.Resource.CollectionId ?? access.Resource.RegionId!
                                                 : access.Resource.RegionId!, out var ownership) &&
            ownership.Kind == OwnershipKind.ThreadConfined;

        // The views a candidate's questions made go when the candidate is done (#486). A run stopped before pairing-end still shows how
        // far pairing got and what it holds: where diagnostics are on, a line at most once an interval, looked for after each candidate,
        // at each pair of executions the search for witnesses looks at and as each witness moves to the found pairs, since one candidate
        // of large sides searches for minutes.
        var considered = 0L;
        foreach (var candidate in index.Pairs())
        {
            Consider(candidate);
            current?.Forget();
            current = null;
            if (progress is null)
                continue;
            considered++;
            CheckProgress();
        }

        void CheckProgress()
        {
            if (progress?.Due == true)
                Progress();
        }

        void Progress() =>
            progress!.Report($"pairing-progress:{scope}",
                             [$"considered={considered} comparisons={counted} executionPairs={executionPairs} candidates={numbered} " +
                              $"witnesses={found.Count} pending={current?.Gathered ?? 0} suppressed={suppressed} buckets={index.Buckets} " +
                              $"heldViews={sides.Values.Sum(side => (long)side.Held)}",
                              $"timing {(timingCounters is null ? "none" : timingCounters.Since(timingBefore!))}"]);

        // In the order of an all-pairs loop over every execution of every access: by the earlier one, then the later one. Findings keep the
        // first of two pairs with one identity, so this order makes them what the plain loop gives. Each found pair holds the numbers of
        // its two views until they have their places, and is then ordered by one number, as no comparison reads a view.
        var places = kept.Places();
        var orders = CollectionsMarshal.AsSpan(found);
        for (var at = 0; at < orders.Length; at++)
        {
            WorkCancellation.Check();
            orders[at].Order = orders[at].Order.InPlaces(places);
        }

        var pairs = found.OrderBy(item => item.Order.Key).Select(item => item.Pair).ToArray();
        DiagnosticCheckpoint.Reach($"pairing-end:{scope}", collect: true,
                                   () => [$"comparisons={counted} executionPairs={executionPairs} candidates={numbered} witnesses={pairs.Length} suppressed={suppressed} " +
                                          $"buckets={index.Buckets} largestBucket={index.LargestBucket}",
                                          $"timing {(timingCounters is null ? "none" : timingCounters.Since(timingBefore!))}"]);
        return new PairAnalysis(pairs, counted, suppressed, skips)
        {
            CartesianBound = (long)candidates.Length * (candidates.Length + 1) / 2,
            Buckets = index.Buckets,
            LargestBucket = index.LargestBucket,
            Candidates = numbered,
            Assumed = assumed
        };
    }

    /// <summary>One access as pairing sees it (ADR 0038): where each of its executions stands in collection order, the view each gives,
    /// made once when first asked, and its executions grouped by variant. An access built for one execution alone is one execution, at its
    /// place in the list, and its own view.</summary>
    private sealed class PairingSide
    {
        /// <summary>The views kept for found pairs so far, by execution, each with its number among the kept views; none until the first
        /// is asked for.</summary>
        private Dictionary<int, (Access View, int Number)>? _views;

        /// <summary>Where the kept views are numbered.</summary>
        private readonly KeptViews _kept;

        /// <summary>The number of an access built for one execution alone among the kept views, once kept; -1 before.</summary>
        private int _ownNumber = -1;

        /// <summary>The views the questions of the candidate being considered made, by execution, apart from those kept; let go when the
        /// candidate is done (#486).</summary>
        private Dictionary<int, Access>? _asked;

        /// <summary>The executions grouped by variant, the variants one after another (<see cref="_variantStart"/>); null where that is
        /// execution order itself, every variant's executions standing next to each other.</summary>
        private readonly int[]? _byVariant;

        /// <summary>Where each variant's executions start in <see cref="_byVariant"/>, and after the last variant where they end; null where
        /// every variant has one execution, which is then the execution of its own number.</summary>
        private readonly int[]? _variantStart;

        /// <summary>Its position when it has no executions: its execution's number, then its place among the scope's candidates.</summary>
        private readonly long _position;

        /// <summary>The access as pairing sees it.</summary>
        /// <param name="access">The access.</param>
        /// <param name="index">Its place among the scope's candidates.</param>
        /// <param name="executionNumber">Where it has no executions, its execution's number among those of the scope's candidates.</param>
        /// <param name="kept">Where the views kept for found pairs are numbered.</param>
        internal PairingSide(Access access, int index, int executionNumber, KeptViews kept)
        {
            Access = access;
            Index = index;
            _kept = kept;
            _position = AccessFolding.PositionOf(executionNumber, index);
            if (access.Executions.Count == 0)
            {
                VariantCount = 1;
                return;
            }

            // A variant is numbered in the order of its first execution, so the variants of executions in execution order never step
            // back exactly where every variant's executions stand next to each other.
            var numbers = new Dictionary<AccessVariant, int>(ReferenceEqualityComparer.Instance);
            var variantOf = new int[access.Executions.Count];
            var counts = new List<int>();
            var together = true;
            for (var execution = 0; execution < access.Executions.Count; execution++)
            {
                if (!numbers.TryGetValue(access.Executions[execution].Variant, out var variant))
                {
                    numbers.Add(access.Executions[execution].Variant, variant = counts.Count);
                    counts.Add(0);
                }
                together &= execution == 0 || variant >= variantOf[execution - 1];
                variantOf[execution] = variant;
                counts[variant]++;
            }

            VariantCount = counts.Count;
            if (counts.Count == access.Executions.Count)
                return;
            _variantStart = new int[counts.Count + 1];
            for (var variant = 0; variant < counts.Count; variant++)
                _variantStart[variant + 1] = _variantStart[variant] + counts[variant];
            if (together)
                return;
            _byVariant = new int[access.Executions.Count];
            var next = _variantStart[..counts.Count];
            for (var execution = 0; execution < access.Executions.Count; execution++)
                _byVariant[next[variantOf[execution]]++] = execution;
        }

        internal Access Access { get; }

        /// <summary>Its place among the scope's candidates.</summary>
        internal int Index { get; }

        /// <summary>The number of the execution one of its executions is, read from its position (<see cref="AccessExecution.Position"/>);
        /// an access built for one execution alone has its execution's number. The executions one execution has of one access stand in the
        /// order of their places in the access's list, which is the order of their variants' content (ADR 0042).</summary>
        /// <param name="execution">The execution's place in the access's list.</param>
        internal int Number(int execution) => (int)((Access.Executions.Count == 0 ? _position : Access.Executions[execution].Position) >> 32);

        /// <summary>How two sides compare by content (ADR 0042): by their accesses (<see cref="PairContent.CompareViews"/>, which reads the
        /// variant of an access built for one execution alone), and two equal throughout by their places among the candidates, so that two
        /// sides never compare equal.</summary>
        /// <param name="one">One side.</param>
        /// <param name="other">The other.</param>
        internal static int Content(PairingSide one, PairingSide other) =>
            PairContent.CompareViews(one.Access, other.Access) is var order and not 0 ? order : one.Index.CompareTo(other.Index);

        /// <summary>How many variants the executions have.</summary>
        internal int VariantCount { get; }

        /// <summary>The id of a variant's path root, read from its first execution and kept nowhere (ADR 0042): path roots are told apart
        /// by id, as occurrences are.</summary>
        /// <param name="variant">The variant's number.</param>
        internal string RootOf(int variant) =>
            Access.Executions.Count == 0 ? Access.PathRoot.RootId : Access.Executions[Variant(variant)[0]].Variant.PathRoot.RootId;

        /// <summary>The executions of a variant, in collection order; the variants are numbered in the order of their first executions.</summary>
        /// <param name="variant">The variant's number.</param>
        internal VariantExecutions Variant(int variant) =>
            _variantStart is null
                ? new VariantExecutions(null, variant, 1)
                : new VariantExecutions(_byVariant, _variantStart[variant], _variantStart[variant + 1] - _variantStart[variant]);

        /// <summary>The access as one of its executions has it, kept for a found pair, with its number among the kept views
        /// (<see cref="KeptViews"/>): made and numbered the first time it is asked for, the same afterwards, and found with one lookup.
        /// An access built for one execution alone is its own view.</summary>
        /// <param name="execution">The execution.</param>
        internal (Access View, int Number) Keep(int execution) =>
            Access.Executions.Count != 0 ? Kept(execution) : (Access, _ownNumber >= 0 ? _ownNumber : _ownNumber = _kept.Add(this, execution));

        /// <summary>An execution's kept view with its number, kept the first time: the view a question of this candidate made, or a new
        /// one.</summary>
        /// <param name="execution">The execution.</param>
        private (Access View, int Number) Kept(int execution)
        {
            _views ??= [];
            if (!_views.TryGetValue(execution, out var kept))
            {
                if (_asked is null || !_asked.Remove(execution, out var view))
                    view = Access.View(Access.Executions[execution]);
                _views.Add(execution, kept = (view, _kept.Add(this, execution)));
            }
            return kept;
        }

        /// <summary>The access as one of its executions has it, for a question about a pair of executions of the candidate being
        /// considered: the view the side keeps (<see cref="View"/>), or the one the candidate's questions made, made at the first of them
        /// and let go with the candidate (<see cref="Forget"/>; #486). Pairing asks about every pair of variants, and keeping a view of
        /// every execution it asked about held one for nearly every copy of a side; a view made anew is equal to the kept one field for
        /// field, and a question reads its fields only.</summary>
        /// <param name="execution">The execution.</param>
        internal Access Asked(int execution)
        {
            if (Access.Executions.Count == 0)
                return Access;
            if (_views is not null && _views.TryGetValue(execution, out var kept))
                return kept.View;
            _asked ??= [];
            if (!_asked.TryGetValue(execution, out var view))
                _asked.Add(execution, view = Access.View(Access.Executions[execution]));
            return view;
        }

        /// <summary>Lets go of the views the questions of the candidate just considered made.</summary>
        internal void Forget() => _asked = null;

        /// <summary>The views the side holds: those kept for found pairs and those of the candidate being considered.</summary>
        internal int Held => (_views?.Count ?? 0) + (_asked?.Count ?? 0);
    }

    /// <summary>The executions of one variant of a side, in collection order: a run of a side's executions grouped by variant, or of the
    /// executions themselves where they stand grouped already.</summary>
    private readonly struct VariantExecutions
    {
        private readonly int[]? _order;
        private readonly int _start;

        /// <summary>The executions of a variant.</summary>
        /// <param name="order">The side's executions grouped by variant, or null where execution order groups them.</param>
        /// <param name="start">Where the variant's executions start in that order.</param>
        /// <param name="length">How many executions the variant has.</param>
        internal VariantExecutions(int[]? order, int start, int length)
        {
            _order = order;
            _start = start;
            Length = length;
        }

        /// <summary>How many executions the variant has.</summary>
        internal int Length { get; }

        /// <summary>The variant's execution at a place, in collection order.</summary>
        /// <param name="index">The place.</param>
        internal int this[int index] => _order is null ? _start + index : _order[_start + index];
    }

    /// <summary>Which candidate of a pair of accesses a witness is of (ADR 0042): the ids of the path roots of its two variants (in text
    /// order for the self-pair, whose two sides are one access) and the orientation it was found in.</summary>
    /// <param name="OneRoot">The path root of the first side's variant.</param>
    /// <param name="OtherRoot">The path root of the second side's variant.</param>
    /// <param name="Orientation">The orientation: 0, or 1 for the pairs that put the second side's execution first where each orientation
    /// gives its own witness.</param>
    private readonly record struct CandidateKey(string OneRoot, string OtherRoot, int Orientation);

    /// <summary>The first pair of executions of one pair of variants that passes, with the candidate it is a witness of.</summary>
    /// <param name="Executions">The execution of each side.</param>
    /// <param name="Candidate">The candidate it is a witness of.</param>
    private readonly record struct Witness((int One, int Other) Executions, CandidateKey Candidate);

    /// <summary>The pairs of executions of two accesses a candidate pair compares, one of them taken from each side; the same access twice
    /// is the self-pair of a bucket, whose executions pair with themselves and with each other once.</summary>
    /// <param name="one">The candidate's first side.</param>
    /// <param name="other">Its second side.</param>
    /// <param name="byPosition">Whether a pair of executions puts the earlier one first, as the loop within a bucket does, rather than
    /// <paramref name="one"/>'s.</param>
    private sealed class ExecutionPairs(PairingSide one, PairingSide other, bool byPosition)
    {
        private bool IsSelf => ReferenceEquals(one, other);

        /// <summary>The first pair of executions in collection order: the first execution of each side, or of the one access with
        /// itself.</summary>
        internal (int One, int Other) FirstExecutions() => (0, 0);

        /// <summary>A witness as the found pairs keep it: the two kept views of its pair of executions, in the order the pair compares
        /// them, and where it stands among the found pairs (<see cref="WitnessOrder"/>), by the numbers of the two views until pairing
        /// places them; each view and its number found with one lookup.</summary>
        /// <param name="executions">The execution of each side.</param>
        internal (Access First, Access Second, WitnessOrder Order) Kept((int One, int Other) executions)
        {
            var (oneView, oneNumber) = one.Keep(executions.One);
            var (otherView, otherNumber) = other.Keep(executions.Other);
            var order = WitnessOrder.Of(oneNumber, otherNumber);
            return Swapped(executions) ? (otherView, oneView, order) : (oneView, otherView, order);
        }

        /// <summary>The two views of a pair of executions as one question reads them, in the order the pair compares them: those the
        /// sides keep or made for this candidate's questions (<see cref="PairingSide.Asked"/>).</summary>
        /// <param name="oneExecution">The execution of the first side.</param>
        /// <param name="otherExecution">The execution of the second side.</param>
        internal (Access First, Access Second) Asked(int oneExecution, int otherExecution) =>
            Swapped((oneExecution, otherExecution))
                ? (other.Asked(otherExecution), one.Asked(oneExecution))
                : (one.Asked(oneExecution), other.Asked(otherExecution));

        /// <summary>The witnesses <see cref="Witnesses"/> has gathered and pairing has not yet moved to the found pairs, for a progress
        /// line written while it searches or moves them.</summary>
        internal int Gathered { get; private set; }

        /// <summary>Counts one gathered witness moved to the found pairs.</summary>
        internal void Moved() => Gathered--;

        /// <summary>Lets go of the views the candidate's questions made on both sides.</summary>
        internal void Forget()
        {
            one.Forget();
            other.Forget();
        }

        /// <summary>For each pair of the two sides' variants, the first pair of executions in collection order that passes, with the
        /// candidate it is a witness of: its two variants' path roots, an unordered pair for the self-pair, and the orientation it was
        /// found in (ADR 0042).</summary>
        /// <param name="passes">Whether a pair of executions passes what the executions decide.</param>
        /// <param name="once">Whether one witness is enough.</param>
        /// <param name="byOrientation">Whether each orientation of a pair of variants gives its own witness: a pair reported on its
        /// earlier execution's resource names another resource when the earlier execution is the other side's.</param>
        /// <param name="examined">Told of each pair of executions the search looks at, before an orientation may reject it unasked, or
        /// null (#486).</param>
        internal List<Witness> Witnesses(Func<(int One, int Other), bool> passes, bool once, bool byOrientation, Action? examined = null)
        {
            var witnesses = new List<Witness>();
            Func<(int One, int Other), bool>[] filters = byOrientation
                ? [executions => Examined() && !Swapped(executions) && passes(executions),
                   executions => Examined() && Swapped(executions) && passes(executions)]
                : [executions => Examined() && passes(executions)];
            for (var oneVariant = 0; oneVariant < one.VariantCount; oneVariant++)
            {
                for (var otherVariant = IsSelf ? oneVariant : 0; otherVariant < other.VariantCount; otherVariant++)
                {
                    for (var orientation = 0; orientation < filters.Length; orientation++)
                    {
                        WorkCancellation.Check();
                        var (ones, others) = (one.Variant(oneVariant), other.Variant(otherVariant));
                        if (First(ones, others, IsSelf && oneVariant == otherVariant, filters[orientation]) is not { } found)
                            continue;
                        var (oneRoot, otherRoot) = (one.RootOf(oneVariant), other.RootOf(otherVariant));
                        var candidate = IsSelf && string.CompareOrdinal(otherRoot, oneRoot) < 0
                            ? new CandidateKey(otherRoot, oneRoot, orientation)
                            : new CandidateKey(oneRoot, otherRoot, orientation);
                        witnesses.Add(new Witness(found, candidate));
                        Gathered = witnesses.Count;
                        if (once)
                            return witnesses;
                    }
                }
            }

            return witnesses;

            bool Examined()
            {
                examined?.Invoke();
                return true;
            }
        }

        /// <summary>Whether a pair of executions puts the second side's execution first.</summary>
        /// <param name="executions">The execution of each side.</param>
        private bool Swapped((int One, int Other) executions) => byPosition && Precedes(other, executions.Other, one, executions.One);

        /// <summary>How the first side compares with the second by content (<see cref="PairingSide.Content"/>), once a candidate.</summary>
        private int? _content;

        /// <summary>Whether an execution of one side comes before an execution of the other in collection order (ADR 0042): by the numbers
        /// of the two executions; within one execution by the content of the two accesses, and of one access by place in its list, which is
        /// the order of its variants' content; never by the order the fold first met them, which another execution can decide.</summary>
        /// <param name="side">The one side.</param>
        /// <param name="execution">Its execution.</param>
        /// <param name="otherSide">The other side, the same one for two variants of the self-pair.</param>
        /// <param name="otherExecution">Its execution.</param>
        private bool Precedes(PairingSide side, int execution, PairingSide otherSide, int otherExecution)
        {
            var (number, otherNumber) = (side.Number(execution), otherSide.Number(otherExecution));
            if (number != otherNumber)
                return number < otherNumber;
            if (ReferenceEquals(side, otherSide))
                return execution < otherExecution;
            var content = _content ??= PairingSide.Content(one, other);
            return ReferenceEquals(side, one) ? content < 0 : content > 0;
        }

        /// <summary>The first pair of executions of two variants, in collection order (<see cref="Precedes"/>), that passes: by the earlier
        /// execution, then the later one. A variant of the self-pair with itself pairs each execution with itself and with every later one;
        /// two variants pair each execution of one with each execution of the other.</summary>
        /// <param name="ones">The first side's executions of one variant, in collection order.</param>
        /// <param name="others">The second side's executions of one variant, in collection order.</param>
        /// <param name="self">Whether the two are one variant of the self-pair, so that <paramref name="ones"/> stands for both.</param>
        /// <param name="passes">Whether a pair of executions passes what the executions decide.</param>
        private (int One, int Other)? First(VariantExecutions ones, VariantExecutions others, bool self, Func<(int One, int Other), bool> passes)
        {
            if (self)
            {
                for (var first = 0; first < ones.Length; first++)
                {
                    for (var second = first; second < ones.Length; second++)
                    {
                        WorkCancellation.Check();
                        if (passes((ones[first], ones[second])))
                            return (ones[first], ones[second]);
                    }
                }

                return null;
            }

            var (atOne, atOther) = (0, 0);
            while (atOne < ones.Length || atOther < others.Length)
            {
                WorkCancellation.Check();
                // The earlier of the two next executions pairs with every execution of the other side that comes after it, in order.
                if (atOther >= others.Length || atOne < ones.Length && Precedes(one, ones[atOne], other, others[atOther]))
                {
                    for (var later = atOther; later < others.Length; later++)
                    {
                        if (passes((ones[atOne], others[later])))
                            return (ones[atOne], others[later]);
                    }
                    atOne++;
                }
                else
                {
                    for (var later = atOne; later < ones.Length; later++)
                    {
                        if (passes((ones[later], others[atOther])))
                            return (ones[later], others[atOther]);
                    }
                    atOther++;
                }
            }

            return null;
        }
    }

    /// <summary>The views the found pairs hold, numbered in the order pairing first keeps them (ADR 0042). A found pair holds the numbers
    /// of its two views while pairing runs, and once it is done each number is given its view's place in collection order, so that the
    /// found pairs are ordered by one number each and no comparison of them reads a view.</summary>
    private sealed class KeptViews
    {
        private readonly List<(PairingSide Side, int Execution)> _views = [];

        /// <summary>Numbers a view kept for a found pair.</summary>
        /// <param name="side">The side whose view it is.</param>
        /// <param name="execution">The execution of the side it is the view of.</param>
        internal int Add(PairingSide side, int execution)
        {
            _views.Add((side, execution));
            return _views.Count - 1;
        }

        /// <summary>Each kept view's place in collection order, by its number: by the number of its execution; of one execution, by the
        /// content of the accesses (<see cref="PairingSide.Content"/>), ranked once for the sides that keep a view; of one access, by place
        /// in its list, which is the order of its variants' content.</summary>
        internal int[] Places()
        {
            var sides = _views.Select(view => view.Side).Distinct().ToArray();
            try
            {
                Array.Sort(sides, PairingSide.Content);
            }
            catch (InvalidOperationException sorting) when (sorting.InnerException is OperationCanceledException canceled)
            {
                // The comparison checks for cancellation as it compares terms and protections; the sort wraps what it throws, and a
                // cancelled analysis must end as cancelled, not as failed.
                ExceptionDispatchInfo.Throw(canceled);
            }
            var ranks = new Dictionary<PairingSide, int>(sides.Length, ReferenceEqualityComparer.Instance);
            for (var rank = 0; rank < sides.Length; rank++)
            {
                WorkCancellation.Check();
                ranks.Add(sides[rank], rank);
            }

            // No two kept views share a side and an execution, so no two keys are equal.
            var keys = _views.Select(view => (view.Side.Number(view.Execution), ranks[view.Side], view.Execution)).ToArray();
            var numbers = Enumerable.Range(0, keys.Length).ToArray();
            Array.Sort(keys, numbers);
            var places = new int[numbers.Length];
            for (var place = 0; place < numbers.Length; place++)
            {
                WorkCancellation.Check();
                places[numbers[place]] = place;
            }

            return places;
        }
    }

    /// <summary>Where a witness stands among the found pairs, in the order of an all-pairs loop over every execution of every access:
    /// by its earlier view, then its later one, in collection order (<see cref="KeptViews.Places"/>), so by its earlier execution and
    /// that execution's view, then its later execution and view. Two views of one execution stand in the order of their content, not of
    /// the order the fold first met their accesses, which another execution can decide (ADR 0042), so the order of found pairs, which a
    /// finding's shown witness and the solver's budget fall back to, reads none. It is one number, as the found pairs hold one each.</summary>
    /// <param name="Key">While pairing runs, the numbers of the pair's two kept views, the first side's in the high half; once they are
    /// placed, the earlier view's place in the high half and the later one's in the low.</param>
    private readonly record struct WitnessOrder(long Key)
    {
        /// <summary>A witness's order by the numbers of its two kept views.</summary>
        /// <param name="one">The first side's view's number.</param>
        /// <param name="other">The second side's.</param>
        internal static WitnessOrder Of(int one, int other) => new((long)one << 32 | (uint)other);

        /// <summary>The order once the kept views are placed: the earlier place, then the later.</summary>
        /// <param name="places">Each kept view's place, by its number.</param>
        internal WitnessOrder InPlaces(int[] places)
        {
            var (one, other) = (places[(int)(Key >> 32)], places[(int)Key]);
            return new WitnessOrder((long)Math.Min(one, other) << 32 | (uint)Math.Max(one, other));
        }
    }

    /// <summary>What a pair of executions decides, in the order of the filters around it: the hosted transient and the timing before the
    /// pair's own confinement and conditions, the disjoint iteration before its freshness; null where the pair stands.</summary>
    /// <param name="views">The two executions' views, in the order the pair compares them.</param>
    /// <param name="middle">The skip the pair's own confinement or conditions give, or null.</param>
    /// <param name="last">The skip the pair's freshness gives, or null.</param>
    /// <param name="executions">The scope's executions.</param>
    /// <param name="heap">The scope's heap.</param>
    /// <param name="assumptions">The assumptions the timing rests on.</param>
    internal static string? Decide((Access First, Access Second) views, string? middle, string? last, ExecutionAnalysis executions,
                                   HeapSolution heap, out IReadOnlySet<string> assumptions)
    {
        var (first, second) = views;
        assumptions = NoAssumptions;
        if (first.ExecutionId == second.ExecutionId && IsHostedInstanceTransient(first, heap) && IsHostedInstanceTransient(second, heap))
            return SKIP_NO_OVERLAP;
        if (Skip(executions.Timing(first, second, out assumptions)) is { } timing)
            return timing;
        if (middle is not null)
            return middle;
        return IsDisjointIteration(first, second) ? SKIP_DISJOINT_ITERATION : last;
    }

    /// <summary>Whether an access is on a transient resolved for a hosted service, which is one object per hosted instance: an execution
    /// overlapping itself because the instance count is unknown runs its two sides on different instances, so on different transients.
    /// A pair of one execution is skipped only where both sides are on one: a side that reaches the resource through a holder every
    /// instance shares reaches one object from every instance, and which side the pair puts first decides nothing. A holder of one
    /// instance does not make what it holds one object per instance: a collection a singleton hands to the transient is one object for
    /// all of them, and the pair is skipped though it races (#485).</summary>
    /// <param name="access">The access.</param>
    /// <param name="heap">The heap whose regions say what the access is on.</param>
    internal static bool IsHostedInstanceTransient(Access access, HeapSolution heap) =>
        heap.Regions[access.IsReferenceAccess ? access.Resource.CollectionId ?? access.Resource.RegionId!
                                               : access.Resource.RegionId!] is { Kind: HeapRegionKind.Di } region &&
        region.Context.StartsWith($"di|{DiIndex.HOSTED_SERVICE_KEY}|", StringComparison.Ordinal);

    /// <summary>The skip a pair's timing gives: none for two accesses that may run at once (<see cref="ExecutionAnalysis.Timing"/>).</summary>
    /// <param name="timing">The timing of the pair.</param>
    internal static string? Skip(PairTiming timing) => timing switch
    {
        PairTiming.NoOverlap => SKIP_NO_OVERLAP,
        PairTiming.Ordered => SKIP_ORDERED,
        _ => null
    };

    /// <summary>Whether the two accesses are two iterations of one run of a parallel loop, each naming the cell its own
    /// iteration number names. Two runs of a loop prove nothing, so the two must be one execution of one body: a loop that
    /// joins before it returns can only overlap itself within one run (TD-068).</summary>
    /// <param name="first">One access.</param>
    /// <param name="second">The other access.</param>
    internal static bool IsDisjointIteration(Access first, Access second) =>
        first.IsIterationIndexed && second.IsIterationIndexed &&
        string.Equals(first.ExecutionId, second.ExecutionId, StringComparison.Ordinal) &&
        string.Equals(first.BodyId, second.BodyId, StringComparison.Ordinal);
}

internal enum PairEnumeration
{
    Resource,
    Wildcard,
    OpenRegion
}

/// <summary>An unordered pair of accesses to compare, the resource it is reported on, and the enumeration that produced it.</summary>
/// <param name="First">One access of the pair.</param>
/// <param name="Second">The other access of the pair.</param>
/// <param name="Reported">The resource the pair is reported on.</param>
/// <param name="Uncertainties">The uncertainties the pair carries.</param>
/// <param name="Enumeration">The enumeration that produced the pair.</param>
internal sealed record CandidatePair(Access First, Access Second, AccessResource Reported, IReadOnlyList<string> Uncertainties,
                                     PairEnumeration Enumeration)
{
    /// <summary>Whether the pair puts the earlier access first, as the loop within a bucket and between two field buckets of one region
    /// does, rather than the first bucket's: a pair of executions of two recorded-once accesses is oriented the same way (ADR 0038).</summary>
    internal bool ByPosition { get; init; }

    /// <summary>Whether the pair is reported on its first access's resource, as a pair within a bucket is: a pair of executions is then reported
    /// on its earlier execution's.</summary>
    internal bool ReportsFirst { get; init; }
}

/// <summary>
/// The buckets of one scope's non-construction-local accesses (R4): a resource bucket per resource identity, and a wildcard bucket per
/// scope and region, never a resource bucket. A field's bucket lies under its region; a collection's bucket under the region of each
/// of its accesses (ADR 0044). Each unordered pair that may race comes from exactly one enumeration, once: within a resource bucket;
/// between two cell buckets of one collection; between two field buckets of one region whose storage one continues the other's (R3);
/// within a wildcard bucket and between it and each resource bucket under its region; or between a bucket under an open region and a
/// bucket under a closed region of its group, unless the one is that region's wildcard bucket and the other lies under it. Which
/// resources meet and which names their pair is <see cref="Meets(AccessResource, AccessResource, HeapSolution)"/>'s, asked of the
/// resources by which each bucket lies under its region (<see cref="Judge"/>).
/// </summary>
internal sealed partial class CandidateIndex
{
    private sealed class RegionBuckets(string scope, string regionId)
    {
        internal string Scope { get; } = scope;
        internal string RegionId { get; } = regionId;
        internal List<List<Access>> Resources { get; } = [];
        internal List<Access> Wildcard { get; } = [];
    }

    /// <summary>The resource buckets, one for each resource identity, in the order of their identities: <see cref="Build(IReadOnlyList{Access}, HeapSolution, IComparer{string})"/>
    /// finds a resource's bucket by the key of its identity (<see cref="AccessResource.KeyIn"/>) and sorts the buckets once at the end, so
    /// that no bucket keeps the identity's text (issue 474).</summary>
    private readonly List<List<Access>> _resources = [];

    /// <summary>The cell buckets of one collection, by that collection's identity: a cell meets the cells it may be, and no more
    /// (TD-075).</summary>
    private readonly SortedDictionary<string, List<List<Access>>> _cells;

    /// <summary>The field buckets of one region, by scope and region: storage that continues another's through a struct's fields meets
    /// it (R3).</summary>
    private readonly SortedDictionary<string, List<List<Access>>> _fields;
    private readonly Dictionary<(string Scope, string RegionId), RegionBuckets> _regions = [];
    private readonly List<RegionBuckets> _regionOrder = [];
    private readonly Dictionary<Access, int> _positions = new(ReferenceEqualityComparer.Instance);
    private readonly HeapSolution _heap;

    /// <summary>The regions a bucket lies under, for each bucket that lies under more than one: a collection's bucket lies under the
    /// region of each of its accesses (ADR 0044), every other bucket under its first access's region alone.</summary>
    private readonly Dictionary<List<Access>, List<string>> _lodged = new(ReferenceEqualityComparer.Instance);

    /// <summary>The resources by which a collection's or a wildcard's bucket lies under a region (<see cref="Through"/>), as the
    /// open-region enumeration first asks for them.</summary>
    private readonly Dictionary<(List<Access> Bucket, string RegionId), IReadOnlyList<AccessResource>> _through = [];

    private CandidateIndex(HeapSolution heap, IComparer<string> bucketOrder)
    {
        _heap = heap;
        _cells = new SortedDictionary<string, List<List<Access>>>(bucketOrder);
        _fields = new SortedDictionary<string, List<List<Access>>>(bucketOrder);
    }

    public int Buckets => _resources.Count + _regionOrder.Count(region => region.Wildcard.Count != 0);

    public int LargestBucket => _resources.Select(bucket => bucket.Count)
                                          .Concat(_regionOrder.Select(region => region.Wildcard.Count))
                                          .DefaultIfEmpty(0)
                                          .Max();

    public static CandidateIndex Build(IReadOnlyList<Access> accesses, HeapSolution heap) => Build(accesses, heap, StringComparer.Ordinal);

    /// <summary>The index of a scope's accesses, its buckets enumerated in the order a comparer gives their keys: the ordinal order of
    /// <see cref="Build(IReadOnlyList{Access}, HeapSolution)"/>, or another one, with which a test shows that no outcome of pairing reads
    /// that order. The resource buckets are ordered by their identities' texts: in the ordinal order without joining them
    /// (<see cref="AccessResource.IDENTITY_ORDER"/>), in any other order, which only a test gives, by the joined texts.</summary>
    /// <param name="accesses">The scope's non-construction-local accesses.</param>
    /// <param name="heap">The scope's heap, whose regions say which are open and which group they are of.</param>
    /// <param name="bucketOrder">The order of the buckets' keys: resource identities, collection keys, scope and region.</param>
    internal static CandidateIndex Build(IReadOnlyList<Access> accesses, HeapSolution heap, IComparer<string> bucketOrder)
    {
        var index = new CandidateIndex(heap, bucketOrder);
        // The numbers of the identities' parts, and the bucket of each identity by its key: what the build alone reads.
        var numbers = new TextNumbers();
        var buckets = new Dictionary<ResourceKey, List<Access>>();
        foreach (var access in accesses)
        {
            index._positions.TryAdd(access, index._positions.Count);
            var region = index.Region(access.Resource.Scope, access.Resource.RegionId!);
            if (access.Resource.IsWildcard)
            {
                region.Wildcard.Add(access);
                continue;
            }

            var identity = access.Resource.KeyIn(numbers);
            if (!buckets.TryGetValue(identity, out var bucket))
            {
                buckets.Add(identity, bucket = []);
                index._resources.Add(bucket);
                region.Resources.Add(bucket);
                var (family, key) = access.Resource.Selector is not null ? (index._cells, CollectionKey(access.Resource))
                    : IsField(access.Resource) ? (index._fields, $"{access.Resource.Scope}|{access.Resource.RegionId}")
                    : (null, "");
                if (family is not null)
                {
                    if (!family.TryGetValue(key, out var members))
                        family.Add(key, members = []);
                    members.Add(bucket);
                }
            }
            else if (access.Resource.RegionId != bucket[0].Resource.RegionId)
                index.Lodge(bucket, region);

            bucket.Add(access);
        }

        // Every access of a bucket has the bucket's identity, so its first access stands for it.
        var order = ReferenceEquals(bucketOrder, StringComparer.Ordinal)
            ? AccessResource.IDENTITY_ORDER
            : Comparer<AccessResource>.Create((one, other) => bucketOrder.Compare(one.Identity, other.Identity));
        index._resources.Sort((one, other) => order.Compare(one[0].Resource, other[0].Resource));
        return index;
    }

    private RegionBuckets Region(string scope, string regionId)
    {
        if (!_regions.TryGetValue((scope, regionId), out var region))
        {
            _regions.Add((scope, regionId), region = new RegionBuckets(scope, regionId));
            _regionOrder.Add(region);
        }

        return region;
    }

    /// <summary>Puts a bucket under one more region, once: an access reached its collection through that region (ADR 0044).</summary>
    /// <param name="bucket">The bucket, whose first access's region it already lies under.</param>
    /// <param name="region">The region of the access.</param>
    private void Lodge(List<Access> bucket, RegionBuckets region)
    {
        if (!_lodged.TryGetValue(bucket, out var regions))
            _lodged.Add(bucket, regions = [bucket[0].Resource.RegionId!]);
        if (regions.Contains(region.RegionId))
            return;
        regions.Add(region.RegionId);
        region.Resources.Add(bucket);
    }

    /// <summary>Whether a bucket lies under a region: a resource bucket under each region it was registered under, a wildcard bucket
    /// under its own.</summary>
    /// <param name="bucket">The bucket.</param>
    /// <param name="regionId">The region.</param>
    private bool LiesUnder(List<Access> bucket, string regionId) =>
        _lodged.TryGetValue(bucket, out var regions) ? regions.Contains(regionId) : bucket[0].Resource.RegionId == regionId;

    /// <summary>The resources by which a bucket lies under a region, one for each way its accesses came through it that
    /// <see cref="Meets(AccessResource, AccessResource, HeapSolution)"/> can tell apart: one for each <see cref="LodgingKey"/>, so that no
    /// two of them have equal keys. A bucket's identity does not fix them: a collection is reached by several paths, a collection the
    /// heap does not resolve and a struct field are named by their member whatever path of the region reached them, the fields below a
    /// cell are named without their assembly, and a wildcard bucket's wildcards leave out different fields. The list is in the order the
    /// fold met the accesses, which nothing reads: <see cref="Judge"/> asks whether some pair meets and, where pairs disagree, takes the
    /// least by their keys. Each access of the bucket on the region is read once, and its key is made unless an earlier access held the
    /// very resource.</summary>
    /// <param name="bucket">The bucket.</param>
    /// <param name="regionId">A region the bucket lies under.</param>
    private IReadOnlyList<AccessResource> Through(List<Access> bucket, string regionId)
    {
        if (bucket.Count == 1)
            return [bucket[0].Resource];
        if (_through.TryGetValue((bucket, regionId), out var known))
            return known;
        var through = new List<AccessResource>();
        var met = new HashSet<AccessResource>(ReferenceEqualityComparer.Instance);
        var keys = new HashSet<LodgingKey>();
        foreach (var access in bucket)
        {
            WorkCancellation.Check();
            if (access.Resource.RegionId == regionId && met.Add(access.Resource) && keys.Add(LodgingKey.Of(access.Resource)))
                through.Add(access.Resource);
        }

        _through.Add((bucket, regionId), through);
        return through;
    }

    /// <summary>What <see cref="Meets(AccessResource, AccessResource, HeapSolution)"/> reads of a resource on its region beyond what its
    /// bucket's identity fixes, kept part by part: the root field a wildcard may leave out; for a wildcard the fields it leaves out, in
    /// ordinal order; for any other resource its path, the identity of its member and each member of its chain as
    /// <see cref="Continues"/> compares them. Two keys are equal, and are ordered, part by part and element by element in ordinal order,
    /// a shorter list before a longer one it begins, so no text joined from the parts decides anything. Two resources of one bucket on
    /// one region with equal keys meet every other resource alike.</summary>
    /// <param name="Root">The key of the root field the path starts with, empty where the analysis names none.</param>
    /// <param name="Excluded">For a wildcard, the keys of the fields it leaves out, in ordinal order; empty otherwise.</param>
    /// <param name="Path">For a resource that is no wildcard, its path; empty for a wildcard.</param>
    /// <param name="Member">For a resource that is no wildcard, the identity of its member; empty for a wildcard.</param>
    /// <param name="Chain">For a resource that is no wildcard, each member of its chain as it is compared; empty for a wildcard.</param>
    private sealed record LodgingKey(string Root, IReadOnlyList<string> Excluded, IReadOnlyList<string> Path, string Member,
                                     IReadOnlyList<string> Chain) : IComparable<LodgingKey>
    {
        /// <summary>The key of a resource.</summary>
        /// <param name="resource">The resource.</param>
        internal static LodgingKey Of(AccessResource resource)
        {
            var root = resource.Storage?.Fields.FirstOrDefault() is { } field ? FieldSlot.Key(field) : string.Empty;
            return resource.IsWildcard
                ? new LodgingKey(root, [.. resource.WildcardExclusions.Order(StringComparer.Ordinal)], [], string.Empty, [])
                : new LodgingKey(root, [], resource.AccessPath, MemberIdentity(resource),
                                 [.. Enumerable.Range(0, Length(resource)).Select(at => Link(resource, at))]);
        }

        /// <summary>Whether two keys are equal part by part.</summary>
        /// <param name="other">The other key.</param>
        public bool Equals(LodgingKey? other) => other is not null && CompareTo(other) == 0;

        /// <summary>A hash of every part.</summary>
        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(Root, StringComparer.Ordinal);
            hash.Add(Member, StringComparer.Ordinal);
            foreach (var part in new[] { Excluded, Path, Chain })
            {
                hash.Add(part.Count);
                // bounded: the elements of one part of a key.
                foreach (var element in part)
                    hash.Add(element, StringComparer.Ordinal);
            }

            return hash.ToHashCode();
        }

        /// <summary>How two keys compare: the root field, the excluded fields, the path, the member, then the chain.</summary>
        /// <param name="other">The other key.</param>
        public int CompareTo(LodgingKey? other)
        {
            if (other is null)
                return 1;
            var order = string.CompareOrdinal(Root, other.Root);
            if (order == 0)
                order = Compare(Excluded, other.Excluded);
            if (order == 0)
                order = Compare(Path, other.Path);
            if (order == 0)
                order = string.CompareOrdinal(Member, other.Member);
            return order != 0 ? order : Compare(Chain, other.Chain);
        }

        /// <summary>How two lists of texts compare, element by element in ordinal order, a shorter one before a longer one it
        /// begins.</summary>
        /// <param name="one">One list.</param>
        /// <param name="other">The other list.</param>
        private static int Compare(IReadOnlyList<string> one, IReadOnlyList<string> other)
        {
            // bounded: the elements of the shorter list.
            for (var at = 0; at < Math.Min(one.Count, other.Count); at++)
            {
                var order = string.CompareOrdinal(one[at], other[at]);
                if (order != 0)
                    return order;
            }

            return one.Count.CompareTo(other.Count);
        }
    }

    /// <summary>How a bucket of an open region and a bucket of a closed region of its group meet.</summary>
    internal enum OpenVerdict
    {
        /// <summary>They do not meet.</summary>
        None,

        /// <summary>They do not meet, and a wildcard among them leaves out a field by which the other lies under its region.</summary>
        Rejected,

        /// <summary>They meet, and a pair is reported on its open side's resource, the longer path.</summary>
        ReportedOpen,

        /// <summary>They meet, and a pair is reported on its closed side's resource.</summary>
        ReportedClosed
    }

    /// <summary>How two buckets meet across an alias group, judged by every resource by which each lies under its region rather than by
    /// its first access: they meet when some resource of the open side meets some resource of the closed side as an open and a closed
    /// region do (<see cref="Meets(AccessResource, AccessResource, HeapSolution)"/>), and are rejected when none does and a wildcard left
    /// one out. The two resources that meet name the pair by the closed side, or by the open side where its path is the longer; where
    /// two such pairs of resources would name different sides, the pair whose open side's key (<see cref="LodgingKey"/>) comes first,
    /// then whose closed side's key does, names it. The choice is strict where each side has one resource for each key, as
    /// <see cref="Through"/> gives them; where a side has several resources of one key, as the reference gives them, they meet alike, so
    /// the least pair names one side. Whether they meet, whether they are rejected and which side names them read no order of the
    /// resources.</summary>
    /// <param name="throughOpen">The resources by which the open side lies under the open region.</param>
    /// <param name="throughClosed">The resources by which the closed side lies under the closed region.</param>
    /// <param name="heap">The heap whose regions say which are open and which group they are of.</param>
    internal static OpenVerdict Judge(IReadOnlyList<AccessResource> throughOpen, IReadOnlyList<AccessResource> throughClosed,
                                      HeapSolution heap)
    {
        var excluded = false;
        OpenVerdict? side = null;
        var disagree = false;
        foreach (var one in throughOpen)
        {
            WorkCancellation.Check();
            foreach (var other in throughClosed)
            {
                WorkCancellation.Check();
                if (!Keeps(one, other))
                {
                    excluded = true;
                    continue;
                }

                if (Verdict(one, other, heap) is { } verdict)
                {
                    disagree |= side is { } seen && seen != verdict;
                    side ??= verdict;
                }
            }
        }

        if (side is not { } found)
            return excluded ? OpenVerdict.Rejected : OpenVerdict.None;
        if (!disagree)
            return found;
        (LodgingKey Open, LodgingKey Closed)? least = null;
        foreach (var one in throughOpen)
        {
            WorkCancellation.Check();
            foreach (var other in throughClosed)
            {
                WorkCancellation.Check();
                if (!Keeps(one, other) || Verdict(one, other, heap) is not { } verdict)
                    continue;
                var (open, closed) = (LodgingKey.Of(one), LodgingKey.Of(other));
                if (least is not { } kept || Precedes(open, closed, kept))
                    (least, found) = ((open, closed), verdict);
            }
        }

        return found;

        static bool Precedes(LodgingKey open, LodgingKey closed, (LodgingKey Open, LodgingKey Closed) kept)
        {
            var order = open.CompareTo(kept.Open);
            return order < 0 || order == 0 && closed.CompareTo(kept.Closed) < 0;
        }
    }

    /// <summary>The side that names the pair of an open region's resource and a closed region's resource of its group that meet, or null
    /// where they do not meet so.</summary>
    /// <param name="open">The open region's resource.</param>
    /// <param name="closed">The closed region's resource.</param>
    /// <param name="heap">The heap whose regions say which are open and which group they are of.</param>
    private static OpenVerdict? Verdict(AccessResource open, AccessResource closed, HeapSolution heap) =>
        Meets(open, closed, heap) is { Enumeration: PairEnumeration.OpenRegion } meeting
            ? ReferenceEquals(meeting.Reported, closed) ? OpenVerdict.ReportedClosed : OpenVerdict.ReportedOpen
            : null;

    /// <summary>Which of two buckets is the open side of their pair across an alias group, and through which regions: of two buckets
    /// that meet through several pairs of regions, the orientation that comes first orients them.</summary>
    /// <param name="OpenRegion">The open region.</param>
    /// <param name="ClosedRegion">The closed region.</param>
    /// <param name="OpenSide">A resource of the open side's bucket, which has that bucket's identity.</param>
    private sealed record Orientation(string OpenRegion, string ClosedRegion, AccessResource OpenSide)
    {
        /// <summary>Whether this orientation comes before another: by the ordinal order of the open regions' identities, then of the
        /// closed ones', then, for two buckets that each lie under both regions, by the parts of the open side's identity one by one
        /// (<see cref="AccessResource.PARTS_ORDER"/>). A region's identity is its name with its creation context, which the heap gives
        /// before accesses are collected, and a bucket's identity is its resource's, so the choice does not read the order of the fold.
        /// It is strict: two orientations of one pair of buckets through the same regions put the two buckets on the open side, and two
        /// buckets differ in at least one part of their identities, which their joined texts need not show.</summary>
        /// <param name="other">The other orientation.</param>
        internal bool ComesBefore(Orientation other)
        {
            var order = string.CompareOrdinal(OpenRegion, other.OpenRegion);
            if (order == 0)
                order = string.CompareOrdinal(ClosedRegion, other.ClosedRegion);
            return order != 0 ? order < 0 : AccessResource.PARTS_ORDER.Compare(OpenSide, other.OpenSide) < 0;
        }
    }

    /// <summary>A block of the open-region enumeration: a bucket under an open region, a bucket under a closed region of its group, and
    /// how they meet.</summary>
    /// <param name="Open">The open side's bucket.</param>
    /// <param name="Closed">The closed side's bucket.</param>
    /// <param name="Orientation">The regions the two lie under and which side is open.</param>
    /// <param name="Verdict">How they meet.</param>
    private sealed record OpenBlock(List<Access> Open, List<Access> Closed, Orientation Orientation, OpenVerdict Verdict)
    {
        /// <summary>Whether this block is given rather than another block of the same two buckets: one that meets before a rejected one,
        /// then the one whose orientation comes first (<see cref="Orientation.ComesBefore"/>).</summary>
        /// <param name="kept">The block kept so far.</param>
        internal bool Precedes(OpenBlock kept) =>
            (Verdict == OpenVerdict.Rejected) != (kept.Verdict == OpenVerdict.Rejected)
                ? kept.Verdict == OpenVerdict.Rejected
                : Orientation.ComesBefore(kept.Orientation);
    }

    /// <summary>Two buckets as one key, whichever comes first.</summary>
    private sealed class UnorderedBuckets : IEqualityComparer<(List<Access> One, List<Access> Other)>
    {
        internal static readonly UnorderedBuckets INSTANCE = new();

        /// <summary>Whether two pairs hold the same two buckets, in either order.</summary>
        /// <param name="x">One pair.</param>
        /// <param name="y">The other pair.</param>
        public bool Equals((List<Access> One, List<Access> Other) x, (List<Access> One, List<Access> Other) y) =>
            ReferenceEquals(x.One, y.One) && ReferenceEquals(x.Other, y.Other) || ReferenceEquals(x.One, y.Other) && ReferenceEquals(x.Other, y.One);

        /// <summary>A hash of the two buckets that does not depend on their order.</summary>
        /// <param name="pair">The pair.</param>
        public int GetHashCode((List<Access> One, List<Access> Other) pair) =>
            RuntimeHelpers.GetHashCode(pair.One) ^ RuntimeHelpers.GetHashCode(pair.Other);
    }

    /// <summary>The blocks of the open-region enumeration, each pair of buckets once: every bucket under an open region with every bucket
    /// under a closed region of its scope and group, their wildcard buckets among them, judged by <see cref="Judge"/>. A bucket is not
    /// paired with itself, whose pairs are its own, and a region's wildcard bucket is not paired here with a bucket that lies under its
    /// region, whose pairs the wildcard's enumeration gives and names (ADR 0044). A bucket under more than one region can meet another
    /// through more than one pair of regions; the two are then one block, the one <see cref="OpenBlock.Precedes"/> chooses.</summary>
    /// <param name="tested">Told of each pair of buckets compared; null for no one.</param>
    private IEnumerable<OpenBlock> OpenRegionBlocks(Action? tested)
    {
        // Each region is looked up once, and the closed regions of each scope and group are listed once, in region order, so that an open
        // region meets them without a pass over every region.
        var regions = _regionOrder.Select(region => (Buckets: region, Heap: _heap.Regions[region.RegionId])).ToArray();
        var closedOf = regions.Where(region => !region.Heap.IsOpen).ToLookup(region => (region.Buckets.Scope, region.Heap.Group), region => region.Buckets);
        Dictionary<(List<Access> One, List<Access> Other), OpenBlock>? lodged = null;
        foreach (var (open, heapRegion) in regions.Where(region => region.Heap.IsOpen))
        {
            WorkCancellation.Check();
            foreach (var closed in closedOf[(open.Scope, heapRegion.Group)])
            {
                WorkCancellation.Check();
                foreach (var openBucket in Filled(open))
                {
                    WorkCancellation.Check();
                    foreach (var closedBucket in Filled(closed))
                    {
                        WorkCancellation.Check();
                        tested?.Invoke();
                        if (ReferenceEquals(openBucket, closedBucket) ||
                            ReferenceEquals(openBucket, open.Wildcard) && LiesUnder(closedBucket, open.RegionId) ||
                            ReferenceEquals(closedBucket, closed.Wildcard) && LiesUnder(openBucket, closed.RegionId))
                            continue;
                        var verdict = Judge(Through(openBucket, open.RegionId), Through(closedBucket, closed.RegionId), _heap);
                        if (verdict == OpenVerdict.None)
                            continue;
                        var orientation = new Orientation(open.RegionId, closed.RegionId, openBucket[0].Resource);
                        var block = new OpenBlock(openBucket, closedBucket, orientation, verdict);
                        // Two buckets each under one region meet through that one pair of regions alone.
                        if (!_lodged.ContainsKey(openBucket) && !_lodged.ContainsKey(closedBucket))
                        {
                            yield return block;
                            continue;
                        }

                        lodged ??= new Dictionary<(List<Access> One, List<Access> Other), OpenBlock>(UnorderedBuckets.INSTANCE);
                        if (!lodged.TryGetValue((openBucket, closedBucket), out var kept) || block.Precedes(kept))
                            lodged[(openBucket, closedBucket)] = block;
                    }
                }
            }
        }

        if (lodged is null)
            yield break;
        foreach (var block in lodged.Values)
        {
            WorkCancellation.Check();
            yield return block;
        }
    }

    /// <summary>A pair of an open and a closed region two buckets lie under, as the reference rule chooses among them.</summary>
    /// <param name="Orientation">The two regions and the open side.</param>
    /// <param name="OneOpen">Whether the first resource asked about is on the open side.</param>
    /// <param name="Verdict">How the two buckets meet through them.</param>
    private sealed record RegionPairing(Orientation Orientation, bool OneOpen, OpenVerdict Verdict);

    /// <summary>
    /// Whether two accesses' resources meet as the index pairs them, given every resource by which each one's bucket lies under its
    /// regions: the rule the tests' reference asks of every pair (ADR 0044). A wildcard that leaves out the other's root field meets it
    /// not at all. Two resources that meet by <see cref="Meets(AccessResource, AccessResource, HeapSolution)"/> as one resource, two
    /// cells of one collection or two depths of one region's storage meet so. A wildcard meets a resource whose bucket lies under its
    /// region as the wildcard's pair, named by the wildcard. Otherwise the two meet across an alias group when a region one bucket lies
    /// under is open, a region the other lies under is a closed one of its group, and <see cref="Judge"/> says they meet there; of several
    /// such pairs of regions, the orientation that comes first (<see cref="Orientation.ComesBefore"/>) orients the pair.
    /// </summary>
    /// <param name="one">One access's resource.</param>
    /// <param name="other">The other access's resource.</param>
    /// <param name="heap">The heap whose regions say which are open and which group they are of.</param>
    /// <param name="through">For a resource, the resources of every access of its bucket: its resource bucket, or its region's wildcard
    /// bucket.</param>
    internal static Meeting? Meets(AccessResource one, AccessResource other, HeapSolution heap,
                                   Func<AccessResource, IReadOnlyList<AccessResource>> through)
    {
        if (!Keeps(one, other))
            return null;
        var plain = Meets(one, other, heap);
        if (plain is { Enumeration: PairEnumeration.Resource })
            return plain;
        var (ones, others) = (through(one), through(other));
        if (one.IsWildcard != other.IsWildcard)
        {
            var wildcard = one.IsWildcard ? one : other;
            var (resource, lodgings) = one.IsWildcard ? (other, others) : (one, ones);
            if (lodgings.Any(lodging => lodging.RegionId == wildcard.RegionId))
                return new Meeting(PairEnumeration.Wildcard, wildcard, resource, wildcard);
        }
        else if (one.IsWildcard && one.RegionId == other.RegionId)
            return plain;

        RegionPairing? chosen = null;
        foreach (var oneRegion in ones.Select(lodging => lodging.RegionId!).Distinct(StringComparer.Ordinal))
        {
            foreach (var otherRegion in others.Select(lodging => lodging.RegionId!).Distinct(StringComparer.Ordinal))
            {
                var (oneHeap, otherHeap) = (heap.Regions[oneRegion], heap.Regions[otherRegion]);
                if (oneHeap.Group != otherHeap.Group || oneHeap.IsOpen == otherHeap.IsOpen)
                    continue;
                var oneThrough = ones.Where(lodging => lodging.RegionId == oneRegion).ToArray();
                var otherThrough = others.Where(lodging => lodging.RegionId == otherRegion).ToArray();
                var pairing = oneHeap.IsOpen
                    ? new RegionPairing(new Orientation(oneRegion, otherRegion, one), true, Judge(oneThrough, otherThrough, heap))
                    : new RegionPairing(new Orientation(otherRegion, oneRegion, other), false, Judge(otherThrough, oneThrough, heap));
                if (pairing.Verdict is OpenVerdict.ReportedOpen or OpenVerdict.ReportedClosed &&
                    (chosen is null || pairing.Orientation.ComesBefore(chosen.Orientation)))
                    chosen = pairing;
            }
        }

        if (chosen is null)
            return null;
        var (open, closed) = chosen.OneOpen ? (one, other) : (other, one);
        return new Meeting(PairEnumeration.OpenRegion, open, closed, chosen.Verdict == OpenVerdict.ReportedClosed ? closed : open);
    }

    /// <summary>The pairs in the order of an all-pairs loop over the accesses: by the earlier access, then the later one. Findings keep
    /// the first of two pairs with one identity, so this order makes them what the plain loop gives.</summary>
    public IEnumerable<CandidatePair> OrderedPairs() =>
        Pairs().Select(pair => (Pair: pair, First: _positions[pair.First], Second: _positions[pair.Second]))
               .OrderBy(item => Math.Min(item.First, item.Second))
               .ThenBy(item => Math.Max(item.First, item.Second))
               .Select(item => item.Pair);

    /// <summary>Every pair that may race, each from one enumeration and once (see the class): within each resource bucket, across the
    /// cell buckets of a collection, across the field buckets of a region, within and across each region's wildcard bucket, and across
    /// the buckets of an open region and a closed region of its group (<see cref="OpenRegionBlocks"/>).</summary>
    public IEnumerable<CandidatePair> Pairs()
    {
        foreach (var bucket in _resources)
        {
            foreach (var pair in Within(bucket, PairEnumeration.Resource))
                yield return pair;
        }

        // Two cells of one collection meet only where their selectors may name one cell; proven-distinct cells never do, which is
        // what keeps this short of the all-pairs loop (TD-075).
        foreach (var cells in _cells.Values)
        {
            for (var first = 0; first < cells.Count; first++)
            {
                for (var second = first + 1; second < cells.Count; second++)
                {
                    if (Meets(cells[first][0].Resource, cells[second][0].Resource, _heap) is null)
                        continue;
                    foreach (var pair in Across(cells[first], cells[second], (item, other) => ReportedCell(item.Resource, other.Resource),
                                                _ => [], PairEnumeration.Resource))
                    {
                        yield return pair;
                    }
                }
            }
        }

        // The whole of a struct's storage meets each field below it on one region, and is named by the longer path (R3). Two
        // resources of one length on one region are two resources, so only buckets of two lengths are compared.
        foreach (var fields in _fields.Values.Where(fields => fields.Count > 1))
        {
            for (var first = 0; first < fields.Count; first++)
            {
                for (var second = first + 1; second < fields.Count; second++)
                {
                    var (one, other) = (fields[first], fields[second]);
                    if (Length(one[0].Resource) == Length(other[0].Resource) || Meets(one[0].Resource, other[0].Resource, _heap) is not { } meeting)
                        continue;
                    var byOne = ReferenceEquals(meeting.Reported, one[0].Resource);
                    foreach (var item in one)
                    {
                        foreach (var otherItem in other)
                        {
                            // Oriented as the all-pairs loop meets them: the earlier access first.
                            var (earlier, later) = _positions[item] <= _positions[otherItem] ? (item, otherItem) : (otherItem, item);
                            yield return new CandidatePair(earlier, later, byOne ? item.Resource : otherItem.Resource, [], PairEnumeration.Resource)
                            {
                                ByPosition = true
                            };
                        }
                    }
                }
            }
        }

        foreach (var region in _regionOrder.Where(region => region.Wildcard.Count != 0))
        {
            foreach (var pair in Within(region.Wildcard, PairEnumeration.Wildcard))
                yield return pair;
            foreach (var bucket in region.Resources)
            {
                foreach (var pair in Across(region.Wildcard, bucket, (first, _) => first.Resource, _ => [], PairEnumeration.Wildcard))
                    yield return pair;
            }
        }

        foreach (var block in OpenRegionBlocks(null))
        {
            if (block.Verdict == OpenVerdict.Rejected)
                continue;
            var byClosed = block.Verdict == OpenVerdict.ReportedClosed;
            foreach (var pair in Across(block.Open, block.Closed, (first, second) => byClosed ? second.Resource : first.Resource,
                                        first => first.Uncertainties, PairEnumeration.OpenRegion))
            {
                yield return pair;
            }
        }
    }

    /// <summary>Which of two cells of one collection a pair between them is reported on: the one with the longer path, which
    /// names the field of the struct the cell holds (R3); between two of one length, the cell that is proven, since that is what a
    /// reader can act on, and the first by text where that does not decide it. The choice does not depend on which side is
    /// which.</summary>
    /// <param name="first">One cell.</param>
    /// <param name="second">The other cell.</param>
    internal static AccessResource ReportedCell(AccessResource first, AccessResource second) =>
        first.AccessPath.Count != second.AccessPath.Count ? Longer(first, second)
            : (first.Selector!.IsProven, second.Selector!.IsProven) switch
            {
                (false, true) => second,
                (true, false) => first,
                _ => string.CompareOrdinal(second.Selector.Text, first.Selector.Text) < 0 ? second : first
            };

    /// <summary>How two resources meet (<see cref="Meets(AccessResource, AccessResource, HeapSolution)"/>), oriented as the pair is
    /// enumerated.</summary>
    /// <param name="Enumeration">The enumeration that produces the pair.</param>
    /// <param name="First">The pair's first resource: the wildcard of a wildcard pair on one region, the open side of a pair across an
    /// alias group, the first resource asked about otherwise.</param>
    /// <param name="Second">The pair's other resource.</param>
    /// <param name="Reported">The resource the pair is named by: one of the two.</param>
    internal sealed record Meeting(PairEnumeration Enumeration, AccessResource First, AccessResource Second, AccessResource Reported);

    /// <summary>
    /// Whether two resources meet, and which of them names their pair: the one rule the index enumerates and the tests' reference
    /// asks (R3, ADR 0010, TD-042, TD-075). A resource is a base and a chain of struct members below it: a field's base is its region
    /// and its chain the region's field and every struct field below it, empty for a box's whole storage; a cell's base is its
    /// collection, however the field holding it is named, with its selector, and its chain the struct fields below the cell; a
    /// collection's structure is its collection alone and meets only itself and the wildcard (ADR 0010). Two resources meet when
    /// their bases meet — one resource; one region; one collection, cells compared by selector overlap; an open and a closed region of
    /// one alias group, cells by the path to the collection and the selector's text — and either chain is a prefix of the other: an
    /// access to the whole of a struct meets one to any field below it. Only a struct's storage is continued below, so the shorter
    /// chain of two that differ always ends at one. The wildcard of TD-042 meets every resource of its region and, across an alias
    /// group, every resource of the other region.
    /// <para>A pair is named as before for one length — the shared resource, <see cref="ReportedCell"/>'s for two cells, the closed
    /// side's across an alias group — and by the longer path for two; a pair with the wildcard by the wildcard on one region and by
    /// the closed side's resource across an alias group.</para>
    /// </summary>
    /// <param name="one">One resource.</param>
    /// <param name="other">The other resource.</param>
    /// <param name="heap">The heap whose regions say which are open and which group they are of.</param>
    internal static Meeting? Meets(AccessResource one, AccessResource other, HeapSolution heap)
    {
        if (one.Scope != other.Scope || !WildcardCovers(one, other) || !WildcardCovers(other, one))
            return null;
        if (AccessResource.SameIdentity(one, other))
            return new Meeting(one.IsWildcard ? PairEnumeration.Wildcard : PairEnumeration.Resource, one, other, one);
        // Two cells of one collection meet where their selectors may name one cell, however the collection is reached (TD-075).
        if (one.Selector is { } selector && other.Selector is { } otherSelector && CollectionKey(one) == CollectionKey(other))
        {
            return selector.MayOverlap(otherSelector) && Continues(one, other)
                ? new Meeting(PairEnumeration.Resource, one, other, ReportedCell(one, other))
                : null;
        }

        var wildcard = one.IsWildcard || other.IsWildcard;
        if (one.RegionId == other.RegionId)
        {
            if (wildcard)
            {
                var (first, second) = one.IsWildcard ? (one, other) : (other, one);
                return new Meeting(PairEnumeration.Wildcard, first, second, first);
            }

            return IsField(one) && IsField(other) && Length(one) != Length(other) && Continues(one, other)
                ? new Meeting(PairEnumeration.Resource, one, other, Longer(one, other))
                : null;
        }

        var (oneRegion, otherRegion) = (heap.Regions[one.RegionId!], heap.Regions[other.RegionId!]);
        if (oneRegion.Group != otherRegion.Group || oneRegion.IsOpen == otherRegion.IsOpen)
            return null;
        var (open, closed) = oneRegion.IsOpen ? (one, other) : (other, one);
        if (wildcard || MemberIdentity(open) == MemberIdentity(closed) && open.AccessPath.SequenceEqual(closed.AccessPath))
            return new Meeting(PairEnumeration.OpenRegion, open, closed, closed);
        // Two cells continue each other only below one field and one selector, as their paths up to the cell say.
        var continued = IsField(open) && IsField(closed) ||
                        open.Selector is not null && closed.Selector is not null && MemberIdentity(open) == MemberIdentity(closed) &&
                        open.AccessPath.Take(open.AccessPath.Count - open.StructPath.Count)
                            .SequenceEqual(closed.AccessPath.Take(closed.AccessPath.Count - closed.StructPath.Count));
        return continued && Length(open) != Length(closed) && Continues(open, closed)
            ? new Meeting(PairEnumeration.OpenRegion, open, closed, Longer(open, closed))
            : null;
    }

    /// <summary>Whether a wildcard includes the other resource's root storage field. The unknown-effect walk records the fields
    /// <c>UnseenWrites.MayWrite</c> excludes; indexed enumeration (<c>Within</c> and <c>Across</c>) and the reference match (<c>Meets</c>) honor them.</summary>
    /// <param name="wildcard">The possible wildcard.</param>
    /// <param name="other">The resource it may meet.</param>
    private static bool WildcardCovers(AccessResource wildcard, AccessResource other) =>
        !wildcard.IsWildcard || other.Storage?.Fields.FirstOrDefault() is not { } field ||
        !wildcard.WildcardExclusions.Contains(FieldSlot.Key(field));

    /// <summary>The collection a cell is of, without the cell or the struct fields below it: what two cells must share to meet.</summary>
    /// <param name="resource">A cell.</param>
    private static string CollectionKey(AccessResource resource) =>
        resource.CollectionId is { } collection
            ? $"{resource.Scope}|{collection}"
            : $"{resource.Scope}|{resource.Assembly}|{resource.RegionId ?? resource.Region}|{MemberIdentity(resource)}";

    /// <summary>Whether a resource is a field's storage on its region: no wildcard, no cell, no collection's structure.</summary>
    /// <param name="resource">The resource.</param>
    private static bool IsField(AccessResource resource) =>
        resource is { IsWildcard: false, Selector: null, CollectionId: null };

    /// <summary>How many members a resource's chain has (<see cref="Meets(AccessResource, AccessResource, HeapSolution)"/>): a field's
    /// own and the struct fields below it, none for a box's whole storage; for a cell, the struct fields below it.</summary>
    /// <param name="resource">A resource that is no wildcard.</param>
    private static int Length(AccessResource resource) => resource.StructPath.Count + Head(resource);

    /// <summary>Whether a resource's chain starts with its own field: a field's storage, save a box's whole storage.</summary>
    /// <param name="resource">A resource that is no wildcard.</param>
    private static int Head(AccessResource resource) => resource.Selector is null && resource.Member.Name.Length != 0 ? 1 : 0;

    /// <summary>Whether either chain is a prefix of the other, member by member.</summary>
    /// <param name="one">One resource.</param>
    /// <param name="other">The other resource.</param>
    private static bool Continues(AccessResource one, AccessResource other)
    {
        for (var at = 0; at < Math.Min(Length(one), Length(other)); at++)
        {
            if (Link(one, at) != Link(other, at))
                return false;
        }

        return true;
    }

    /// <summary>The identity of a resource's chain member at a position.</summary>
    /// <param name="resource">The resource.</param>
    /// <param name="at">The position, from the outermost member.</param>
    private static string Link(AccessResource resource, int at) =>
        resource.Storage is { } path
            ? SlotIdentity(at < Head(resource) ? path.Member : path.Below.ElementAt(at - Head(resource)))
            : at < Head(resource) ? resource.Member.Identity : resource.StructPath[at - Head(resource)].Identity;

    /// <summary>The root member's storage identity when a path retains the declaring field. Region aliasing already decides whether
    /// generic bindings may overlap, so an open frame and a closed one compare the same field definition here. The member and prefix
    /// checks in <c>Meets</c>, <c>Link</c> and the fallback collection key share this rule.</summary>
    /// <param name="resource">The resource whose field is compared.</param>
    private static string MemberIdentity(AccessResource resource) =>
        resource.Storage is { } path ? SlotIdentity(path.Member) : resource.Member.Identity;

    /// <summary>A field's declaring definition shape and kind, independent of the current frame's type substitution. Arity and
    /// containing-type nesting remain part of the definition.</summary>
    /// <param name="field">The field retained by the storage path.</param>
    private static string SlotIdentity(IrFieldRef field) => $"{field.Assembly}:{ProgramIndex.Shape(field.ContainingTypeId).Shape}.{field.Name}|{field.Kind}";

    /// <summary>The resource with the longer path of two whose paths differ in length.</summary>
    /// <param name="one">One resource.</param>
    /// <param name="other">The other resource.</param>
    private static AccessResource Longer(AccessResource one, AccessResource other) =>
        other.AccessPath.Count > one.AccessPath.Count ? other : one;

    private static IEnumerable<CandidatePair> Within(IReadOnlyList<Access> bucket, PairEnumeration enumeration)
    {
        for (var first = 0; first < bucket.Count; first++)
        {
            for (var second = first; second < bucket.Count; second++)
                if (WildcardCovers(bucket[first].Resource, bucket[second].Resource) && WildcardCovers(bucket[second].Resource, bucket[first].Resource))
                    yield return new CandidatePair(bucket[first], bucket[second], bucket[first].Resource, [], enumeration) { ByPosition = true, ReportsFirst = true };
        }
    }

    /// <summary>Every pair of an access of the first bucket with an access of the second, the first access first.</summary>
    /// <param name="firsts">The first bucket.</param>
    /// <param name="seconds">The second bucket.</param>
    /// <param name="reported">The resource a pair of two accesses is reported on.</param>
    /// <param name="uncertainties">The uncertainties a pair carries, from its first access.</param>
    /// <param name="enumeration">The enumeration the pairs come from.</param>
    private static IEnumerable<CandidatePair> Across(IReadOnlyList<Access> firsts, IReadOnlyList<Access> seconds, Func<Access, Access, AccessResource> reported,
                                                     Func<Access, IReadOnlyList<string>> uncertainties, PairEnumeration enumeration)
    {
        foreach (var first in firsts)
        {
            foreach (var second in seconds)
                if (WildcardCovers(first.Resource, second.Resource) && WildcardCovers(second.Resource, first.Resource))
                    yield return new CandidatePair(first, second, reported(first, second),
                                                   uncertainties(first), enumeration);
        }
    }
}
