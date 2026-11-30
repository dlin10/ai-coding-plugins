using ConcurrencyHunter.Analysis;

namespace ConcurrencyHunter.Core.Tests.Engine;

public sealed partial class WindowFieldProbeTests
{
    private const string REGISTRY = "di:Registry@Singleton";
    private const string CELLS = "Registry._cells";
    private const string OTHER = "Registry._other";
    private const string CELL_WRITE = "_window.Span[0] = 1;";
    private const string SET_CELL = "_cells[0] = 2;";
    private const string WRITE_WINDOW = "static void Write(Memory<int> m, int i) => m.Span[i] = 1;";
    private const string FILL = "Registry.Fill";
    private const string SET = "Registry.Set";
    private const string STORE_CELLS = "Store.Cells";
    private const string DEEP = "_deep.N.N.N.N.N.N";
    private static readonly string[] DeepFields = ["Registry._deep", "D1.N", "D2.N", "D3.N", "D4.N", "D5.N", "D6.N"];
    private const string DEEP_CHAIN_TYPES = """
        public struct D1 { public D2 N; }
        public struct D2 { public D3 N; }
        public struct D3 { public D4 N; }
        public struct D4 { public D5 N; }
        public struct D5 { public D6 N; }
        public struct D6 { public D7 N; }
        public struct D7 { public D8 N; public int[] Cells; public Memory<int> Window; }
        """;
    private const string DEEP_TYPES = DEEP_CHAIN_TYPES + "\npublic struct D8 { public int[] Cells; public Memory<int> Window; }";
    private const string DEEP_STORE_TYPES = DEEP_CHAIN_TYPES + "\npublic struct D8 { public int Count; }";
    private const string LOOKALIKE_MEMORY = """
        namespace System
        {
            public sealed class Memory<T>
            {
                private readonly T[] _array;
                public Memory(T[] array) => _array = array;
                public Span<T> Span => _array;
            }
        }
        """;

    private enum Route { None, Direct, Callee, Either }

    // A target names the Set-side holder of the same array. It keeps this oracle independent of generated region IDs.
    private sealed record AccessTruth(string Site, AccessOperation Operation, string Region, string[] StorageFields, int Cell,
                                      string Selector, string Target, string? Feed, bool SeparateHolder)
    {
        public string[] Path => [.. StorageFields.Take(Cell).Select(FieldName), Selector,
                                 .. StorageFields.Skip(Cell).Select(FieldName)];
    }

    private sealed record FieldProbe(HostedServiceProbe Probe, string[] Truth, AccessTruth[] Accesses, Route Route,
                                     bool NeedsTie = false, string[]? AlternateTruth = null, string? MatchSetAtSite = null,
                                     string? RecordedWindowSite = null, bool MatchPairBySites = false);

