using ConcurrencyHunter.Accesses;
using ConcurrencyHunter.Analysis;
using ConcurrencyHunter.Core.Tests.Fixtures;
using ConcurrencyHunter.Execution;
using ConcurrencyHunter.Heap;
using ConcurrencyHunter.Providers;
using ConcurrencyHunter.Solving;
using Microsoft.CodeAnalysis;
using Xunit;

namespace ConcurrencyHunter.Core.Tests.Engine;

/// <summary>The order the fold of a whole source file met the executions of its two hosted services in.</summary>
public enum FoldOrder
{
    /// <summary>The order the analysis folds in.</summary>
    Natural,

    /// <summary>The execution of <c>FirstWorker</c> folded before that of <c>SecondWorker</c>.</summary>
    FirstWorkerFirst,

    /// <summary>The execution of <c>SecondWorker</c> folded before that of <c>FirstWorker</c>.</summary>
    SecondWorkerFirst
}

/// <summary>The findings of one fold order, and for each bucket of the candidate index whose accesses lie under more than one region
/// and come from both hosted services, the execution its first access comes from.</summary>
/// <param name="Findings">The findings the analysis reports for that order.</param>
/// <param name="MixedBucketFirsts">For each such bucket, <c>FirstWorker</c>, <c>SecondWorker</c> or <c>other</c>.</param>
internal sealed record FoldAnswer(IReadOnlyList<Finding> Findings, string[] MixedBucketFirsts);

/// <summary>Analyses a whole source file with two hosted services, <c>FirstWorker</c> and <c>SecondWorker</c>, in the order the
/// analysis folds their executions and in both orders of the two. Swapping the registrations of the two does not change the order
/// the fold meets them in, so for a swapped order the harness works inside the analysis's pairing callback: it unfolds the folded
/// accesses by execution (<see cref="AccessExecutionList"/>), swaps the places of the two executions, folds them again
/// (<see cref="AccessFolding"/>) and pairs that fold. Everything after the pairing is the product's own: the marking of deciding
/// gaps, the solver under its budget and the findings. The findings stage numbers sites over the analysis's own fold, which holds
/// the same accesses. The product gains no parameter for it.</summary>
internal static class FoldOrderHarness
{
    private const string FIRST_WORKER = "FirstWorker";
    private const string SECOND_WORKER = "SecondWorker";
    private const string OTHER = "other";

    /// <summary>The answers of the three fold orders of a source file, after asserting that it compiles and that in each swapped
    /// order every mixed bucket starts with an access of the hosted service placed first.</summary>
    /// <param name="source">The whole source file, with its usings and its startup.</param>
    /// <param name="options">The fixture's options, such as a library the source references; the defaults when null.</param>
    /// <param name="repositoryRoot">The repository root whose project models the analysis reads; the one found from the fixture's root
    /// directory when null.</param>
    internal static async Task<IReadOnlyDictionary<FoldOrder, FoldAnswer>> AnalyzeAsync(string source, FixtureOptions? options = null,
                                                                                       string? repositoryRoot = null)
    {
        var solution = FixtureSolution.Create(options ?? new FixtureOptions(), ("Case.cs", source));
        var compilation = await solution.Projects.Single().GetCompilationAsync();
        Assert.Empty(compilation!.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var answers = new Dictionary<FoldOrder, FoldAnswer>();
        foreach (var order in Enum.GetValues<FoldOrder>())
        {
            var firsts = Array.Empty<string>();
            PairAnalysis Pair(IReadOnlyList<Access> folded, ExecutionAnalysis executions, HeapSolution heap)
            {
                var (accesses, first, second) = Reorder(folded, order);
                firsts = MixedBucketFirsts(accesses, first, second, heap);
                if (order != FoldOrder.Natural)
                    Assert.All(firsts, worker => Assert.Equal(order == FoldOrder.FirstWorkerFirst ? FIRST_WORKER : SECOND_WORKER, worker));
                return InterproceduralPairing.Pair(accesses, executions, heap);
            }

            var result = repositoryRoot is null
                ? await PhaseOneAnalyzer.AnalyzeAsync(solution, EngineFixture.ROOT_DIRECTORY, ProviderRegistry.BuiltIn, Pair, CancellationToken.None)
                : await PhaseOneAnalyzer.AnalyzeAsync(solution, EngineFixture.ROOT_DIRECTORY, repositoryRoot, ProviderRegistry.BuiltIn, Pair,
                                                      PhaseOneAnalyzer.EnvironmentLimits(), Z3ConstraintSolver.Create,
                                                      new GenerationSetup(ModelGeneration.ReadOnly), CancellationToken.None);
            answers[order] = new FoldAnswer(result.Findings, firsts);
        }

        return answers;
    }

    /// <summary>A scope's folded accesses in the given order, with the executions of the two hosted services.</summary>
    /// <param name="folded">The analysis's folded accesses.</param>
    /// <param name="order">The fold order.</param>
    private static Reordered Reorder(IReadOnlyList<Access> folded, FoldOrder order)
    {
        var groups = new AccessExecutionList([folded]).GroupBy(access => access.ExecutionId)
                                                      .ToDictionary(group => group.Key, group => group.ToArray());
        var places = groups.Keys.ToArray();
        var first = Assert.Single(places, execution => execution.Contains(FIRST_WORKER, StringComparison.Ordinal));
        var second = Assert.Single(places, execution => execution.Contains(SECOND_WORKER, StringComparison.Ordinal));
        if (order == FoldOrder.Natural)
            return new(folded, first, second);

        var (leading, trailing) = order == FoldOrder.FirstWorkerFirst ? (first, second) : (second, first);
        var positions = new[] { Array.IndexOf(places, first), Array.IndexOf(places, second) }.Order().ToArray();
        places[positions[0]] = leading;
        places[positions[1]] = trailing;
        var folding = new AccessFolding();
        for (var position = 0; position < places.Length; position++)
            folding.Add(groups[places[position]], position);
        return new(folding.Accesses(), first, second);
    }

    /// <summary>For each bucket of the candidate index under more than one region with accesses of both hosted services, the
    /// execution of its first access: the access the fold met first, by which the index once chose the bucket's region.</summary>
    /// <param name="accesses">The folded accesses.</param>
    /// <param name="first">The execution of <c>FirstWorker</c>.</param>
    /// <param name="second">The execution of <c>SecondWorker</c>.</param>
    /// <param name="heap">The analysis's heap.</param>
    private static string[] MixedBucketFirsts(IReadOnlyList<Access> accesses, string first, string second, HeapSolution heap) =>
        CandidateIndex.Build(accesses.Where(access => !access.IsConstructionLocal).ToArray(), heap).ResourceBuckets
                      .Where(bucket => bucket.Select(access => access.Resource.RegionId).Distinct().Skip(1).Any() &&
                                       bucket.Any(access => access.ExecutionId == first) &&
                                       bucket.Any(access => access.ExecutionId == second))
                      .Select(bucket => bucket[0].ExecutionId == first ? FIRST_WORKER : bucket[0].ExecutionId == second ? SECOND_WORKER : OTHER)
                      .ToArray();

    /// <summary>A scope's folded accesses in one fold order, with the executions of the two hosted services.</summary>
    /// <param name="Accesses">The folded accesses in that order.</param>
    /// <param name="First">The execution of <c>FirstWorker</c>.</param>
    /// <param name="Second">The execution of <c>SecondWorker</c>.</param>
    private sealed record Reordered(IReadOnlyList<Access> Accesses, string First, string Second);
}
