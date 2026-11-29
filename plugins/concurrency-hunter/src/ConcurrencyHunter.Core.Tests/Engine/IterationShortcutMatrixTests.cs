using System.Text.Json;
using ConcurrencyHunter.Accesses;
using ConcurrencyHunter.Analysis;
using ConcurrencyHunter.Core.Tests.Fixtures;
using Xunit;
using static ConcurrencyHunter.Core.Tests.Engine.EngineFixture;
using static ConcurrencyHunter.Core.Tests.Engine.HostedServiceProbe;

namespace ConcurrencyHunter.Core.Tests.Engine;

public sealed class IterationShortcutMatrixTests
{
    private const string FIRST = "_registry.Fill();";
    private const string SECOND = "_ = 0;";
    private const string FOREACH_INDEXED = "foreach-indexed";
    private const string METHOD_GROUP = "method-group";
    private const string ASSIGN_A = "/*@a*/_cells[i] = 1;";
    private const string WRITE = "private static void Write(int[] cells, int index) { /*@a*/cells[index] = 1; }";
    private const string WRITE_SPAN = "private static void WriteSpan(Span<int> cells, int index) { /*@a*/cells[index] = 1; }";
    private const string TWO_VISITS = "pair-callee-at-i-and-i-plus-1";
    private const string TWO_RUNS = "two-runs";
    private const string REUSED_BODY = "body-reused-by-a-call";
    private const string PROBE_USINGS = "using System.Collections.Generic;\nusing System.Linq;\n";

    private sealed record Form(string Name, string Expression, Func<int, int> CellAt, string Members = "");
    private sealed record Axes(string Form, string Route, string Body, string Loop);
    private sealed record Cell(HostedServiceProbe Probe, Axes? Axes, string[]? ExplicitTruth, Func<int, int>? IndexA = null,
                               Func<int, int>? IndexB = null, int From = 0, bool ReadsA = false);

    // The expressions use the placeholders array and k, replaced with the holder and index for each route.
    // CellAt is the actual .NET array index for iteration k, independent of the analysis.
    private static readonly Form[] Forms =
    [
        new("direct", "array[k]", k => k),
        new("window-at-0", "array.AsSpan(0, 2)[k]", k => k),
        new("window-at-1", "array.AsSpan(1, 2)[k]", k => k + 1),
        new("memory-at-1", "array.AsMemory(1, 2).Span[k]", k => k + 1),
        new("cut-at-i", "array.AsSpan(k, 2)[0]", k => k),
        new("cut-at-i-cell-1", "array.AsSpan(k, 2)[1]", k => k + 1),
        new("widened", "array[(long)k]", k => k),
        new("narrowed", "array[(byte)k]", k => (byte)k),
        new("moving", "array.AsMemory(1 - k, 2).Span[k]", _ => 1),
        new("constant", "array[1]", _ => 1),
        new("start-field", "array.AsSpan(Start, 2)[k]", k => k, "public int Start;"),
        new("constant-left", "array[1 + k]", k => 1 + k),
        new("nested-sums", "array[k + -1 + 2]", k => k + -1 + 2),
        new("twice", "array[k + k]", k => k + k),
        new("scaled", "array[2 * k]", k => 2 * k),
        new("through-call", "array[Same(k)]", k => k, "private static int Same(int k) => k;")
    ];

    private static readonly string[] Routes = ["body", "callee", "callee-field", "callee-2", "async-prefix", "async-tail"];
    private static readonly Dictionary<string, Cell> Cells = BuildCells();

    // Each ordinary loop has two iterations that may run together. Within one iteration the statements run in order.
    // A pair with at least one write races when the two indices can agree across distinct iterations.
    // The loop-shape cases give their truth explicitly.
    private static string[] Truth(Cell cell)
    {
        if (cell.ExplicitTruth is { } pairs)
            return pairs;

        var a = cell.IndexA!;
        var b = cell.IndexB;
        var first = cell.From;
        var second = first + 1;
        var truth = new List<string>();
        if (!cell.ReadsA && a(first) == a(second))
            truth.Add("aa");
        if (b is not null)
        {
            if (a(first) == b(second) || a(second) == b(first))
                truth.Add("ab");
            if (b(first) == b(second))
                truth.Add("bb");
        }
        return truth.ToArray();
    }

    private static string[] WitnessTruth(string cell) => cell switch
    {
        TWO_VISITS => ["i | i+1"],
        TWO_RUNS => ["first | second"],
        REUSED_BODY => ["call | loop"],
        _ => []
    };