    private static readonly Dictionary<string, FieldProbe> Probes = new(StringComparer.Ordinal)
    {
        ["field-conversion"] = new(Window("_cells", CELL_WRITE),
            [Pair("_cells.[0]")], [CellOf()], Route.Direct),
        ["field-as-memory"] = new(Window("_cells.AsMemory()", CELL_WRITE),
            [Pair("_cells.[0]")], [CellOf()], Route.Direct),
        ["field-memory-ctor"] = new(Window("new Memory<int>(_cells)", CELL_WRITE),
            [Pair("_cells.[0]")], [CellOf()], Route.Direct),
        ["field-read-only-read"] = new(ReadOnlyWindow("_ = _view.Span[0];"),
            [Pair("_cells.[0]", AccessOperation.Read)], [CellOf(operation: AccessOperation.Read)], Route.Direct),
        ["field-other-cell"] = new(Window("_cells", "_window.Span[1] = 1;"),
            [], [CellOf(selector: "[1]")], Route.Direct),
        ["field-local-slice"] = new(Window("_cells", "_window.Span.Slice(1)[0] = 1;", "_cells[1] = 2;"),
            [Pair("_cells.[1]")], [CellOf(selector: "[1]")], Route.Direct),
        ["field-handed-to-a-callee"] = new(Window("_cells", "Write(_window, 0);", helpers: WRITE_WINDOW),
            [Pair("_cells.[0]", site: "Registry.Write")], [CellOf(site: "Registry.Write")], Route.Callee),
        ["field-of-a-per-call-object"] = new(PerCallWriter("new Writer(_cells).Write();", """
                private readonly Memory<int> _window;
                public Writer(int[] array) => _window = array;
                public void Write() => _window.Span[0] = 1;
                """),
            [Pair("_cells.[0]", site: "Writer.Write")], [CellOf(site: "Writer.Write")], Route.Direct, NeedsTie: true),
        ["field-of-another-object"] = new(StoreWindow(CELL_WRITE),
            [Pair("Cells.[0]")],
            [CellOf(STORE_CELLS, region: "di:Store@Singleton")], Route.Direct, NeedsTie: true),
        ["field-of-a-nested-holder"] = new(Registry("""
                private struct Box { public int[] Cells; }
                private Box _box;
                private readonly Memory<int> _window;
                public Registry()
                {
                    _box.Cells = new int[4];
                    _window = _box.Cells;
                }
                """, CELL_WRITE, "_box.Cells[0] = 2;"),
            [Pair("_box.Cells.[0]")],
            [CellOf("Registry.Box.Cells", fields: ["Registry._box", "Registry.Box.Cells"])], Route.Direct, NeedsTie: true),
        ["field-static"] = new(Registry("""
                private static readonly int[] Cells = new int[4];
                private static readonly Memory<int> Window = Cells;
                """, "Window.Span[0] = 1;", "Cells[0] = 2;"),
            [Pair("Cells.[0]")], [CellOf("Registry.Cells", region: "static:Registry")], Route.Direct),
        ["field-over-its-own-array"] = new(Registry("""
                private readonly Memory<int> _window;
                public Registry() => _window = new int[4];
                """, CELL_WRITE, "_window.Span[0] = 2;"),
            [Pair("_window.[0]")], [CellOf("Registry._window")], Route.None),
        ["field-of-two-arrays"] = new(Window("Environment.TickCount > 0 ? _cells : _other", CELL_WRITE,
                "_cells[0] = 2; _other[0] = 2;", extraFields: "private readonly int[] _other = new int[4];"),
            [Pair("_cells.[0]"), Pair("_other.[0]")], [CellOf(), CellOf(OTHER)], Route.Direct),
        ["field-with-a-start"] = new(Window("_cells.AsMemory(1, 2)", CELL_WRITE, "_cells[1] = 2;"),
            [Pair("_cells.[1]")], [CellOf(selector: "[1]")], Route.None),
        ["callee-of-another-object"] = new(StoreWindow("Write(_window, 0);", WRITE_WINDOW),
            [Pair("Cells.[0]", site: "Registry.Write")],
            [CellOf(STORE_CELLS, site: "Registry.Write", region: "di:Store@Singleton")], Route.Callee, NeedsTie: true),
        ["callee-of-two-arrays"] = new(Window("Environment.TickCount > 0 ? _cells : _other", "Write(_window, 0);",
                "_cells[0] = 2; _other[0] = 2;", WRITE_WINDOW, "private readonly int[] _other = new int[4];"),
            [Pair("_cells.[0]", site: "Registry.Write"), Pair("_other.[0]", site: "Registry.Write")],
            [CellOf(site: "Registry.Write"), CellOf(OTHER, site: "Registry.Write")], Route.Callee),
        ["field-first-holder-wider"] = new(FirstHolderWider(CELL_WRITE),
            [Pair("_either.[0]")], [CellOf("Registry._either", target: "_cells")], Route.Direct),
        ["field-window-tie"] = new(Registry("""
                private readonly Memory<int> _a;
                private readonly Memory<int> _b;
                public Registry()
                {
                    _a = new int[4];
                    _b = _a;
                }
                """, "_b.Span[0] = 1;", "_a.Span[0] = 2;"),
            [Pair("_a.[0]")], [CellOf("Registry._b", target: "_a")], Route.None,
            AlternateTruth: [Pair("_b.[0]")]),
        ["field-read-feeds-a-write"] = new(Window("_cells", """
                _window.Span[0] =
                    /* feed */ _window.Span[0] + 1;
                """),
            [Pair("_cells.[0]", AccessOperation.ReadModifyWrite)],
            [CellOf(operation: AccessOperation.ReadModifyWrite, feed: "_window.Span[0]")], Route.Direct),
        ["field-read-other-cell"] = new(Window("_cells", "_window.Span[0] = _window.Span[1];", "_cells[1] = 2;"),
            [Pair("_cells.[1]", AccessOperation.Read)],
            [CellOf(), CellOf(selector: "[1]", operation: AccessOperation.Read)], Route.Direct),
        ["callee-read-feeds-a-write"] = new(Window("_cells", "Bump(_window, 0);", helpers: """
                static void Bump(Memory<int> m, int i) =>
                    m.Span[i] =
                        /* feed */ m.Span[i] + 1;
                """),
            [Pair("_cells.[0]", AccessOperation.ReadModifyWrite, "Registry.Bump")],
            [CellOf(site: "Registry.Bump", operation: AccessOperation.ReadModifyWrite, feed: "m.Span[i]")], Route.Callee),
        ["mixed-read-feeds-a-write"] = new(Window("_cells", """
                _window.Span[0] =
                    /* feed */ _cells[0] + 1;
                """),
            [Pair("_cells.[0]", AccessOperation.ReadModifyWrite)],
            [CellOf(operation: AccessOperation.ReadModifyWrite, feed: "_cells[0]")], Route.Direct),
        ["callee-first-holder-wider"] = new(FirstHolderWider("Write(_window, 0);", WRITE_WINDOW),
            [Pair("_either.[0]", site: "Registry.Write")],
            [CellOf("Registry._either", site: "Registry.Write", target: "_cells")], Route.Callee),
        ["field-struct-cell-member"] = new(StructCell("_window.Span[0].Count = 1;"),
            [Pair("_counters.Count.[0]")],
            [CellOf("Registry._counters", fields: ["Registry._counters", "Counter.Count"], cell: 1)], Route.None),
        ["field-struct-member-window-first"] = new(StructCell("_window.Span[0].Count = 1;", windowFirst: true),
            [Pair("_counters.Count.[0]")],
            [CellOf("Registry._counters", fields: ["Registry._counters", "Counter.Count"], cell: 1)], Route.None),
        ["callee-struct-cell-member"] = new(StructCell("Touch(_window, 0);",
                "static void Touch(Memory<Counter> m, int i) => m.Span[i].Count = 1;"),
            [Pair("_counters.Count.[0]", site: "Registry.Touch")],
            [CellOf("Registry._counters", site: "Registry.Touch", fields: ["Registry._counters", "Counter.Count"], cell: 1)],
            Route.None),
        ["callee-of-a-per-call-object"] = new(PerCallWriter("new Writer(_cells).Run();", """
                private readonly Memory<int> _window;
                public Writer(int[] array) => _window = array;
                public void Run() => Write(_window, 0);
                static void Write(Memory<int> m, int i) => m.Span[i] = 1;
                """),
            [Pair("_cells.[0]", site: "Writer.Write")], [CellOf(site: "Writer.Write")], Route.Callee, NeedsTie: true),
        ["callee-array-of-a-per-call-object"] = new(PerCallWriter("new Writer(_cells).Run();", """
                private readonly int[] _array;
                public Writer(int[] array) => _array = array;
                public void Run() => Write(_array, 0);
                static void Write(int[] a, int i) => a[i] = 1;
                """),
            [Pair("_cells.[0]", site: "Writer.Write")],
            [CellOf("Writer._array", site: "Writer.Write", region: "alloc:Registry.Fill()#Writer", target: "_cells", separateHolder: true)],
            Route.None, AlternateTruth: [Pair("_array.[0]", site: "Writer.Write")]),
        ["field-effect-keeps-its-place"] = new(Window("_cells", "_window.Span.CopyTo(_copy);",
                extraFields: "private readonly int[] _copy = new int[4];"),
            [Pair("_cells.[0]", AccessOperation.Read)],
            [CellOf(operation: AccessOperation.Read, selector: "[0]"), CellOf(operation: AccessOperation.Read, selector: "[1]"),
             CellOf(operation: AccessOperation.Read, selector: "[2]"), CellOf(operation: AccessOperation.Read, selector: "[3]")],
            Route.None),
        ["field-array-past-the-depth-bound"] = new(DeepArray(DEEP + ".N", CELL_WRITE),
            [], [], Route.None, MatchSetAtSite: FILL),
        ["field-window-past-the-depth-bound"] = new(DeepWindow(DEEP + ".N.Window", DEEP + ".N.Window.Span[0] = 1;"),
            [Pair("_cells.[0]")], [CellOf()], Route.None),
        ["callee-array-past-the-depth-bound"] = new(DeepArray(DEEP + ".N", "Write(_window, 0);", WRITE_WINDOW),
            [], [], Route.None, MatchSetAtSite: "Registry.Write"),
        ["callee-window-past-the-depth-bound"] = new(DeepWindow(DEEP + ".N.Window", $"Write({DEEP}.N.Window, 0);", WRITE_WINDOW),
            [Pair("_cells.[0]", site: "Registry.Write")], [CellOf(site: "Registry.Write")], Route.None),
        ["field-array-at-the-depth-bound"] = new(DeepArray(DEEP, CELL_WRITE),
            [Pair(DEEP + ".Cells.[0]")], [CellOf(fields: [.. DeepFields, "D7.Cells"])], Route.Direct, NeedsTie: true),
        ["field-window-at-the-depth-bound"] = new(DeepWindow(DEEP + ".Window", DEEP + ".Window.Span[0] = 1;"),
            [Pair("_cells.[0]")], [CellOf()], Route.Direct),
        ["field-ref-local"] = new(Window("_cells", "ref int c = ref _window.Span[0]; c = 1;"),
            [Pair("_cells.[0]")], [CellOf()], Route.Either),
        ["field-ref-cell-argument"] = new(Window("_cells", "Put(ref _window.Span[0]);",
                helpers: "static void Put(ref int c) => c = 1;"),
            [Pair("_cells.[0]", site: "Registry.Put")], [CellOf(site: "Registry.Put")], Route.Either),
        ["field-ref-return"] = new(Window("_cells", "At(0) = 1;", helpers: "ref int At(int i) => ref _window.Span[i];"),
            [Pair("_cells.[0]")], [CellOf()], Route.Either),
        ["field-ref-iteration"] = new(Window("_cells", "foreach (ref int c in _window.Span) c = 1;"),
            [Pair("_cells.[0]")], [CellOf(selector: "[?]")], Route.Either),
        ["field-conditional-ref"] = new(Window("_cells", """
                ref int c = ref (Environment.TickCount > 0 ? ref _window.Span[0] : ref _other[0]);
                c = 1;
                """, "_cells[0] = 2; _other[0] = 2;", extraFields: "private readonly int[] _other = new int[4];"),
            [Pair("_cells.[0]"), Pair("_other.[0]")], [CellOf(), CellOf(OTHER)], Route.Either),
        ["field-ref-readonly-local"] = new(ReadOnlyWindow("ref readonly int c = ref _view.Span[0]; _ = c;"),
            [Pair("_cells.[0]", AccessOperation.Read)], [CellOf(operation: AccessOperation.Read)], Route.Either),
        ["field-in-cell-argument"] = new(ReadOnlyWindow("Peek(in _view.Span[0]);", "static int Peek(in int c) => c;"),
            [Pair("_cells.[0]", AccessOperation.Read, "Registry.Peek")],
            [CellOf(site: "Registry.Peek", operation: AccessOperation.Read)], Route.Either),
        ["field-ref-readonly-return"] = new(ReadOnlyWindow("_ = At(0);", "ref readonly int At(int i) => ref _view.Span[i];"),
            [Pair("_cells.[0]", AccessOperation.Read)], [CellOf(operation: AccessOperation.Read)], Route.Either),
        ["field-ref-readonly-iteration"] = new(ReadOnlyWindow("var sum = 0; foreach (ref readonly int c in _view.Span) sum += c; _ = sum;"),
            [Pair("_cells.[0]", AccessOperation.Read)], [CellOf(selector: "[?]", operation: AccessOperation.Read)], Route.Either),
        ["field-alias-beside-a-deep-write"] = new(AliasBesideDeepWrite(CELL_WRITE),
            [], [], Route.None, MatchSetAtSite: FILL, MatchPairBySites: true),
        ["callee-alias-beside-a-deep-write"] = new(AliasBesideDeepWrite("Write(_window, 0);", WRITE_WINDOW),
            [], [], Route.None, MatchSetAtSite: "Registry.Write", MatchPairBySites: true),
        ["field-holder-beside-a-deep-field"] = new(HolderBesideDeepField(CELL_WRITE),
            [], [], Route.None, RecordedWindowSite: FILL),
        ["callee-holder-beside-a-deep-field"] = new(HolderBesideDeepField("Write(_window, 0);", WRITE_WINDOW),
            [], [], Route.None, RecordedWindowSite: "Registry.Write"),
    };

