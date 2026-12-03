using System.Collections.Concurrent;
using System.Text.Json;
using ConcurrencyHunter.Accesses;
using ConcurrencyHunter.Analysis;
using ConcurrencyHunter.Core.Tests.Fixtures;
using Xunit;

namespace ConcurrencyHunter.Core.Tests.Engine;

/// <summary>The reference inputs of the window storage work (ADRs 0043 to 0045), each a whole program in
/// <c>WindowStorageReferences/</c> where <c>Registry.Fill</c> in the first hosted service writes one cell through a deep path, a
/// window or a choice of arrays and the second hosted service reads cells with its <c>Peek</c> members. What .NET wrote and which
/// of those reads race with the write are data in <c>WindowStorageReferences/truth.json</c>, observed by running each program; the
/// analysis does not compute them. Each input is answered in the order the fold meets its two executions and in both orders
/// (<see cref="FoldOrderHarness"/>); an answer that differs from the truth is pinned in <see cref="Differences"/> with the issue
/// whose limit causes it.</summary>
public sealed class WindowStorageReferenceTests
{
    private const string FILL = "Registry.Fill(";
    private const string PEEK = ".Peek";

    private const string DEEP_WILDCARD =
        "issue 588: the write's path passes the depth bound, so it is a wildcard on the region of its holder and meets every cell " +
        "reached under that region, the arrays it cannot reach among them.";

    private const string CELL_NOT_REACHED_THROUGH_THE_REGION =
        "issue 595: a cell lies under the regions its own accesses reached it through, not under every region its collection was " +
        "reached through, so the wildcard of Registry does not meet the read of the cell no access reached through Registry.";

    private const string DEEP_WILDCARD_WITHOUT_START =
        "issues 588 and 590: the write's path passes the depth bound, so it is a wildcard at the index it writes and meets that " +
        "index of every array under the region of its holder; the window's start does not travel with it, so the cell .NET " +
        "writes, the start plus the index, is not the one it meets.";

    private const string START_NOT_CARRIED =
        "issue 580: a window with a start reaches no array through the heap, so the write through the field that keeps it pairs " +
        "with no read of the arrays.";

    private const string WHOLE_ARRAY_ONLY =
        "issue 590: only the window over the whole array carries its array through the heap, as its first cell; the window cut at " +
        "a start carries nothing, so the write at the start's cell is lost.";

    private static readonly Lazy<Dictionary<string, ReferenceTruth>> Truths = new(() =>
        JsonSerializer.Deserialize<Dictionary<string, ReferenceTruth>>(File.ReadAllText(ReferenceFile("truth.json")))!);

    private static readonly ConcurrentDictionary<string, Lazy<Task<IReadOnlyDictionary<FoldOrder, FoldAnswer>>>> Answers = new(StringComparer.Ordinal);

    /// <summary>The answers that differ from the truth, by input and fold order: the racing readers the analysis gives and why.</summary>
    private static readonly Dictionary<(string Input, FoldOrder Order), ProbeDifference> Differences = Pinned(
        new("neighbor-read", Enum.GetValues<FoldOrder>(), [], CELL_NOT_REACHED_THROUGH_THE_REGION),
        new("partial-0", Enum.GetValues<FoldOrder>(),
            ["Registry.PeekLocalSecond0", "Registry.PeekLocalThird1", "Store.PeekFirst0", "Store.PeekSecond0", "Store.PeekThird0", "Store.PeekWords0"],
            DEEP_WILDCARD),
        new("two-arrays-index-zero", Enum.GetValues<FoldOrder>(), ["Store.PeekFirst0", "Store.PeekSecond0", "Store.PeekThird0"], DEEP_WILDCARD),
        new("one-array-unknown-index", Enum.GetValues<FoldOrder>(), SixReads, DEEP_WILDCARD),
        new("two-arrays-unknown-index", Enum.GetValues<FoldOrder>(), SixReads, DEEP_WILDCARD),
        new("shift-0", Enum.GetValues<FoldOrder>(), ["Store.PeekFirst0", "Store.PeekSecond0", "Store.PeekThird0"], DEEP_WILDCARD_WITHOUT_START),
        new("shift-1", Enum.GetValues<FoldOrder>(), ["Store.PeekFirst1", "Store.PeekSecond1", "Store.PeekThird1"], DEEP_WILDCARD_WITHOUT_START),
        new("shift-i", Enum.GetValues<FoldOrder>(),
            [.. new[] { "First", "Second", "Third" }.SelectMany(array => Enumerable.Range(0, 4).Select(cell => $"Store.Peek{array}{cell}"))],
            DEEP_WILDCARD_WITHOUT_START),
        new("memory", Enum.GetValues<FoldOrder>(), ["Store.PeekFirst0", "Store.PeekSecond0", "Store.PeekThird0"], DEEP_WILDCARD_WITHOUT_START),
        new("shallow", Enum.GetValues<FoldOrder>(), [], START_NOT_CARRIED),
        new("mixed-channel", Enum.GetValues<FoldOrder>(), ["Store.PeekFirst0"], WHOLE_ARRAY_ONLY));