    private static Dictionary<string, Cell> BuildCells()
    {
        var cells = new Dictionary<string, Cell>(StringComparer.Ordinal);
        foreach (var form in Forms.Take(11))
            AddForm(form, "body");
        foreach (var route in Routes.Skip(1))
            foreach (var form in Forms.Take(10))
                AddForm(form, route);
        foreach (var form in Forms.Skip(11))
        {
            AddForm(form, "body");
            AddForm(form, "callee");
        }

        foreach (var extra in new[] { METHOD_GROUP, FOREACH_INDEXED })
            foreach (var name in new[] { "direct", "window-at-1" })
                foreach (var route in new[] { "body", "callee" })
                    AddForm(Forms.Single(form => form.Name == name), route, extra);
        AddForm(Forms[0], "async-prefix", METHOD_GROUP);

        const int NEGATIVE_OFFSET_FROM = 1;
        AddSelector("negative-offset@body", For(ASSIGN_A.Replace("[i]", "[i + -1]", StringComparison.Ordinal), from: NEGATIVE_OFFSET_FROM),
                    Index("negative-offset"), from: NEGATIVE_OFFSET_FROM);
        AddSelector("user-conversion@body", For(ASSIGN_A.Replace("[i]", "[(int)(Even)i]", StringComparison.Ordinal), """
            public readonly struct Even
            {
                public readonly int Value;
                public Even(int value) => Value = value / 2 * 2;
                public static explicit operator Even(int value) => new(value);
                public static explicit operator int(Even even) => even.Value;
            }
            """), k => k / 2 * 2);
        AddSelector("caller-window-at-1", For("WriteSpan(_cells.AsSpan(1, 2), i);", WRITE_SPAN), Index("window-at-1"));
        AddSelector("caller-window-at-i", For("WriteSpan(_cells.AsSpan(i, 2), 0);", WRITE_SPAN), Index("cut-at-i"));
        AddSelector("caller-window-at-start", For("WriteSpan(_cells.AsSpan(Start, 2), i);", WRITE_SPAN + " public int Start;"),
                    Index("start-field"));

        // MAX_ARGUMENT_DEPTH = 4 follows four call edges back to the entry parameter.
        AddSelector("callee-deep-marked", DeepCallee(4), k => k);
        AddSelector("callee-deep-unmarked", DeepCallee(5), k => k);
        // TERM_DEPTH = 4 expands four sum nodes, counting the final addition of the negative constant.
        AddSelector("sums-deep-marked", DeepSum(3), k => k);
        AddSelector("sums-deep-unmarked", DeepSum(4), k => k);

        Add("long-counter-narrowed", Registry("public void Fill() => Parallel.For(0L, 2L, i => { /*@a*/_cells[(int)i] = 1; });"), []);
        Add("half-collision", For("/*@a*/_cells[(int)(Half)i + -2048] = 1;", from: 2048), ["aa"]); // (Half)2049 rounds to 2048.
        Add("float-collision", For("/*@a*/_cells[(int)(float)i + -16777216] = 1;", from: 16777216), ["aa"]); // (float)16777217 rounds down.

        // Each worker's local starts at zero, so two workers can write the same cell.
        Add("local-finally-direct", Registry("""
            public void Fill() => Parallel.For<int>(0, 2, () => 0, (i, state, local) => local, local => { /*@a*/_cells[local] = 1; });
            """), ["aa"]);
        Add("local-finally-callee", Registry("""
            public void Fill() => Parallel.For<int>(0, 2, () => 0, (i, state, local) => local, local => { Write(_cells, local); });
            """ + WRITE), ["aa"]);
        Add("foreach-local-direct", Registry("""
            public void Fill() => Parallel.ForEach(new[] { 0, 1 }, () => 0,
                (item, state, local) => { /*@a*/_cells[local] = 1; return local; }, _ => { });
            """), ["aa"]);
        Add("foreach-local-callee", Registry("""
            public void Fill() => Parallel.ForEach(new[] { 0, 1 }, () => 0,
                (item, state, local) => { Write(_cells, local); return local; }, _ => { });
            """ + WRITE), ["aa"]);
        Add("for-local-body-direct", Registry("""
            public void Fill() => Parallel.For<int>(0, 2, () => 0, (i, state, local) => { /*@a*/_cells[i] = 1; return local; }, _ => { });
            """), []);
        Add("foreach-indexed-local-body", Registry("""
            public void Fill() => Parallel.ForEach(new[] { 0, 1 }, () => 0,
                (item, state, index, local) => { /*@a*/_cells[(int)index] = 1; return local; }, _ => { });
            """), []);
        Add("foreach-partitioner-indexed", Registry("""
            public void Fill() => Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(new[] { 0, 1 }),
                (item, state, index) => { /*@a*/_cells[(int)index] = 1; });
            """), []);

        Add(REUSED_BODY, Registry("public void Fill() => Parallel.For(0, 2, Body); public void Body(int i) { " + ASSIGN_A + " }",
                                  second: "_registry.Body(0);"), ["aa"]);
        // Iteration 1 calls Body(0) while iteration 0 can write cell zero.
        Add("body-recursing-into-itself", Registry("public void Fill() => Parallel.For(0, 2, Body); " +
            "private void Body(int i) { " + ASSIGN_A + " if (i > 0) Body(0); }"), ["aa"]);
        Add("body-recursing-callee", Registry("public void Fill() => Parallel.For(0, 2, Body); " +
            "private void Body(int i) { Write(_cells, i); if (i > 0) Body(0); } " + WRITE), ["aa"]);

        Add("extension-group-for", Registry("public int[] Cells => _cells; public void Fill() => Parallel.For(0, 2, this.WriteAt);",
            extraTypes: """
            public static class RegistryExtensions
            {
                public static void WriteAt(this Registry registry, int i) => /*@a*/registry.Cells[i] = 1;
            }
            """), []);
        Add("extension-group-foreach", Registry("""
            public int[] Cells => _cells;
            public void Fill() => Parallel.ForEach(new[] { 0, 1 }, this.WriteAtIndex);
            """, extraTypes: """
            public static class RegistryExtensions
            {
                public static void WriteAtIndex(this Registry registry, int item, ParallelLoopState state, long index)
                    => /*@a*/registry.Cells[(int)index] = 1;
            }
            """), []);

        // Inner loops can run together, including a recursively started loop. Two successive calls to Parallel.For are ordered.
        Add("nested-loops-direct", For("Parallel.For(0, 2, j => { /*@a*/_cells[j] = 1; });"), ["aa"]);
        Add("nested-loops-callee", For("Parallel.For(0, 2, j => { Write(_cells, j); });", WRITE), ["aa"]);
        Add("recursive-loop-direct", Registry("""
            public void Fill() => Run(1);
            private void Run(int depth) => Parallel.For(0, 2, i => { /*@a*/_cells[i] = 1; if (depth > 0) Run(depth - 1); });
            """), ["aa"]);
        Add("sequential-loops-direct", Registry("""
            public void Fill() { for (var r = 0; r < 2; r++) Parallel.For(0, 2, i => { /*@a*/_cells[i] = 1; }); }
            """), []);

        AddPair("pair-direct-window-at-1", For(ASSIGN_A + " /*@b*/_cells.AsSpan(1, 2)[i] = 1;"), "direct", "window-at-1");
        AddPair("pair-windows-at-0-and-1", For("/*@a*/_cells.AsSpan(0, 2)[i] = 1; /*@b*/_cells.AsSpan(1, 2)[i] = 1;"), "window-at-0", "window-at-1");
        AddPair("pair-memories-at-0-and-1", For("/*@a*/_cells.AsMemory(0, 2).Span[i] = 1; /*@b*/_cells.AsMemory(1, 2).Span[i] = 1;"), "window-at-0", "memory-at-1");
        AddPair("pair-direct-in-body-and-callee", For(ASSIGN_A + " Write(_cells, i);", MarkB(WRITE)), "direct", "direct");
        AddPair("pair-window-at-1-in-body-and-callee", For("/*@a*/_cells.AsSpan(1, 2)[i] = 1; Write(_cells, i);",
            MarkB(WRITE.Replace("cells[index]", "cells.AsSpan(1, 2)[index]", StringComparison.Ordinal))), "window-at-1", "window-at-1");
        AddPair("pair-direct-and-callee-window-at-1", For(ASSIGN_A + " Write(_cells, i);",
            MarkB(WRITE.Replace("cells[index]", "cells.AsSpan(1, 2)[index]", StringComparison.Ordinal))), "direct", "window-at-1");
        AddPair("pair-direct-cut-at-i", For(ASSIGN_A + " /*@b*/_cells.AsSpan(i, 2)[0] = 1;"), "direct", "cut-at-i");
        AddPair("pair-memory-and-span-at-1", For("/*@a*/_cells.AsMemory(1, 2).Span[i] = 1; /*@b*/_cells.AsSpan(1, 2)[i] = 1;"), "memory-at-1", "window-at-1");
        AddPair("pair-direct-constant", For(ASSIGN_A + " /*@b*/_cells[1] = 1;"), "direct", "constant");
        Add(TWO_VISITS, For("Write(_cells, i); Write(_cells, i + 1);", WRITE), ["aa"]);
        AddPair("pair-callee-and-async-prefix", For("Write(_cells, i); _ = WriteAsync(_cells, i);", WRITE +
            " private static async Task WriteAsync(int[] cells, int index) { /*@b*/cells[index] = 1; await Task.Yield(); }"), "direct", "direct");
        AddPair("pair-read-direct-write-window-at-1", For("Seen = /*@a*/_cells[i]; /*@b*/_cells.AsSpan(1, 2)[i] = 1;", "public int Seen;"),
            "direct", "window-at-1", readsA: true);
        AddPair("pair-read-and-write-direct", For("Seen = /*@a*/_cells[i]; /*@b*/_cells[i] = 1;", "public int Seen;"), "direct", "direct", readsA: true);
        AddPair("pair-direct-negative-offset", For(ASSIGN_A + " /*@b*/_cells[i + -1] = 1;", from: NEGATIVE_OFFSET_FROM),
                "direct", "negative-offset", from: NEGATIVE_OFFSET_FROM);
        AddPair("pair-caller-window-and-direct", For(ASSIGN_A + " WriteSpan(_cells.AsSpan(1, 2), i);", MarkB(WRITE_SPAN)), "direct", "window-at-1");
        AddPair("pair-converted-constant", For("int m = 1; /*@a*/_cells[i + (int)(float)m] = 1; /*@b*/_cells[i] = 1;"), "constant-left", "direct");
        // One delegate is selected for the entire loop; the two calls to Run below are successive.
        Add("body-of-two-targets", Registry("""
            public bool Pick;
            private void A(int i) { /*@a*/_cells[i] = 1; }
            private void B(int i) { /*@b*/_cells[i] = 2; }
            public void Fill() { Action<int> body = Pick ? A : B; Parallel.For(0, 2, body); }
            """), []);
        Add("supplied-delegates", Registry("""
            private void Run(Action<int> body) => Parallel.For(0, 2, body);
            public void Fill()
            {
                Run(i => { /*@a*/_cells[i] = 1; });
                Run(i => { /*@b*/_cells[i + 1] = 2; });
            }
            """), []);
        Add(TWO_RUNS, For(ASSIGN_A, second: FIRST), ["aa"]);
        return cells;

        void Add(string name, HostedServiceProbe probe, string[] truth) =>
            cells.Add(name, new Cell(probe, null, truth));

        void AddSelector(string name, HostedServiceProbe probe, Func<int, int> index, int from = 0, Axes? axes = null) =>
            cells.Add(name, new Cell(probe, axes, null, index, From: from));

        void AddPair(string name, HostedServiceProbe probe, string formA, string formB, int from = 0, bool readsA = false) =>
            cells.Add(name, new Cell(probe, null, null, Index(formA), Index(formB), from, readsA));

        void AddForm(Form form, string route, string? extra = null)
        {
            var name = $"{form.Name}@{route}" + (extra is null ? string.Empty : "/" + extra);
            var axes = new Axes(form.Name, route, extra == METHOD_GROUP ? METHOD_GROUP : "lambda",
                                extra == FOREACH_INDEXED ? FOREACH_INDEXED : "for");
            AddSelector(name, Routed(form, axes), form.CellAt, axes: axes);
        }
    }