    private static AccessTruth CellOf(string holder = CELLS, string selector = "[0]", string site = FILL,
                                      AccessOperation operation = AccessOperation.Write, string region = REGISTRY,
                                      string[]? fields = null, int? cell = null, string? target = null, string? feed = null,
                                      bool separateHolder = false)
    {
        fields ??= [holder];
        var cellAt = cell ?? fields.Length;
        return new AccessTruth(site, operation, region, fields, cellAt, selector,
                               target ?? string.Join(".", fields.Take(cellAt).Select(FieldName)), feed, separateHolder);
    }

    private static string Pair(string resource, AccessOperation operation = AccessOperation.Write, string site = FILL)
    {
        var rule = operation == AccessOperation.ReadModifyWrite ? "DCA1002" : "DCA1001";
        return $"{rule} unprotected {resource}: " +
               string.Join(" | ", new[] { $"{operation} {site}", $"Write {SET}" }.Order(StringComparer.Ordinal));
    }

    private static string FieldName(string field) => field[(field.LastIndexOf('.') + 1)..];

    private static HostedServiceProbe Registry(string members, string fill, string set = SET_CELL, string helpers = "",
                                               string types = "", string registrations = "") => new("Registry", $$"""
        {{types}}
        public sealed class Registry
        {
            {{members}}
            public void Fill() { {{fill}} }
            public void Set() { {{set}} }
            {{helpers}}
        }
        """, "_registry.Fill();", "_registry.Set();", registrations);