    /// <summary>The reads of the first two cells of the three arrays of the window-choice inputs.</summary>
    private static string[] SixReads =>
        [.. new[] { "First", "Second", "Third" }.SelectMany(array => Enumerable.Range(0, 2).Select(cell => $"Store.Peek{array}{cell}"))];

    /// <summary>The differences, each pinned for the fold orders it holds in.</summary>
    /// <param name="entries">Each input with its fold orders, the readers the analysis pairs with the write in them and why.</param>
    private static Dictionary<(string Input, FoldOrder Order), ProbeDifference> Pinned(params PinnedAnswer[] entries) =>
        entries.SelectMany(entry => entry.Orders.Select(order => (Key: (entry.Input, order), Difference: new ProbeDifference(entry.Answer, entry.Reason))))
               .ToDictionary(entry => entry.Key, entry => entry.Difference);

    /// <summary>The inputs and the fold orders.</summary>
    public static TheoryData<string, FoldOrder> Cases()
    {
        var cases = new TheoryData<string, FoldOrder>();
        foreach (var input in Truths.Value.Keys)
            foreach (var order in Enum.GetValues<FoldOrder>())
                cases.Add(input, order);
        return cases;
    }

    /// <summary>The reads the analysis pairs with the write of <c>Registry.Fill</c> are the reads .NET shows racing with it, or the
    /// answer the input's difference pins for that fold order.</summary>
    /// <param name="input">The reference input.</param>
    /// <param name="order">The fold order.</param>
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Reference_answers_as_dotnet_calls_for_or_as_its_named_difference(string input, FoldOrder order)
    {
        var answers = await AnswersAsync(input);

        var racing = Racing(answers[order].Findings);

        var expected = Differences.TryGetValue((input, order), out var difference) ? difference.Answer : Truths.Value[input].Racing;
        var expectedText = string.Join(", ", expected.Order(StringComparer.Ordinal));
        var actualText = string.Join(", ", racing);
        Assert.True(expectedText == actualText, $"expected [{expectedText}], answered [{actualText}]");
    }

    /// <summary>The input of issue 494 has a bucket with accesses of both hosted services through two regions, and in each swapped
    /// order the harness found it starting with the service placed first: the swap reaches the fold the index reads.</summary>
    [Fact]
    public async Task Swapped_orders_start_the_shared_bucket_with_the_service_placed_first()
    {
        var answers = await AnswersAsync("instance-control");

        Assert.NotEmpty(answers[FoldOrder.FirstWorkerFirst].MixedBucketFirsts);
        Assert.All(answers[FoldOrder.FirstWorkerFirst].MixedBucketFirsts, first => Assert.Equal("FirstWorker", first));
        Assert.NotEmpty(answers[FoldOrder.SecondWorkerFirst].MixedBucketFirsts);
        Assert.All(answers[FoldOrder.SecondWorkerFirst].MixedBucketFirsts, first => Assert.Equal("SecondWorker", first));
    }