    private static Func<int, int> Index(string form) => form switch
    {
        "negative-offset" => k => k - 1,
        _ => Forms.Single(candidate => candidate.Name == form).CellAt
    };

    private static HostedServiceProbe Routed(Form form, Axes axes)
    {
        var index = axes.Loop == FOREACH_INDEXED ? "(int)index" : "i";
        var array = axes.Route is "body" or "callee-field" ? "_cells" : "cells";
        var write = "/*@a*/" + form.Expression.Replace("array", array, StringComparison.Ordinal)
                                               .Replace("k", axes.Route == "body" ? index : "index", StringComparison.Ordinal) + " = 1;";
        var (statement, members) = axes.Route switch
        {
            "body" => (write, string.Empty),
            "callee" => ($"Write(_cells, {index});", $"private static void Write(int[] cells, int index) {{ {write} }}"),
            "callee-field" => ($"Write({index});", $"private void Write(int index) {{ {write} }}"),
            "callee-2" => ($"Pass(_cells, {index});", $"private static void Write(int[] cells, int index) {{ {write} }} " +
                "private static void Pass(int[] cells, int index) => Write(cells, index);"),
            "async-prefix" => ($"_ = WriteAsync(_cells, {index});",
                $"private static async Task WriteAsync(int[] cells, int index) {{ {write} await Task.Yield(); }}"),
            "async-tail" => ($"_ = WriteAsync(_cells, {index});",
                $"private static async Task WriteAsync(int[] cells, int index) {{ await Task.Yield(); {write} }}"),
            _ => throw new ArgumentOutOfRangeException(nameof(axes))
        };

        members += "\n" + form.Members;
        if (axes.Body == METHOD_GROUP)
            return Registry($"public void Fill() => Parallel.For(0, 2, Body); private void Body(int i) {{ {statement} }}\n{members}");
        if (axes.Loop == FOREACH_INDEXED)
            return Registry($"public void Fill() => Parallel.ForEach(new[] {{ 0, 1 }}, (item, state, index) => {{ {statement} }});\n{members}");
        return For(statement, members);
    }