    private static HostedServiceProbe Window(string from, string fill, string set = SET_CELL, string helpers = "",
                                             string extraFields = "") => Registry($$"""
        private readonly int[] _cells = new int[4];
        {{extraFields}}
        private readonly Memory<int> _window;
        public Registry() => _window = {{from}};
        """, fill, set, helpers);

    private static HostedServiceProbe ReadOnlyWindow(string fill, string helpers = "") => Registry("""
        private readonly int[] _cells = new int[4];
        private readonly ReadOnlyMemory<int> _view;
        public Registry() => _view = _cells;
        """, fill, helpers: helpers);

    private static HostedServiceProbe StoreWindow(string fill, string helpers = "") => Registry("""
        private readonly Store _store;
        private readonly Memory<int> _window;
        public Registry(Store store)
        {
            _store = store;
            _window = store.Cells;
        }
        """, fill, "_store.Cells[0] = 2;", helpers,
        types: "public sealed class Store { public readonly int[] Cells = new int[4]; }",
        registrations: "services.AddSingleton<Store>();");

    private static HostedServiceProbe FirstHolderWider(string fill, string helpers = "") => Registry("""
        private readonly int[] _either;
        private readonly int[] _cells = new int[4];
        private readonly int[] _other = new int[4];
        private readonly Memory<int> _window;
        public Registry()
        {
            _either = Environment.TickCount > 0 ? _cells : _other;
            _window = _cells;
        }
        """, fill, helpers: helpers);