    /// <summary>The first point of issue 494, on its inputs: in every fold order the deep write of the control pairs with the read
    /// through the store in exactly one finding, the write to the neighbouring cell pairs with no read, and in <c>partial-0</c> the read
    /// of the store's second array is found (ADR 0044).</summary>
    [Fact]
    public async Task The_inputs_of_issue_494_answer_alike_in_every_fold_order()
    {
        var control = await AnswersAsync("instance-control");
        var neighbour = await AnswersAsync("instance-neighbor");
        var partial = await AnswersAsync("partial-0");

        foreach (var order in Enum.GetValues<FoldOrder>())
        {
            Assert.Equal(["Store.Peek"], Readers(control[order].Findings));
            Assert.Empty(Readers(neighbour[order].Findings));
            Assert.Contains("Store.PeekSecond0", Racing(partial[order].Findings));
        }
    }

    /// <summary>Every input has its truth and every truth its input; a difference names an input, an issue among those of the window
    /// storage work and an answer other than the truth.</summary>
    [Fact]
    public void Every_input_has_its_truth_and_every_difference_its_issue()
    {
        var inputs = Directory.GetFiles(Path.GetDirectoryName(ReferenceFile("truth.json"))!, "*.txt")
                              .Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal);
        Assert.Equal(inputs, Truths.Value.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(14, Truths.Value.Count);
        Assert.All(Truths.Value.Values, truth => Assert.False(string.IsNullOrWhiteSpace(truth.Evidence)));
        Assert.Equal(33, Differences.Count);
        foreach (var ((input, _), difference) in Differences)
        {
            Assert.Matches(@"^issues? (580|588|589|590|595)( and (580|588|589|590|595))?: ", difference.Reason);
            Assert.NotEqual(Truths.Value[input].Racing.Order(StringComparer.Ordinal), difference.Answer.Order(StringComparer.Ordinal));
        }
    }

    /// <summary>The answers of an input's three fold orders, analysed once per test run.</summary>
    /// <param name="input">The reference input.</param>
    private static Task<IReadOnlyDictionary<FoldOrder, FoldAnswer>> AnswersAsync(string input) =>
        Answers.GetOrAdd(input, name => new Lazy<Task<IReadOnlyDictionary<FoldOrder, FoldAnswer>>>(
            () => FoldOrderHarness.AnalyzeAsync(File.ReadAllText(ReferenceFile(name + ".txt"))))).Value;

    /// <summary>The members of the reads paired with a write of <c>Registry.Fill</c>, in ordinal order.</summary>
    /// <param name="findings">The findings of one fold order.</param>
    private static string[] Racing(IEnumerable<Finding> findings) => Readers(findings).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>The member of the read of each finding that pairs it with a write of <c>Registry.Fill</c>, a member once for each such
    /// finding, in ordinal order.</summary>
    /// <param name="findings">The findings of one fold order.</param>
    private static string[] Readers(IEnumerable<Finding> findings) =>
        findings.SelectMany(finding => new[] { (finding.AccessA, finding.AccessB), (finding.AccessB, finding.AccessA) })
                .Where(pair => pair.Item1.Symbol.StartsWith(FILL, StringComparison.Ordinal) && pair.Item1.Operation == AccessOperation.Write &&
                               pair.Item2.Symbol.Contains(PEEK, StringComparison.Ordinal))
                .Select(pair => pair.Item2.Symbol[..pair.Item2.Symbol.IndexOf('(', StringComparison.Ordinal)])
                .Order(StringComparer.Ordinal)
                .ToArray();

    private static string ReferenceFile(string name) => RepositoryFiles.FindRepositoryFile(
        "plugins", "concurrency-hunter", "src", "ConcurrencyHunter.Core.Tests", "Engine", "WindowStorageReferences", name);

    /// <summary>What .NET did in one reference input.</summary>
    /// <param name="Written">The cells the write of <c>Registry.Fill</c> reached over the runs.</param>
    /// <param name="Racing">The reads of the second hosted service whose cell the write reached, by member.</param>
    /// <param name="Evidence">Where and how it was observed.</param>
    private sealed record ReferenceTruth(string[] Written, string[] Racing, string Evidence);

    /// <summary>An answer that differs from the truth in some fold orders of one input.</summary>
    /// <param name="Input">The reference input.</param>
    /// <param name="Orders">The fold orders the answer holds in.</param>
    /// <param name="Answer">The readers the analysis pairs with the write in those orders.</param>
    /// <param name="Reason">The issue whose limit causes it, and how.</param>
    private sealed record PinnedAnswer(string Input, FoldOrder[] Orders, string[] Answer, string Reason);
}