    private static string MarkB(string statement) => statement.Replace("/*@a*/", "/*@b*/", StringComparison.Ordinal);

    private static HostedServiceProbe DeepCallee(int calls)
    {
        var members = string.Join("\n", Enumerable.Range(1, calls - 1).Select(level =>
            $"private static void Pass{level}(int[] cells, int index) => " +
            (level + 1 == calls ? "Write(cells, index);" : $"Pass{level + 1}(cells, index);")));
        return For("Pass1(_cells, i);", WRITE + "\n" + members);
    }

    private static HostedServiceProbe DeepSum(int ones) =>
        For($"/*@a*/_cells[i{string.Concat(Enumerable.Repeat(" + 1", ones))} + -{ones}] = 1;");

    private static HostedServiceProbe For(string statements, string members = "", int from = 0, string second = SECOND) =>
        Registry($"public void Fill() => Parallel.For({from}, {from + 2}, i => {{ {statements} }});\n{members}", second);

    private static HostedServiceProbe Registry(string members, string second = SECOND, string extraTypes = "") =>
        new("Registry", $$"""
            public sealed class Registry
            {
                private readonly int[] _cells = new int[4];
                {{members}}
            }
            {{extraTypes}}
            """, FIRST, second);

    private sealed record Mark(string Marker, string Execution, string? SelectorTerm, bool IsIterationIndexed);
    private sealed record Witness(Mark First, Mark Second);
    private sealed record FinalWitness(string Visits, Witness Pair);
    private sealed record FoldedAnswer(Mark[] Accesses, Witness[] Pairs);
    private sealed record BaseRecord(Dictionary<string, string[]> BaseAnswers, Dictionary<string, Mark[]> BaseMarks,
                                     Dictionary<string, FinalWitness[]> FinalWitnesses, Dictionary<string, FoldedAnswer> Folded);

    private static string EngineSource(Cell cell) => PROBE_USINGS + cell.Probe.Source();

    private static string? MarkerAt(Access access, IReadOnlyList<Marker> markers) => SideMarker(DescribeAccess(access, markers));

    private static string? SideMarker(string side) =>
        side.EndsWith(" @a", StringComparison.Ordinal) ? "a" :
        side.EndsWith(" @b", StringComparison.Ordinal) ? "b" : null;

    private static string PairName(string a, string b) => StringComparer.Ordinal.Compare(a, b) <= 0 ? a + b : b + a;

    private static string[] FindingPairs(ProbeAnswer answer)
    {
        var pairs = new List<string>();
        foreach (var finding in answer.Findings.Where(finding => finding.StartsWith("DCA1001 ", StringComparison.Ordinal)))
        {
            var colon = finding.IndexOf(": ", StringComparison.Ordinal);
            if (!finding[..colon].Contains(" _cells.[", StringComparison.Ordinal))
                continue;

            var sides = finding[(colon + 2)..].Split(" | ", StringSplitOptions.None);
            if (SideMarker(sides[0]) is { } a && SideMarker(sides[1]) is { } b)
                pairs.Add(PairName(a, b));
        }
        return Canonical(pairs);
    }

    private static string[] CellAccesses(ProbeAnswer answer, Marker marker) =>
        answer.Accesses.Where(access => access.Contains(" _cells.[", StringComparison.Ordinal) &&
                                        SideMarker(access) == marker.Name).ToArray();

    private static Access[] MarkedAccesses(EngineRun run, Cell cell)
    {
        var markers = Markers(Usings + EngineSource(cell));
        return run.Of("_cells").Where(access => access.Resource.Selector is not null &&
            MarkerAt(access, markers) is { } marker && access.Operation == OperationAt(cell, marker)).ToArray();
    }

    private static AccessOperation OperationAt(Cell cell, string marker) =>
        cell.ReadsA && marker == "a" ? AccessOperation.Read : AccessOperation.Write;

    private static string? TermText(ValueTerm? term) => term switch
    {
        null => null,
        VariableTerm variable => $"{variable.Identity}:{TypeOf(variable)}",
        ConstantTerm constant => $"{constant.Value}:{TypeOf(constant)}",
        SumTerm sum => $"({TermText(sum.Left)} + {TermText(sum.Right)})",
        ConvertTerm convert => $"{TypeOf(convert)}({TermText(convert.Operand)})",
        _ => throw new ArgumentOutOfRangeException(nameof(term), term, null)
    };

    private static string TypeOf(ValueTerm term) => (term.Signed ? "i" : "u") + term.Width;

    private static Mark DescribeMark(Access access, string marker) =>
        new(marker, access.ExecutionId, TermText(access.SelectorTerm), access.IsIterationIndexed);

    private static string MarkKey(Mark mark) => $"{mark.Marker} | {mark.Execution} | {mark.SelectorTerm} | {mark.IsIterationIndexed}";