    private static HostedServiceProbe PerCallWriter(string fill, string writer) => Registry(
        "private readonly int[] _cells = new int[4];", fill, types: $$"""
        public sealed class Writer
        {
            {{writer}}
        }
        """);

    private static HostedServiceProbe StructCell(string fill, string helpers = "", bool windowFirst = false)
    {
        const string ARRAY = "private readonly Counter[] _counters = new Counter[4];";
        const string WINDOW = "private readonly Memory<Counter> _window;";
        var fields = windowFirst ? WINDOW + "\n" + ARRAY : ARRAY + "\n" + WINDOW;
        return Registry(fields + "\npublic Registry() => _window = _counters;", fill, "_counters[0].Count = 2;", helpers,
                        types: "public struct Counter { public int Count; }");
    }

    private static HostedServiceProbe DeepArray(string chain, string fill, string helpers = "") => Registry($$"""
        private D1 _deep;
        private readonly Memory<int> _window;
        public Registry()
        {
            {{chain}}.Cells = new int[4];
            _window = {{chain}}.Cells;
        }
        """, fill, $"{chain}.Cells[0] = 2;", helpers, types: DEEP_TYPES);

    private static HostedServiceProbe DeepWindow(string field, string fill, string helpers = "") => Registry($$"""
        private readonly int[] _cells = new int[4];
        private D1 _deep;
        public Registry() => {{field}} = _cells;
        """, fill, helpers: helpers, types: DEEP_TYPES);