    private static Mark[] Marks(EngineRun run, Cell cell)
    {
        var markers = Markers(Usings + EngineSource(cell));
        return MarkedAccesses(run, cell).Select(access => DescribeMark(access, MarkerAt(access, markers)!))
                                        .OrderBy(MarkKey, StringComparer.Ordinal).ToArray();
    }

    private static Witness DescribeWitness(Access a, Access b)
    {
        var first = DescribeMark(a, "a");
        var second = DescribeMark(b, "a");
        return StringComparer.Ordinal.Compare(MarkKey(first), MarkKey(second)) <= 0 ? new(first, second) : new(second, first);
    }

    private static string WitnessKey(Witness witness) => MarkKey(witness.First) + " || " + MarkKey(witness.Second);

    private static FoldedAnswer Folded(Cell cell)
    {
        var run = AnalyzeFolded(EngineSource(cell));
        var markers = Markers(Usings + EngineSource(cell));
        var pairs = run.Pairs.Pairs.Where(pair => pair.Resource.Selector is not null &&
            Resource(pair.Resource).StartsWith("_cells.[", StringComparison.Ordinal) &&
            MarkerAt(pair.First, markers) == "a" && MarkerAt(pair.Second, markers) == "a" &&
            pair.First.Operation == AccessOperation.Write && pair.Second.Operation == AccessOperation.Write);
        return new(Marks(run, cell), pairs.Select(pair => DescribeWitness(pair.First, pair.Second))
                                         .OrderBy(WitnessKey, StringComparer.Ordinal).ToArray());
    }

    private static async Task<FinalWitness[]> FinalWitnesses(string name, Cell cell)
    {
        // HostedServiceProbe renders the marker pairs but drops the execution and selector on each side.
        // Run the same source through its underlying entry point to read the final finding's witness.
        var source = Usings + EngineSource(cell);
        var markers = Markers(source);
        var solution = FixtureSolution.Create(("Case.cs", source));
        var result = await PhaseOneAnalyzer.AnalyzeAsync(solution, ROOT_DIRECTORY, CancellationToken.None);
        return result.Findings.Where(finding => finding.RuleId == "DCA1001" &&
            Resource(finding.Resource).StartsWith("_cells.[", StringComparison.Ordinal) &&
            MarkerAt(finding.AccessA, markers) == "a" && MarkerAt(finding.AccessB, markers) == "a")
            .Select(finding =>
            {
                var a = VisitName(name, finding.AccessA);
                var b = VisitName(name, finding.AccessB);
                return new FinalWitness(string.Join(" | ", new[] { a, b }.Order(StringComparer.Ordinal)),
                                        DescribeWitness(finding.AccessA, finding.AccessB));
            })
            .OrderBy(witness => WitnessKey(witness.Pair), StringComparer.Ordinal).ToArray();
    }

    private static string VisitName(string cell, Access access) => cell switch
    {
        TWO_VISITS => access.SelectorTerm switch
        {
            VariableTerm => "i",
            SumTerm { Left: VariableTerm, Right: ConstantTerm { Value: 1 } } => "i+1",
            _ => $"unknown ({TermText(access.SelectorTerm)})"
        },
        TWO_RUNS => access.PathRoot.Symbol.StartsWith("FirstWorker.", StringComparison.Ordinal) ? "first" :
                    access.PathRoot.Symbol.StartsWith("SecondWorker.", StringComparison.Ordinal) ? "second" : access.PathRoot.Symbol,
        REUSED_BODY => access.PathRoot.Symbol.StartsWith("FirstWorker.", StringComparison.Ordinal) ? "loop" :
                       access.PathRoot.Symbol.StartsWith("SecondWorker.", StringComparison.Ordinal) ? "call" : access.PathRoot.Symbol,
        _ => throw new ArgumentOutOfRangeException(nameof(cell), cell, null)
    };

    private static string IterationIdentity(string cell, EngineRun run, Access access)
    {
        Assert.True(run.Execution.Analysis.Entries.TryGetValue(access.ExecutionId, out var entries) && entries.Count == 1,
                    $"Mark oracle: {cell} expected one entry for execution {access.ExecutionId}");
        var entry = entries[0];
        var instance = run.Execution.Heap.Heap.Instances[entry.InstanceId];
        var body = run.Execution.Heap.Program.Result.Bodies[instance.BodyId];
        var parameters = body.Parameters.Where(parameter => parameter.Ordinal == 0).ToArray();
        Assert.True(parameters.Length == 1, $"Mark oracle: {cell} expected one ordinal-zero parameter in body {instance.BodyId}");
        return $"local|{entry.InstanceId}|{instance.BodyId}:{parameters[0].Value}";
    }

    private sealed record PairDifference(string Cell, string Pair, string Reason, string? Visits = null);
    private sealed record Uncollected(string Cell, string Marker, string Reason);

    private const string OFFSET = "issue 554: the shortcut marks the unshifted index only, so it cannot separate iterations of the shifted cell";
    private const string CUT_AT_INDEX = "issue 554: the iteration is the window start, so the index inside the window does not carry its mark";
    private const string CALLEE = "issue 563: the mark is read in the body holding the access, so the callee's bound iteration cannot separate the pair";
    private const string NARROWED = "issue 583: the shortcut rejects a byte conversion for the iteration width, even in this two-iteration range";
    private const string CALLEE_NARROWED = CALLEE + "; " + NARROWED;
    private const string SYMBOLIC_OFFSET = "TD-092: the start is a read of a mutable field, a value of one execution, so the symbolic window offset cannot give a mark";
    private const string ASYNC_TAIL = "issue 563 (D-0009): the access runs in the async tail, an execution of its own without the loop body's mark";
    private const string TWICE_INDEX = "issue 583: the repeated index gives 2k, outside the single-iteration-index shortcut";
    private const string SCALED_INDEX = "issue 583: the multiplication is an opaque value to the cell term builder and cannot show distinct cells";
    private const string THROUGH_CALL = "TD-092: only a parameter's input value binds along the call path, so the returned index is opaque to the cell term builder and cannot show distinct cells";
    private const string ARGUMENT_DEPTH = CALLEE + "; the argument budget also stops before reaching the entry's index";
    private const string SUMS_INSIDE_DEPTH = "issue 583: the sums retain the iteration variable but the shortcut does not mark the sum as an index";
    private const string SUMS_OUTSIDE_DEPTH = "TD-043: the term budget stops before reaching the entry's index, and the shortcut cannot mark the sum";
    private const string CALLEE_WITNESS = CALLEE + "; the representative pairs the i visit with itself although only the i and i+1 visits can race";