    private static HostedServiceProbe AliasBesideDeepWrite(string fill, string? helpers = null) => Registry($$"""
        private readonly int[] _cells = new int[4];
        private readonly Memory<int> _window;
        private D1 _deep;
        public Registry()
        {
            {{DEEP}}.N.Cells = _cells;
            _window = _cells;
        }
        """, "_ = new Alias(_cells); " + fill, $"{DEEP}.N.Cells[0] = 2;", helpers ?? string.Empty, types: DEEP_TYPES + "\n" + """
        public sealed class Alias
        {
            private readonly int[] _alias;
            public Alias(int[] cells) => _alias = cells;
        }
        """);

    private static HostedServiceProbe HolderBesideDeepField(string fill, string? helpers = null) => Registry("""
        private readonly Store _store;
        private readonly Memory<int> _window;
        public Registry(Store store)
        {
            _store = store;
            _window = store.Cells;
        }
        """, fill, "_store.Set();", helpers ?? string.Empty, types: DEEP_STORE_TYPES + "\n" + $$"""
        public sealed class Store
        {
            public readonly int[] Cells = new int[4];
            private D1 _deep;
            public void Set() => {{DEEP}}.N.Count = 2;
        }
        """, registrations: "services.AddSingleton<Store>();");

    private static HostedServiceProbe LookalikeWindow(string type, string types = "") => Registry($$"""
        private readonly int[] _cells = new int[4];
        private readonly {{type}} _window;
        public Registry() => _window = new {{type}}(_cells);
        """, CELL_WRITE, types: types);
}