    private const string ALTERNATIVE_TARGETS = "issue 576: two alternative targets of one delegate value are paired despite one target being chosen for the entire run";
    private const string FINALLY_LOCAL = "issue 574: the localFinally parameter is marked as the iteration index although two workers can receive the same local";
    private const string FOREACH_LOCAL = "issue 574: the non-indexed ForEach body marks its third parameter, the worker local, as the iteration index";
    private const string RECURSING_BODY = "issue 574: the recursive body access is marked even though one iteration can call it with another iteration's index";
    private const string NESTED_LOOP = "issue 574: the inner loop reuses an execution across overlapping outer iterations and its mark suppresses their same-index pair";
    private const string RECURSIVE_LOOP = "issue 574: a recursively started loop shares the execution and mark of the original loop, suppressing their same-index pair";
    private const string REDUCED_EXTENSION = "issue 575: a reduced extension method group loses the marked array write through its bound receiver";

    private static readonly PairDifference[] Wider =
    [
        new("window-at-1@body", "aa", OFFSET),
        new("memory-at-1@body", "aa", OFFSET),
        new("cut-at-i@body", "aa", CUT_AT_INDEX),
        new("cut-at-i-cell-1@body", "aa", CUT_AT_INDEX),
        new("narrowed@body", "aa", NARROWED),
        new("start-field@body", "aa", SYMBOLIC_OFFSET),
        new("direct@callee", "aa", CALLEE),
        new("window-at-0@callee", "aa", CALLEE),
        new("window-at-1@callee", "aa", CALLEE),
        new("memory-at-1@callee", "aa", CALLEE),
        new("cut-at-i@callee", "aa", CALLEE),
        new("cut-at-i-cell-1@callee", "aa", CALLEE),
        new("widened@callee", "aa", CALLEE),
        new("narrowed@callee", "aa", CALLEE_NARROWED),
        new("direct@callee-field", "aa", CALLEE),
        new("window-at-0@callee-field", "aa", CALLEE),
        new("window-at-1@callee-field", "aa", CALLEE),
        new("memory-at-1@callee-field", "aa", CALLEE),
        new("cut-at-i@callee-field", "aa", CALLEE),
        new("cut-at-i-cell-1@callee-field", "aa", CALLEE),
        new("widened@callee-field", "aa", CALLEE),
        new("narrowed@callee-field", "aa", CALLEE_NARROWED),
        new("direct@callee-2", "aa", CALLEE),
        new("window-at-0@callee-2", "aa", CALLEE),
        new("window-at-1@callee-2", "aa", CALLEE),
        new("memory-at-1@callee-2", "aa", CALLEE),
        new("cut-at-i@callee-2", "aa", CALLEE),
        new("cut-at-i-cell-1@callee-2", "aa", CALLEE),
        new("widened@callee-2", "aa", CALLEE),
        new("narrowed@callee-2", "aa", CALLEE_NARROWED),
        new("direct@async-prefix", "aa", CALLEE),
        new("window-at-0@async-prefix", "aa", CALLEE),
        new("window-at-1@async-prefix", "aa", CALLEE),
        new("memory-at-1@async-prefix", "aa", CALLEE),
        new("cut-at-i@async-prefix", "aa", CALLEE),
        new("cut-at-i-cell-1@async-prefix", "aa", CALLEE),
        new("widened@async-prefix", "aa", CALLEE),
        new("narrowed@async-prefix", "aa", CALLEE_NARROWED),
        new("direct@async-tail", "aa", ASYNC_TAIL),
        new("window-at-0@async-tail", "aa", ASYNC_TAIL),
        new("window-at-1@async-tail", "aa", ASYNC_TAIL),
        new("memory-at-1@async-tail", "aa", ASYNC_TAIL),
        new("cut-at-i@async-tail", "aa", ASYNC_TAIL),
        new("cut-at-i-cell-1@async-tail", "aa", ASYNC_TAIL),
        new("widened@async-tail", "aa", ASYNC_TAIL),
        new("narrowed@async-tail", "aa", ASYNC_TAIL),
        new("constant-left@body", "aa", OFFSET),
        new("constant-left@callee", "aa", CALLEE),
        new("nested-sums@body", "aa", OFFSET),
        new("nested-sums@callee", "aa", CALLEE),
        new("twice@body", "aa", TWICE_INDEX),
        new("twice@callee", "aa", TWICE_INDEX),
        new("scaled@body", "aa", SCALED_INDEX),
        new("scaled@callee", "aa", SCALED_INDEX),
        new("through-call@body", "aa", THROUGH_CALL),
        new("through-call@callee", "aa", THROUGH_CALL),
        new("window-at-1@body/method-group", "aa", OFFSET),
        new("direct@callee/method-group", "aa", CALLEE),
        new("window-at-1@callee/method-group", "aa", CALLEE),
        new("window-at-1@body/foreach-indexed", "aa", OFFSET),
        new("direct@callee/foreach-indexed", "aa", CALLEE),
        new("window-at-1@callee/foreach-indexed", "aa", CALLEE),
        new("direct@async-prefix/method-group", "aa", CALLEE),
        new("negative-offset@body", "aa", OFFSET),
        new("caller-window-at-1", "aa", CALLEE),
        new("caller-window-at-i", "aa", CALLEE),
        new("caller-window-at-start", "aa", SYMBOLIC_OFFSET),
        new("callee-deep-marked", "aa", CALLEE),
        new("callee-deep-unmarked", "aa", ARGUMENT_DEPTH),
        new("sums-deep-marked", "aa", SUMS_INSIDE_DEPTH),
        new("sums-deep-unmarked", "aa", SUMS_OUTSIDE_DEPTH),
        new("pair-direct-window-at-1", "bb", OFFSET),
        new("pair-windows-at-0-and-1", "bb", OFFSET),
        new("pair-memories-at-0-and-1", "bb", OFFSET),
        new("pair-direct-in-body-and-callee", "ab", CALLEE),
        new("pair-direct-in-body-and-callee", "bb", CALLEE),
        new("pair-window-at-1-in-body-and-callee", "aa", OFFSET),
        new("pair-window-at-1-in-body-and-callee", "ab", OFFSET + "; " + CALLEE),
        new("pair-window-at-1-in-body-and-callee", "bb", CALLEE),
        new("pair-direct-and-callee-window-at-1", "bb", CALLEE),
        new("pair-direct-cut-at-i", "ab", CUT_AT_INDEX),
        new("pair-direct-cut-at-i", "bb", CUT_AT_INDEX),
        new("pair-memory-and-span-at-1", "aa", OFFSET),
        new("pair-memory-and-span-at-1", "ab", OFFSET),
        new("pair-memory-and-span-at-1", "bb", OFFSET),
        new("pair-callee-at-i-and-i-plus-1", "aa", CALLEE_WITNESS, "i | i"),
        new("pair-callee-and-async-prefix", "aa", CALLEE),
        new("pair-callee-and-async-prefix", "ab", CALLEE),
        new("pair-callee-and-async-prefix", "bb", CALLEE),
        new("pair-read-direct-write-window-at-1", "bb", OFFSET),
        new("pair-direct-negative-offset", "bb", OFFSET),
        new("pair-caller-window-and-direct", "bb", CALLEE),
        new("pair-converted-constant", "aa", OFFSET),
        new("body-of-two-targets", "ab", ALTERNATIVE_TARGETS),
        new("supplied-delegates", "aa", "issue 584: a delegate supplied as a parameter is absent from the shortcut's map of bodies to index parameters"),
        new("supplied-delegates", "ab", "issue 585: both delegate targets share the helper's spawn execution, so the analysis loses the order of the two calls"),
        new("supplied-delegates", "bb", "issue 584: the second delegate writes at a nonzero offset and is absent from the shortcut's map of bodies to index parameters")
    ];

    private static readonly PairDifference[] Missed =
    [
        new("local-finally-direct", "aa", FINALLY_LOCAL),
        new("foreach-local-direct", "aa", FOREACH_LOCAL),
        new("body-recursing-into-itself", "aa", RECURSING_BODY),
        new("nested-loops-direct", "aa", NESTED_LOOP),
        new("recursive-loop-direct", "aa", RECURSIVE_LOOP),
        new("pair-callee-at-i-and-i-plus-1", "aa", "issue 563: the final finding picks the unmarked i self-visit and omits the racing visits", "i | i+1")
    ];

    private static readonly Uncollected[] NotCollected =
    [
        new("extension-group-for", "a", REDUCED_EXTENSION),
        new("extension-group-foreach", "a", REDUCED_EXTENSION)
    ];

    private static readonly Lazy<BaseRecord> Base = new(() =>
        JsonSerializer.Deserialize<BaseRecord>(File.ReadAllText(RepositoryFiles.FindRepositoryFile(
            "plugins", "concurrency-hunter", "src", "ConcurrencyHunter.Core.Tests", "Engine", "IterationShortcutMatrixBase.json")))!);

    public static TheoryData<string> CellNames() => new(Cells.Keys);

    [Theory]
    [MemberData(nameof(CellNames))]
    public async Task Cell_answers_its_base_and_its_truth(string cell)
    {
        var fixture = Cells[cell];
        var answer = await fixture.Probe.AnalyzeAsync(new ProbeInputs());
        foreach (var marker in Markers(fixture.Probe.Source()))
        {
            var accesses = CellAccesses(answer, marker);
            if (NotCollected.Any(site => site.Cell == cell && site.Marker == marker.Name))
                Assert.True(accesses.Length == 0, $"Cell oracle: {cell} @{marker.Name} unexpectedly collected {string.Join(", ", accesses)}");
            else
                Assert.True(accesses.Any(access => access.StartsWith($"{OperationAt(fixture, marker.Name)} _cells.[", StringComparison.Ordinal)),
                            $"Cell oracle: {cell} @{marker.Name} collected no {OperationAt(fixture, marker.Name)} on an array cell");
        }

        var pairs = FindingPairs(answer);
        AssertSet($"Cell oracle: {cell} base pairs", Base.Value.BaseAnswers[cell], pairs);
        AssertDifferences(cell, "pairs", Truth(fixture), pairs);

        var witnessTruth = WitnessTruth(cell);
        if (witnessTruth.Length == 0)
            return;

        var witnesses = await FinalWitnesses(cell, fixture);
        Assert.True(Base.Value.FinalWitnesses[cell].SequenceEqual(witnesses),
                    $"Cell oracle: {cell} final witnesses changed to {string.Join(", ", witnesses.Select(witness => witness.Pair))}");
        AssertDifferences(cell, "final witnesses", witnessTruth.Select(visits => WithVisits("aa", visits)),
                          witnesses.Select(witness => WithVisits("aa", witness.Visits)), withVisits: true);
    }

    private static void AssertDifferences(string cell, string subject, IEnumerable<string> truth, IEnumerable<string> actual,
                                          bool withVisits = false)
    {
        AssertSet($"Cell oracle: {cell} wider {subject}", Differences(Wider, cell, withVisits), actual.Except(truth, StringComparer.Ordinal));
        AssertSet($"Cell oracle: {cell} missed {subject}", Differences(Missed, cell, withVisits), truth.Except(actual, StringComparer.Ordinal));
    }

    private static IEnumerable<string> Differences(PairDifference[] entries, string cell, bool withVisits) =>
        entries.Where(entry => entry.Cell == cell && (entry.Visits is not null) == withVisits)
               .Select(entry => entry.Visits is { } visits ? WithVisits(entry.Pair, visits) : entry.Pair);

    private static string WithVisits(string pair, string visits) => $"{pair} ({visits})";

    [Theory]
    [MemberData(nameof(CellNames))]
    public void Marked_access_has_its_base_mark(string cell)
    {
        var fixture = Cells[cell];
        var run = Analyze(EngineSource(fixture));
        var marks = Marks(run, fixture);
        Assert.True(Base.Value.BaseMarks[cell].SequenceEqual(marks),
                    $"Mark oracle: {cell} marks changed to {string.Join(", ", marks.Select(MarkKey))}");

        if (cell is not ("callee-deep-marked" or "callee-deep-unmarked" or "sums-deep-marked" or "sums-deep-unmarked"))
            return;

        var accesses = MarkedAccesses(run, fixture);
        Assert.True(accesses.Length == 1, $"Mark oracle: {cell} should collect one marked cell access");
        var access = accesses[0];
        var iteration = IterationIdentity(cell, run, access);
        var containsIteration = access.SelectorTerm?.Variables.Contains(iteration, StringComparer.Ordinal) ?? false;
        Assert.True(containsIteration == cell.EndsWith("-marked", StringComparison.Ordinal),
                    $"Mark oracle: {cell} bound term {TermText(access.SelectorTerm)} at depth boundary for {iteration}");
    }

    [Fact]
    public void Two_visits_of_one_site_on_the_base() => AssertFolded(TWO_VISITS);

    [Fact]
    public void Two_runs_on_the_base() => AssertFolded(TWO_RUNS);

    [Fact]
    public void Body_reused_by_a_call_on_the_base() => AssertFolded(REUSED_BODY);

    private static void AssertFolded(string cell)
    {
        var actual = Folded(Cells[cell]);
        var expected = Base.Value.Folded[cell];
        Assert.True(expected.Accesses.SequenceEqual(actual.Accesses),
                    $"Mark oracle: {cell} folded visits changed to {string.Join(", ", actual.Accesses.Select(MarkKey))}");
        Assert.True(expected.Pairs.SequenceEqual(actual.Pairs),
                    $"Cell oracle: {cell} folded pairs changed to {string.Join(", ", actual.Pairs.Select(WitnessKey))}");
    }

    [Fact]
    public void Every_listed_cell_exists_and_every_axis_value_occurs()
    {
        Assert.True(Cells.Count == 127 && Cells.Keys.All(cell => cell.Length <= 50),
                    "Cell oracle: expected 127 cells with names at most 50 characters long");
        AssertSet("Cell oracle: base answer inventory", Cells.Keys, Base.Value.BaseAnswers.Keys);
        AssertSet("Mark oracle: base mark inventory", Cells.Keys, Base.Value.BaseMarks.Keys);
        var witnessCells = Cells.Keys.Where(cell => WitnessTruth(cell).Length != 0).ToArray();
        AssertSet("Cell oracle: final witness inventory", witnessCells, Base.Value.FinalWitnesses.Keys);
        AssertSet("Cell oracle: folded witness inventory", witnessCells, Base.Value.Folded.Keys);

        foreach (var entry in Wider.Concat(Missed))
            Assert.True(Cells.ContainsKey(entry.Cell) && entry.Pair is "aa" or "ab" or "bb" &&
                        (entry.Visits is null || entry.Pair == "aa" && witnessCells.Contains(entry.Cell, StringComparer.Ordinal)) &&
                        !string.IsNullOrWhiteSpace(entry.Reason), $"Cell oracle: invalid difference {entry}");
        foreach (var entry in NotCollected)
            Assert.True(Cells.TryGetValue(entry.Cell, out var cell) && Markers(cell.Probe.Source()).Any(marker => marker.Name == entry.Marker) &&
                        !string.IsNullOrWhiteSpace(entry.Reason), $"Cell oracle: invalid uncollected site {entry}");
        Assert.True(Wider.Select(entry => (entry.Cell, entry.Pair, entry.Visits)).Distinct().Count() == Wider.Length &&
                    Missed.Select(entry => (entry.Cell, entry.Pair, entry.Visits)).Distinct().Count() == Missed.Length &&
                    NotCollected.Select(entry => (entry.Cell, entry.Marker)).Distinct().Count() == NotCollected.Length,
                    "Cell oracle: a listed difference or uncollected marker repeats");

        var axes = Cells.Values.Select(cell => cell.Axes).OfType<Axes>().ToArray();
        AssertSet("Cell oracle: form axis", Forms.Select(form => form.Name), axes.Select(axis => axis.Form).Distinct(StringComparer.Ordinal));
        AssertSet("Cell oracle: route axis", Routes, axes.Select(axis => axis.Route).Distinct(StringComparer.Ordinal));
        AssertSet("Cell oracle: body axis", ["lambda", METHOD_GROUP], axes.Select(axis => axis.Body).Distinct(StringComparer.Ordinal));
        AssertSet("Cell oracle: loop axis", ["for", FOREACH_INDEXED], axes.Select(axis => axis.Loop).Distinct(StringComparer.Ordinal));
    }

    private static void AssertSet(string claim, IEnumerable<string> expected, IEnumerable<string> actual)
    {
        var expectedItems = expected.Order(StringComparer.Ordinal).ToArray();
        var actualItems = actual.Order(StringComparer.Ordinal).ToArray();
        Assert.True(expectedItems.SequenceEqual(actualItems),
                    $"{claim}. Expected [{string.Join(", ", expectedItems)}], observed [{string.Join(", ", actualItems)}]");
    }
}

