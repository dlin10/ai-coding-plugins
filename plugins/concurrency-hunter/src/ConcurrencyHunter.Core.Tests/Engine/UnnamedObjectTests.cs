using ConcurrencyHunter.Analysis;
using ConcurrencyHunter.Core.Tests.Fixtures;
using ConcurrencyHunter.Heap;
using ConcurrencyHunter.Ir;
using ConcurrencyHunter.Providers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace ConcurrencyHunter.Core.Tests.Engine;

/// <summary>A value that may be an unnamed object, an object the heap does not name: the result of an opaque call, a window that
/// starts inside its array, or what a value the heap names only in part reaches through fields, cells, captures, parameters, returns,
/// collections, keepers and tasks. Joined with an object the heap names, such a value is named only in part, and what the heap names
/// of it is not all it may be: a dispatch on it runs what a dispatch with no receiver runs besides the bodies of the receivers it names
/// (issue 607). A lock on it still proves the identity of its named part, as the base does, until issue 600. Each input is a whole
/// program whose <c>Fill</c> runs on the first hosted service and whose <c>Set</c> runs on the second, answered in all three fold
/// orders. Where a race is real, the comment of its list says why in .NET.</summary>
public sealed class UnnamedObjectTests
{
    private const string LOCKS = "private readonly object _gate = new object();\nprivate int _x;\npublic void Fill() { lock (_gate) { _x = 1; } }\n";

    private const string CUT = """
        private readonly object[] _a = new object[2];
        private readonly object[] _b = new object[2];
        private Span<object> Cut(bool useA) => useA ? _a.AsSpan() : new Memory<object>(_b, 1, 1).Span;

        """;

    private const string PICK = """
        private readonly IWork[] _q = new IWork[2];
        private readonly IWork[] _v = new IWork[2];
        private readonly Box _box = new Box();
        private Span<IWork> Pick(bool useQ) => useQ ? _q.AsSpan() : new Memory<IWork>(_v, 1, 1).Span;
        public void Fill() => _box.Value = 1;

        """;

    private const string TASKS = """
        private readonly Task<IWork>[] _tq = new Task<IWork>[2];
        private readonly Task<IWork>[] _tv = new Task<IWork>[2];
        private Span<Task<IWork>> PickTask(bool useQ) => useQ ? _tq.AsSpan() : new Memory<Task<IWork>>(_tv, 1, 1).Span;

        """;

    private const string HOLDERS = """
        private readonly Holder[] _hq = new Holder[2];
        private readonly Holder[] _hv = new Holder[2];
        private readonly Box _box = new Box();
        private Span<Holder> PickHolder(bool useQ) => useQ ? _hq.AsSpan() : new Memory<Holder>(_hv, 1, 1).Span;
        public void Fill() => _box.Value = 1;
        public Registry() { _hq[0] = new Holder { Slot = new Slot { Work = new Quiet() } }; _hv[1] = new Holder { Slot = new Slot { Work = new Loud() } }; }

        """;

    private const string SLOT_HOLDER = "public struct Slot { public IWork Work; }\npublic sealed class Holder { public Slot Slot; }";

    private const string ODD = "(Environment.TickCount & 1) == 1";

    private const string X_RACE = "DCA1003 _x on di:Registry@Singleton Write Registry.Fill() | Write Registry.Set()";
    private const string GUARD_RACE = "DCA1003 _x on di:Registry@Singleton Write Registry.Fill() | Write Registry.Guard(object)";
    private const string PROVIDER_UNKNOWN = "DCA1001 Value on alloc:Registry..ctor(IServiceProvider)#Box Write Registry.Fill() | UnknownEffect Registry.Set()";
    private const string ALIAS_RACE = "DCA1003 _alias on di:Registry@Singleton Read Registry.Set() | Write Registry.Set()";
    private const string USE = "public interface IUse { void Do(Action action); }\npublic sealed class Ignore : IUse { public void Do(Action action) { } }\n";
    private const string PROVIDER = """
        private readonly Box _box = new Box();
        private readonly IServiceProvider _provider;
        public Registry(IServiceProvider provider) => _provider = provider;
        public void Fill() => _box.Value = 1;

        """;
    private const string AWAITED_UNKNOWN = "DCA1001 Value on alloc:Registry..ctor()#Box Write Registry.Fill() | UnknownEffect Registry.SetAsync()";
    private const string BOX_UNKNOWN = "DCA1001 Value on alloc:Registry..ctor()#Box Write Registry.Fill() | UnknownEffect Registry.Set()";
    private const string BOX_CALL = "DCA1001 Value on alloc:Registry..ctor()#Box UnknownEffect Registry.Call(IWork) | Write Registry.Fill()";
    private const string BOX_LOUD = "DCA1001 Value on alloc:Registry..ctor()#Box Write Loud.Run(Box) | Write Registry.Fill()";
    private const string BOX_PICK = "DCA1001 Value on alloc:Registry..ctor()#Box Write Registry.Fill() | UnknownEffect Registry.PickBox(bool)";

    private const string MODELS = """
        {"schemaVersion":1,"assemblies":["Stash"],"models":[
          {"member":"M:Stash.Store.Fill``1(``0[],``0)","effects":{"array":["writes-cells"]},"stores":{"array":["arg:value"]}},
          {"member":"M:Stash.Holder.#ctor","effects":{}},
          {"member":"M:Stash.Holder.set_Kept(System.Object)","effects":{},"keeps":{"this":["arg:value"]}},
          {"member":"M:Stash.Holder.get_Kept","effects":{},"result":"[kept:this]"},
          {"member":"M:Stash.Cache.Set(Stash.Holder,System.Object)","effects":{},"keeps":{"cache":["arg:value"]}},
          {"member":"M:Stash.Cache.TryGet(Stash.Holder,System.Object@)","effects":{},"outputs":{"value":"[kept:cache]"}},
          {"member":"M:Stash.Runner.Run``1(System.Func{System.Threading.Tasks.Task{``0}})","effects":{},"fates":{"work":{"fate":"invoke-now"}},"result":"[returns:work]"},
          {"member":"M:Stash.Wrap.FromValue(System.Object)","effects":{},"result":"task([arg:value])"}
        ]}
        """;

    private static readonly Lazy<MetadataReference> Stash = new(() =>
    {
        var compilation = CSharpCompilation.Create("Stash", [CSharpSyntaxTree.ParseText("""
            namespace Stash;
            public static class Store { public static void Fill<T>(T[] array, T value) { } }
            public sealed class Holder { public object Kept { get => null!; set { } } }
            public static class Cache
            {
                public static void Set(Holder cache, object value) { }
                public static bool TryGet(Holder cache, out object value) { value = null!; return false; }
            }
            public static class Runner { public static System.Threading.Tasks.Task<T> Run<T>(System.Func<System.Threading.Tasks.Task<T>> work) => null!; }
            public static class Wrap { public static System.Threading.Tasks.Task<object> FromValue(object value) => null!; }
            public static class Pairs { public static System.Collections.Generic.KeyValuePair<int, object> Make(object value) => new(1, value); }
            """)], StubAssemblies.PlatformWithout([]), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var bytes = new MemoryStream();
        var emit = compilation.Emit(bytes);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
        return MetadataReference.CreateFromImage(bytes.ToArray());
    });

    /// <summary>Races the base lost on dispatches whose receiver the heap names only in part. In .NET the receiver is the <c>Loud</c> in
    /// the second cell of <c>_v</c> or one <c>Activator</c> makes, whose <c>Run</c> writes the box <c>Fill</c> writes.</summary>
    private static readonly string[] DispatchesInputs =
    ["dispatch-cell-partial", "dispatch-field-partial", "dispatch-param-partial", "delegate-field-partial", "dispatch-phi-opaque"];

    public static TheoryData<string> Dispatches() => new(DispatchesInputs);

    /// <summary>Races the base lost because the receiver reached the dispatch by a route the heap knows only in part: a ref local, an out
    /// argument, a struct copy, a copied collection, a dictionary's values, a list behind its interface, a task's result, a capture and an
    /// atomic exchange. In .NET the receiver is what <c>Pick(false)[0]</c> is, the <c>Loud</c> in the second cell of <c>_v</c>.</summary>
    private static readonly string[] RoutesInputs =
    ["dispatch-ref-local-field", "dispatch-ref-local-cell", "dispatch-out-local", "dispatch-struct-copy", "dispatch-collection-copy",
     "dispatch-collection-toarray", "dispatch-dictionary-values", "dispatch-interface-list", "dispatch-tcs-completion", "dispatch-async-return",
     "dispatch-task-fromresult", "dispatch-captured-store", "dispatch-atomic-exchange", "dispatch-ref-local-opaque"];

    public static TheoryData<string> Routes() => new(RoutesInputs);

    /// <summary>Races the base lost through a library a project model describes: a value it stores into an array's cells, a value a
    /// keeper keeps, and what a keeper's read and a modelled output give stored into a field. In .NET <c>Fill</c>, <c>Kept</c> and
    /// <c>TryGet</c> hand back what was put in, the <c>Loud</c>.</summary>
    private static readonly string[] LibraryRoutesInputs =
    ["dispatch-library-stored", "dispatch-library-kept", "dispatch-library-kept-stored", "dispatch-library-output-stored"];

    public static TheoryData<string> LibraryRoutes() => new(LibraryRoutesInputs);

    /// <summary>Races the base lost because the receiver reached the dispatch through a task, a call with no receiver or a modelled
    /// result: a task <c>Task.Run</c> and <c>Task.Factory.StartNew</c> start, a delegate and an interface call whose receiver an opaque
    /// call made, an async delegate a modelled call runs by its fate, a modelled output, a modelled task result and an async call awaited
    /// at once. In .NET each hands back the <c>Loud</c>.</summary>
    private static readonly string[] CompletionRoutesInputs =
    ["dispatch-task-run-sync", "dispatch-start-new-async", "dispatch-no-receiver-delegate", "dispatch-no-receiver-interface",
     "dispatch-fate-async-return", "dispatch-library-output", "dispatch-library-result-task", "dispatch-awaited-async"];

    public static TheoryData<string> CompletionRoutes() => new(CompletionRoutesInputs);

    /// <summary>Dispatches whose every receiver the heap names, answered as the base answers them: no finding, since the receiver is the
    /// <c>Quiet</c> in .NET.</summary>
    private static readonly string[] NamedReceiversInputs =
    ["dispatch-field-complete-control", "dispatch-param-complete-control", "dispatch-ref-local-field-control", "dispatch-ref-local-cell-control",
     "dispatch-out-local-control", "dispatch-struct-copy-control", "dispatch-collection-copy-control", "dispatch-collection-toarray-control",
     "dispatch-dictionary-values-control", "dispatch-interface-list-control", "dispatch-tcs-completion-control", "dispatch-async-return-control",
     "dispatch-task-fromresult-control", "dispatch-captured-store-control", "dispatch-atomic-exchange-control", "dispatch-library-stored-control",
     "dispatch-library-kept-control", "dispatch-task-run-sync-control", "dispatch-start-new-async-control",
     "dispatch-no-receiver-delegate-control", "dispatch-no-receiver-interface-control", "dispatch-fate-async-return-control",
     "dispatch-library-output-control", "dispatch-library-result-task-control", "dispatch-awaited-async-control",
     "dispatch-library-kept-stored-control", "dispatch-library-output-stored-control"];

    public static TheoryData<string> NamedReceivers() => new(NamedReceiversInputs);

    /// <summary>Races the base already found on dispatches, found as before: a receiver that is a window only and a fresh box a callee
    /// writes. Each race is real in .NET: <c>Loud.Run</c> writes the box, or the shared box is the one written.</summary>
    private static readonly string[] FoundBeforeInputs = ["dispatch-phi-window", "dispatch-window-only-control", "fresh-param-partial"];

    public static TheoryData<string> FoundBefore() => new(FoundBeforeInputs);

    /// <summary>A dictionary copied whole, or into a list of its pairs, whose values may be unnamed objects and whose keys are the
    /// <c>Quiet</c>. In .NET a key is the <c>Quiet</c>, so its <c>Run</c> writes nothing; a value is the <c>Loud</c> on one branch.</summary>
    private static readonly string[] DictionaryCopiesInputs =
    ["dispatch-dictionary-copy-keys", "dispatch-dictionary-copy-values", "dispatch-dictionary-pairs-keys", "dispatch-dictionary-pairs-values"];

    public static TheoryData<string> DictionaryCopies() => new(DictionaryCopiesInputs);

    /// <summary>A keeper an opaque call makes holds an unnamed object, and the keeper the read names, reached through two helpers, holds
    /// the <c>Quiet</c>. In .NET the read gives the <c>Quiet</c>, so no race; the read's keeper names no object only until the helpers are
    /// solved.</summary>
    private static readonly string[] KeepersResolvedLateInputs =
    ["dispatch-keeper-resolved-late", "dispatch-keeper-resolved-late-in-set", "dispatch-keeper-resolved-late-control"];

    public static TheoryData<string> KeepersResolvedLate() => new(KeepersResolvedLateInputs);

    /// <summary>The forms of a window that starts inside its array. In .NET each takes the <c>Loud</c> in the second cell of <c>_v</c>.</summary>
    private static readonly string[] WindowsWithAStartInputs =
    ["_v.AsSpan(1)", "_v.AsSpan(1, 1)", "_v.AsSpan().Slice(1)", "new Span<IWork>(_v, 1, 1)", "new Memory<IWork>(_v, 1, 1).Span",
     "_v.AsMemory().Slice(1).Span"];

    public static TheoryData<string> WindowsWithAStart() => new(WindowsWithAStartInputs);

    /// <summary>Races the base lost that reach the dispatch through one place of the mark each, as switching that place off alone showed: a
    /// variable a lambda captures, a static field, a task <c>WaitAsync</c> takes the completion of, a struct a field of an unnamed object
    /// holds, the awaiter and the result of a task, the task <c>Unwrap</c> gives, the value of a pair and a combined delegate. In .NET the
    /// receiver is the <c>Loud</c>: the one in the second cell of <c>_v</c> or of <c>_hv</c>, one <c>Activator</c> or reflection makes or
    /// <c>Pairs.Make</c> hands back, or <c>LoudRun</c> runs.</summary>
    private static readonly string[] PlacesInputs =
    ["dispatch-captured-variable", "dispatch-captured-variable-opaque", "dispatch-static-field", "dispatch-task-waitasync",
     "dispatch-struct-place", "dispatch-awaiter-result", "dispatch-task-result-local", "dispatch-unwrap", "dispatch-pair-value",
     "dispatch-combined-delegate"];

    public static TheoryData<string> Places() => new(PlacesInputs);

    /// <summary>The controls of <see cref="PlacesInputs"/>: the same programs with only the <c>Quiet</c>, answered as the base answers them, with
    /// no finding.</summary>
    private static readonly string[] PlacesControlsInputs =
    ["dispatch-captured-variable-control", "dispatch-static-field-control", "dispatch-task-waitasync-control", "dispatch-struct-place-control",
     "dispatch-awaiter-result-control", "dispatch-task-result-local-control", "dispatch-unwrap-control", "dispatch-pair-value-control",
     "dispatch-combined-delegate-control"];

    public static TheoryData<string> PlacesControls() => new(PlacesControlsInputs);

    /// <summary>The forms of a window over the whole of <c>_v</c>, which the heap reads as <c>_v</c> itself: the dispatch runs the <c>Loud</c>
    /// in its second cell, as the base runs it, and no dispatch with no receiver besides.</summary>
    private static readonly string[] WindowsOfAWholeArrayInputs = ["_v.AsSpan()", "_v.AsMemory().Span", "new Span<IWork>(_v)", "new Memory<IWork>(_v).Span"];

    public static TheoryData<string> WindowsOfAWholeArray() => new(WindowsOfAWholeArrayInputs);

    /// <summary>The lock inputs of issue 600, which a lock on a value named in part answers as the base does until that issue: the lock
    /// proves the identity of the part the heap names, so the races where the lock takes a spare and not <c>_gate</c> in .NET are still
    /// lost (the inputs whose answer is no finding although .NET runs a race: every input of the first group of issue 600 and
    /// lifted-two-callees-same), and the races the base finds are found. When issue 600 lands, these turn red the way it means.</summary>
    private static readonly string[] LocksAsBaseInputs =
    ["lock-issue", "lock-A3-analog", "lock-phi-opaque", "lock-field-partial", "lock-field-opaque", "lock-static-partial", "lock-cell-partial",
     "lock-field-array-partial", "lock-collection-partial", "lock-captured-partial", "lock-param-partial", "wrapper-partial",
     "semaphore-field-partial", "mayletgo-semaphore", "lifted-two-callees-same", "lifted-two-callees-other", "release-partial-monitor",
     "lock-issue-control-both", "lock-issue-control-window", "lock-phi-two-control", "lock-phi-window", "lock-A2", "lock-A3",
     "lock-return-partial", "lock-field-complete-control", "lock-field-null-control", "lock-param-complete-control",
     "lock-cell-complete-control", "lock-dictionary-complete-control", "lock-identity-helper-control", "lock-element-helper-control",
     "nested-partial-inside-gate-control"];

    public static TheoryData<string> LocksAsBase() => new(LocksAsBaseInputs);

    /// <summary>Calls on what a DI locator resolves. The services the container registers are what the heap resolves the locator to, so
    /// with Quiet registered the call runs Quiet.Run, which writes nothing in .NET: no race. A factory registration that returns what
    /// Activator makes gives a Loud, whose Run writes the box: a race, which the base finds as a dispatch with no receiver. A service
    /// nothing registers is null in .NET, so the call throws before any write; the base answers it as a dispatch with no receiver too,
    /// and so does the change.</summary>
    private static readonly string[] LocatorsInputs =
    ["locator-get-required-service", "locator-get-service", "locator-get-service-by-type", "locator-factory-opaque", "locator-unregistered"];

    public static TheoryData<string> Locators() => new(LocatorsInputs);

    /// <summary>F1 of the third review, a declared limit until issue 600: the dispatch on an IUse that may be unnamed hands its callback
    /// off, as a call with no receiver does, so _alias may hold the callback's new object besides _gate; the release of that two-region
    /// value through Leave does not let go of the single-region holding of _gate, since MustHeldLocks.LetGo takes away only an exact key,
    /// and the write of _x reads as protected. In .NET Ignore never runs the callback, Leave lets go of _gate and _x races with Fill; the
    /// base finds that race. The race on _alias is false in .NET and follows from the hand-off the owner decided for a dispatch with the
    /// mark. The base loses the same _x race without any dispatch when _alias takes two regions in the body (f1-base-two-region-alias),
    /// and finds it when Leave takes _gate itself (f1-direct-gate-control). The lock unit of issue 600 turns these answers on purpose.</summary>
    private static readonly string[] HandoffLocksInputs = ["f1-handoff-alias-release", "f1-base-two-region-alias", "f1-direct-gate-control"];

    public static TheoryData<string> HandoffLocks() => new(HandoffLocksInputs);

    [Theory]
    [MemberData(nameof(Locators))]
    public Task A_service_the_container_resolves_is_named(string input) => AssertAnswers(input);

    [Theory]
    [MemberData(nameof(HandoffLocks))]
    public Task A_release_of_a_value_the_hand_off_gave_a_second_region_keeps_the_holding_until_issue_600(string input) => AssertAnswers(input);

    [Theory]
    [MemberData(nameof(Dispatches))]
    public Task A_dispatch_on_a_receiver_that_may_be_unnamed_also_runs_what_no_receiver_runs(string input) => AssertAnswers(input);

    [Theory]
    [MemberData(nameof(Routes))]
    public Task An_unnamed_object_reaches_a_dispatch_by_every_route(string input) => AssertAnswers(input);

    [Theory]
    [MemberData(nameof(LibraryRoutes))]
    public Task An_unnamed_object_reaches_a_dispatch_through_a_modelled_library(string input) => AssertAnswers(input);

    [Theory]
    [MemberData(nameof(CompletionRoutes))]
    public Task An_unnamed_object_reaches_a_dispatch_through_a_task_a_call_with_no_receiver_or_a_modelled_result(string input) => AssertAnswers(input);

    [Theory]
    [MemberData(nameof(NamedReceivers))]
    public Task A_dispatch_whose_receivers_are_all_named_answers_as_before(string input) => AssertAnswers(input);

    [Theory]
    [MemberData(nameof(FoundBefore))]
    public Task A_race_found_before_is_found_as_before(string input) => AssertAnswers(input);

    [Theory]
    [MemberData(nameof(DictionaryCopies))]
    public Task A_dictionary_copy_marks_keys_and_values_apart(string input) => AssertAnswers(input);

    [Theory]
    [MemberData(nameof(KeepersResolvedLate))]
    public Task A_keeper_that_names_no_object_yet_marks_nothing(string input) => AssertAnswers(input);

    [Theory]
    [MemberData(nameof(LocksAsBase))]
    public Task A_lock_on_a_value_named_in_part_answers_as_the_base_until_issue_600(string input) => AssertAnswers(input);

    [Theory]
    [MemberData(nameof(Places))]
    public Task An_unnamed_object_reaches_a_dispatch_through_each_place_of_the_mark(string input) => AssertAnswers(input);

    [Theory]
    [MemberData(nameof(PlacesControls))]
    public Task A_dispatch_through_a_place_of_the_mark_on_named_receivers_answers_as_before(string input) => AssertAnswers(input);

    [Theory]
    [InlineData("dispatch-task-whenany-collection")]
    [InlineData("dispatch-struct-place-copy")]
    public Task A_route_the_mark_does_not_take_loses_the_race_as_the_base_until_issue_606(string input) =>
        // Issue 606, a temporary limit pinned as it is. The task WhenAny takes from a collection completes with what the collection's cells
        // hold, and a cell may hold a task the heap does not name; the result of a task that may be unnamed is not read as one, so the
        // dispatch runs only the Quiet the named task gives. A copy of a struct taken from a field of an object that may be unnamed takes
        // the marks of the named objects' storage only. In .NET both receivers are the Loud, whose Run writes the box: a race the base
        // loses as well.
        AssertAnswers(input);

    [Fact]
    public void A_task_WhenAny_takes_from_a_collection_completes_with_no_mark()
    {
        // The cells of _tasks may hold an unnamed task, and the cell is marked; what WhenAny completes with is not read as one until issue
        // 606, as the base reads no mark at all, so no completion slot is marked.
        var heap = SolveInput("dispatch-task-whenany-collection").Heap;

        Assert.Contains(heap.UnnamedFields, place => place.Slot == PathValue.ELEMENT);
        Assert.DoesNotContain(heap.UnnamedFields, place => place.Slot == PathValue.COMPLETION);
    }

    [Theory]
    [MemberData(nameof(WindowsWithAStart))]
    public async Task A_window_that_starts_inside_its_array_may_hold_an_unnamed_object(string window)
    {
        var answers = await FoldOrderHarness.AnalyzeAsync(Source(string.Empty, Spares(window)));

        Assert.All(answers.Values, answer => Assert.Equal([BOX_UNKNOWN], Lines(answer)));
    }

    [Theory]
    [MemberData(nameof(WindowsOfAWholeArray))]
    public async Task A_window_over_a_whole_array_is_the_array(string window)
    {
        var answers = await FoldOrderHarness.AnalyzeAsync(Source(string.Empty, Spares(window)));

        Assert.All(answers.Values, answer => Assert.Equal([BOX_LOUD], Lines(answer)));
    }

    [Theory]
    [InlineData("dispatch-keeper-nested-work")]
    [InlineData("dispatch-keeper-nested-work-control")]
    public Task A_keeper_read_keeps_the_regions_it_took_while_its_keeper_named_no_object_until_issue_608(string input) =>
        // Issue 608, a temporary limit pinned as it is: while GetGood() names no object yet, TryGet reads the keeper type's store and keeps
        // the WorkHolder that the opaque keeper holds among its output after the keeper resolves to _good. That WorkHolder's Work truly
        // may be an unnamed object, so the dispatch on ((WorkHolder)holder).Work is also an unresolved one: a false race, as .NET runs
        // Quiet.Run, which writes nothing. The control reads _good directly and gives no finding.
        AssertAnswers(input);

    [Fact]
    public Task A_delegate_a_known_call_runs_by_its_fate_still_loses_its_unnamed_part() =>
        // Issue 604, a temporary limit: List<T>.ForEach runs the delegate by its fate, and RunFates hands the call no unnamed part, so
        // the race of Loud's write with Fill, real in .NET, is lost as the base loses it.
        AssertAnswers("fate-field-partial");

    [Theory]
    [InlineData("lock-field-partial", "Fixture:Registry._held")]
    [InlineData("lock-static-partial", "Fixture:Registry.s_held")]
    [InlineData("dispatch-struct-copy", "Fixture:Registry._slot/Fixture:Slot.Work")]
    public void An_unnamed_object_stored_into_a_field_marks_the_field_and_adds_no_region(string input, string slot)
    {
        var heap = SolveInput(input).Heap;

        var place = Assert.Single(heap.UnnamedFields, place => place.Slot == slot);
        Assert.Single(heap.PointsTo(place.Region, place.Slot));
    }

    [Fact]
    public void An_unnamed_object_stored_into_a_cell_marks_the_cells_of_the_array()
    {
        var run = SolveInput("lock-field-array-partial");

        var cells = Assert.Single(run.Heap.UnnamedFields, place => place.Slot == PathValue.ELEMENT);
        Assert.Equal(["alloc:Registry..ctor()#object"], run.Heap.PointsTo(cells.Region, PathValue.ELEMENT).Select(region => run.Heap.Regions[region].Display));
    }

    [Fact]
    public void An_unnamed_object_reaches_a_capture_a_parameter_and_a_return()
    {
        var captured = SolveInput("lock-captured-partial").Heap;
        Assert.NotEmpty(captured.UnnamedFields);

        var parameter = SolveInput("dispatch-param-partial").Heap;
        var call = Assert.Single(parameter.Instances.Values, instance => instance.BodyId.Contains("Registry.Call", StringComparison.Ordinal));
        Assert.Contains((call.Id, 0), parameter.UnnamedParameters);

        var returned = Solve(Source(string.Empty, PICK + """
            private readonly IWork _quiet = new Quiet();
            private Span<IWork> Spares() => _v.AsSpan(1, 1);
            private IWork Step(bool quiet) => quiet ? _quiet : Spares()[0];
            public Registry() { _v[1] = new Loud(); }
            public void Set() => Step(false).Run(_box);
            """)).Heap;
        foreach (var body in new[] { "Registry.Spares", "Registry.Step" })
        {
            var instance = Assert.Single(returned.Instances.Values, instance => instance.BodyId.Contains(body, StringComparison.Ordinal));
            Assert.Contains(instance.Id, returned.UnnamedReturns);
        }
    }

    [Fact]
    public void A_parameter_of_a_merged_instance_is_marked_when_any_call_passes_an_unnamed_object()
    {
        var run = Solve(Source(string.Empty, PICK + """
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); }
            private void Call(IWork work) => work.Run(_box);
            public void Set() { Call(_q[0]); Call(Pick(false)[0]); }
            """), new AnalysisLimits(MaxContextsPerMethod: 1));

        var call = Assert.Single(run.Heap.Instances.Values, instance => instance.BodyId.Contains("Registry.Call", StringComparison.Ordinal));
        Assert.Contains((call.Id, 0), run.Heap.UnnamedParameters);
    }

    [Fact]
    public void A_value_whose_objects_are_all_named_marks_nothing()
    {
        foreach (var input in new[] { "lock-field-complete-control", "lock-cell-complete-control", "lock-param-complete-control",
                                      "dispatch-field-complete-control", "dispatch-collection-toarray-control" })
        {
            var heap = SolveInput(input).Heap;
            Assert.True(heap.UnnamedFields.Count == 0 && heap.UnnamedDispatches.Count == 0 && heap.UnnamedParameters.Count == 0, input);
        }
    }
    [Fact]
    public void A_dispatch_on_a_delegate_that_may_be_unnamed_is_an_unresolved_dispatch_whose_targets_stay_resolved()
    {
        // R3 (DelegateCombinationMatrixTests): a combination does what its operands do alone, and an unnamed operand alone is a call with
        // no receiver, which the base never marks as a call whose targets are unresolved; so the unnamed part adds the facts of a dispatch
        // with no receiver and leaves the targets the named part resolves.
        var heap = SolveInput("delegate-field-partial").Heap;
        var set = Assert.Single(heap.Instances.Values, instance => instance.BodyId.Contains("Registry.Set", StringComparison.Ordinal));
        var call = Assert.Single(set.Summary.Calls, transfer => transfer.Kind == IrCallKind.Delegate);

        Assert.Contains((set.Id, call.OperationId), heap.UnnamedDispatches);
        Assert.Contains((set.Id, call.OperationId), heap.UnresolvedDispatches);
        Assert.DoesNotContain((set.Id, call.OperationId), heap.UnresolvedCallTargets);
    }

    [Fact]
    public void Every_mark_records_what_it_reads_and_the_solve_converges()
    {
        // The worklist audit processes again every instance and call the worklist skips and fails on a write the read map missed, and the
        // convergence check runs one more full pass and fails on any write: a mark set from a fact it did not record as read, or one that
        // a later pass would still add, fails here.
        foreach (var input in DispatchesInputs.Concat(RoutesInputs).Concat(LibraryRoutesInputs).Concat(CompletionRoutesInputs)
                                              .Concat(NamedReceiversInputs).Concat(FoundBeforeInputs).Concat(DictionaryCopiesInputs)
                                              .Concat(KeepersResolvedLateInputs).Concat(LocksAsBaseInputs).Concat(LocatorsInputs)
                                              .Concat(HandoffLocksInputs).Append("fate-field-partial"))
        {
            var entry = Input(input);
            var solution = entry.UsesLibrary
                ? FixtureSolution.Create(new FixtureOptions { MetadataReferences = [Stash.Value] }, ("Case.cs", Source(entry.Types, entry.Members, entry.Registrations)))
                : Solution(Source(entry.Types, entry.Members, entry.Registrations));
            var program = entry.UsesLibrary
                ? EngineFixture.ReachScope(solution, "scope:Fixture", ModelCellFixture.Resolve(solution, MODELS))
                : EngineFixture.ReachScope(solution, "scope:Fixture");
            var scope = new ScopeProgram(program.ScopeId, program.Input.Roots, program.Result,
                                         new SummaryCache(program.Result.Bodies, program.Input.Program, AnalysisLimits.Default),
                                         program.Input.Program, program.Input.DiIndex, program.Input.InjectionBindings)
            {
                MetadataSupertypes = program.MetadataSupertypes
            };
            var exception = Record.Exception(() => WholeProgram.Solve(scope, AnalysisLimits.Default, CancellationToken.None,
                                                                      new SolverWorklistOptions(Audit: true, VerifyConvergence: true)));
            Assert.True(exception is null, $"{input}: {exception?.Message}");
        }
    }

    [Fact]
    public void A_factory_delegate_the_solve_resolves_late_marks_nothing()
    {
        // The second trial marked the result of a call whose delegates were still unknown in an early pass, and a mark that only grows
        // kept it after the call resolved to the factory's lambda: a mark is set only by a condition that grows with the heap's facts.
        var heap = Solve("""
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Routing;
            using Microsoft.Extensions.DependencyInjection;
            using Microsoft.Extensions.Hosting;
            public sealed class Box { public int Value; }
            public interface ILog { void Save(Box box); }
            public sealed class Log : ILog { public void Save(Box box) => _ = box.Value; }
            public sealed class Recorder
            {
                private readonly ILog _log;
                public Recorder(Func<Box, ILog> factory) => _log = factory(new Box());
                public void Record(Box box) => _log.Save(box);
            }
            public sealed class Worker : BackgroundService
            {
                private readonly Recorder _recorder;
                private readonly Box _box = new Box();
                public Worker(Recorder recorder) => _recorder = recorder;
                protected override Task ExecuteAsync(CancellationToken stoppingToken) { _recorder.Record(_box); return Task.CompletedTask; }
            }
            public static class Startup
            {
                public static void Configure(IServiceCollection services, IEndpointRouteBuilder app)
                {
                    services.AddSingleton<Func<Box, ILog>>(_ => box => new Log()); services.AddSingleton<Recorder>(); services.AddHostedService<Worker>();
                }
            }
            """).Heap;

        Assert.Empty(heap.UnnamedCallResults);
        Assert.Empty(heap.UnnamedDispatches);
    }

    private static async Task AssertAnswers(string input)
    {
        var program = Input(input);
        if (program.NaturalOrderOnly)
        {
            // The continuation after the await is a second execution of SecondWorker, which the fold-order harness does not take: the
            // input is answered in the order the analysis folds in.
            var natural = await PhaseOneAnalyzer.AnalyzeAsync(Solution(Source(program.Types, program.Members, program.Registrations)), EngineFixture.ROOT_DIRECTORY,
                                                              ProviderRegistry.BuiltIn, CancellationToken.None);
            Assert.Equal(program.Answer.Order(StringComparer.Ordinal), Lines(new FoldAnswer(natural.Findings, [])));
            return;
        }

        var answers = program.UsesLibrary ? await AnalyzeWithLibraryAsync(program) : await FoldOrderHarness.AnalyzeAsync(Source(program.Types, program.Members, program.Registrations));

        Assert.All(answers, answer => Assert.True(program.Answer.Order(StringComparer.Ordinal).SequenceEqual(Lines(answer.Value)),
                                                  $"{answer.Key}: {string.Join(" / ", Lines(answer.Value))}"));
    }

    private static async Task<IReadOnlyDictionary<FoldOrder, FoldAnswer>> AnalyzeWithLibraryAsync(Case program)
    {
        using var repository = new CellModelRepository(MODELS);
        return await FoldOrderHarness.AnalyzeAsync(Source(program.Types, program.Members, program.Registrations), new FixtureOptions { MetadataReferences = [Stash.Value] },
                                                   repository.Root);
    }

    private static string[] Lines(FoldAnswer answer) =>
        answer.Findings.Select(finding => $"{finding.RuleId} {string.Join('.', finding.Resource.AccessPath)} on {finding.Resource.Region} " +
                                          $"{finding.AccessA.Operation} {finding.AccessA.Symbol} | {finding.AccessB.Operation} {finding.AccessB.Symbol}")
                       .Order(StringComparer.Ordinal)
                       .ToArray();

    private static HeapRun SolveInput(string input) => Solve(Source(Input(input).Types, Input(input).Members, Input(input).Registrations));

    private static HeapRun Solve(string source, AnalysisLimits? limits = null) =>
        EngineFixture.Solve(EngineFixture.ReachScope(Solution(source), "scope:Fixture"), limits);

    private static Solution Solution(string source) => FixtureSolution.Create(("Case.cs", source));

    /// <summary>The registry's members around a window over <c>_v</c>, whose second cell holds the <c>Loud</c>: <c>Set</c> dispatches on the
    /// window's first cell or on the <c>Quiet</c>.</summary>
    /// <param name="window">The expression of the window.</param>
    private static string Spares(string window) => PICK + $$"""
        private readonly IWork _quiet = new Quiet();
        private Span<IWork> Spares() => {{window}};
        private IWork Step(bool quiet) => quiet ? _quiet : Spares()[0];
        public Registry() { _v[1] = new Loud(); }
        public void Set() => Step(false).Run(_box);
        """;

    private static string Source(string types, string members, string registrations = "") => $$"""
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.AspNetCore.Builder;
        using Microsoft.AspNetCore.Http;
        using Microsoft.AspNetCore.Mvc;
        using Microsoft.AspNetCore.Routing;
        using Microsoft.Extensions.DependencyInjection;
        using Microsoft.Extensions.Hosting;
        public sealed class Box { public int Value; }
        public interface IWork { void Run(Box box); }
        public sealed class Quiet : IWork { public void Run(Box box) { } }
        public sealed class Loud : IWork { public void Run(Box box) => box.Value = 2; }
        {{types}}
        public sealed class Registry
        {
        {{members}}
        }
        public sealed class FirstWorker : BackgroundService
        {
            private readonly Registry _registry;
            public FirstWorker(Registry service) => _registry = service;
            protected override Task ExecuteAsync(CancellationToken stoppingToken)
            {
                _registry.Fill();
                return Task.CompletedTask;
            }
        }
        public sealed class SecondWorker : BackgroundService
        {
            private readonly Registry _registry;
            public SecondWorker(Registry service) => _registry = service;
            protected override Task ExecuteAsync(CancellationToken stoppingToken)
            {
                _registry.Set();
                return Task.CompletedTask;
            }
        }
        public static class Startup
        {
            public static void Configure(IServiceCollection services, IEndpointRouteBuilder app)
            {
                services.AddControllers();
                app.MapControllers();
                {{registrations}}
                services.AddSingleton<Registry>(); services.AddHostedService<FirstWorker>(); services.AddHostedService<SecondWorker>();
            }
        }
        """;

    /// <summary>One input: the types it declares besides the registry, the registry's members, the findings it answers with in every
    /// fold order, and whether it reads the project models of <see cref="MODELS"/> over the <c>Stash</c> library.</summary>
    /// <param name="Types">The types declared before the registry.</param>
    /// <param name="Members">The registry's members.</param>
    /// <param name="Answer">The findings, as <see cref="Lines"/> writes them.</param>
    /// <param name="UsesLibrary">Whether the input calls into <c>Stash</c>.</param>
    /// <param name="NaturalOrderOnly">Whether the input is answered in the analysis's own fold order only, as one whose hosted service runs
    /// more than one execution.</param>
    /// <param name="Registrations">Registrations the startup makes before the registry's.</param>
    private sealed record Case(string Types, string Members, string[] Answer, bool UsesLibrary = false, bool NaturalOrderOnly = false,
                               string Registrations = "");

    private static readonly string[] None = [];

    private const string GUARDS = """
        public interface IGuard { void Enter(); void Exit(); }
        public sealed class GuardA : IGuard { private readonly object _gate; public GuardA(object gate) => _gate = gate; public void Enter() => Monitor.Enter(_gate); public void Exit() => Monitor.Exit(_gate); }
        public sealed class GuardB : IGuard { private readonly object _gate; public GuardB(object gate) => _gate = gate; public void Enter() => Monitor.Enter(_gate); public void Exit() => Monitor.Exit(_gate); }
        """;

    private static Case Input(string input) => input switch
    {
        "lock-issue" => new(string.Empty, LOCKS + CUT + """
            public Registry() { _a[0] = _gate; _b[1] = new object(); }
            public void Set() { lock (Cut(false)[0]) { _x = 2; } }
            """, None),
        "lock-issue-control-both" => new(string.Empty, LOCKS + """
            private readonly object[] _a = new object[2];
            private readonly object[] _b = new object[2];
            private Span<object> Cut(bool useA) => useA ? _a.AsSpan() : _b.AsSpan();
            public Registry() { _a[0] = _gate; _b[0] = new object(); }
            public void Set() { lock (Cut(false)[0]) { _x = 2; } }
            """, [X_RACE]),
        "lock-issue-control-window" => new(string.Empty, LOCKS + """
            private readonly object[] _b = new object[2];
            private Span<object> Cut() => new Memory<object>(_b, 1, 1).Span;
            public Registry() { _b[1] = new object(); }
            public void Set() { lock (Cut()[0]) { _x = 2; } }
            """, [X_RACE]),
        "lock-A2" => new(string.Empty, LOCKS + """
            private readonly object[] _a = new object[2];
            private readonly object[] _b = new object[2];
            public Registry() { _a[1] = _gate; _b[1] = new object(); }
            private Span<object> Cut(bool useA) => useA ? _a.AsSpan(1) : new Memory<object>(_b, 1, 1).Span;
            public void Set() { lock (Cut(false)[0]) { _x = 2; } }
            """, [X_RACE]),
        "lock-A3" => new(string.Empty, """
            private readonly List<(int, int)> _gate = new List<(int, int)>();
            private int _x;
            public void Fill() { lock (_gate) { _x = 1; } }
            private readonly List<(int, int)>[] _a = new List<(int, int)>[2];
            private readonly List<(int, int)>[] _b = new List<(int, int)>[2];
            public Registry() { _a[1] = _gate; _b[1] = new List<(int, int)>(); }
            private Span<List<(int, int)>> Cut(bool useA) => useA ? _a.AsSpan(1) : _b.AsSpan().Slice(1);
            public void Set() { lock (Cut(false)[0]) { _x = 2; } }
            """, [X_RACE]),
        "lock-A3-analog" => new(string.Empty, """
            private readonly List<(int, int)> _gate = new List<(int, int)>();
            private int _x;
            public void Fill() { lock (_gate) { _x = 1; } }
            private readonly List<(int, int)>[] _a = new List<(int, int)>[2];
            private readonly List<(int, int)>[] _b = new List<(int, int)>[2];
            public Registry() { _a[0] = _gate; _b[1] = new List<(int, int)>(); }
            private Span<List<(int, int)>> Cut(bool useA) => useA ? _a.AsSpan() : _b.AsSpan().Slice(1);
            public void Set() { lock (Cut(false)[0]) { _x = 2; } }
            """, None),
        "lock-phi-window" => new(string.Empty, LOCKS + $$"""
            private readonly object[] _b = new object[2];
            public Registry() { _b[1] = new object(); }
            public void Set() { object o = {{ODD}} ? new Memory<object>(_b, 1, 1).Span[0] : _gate; lock (o) { _x = 2; } }
            """, [X_RACE]),
        "lock-phi-opaque" => new(string.Empty, LOCKS + $$"""
            public void Set() { object o = {{ODD}} ? Activator.CreateInstance<object>() : _gate; lock (o) { _x = 2; } }
            """, None),
        "lock-field-partial" => new(string.Empty, LOCKS + CUT + """
            private readonly object _held;
            public Registry() { _a[0] = _gate; _b[1] = new object(); _held = Cut(false)[0]; }
            public void Set() { lock (_held) { _x = 2; } }
            """, None),
        "lock-field-opaque" => new(string.Empty, LOCKS + $$"""
            private readonly object _held;
            public Registry() { _held = {{ODD}} ? Activator.CreateInstance<object>() : _gate; }
            public void Set() { lock (_held) { _x = 2; } }
            """, None),
        "lock-cell-partial" => new(string.Empty, LOCKS + CUT + """
            private readonly object[] _c = new object[2];
            private object[] Arr() => _c;
            public Registry() { _a[0] = _gate; _b[1] = new object(); Arr()[1] = Cut(false)[0]; }
            public void Set() { lock (Arr()[1]) { _x = 2; } }
            """, None),
        "lock-field-array-partial" => new(string.Empty, LOCKS + CUT + """
            private readonly object[] _c = new object[2];
            public Registry() { _a[0] = _gate; _b[1] = new object(); _c[1] = Cut(false)[0]; }
            public void Set() { lock (_c[1]) { _x = 2; } }
            """, None),
        "lock-param-partial" => new(string.Empty, LOCKS + CUT + """
            public Registry() { _a[0] = _gate; _b[1] = new object(); }
            private void Guard(object gate) { lock (gate) { _x = 2; } }
            public void Set() => Guard(Cut(false)[0]);
            """, None),
        "lock-return-partial" => new(string.Empty, LOCKS + """
            private readonly object[] _b = new object[2];
            public Registry() { _b[1] = new object(); }
            private object Gate(bool useGate) => useGate ? _gate : new Memory<object>(_b, 1, 1).Span[0];
            public void Set() { lock (Gate(false)) { _x = 2; } }
            """, [X_RACE]),
        "lock-field-complete-control" => new(string.Empty, LOCKS + """
            private readonly object _held;
            public Registry() { _held = _gate; }
            public void Set() { lock (_held) { _x = 2; } }
            """, None),
        "lock-phi-two-control" => new(string.Empty, LOCKS + $$"""
            private readonly object _other = new object();
            public void Set() { object o = {{ODD}} ? _other : _gate; lock (o) { _x = 2; } }
            """, [X_RACE]),
        "lock-field-null-control" => new(string.Empty, LOCKS + """
            private object _maybe;
            public void Set() { lock (_maybe ?? _gate) { _x = 2; } }
            """, None),
        "lock-param-complete-control" => new(string.Empty, LOCKS + """
            private void Guard(object gate) { lock (gate) { _x = 2; } }
            public void Set() => Guard(_gate);
            """, None),
        "lock-cell-complete-control" => new(string.Empty, LOCKS + """
            private readonly object[] _c = new object[2];
            public Registry() { _c[1] = _gate; }
            public void Set() { lock (_c[1]) { _x = 2; } }
            """, None),
        "lock-dictionary-complete-control" => new(string.Empty, LOCKS + """
            private readonly Dictionary<string, object> _locks = new Dictionary<string, object>();
            public Registry() { _locks["k"] = _gate; }
            public void Set() { lock (_locks["k"]) { _x = 2; } }
            """, None),
        "dispatch-cell-partial" => new(string.Empty, PICK + """
            private readonly IWork[] _w = new IWork[2];
            private IWork[] Works() => _w;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); Works()[1] = Pick(false)[0]; }
            public void Set() => Works()[1].Run(_box);
            """, [BOX_UNKNOWN]),
        "dispatch-phi-window" => new(string.Empty, PICK + $$"""
            public Registry() { _v[1] = new Loud(); }
            public void Set() { IWork w = {{ODD}} ? new Memory<IWork>(_v, 1, 1).Span[0] : new Quiet(); w.Run(_box); }
            """, [BOX_LOUD]),
        "dispatch-field-partial" => new(string.Empty, PICK + """
            private readonly IWork _work;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _work = Pick(false)[0]; }
            public void Set() => _work.Run(_box);
            """, [BOX_UNKNOWN]),
        "dispatch-param-partial" => new(string.Empty, PICK + """
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); }
            private void Call(IWork work) => work.Run(_box);
            public void Set() => Call(Pick(false)[0]);
            """, [BOX_CALL]),
        "delegate-field-partial" => new(string.Empty, """
            private readonly Action<Box>[] _q = new Action<Box>[2];
            private readonly Action<Box>[] _v = new Action<Box>[2];
            private readonly Box _box = new Box();
            private readonly Action<Box> _act;
            private Span<Action<Box>> PickAction(bool useQ) => useQ ? _q.AsSpan() : new Memory<Action<Box>>(_v, 1, 1).Span;
            public Registry() { _q[0] = box => { }; _v[1] = box => box.Value = 2; _act = PickAction(false)[0]; }
            public void Fill() => _box.Value = 1;
            public void Set() => _act(_box);
            """, [BOX_UNKNOWN]),
        "dispatch-window-only-control" => new(string.Empty, PICK + """
            private readonly IWork _work;
            public Registry() { _v[1] = new Loud(); _work = new Memory<IWork>(_v, 1, 1).Span[0]; }
            public void Set() => _work.Run(_box);
            """, [BOX_LOUD]),
        "dispatch-field-complete-control" => new(string.Empty, PICK + """
            private readonly IWork _work;
            public Registry() { _work = new Quiet(); }
            public void Set() => _work.Run(_box);
            """, None),
        "dispatch-phi-opaque" => new(string.Empty, PICK + $$"""
            public void Set() { IWork w = {{ODD}} ? (IWork)Activator.CreateInstance(typeof(Loud))! : new Quiet(); w.Run(_box); }
            """, [BOX_UNKNOWN]),
        "fresh-param-partial" => new(string.Empty, """
            private readonly Box[] _q = new Box[2];
            private readonly Box[] _v = new Box[2];
            private readonly Box _shared = new Box();
            private Span<Box> PickBox(bool useQ) => useQ ? _q.AsSpan() : new Memory<Box>(_v, 1, 1).Span;
            public Registry() { _v[1] = _shared; }
            private static void Touch(Box box) => box.Value = 2;
            public void Fill() => _shared.Value = 1;
            public void Set() { var box = (Environment.TickCount & 1) == 1 ? PickBox(false)[0] : new Box(); Touch(box); }
            """, [BOX_PICK]),
        "semaphore-field-partial" => new(string.Empty, """
            private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
            private int _x;
            private readonly SemaphoreSlim[] _a = new SemaphoreSlim[2];
            private readonly SemaphoreSlim[] _b = new SemaphoreSlim[2];
            private readonly SemaphoreSlim _held;
            private Span<SemaphoreSlim> Cut(bool useA) => useA ? _a.AsSpan() : new Memory<SemaphoreSlim>(_b, 1, 1).Span;
            public Registry() { _a[0] = _gate; _b[1] = new SemaphoreSlim(1, 1); _held = Cut(false)[0]; }
            public void Fill() { _gate.Wait(); try { _x = 1; } finally { _gate.Release(); } }
            public void Set() { _held.Wait(); try { _x = 2; } finally { _held.Release(); } }
            """, None),
        "wrapper-partial" => new(string.Empty, LOCKS + CUT + """
            public Registry() { _a[0] = _gate; _b[1] = new object(); }
            private static void Enter(object gate) => Monitor.Enter(gate);
            private static void Exit(object gate) => Monitor.Exit(gate);
            public void Set() { var gate = Cut(false)[0]; Enter(gate); try { _x = 2; } finally { Exit(gate); } }
            """, None),
        "lock-identity-helper-control" => new(string.Empty, LOCKS + """
            private static object Same(object gate) => gate;
            public void Set() { lock (Same(_gate)) { _x = 2; } }
            """, None),
        "lock-element-helper-control" => new(string.Empty, LOCKS + """
            private readonly object[] _c = new object[2];
            public Registry() { _c[1] = _gate; }
            private object Gate() => _c[1];
            public void Set() { lock (Gate()) { _x = 2; } }
            """, None),
        "lock-collection-partial" => new(string.Empty, LOCKS + CUT + """
            private readonly Dictionary<string, object> _locks = new Dictionary<string, object>();
            public Registry() { _a[0] = _gate; _b[1] = new object(); _locks["k"] = Cut(false)[0]; }
            public void Set() { lock (_locks["k"]) { _x = 2; } }
            """, None),
        "lock-static-partial" => new(string.Empty, LOCKS + CUT + """
            private static object s_held;
            public Registry() { _a[0] = _gate; _b[1] = new object(); s_held = Cut(false)[0]; }
            public void Set() { lock (s_held) { _x = 2; } }
            """, None),
        "lock-captured-partial" => new(string.Empty, LOCKS + CUT + """
            public Registry() { _a[0] = _gate; _b[1] = new object(); }
            public void Set() { var gate = Cut(false)[0]; Action write = () => { lock (gate) { _x = 2; } }; write(); }
            """, None),
        "dispatch-param-complete-control" => new(string.Empty, PICK + """
            private void Call(IWork work) => work.Run(_box);
            public void Set() => Call(new Quiet());
            """, None),
        "lifted-two-callees-same" => new(GUARDS, LOCKS + CUT + """
            private readonly IGuard[] _guards = new IGuard[2];
            public Registry() { _a[0] = _gate; _b[1] = new object(); _guards[0] = new GuardA(_gate); _guards[1] = new GuardB(Cut(false)[0]); }
            public void Set() { var guard = _guards[Environment.TickCount & 1]; guard.Enter(); try { _x = 2; } finally { guard.Exit(); } }
            """, None),
        "lifted-two-callees-other" => new(GUARDS, LOCKS + CUT + """
            private readonly object _other = new object();
            private readonly IGuard[] _guards = new IGuard[2];
            public Registry() { _a[0] = _other; _b[1] = new object(); _guards[0] = new GuardA(_gate); _guards[1] = new GuardB(Cut(false)[0]); }
            public void Set() { var guard = _guards[Environment.TickCount & 1]; guard.Enter(); try { _x = 2; } finally { guard.Exit(); } }
            """, [X_RACE]),
        "mayletgo-semaphore" => new(string.Empty, """
            private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
            private int _x;
            private readonly SemaphoreSlim[] _a = new SemaphoreSlim[2];
            private readonly SemaphoreSlim[] _b = new SemaphoreSlim[2];
            private Span<SemaphoreSlim> Cut(bool useA) => useA ? _a.AsSpan() : new Memory<SemaphoreSlim>(_b, 1, 1).Span;
            public Registry() { _a[0] = _gate; _b[1] = new SemaphoreSlim(0, 1); }
            private static void Leave(SemaphoreSlim semaphore) => semaphore.Release();
            public void Fill() { _gate.Wait(); try { _x = 1; } finally { _gate.Release(); } }
            public void Set() { _gate.Wait(); Leave(Cut((Environment.TickCount & 1) == 1)[0]); _x = 2; }
            """, [X_RACE]),
        "release-partial-monitor" => new(string.Empty, LOCKS + CUT + """
            public Registry() { _a[0] = _gate; _b[1] = new object(); }
            private static void Leave(object gate) => Monitor.Exit(gate);
            public void Set() { Monitor.Enter(_gate); Leave(Cut((Environment.TickCount & 1) == 1)[0]); _x = 2; }
            """, [X_RACE]),
        "nested-partial-inside-gate-control" => new(string.Empty, LOCKS + CUT + """
            public Registry() { _a[0] = _gate; _b[1] = new object(); }
            public void Set() { lock (_gate) { lock (Cut(false)[0]) { } _x = 2; } }
            """, None),
        "dispatch-ref-local-field" => new(string.Empty, PICK + """
            private IWork _held;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); ref var cell = ref _held; cell = Pick(false)[0]; }
            public void Set() => _held.Run(_box);
            """, [BOX_UNKNOWN]),
        "dispatch-ref-local-field-control" => new(string.Empty, PICK + """
            private IWork _held;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); ref var cell = ref _held; cell = _q[0]; }
            public void Set() => _held.Run(_box);
            """, None),
        "dispatch-ref-local-cell" => new(string.Empty, PICK + """
            private readonly IWork[] _c = new IWork[2];
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); ref var cell = ref _c[1]; cell = Pick(false)[0]; }
            public void Set() => _c[1].Run(_box);
            """, [BOX_UNKNOWN]),
        "dispatch-ref-local-cell-control" => new(string.Empty, PICK + """
            private readonly IWork[] _c = new IWork[2];
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); ref var cell = ref _c[1]; cell = _q[0]; }
            public void Set() => _c[1].Run(_box);
            """, None),
        "dispatch-out-local" => new(string.Empty, PICK + """
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); }
            private void Get(out IWork work) => work = Pick(false)[0];
            public void Set() { Get(out var work); work.Run(_box); }
            """, [BOX_UNKNOWN]),
        "dispatch-out-local-control" => new(string.Empty, PICK + """
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); }
            private void Get(out IWork work) => work = _q[0];
            public void Set() { Get(out var work); work.Run(_box); }
            """, None),
        "dispatch-struct-copy" => new("""
            public struct Slot { public IWork Work; }
            """, PICK + """
            private Slot _slot;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); var slot = new Slot { Work = Pick(false)[0] }; _slot = slot; }
            public void Set() => _slot.Work.Run(_box);
            """, [BOX_UNKNOWN]),
        "dispatch-struct-copy-control" => new("""
            public struct Slot { public IWork Work; }
            """, PICK + """
            private Slot _slot;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); var slot = new Slot { Work = _q[0] }; _slot = slot; }
            public void Set() => _slot.Work.Run(_box);
            """, None),
        "dispatch-collection-copy" => new(string.Empty, PICK + """
            private readonly List<IWork> _list = new List<IWork>();
            private readonly List<IWork> _copy;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _list.Add(Pick(false)[0]); _copy = new List<IWork>(_list); }
            public void Set() => _copy[0].Run(_box);
            """, [BOX_UNKNOWN]),
        "dispatch-collection-copy-control" => new(string.Empty, PICK + """
            private readonly List<IWork> _list = new List<IWork>();
            private readonly List<IWork> _copy;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _list.Add(_q[0]); _copy = new List<IWork>(_list); }
            public void Set() => _copy[0].Run(_box);
            """, None),
        "dispatch-collection-toarray" => new(string.Empty, PICK + """
            private readonly List<IWork> _list = new List<IWork>();
            private readonly IWork[] _copy;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _list.Add(Pick(false)[0]); _copy = _list.ToArray(); }
            public void Set() => _copy[0].Run(_box);
            """, [BOX_UNKNOWN]),
        "dispatch-collection-toarray-control" => new(string.Empty, PICK + """
            private readonly List<IWork> _list = new List<IWork>();
            private readonly IWork[] _copy;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _list.Add(_q[0]); _copy = _list.ToArray(); }
            public void Set() => _copy[0].Run(_box);
            """, None),
        "dispatch-dictionary-values" => new(string.Empty, PICK + """
            private readonly Dictionary<string, IWork> _map = new Dictionary<string, IWork>();
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _map["k"] = Pick(false)[0]; }
            public void Set() { foreach (var work in _map.Values) work.Run(_box); }
            """, [BOX_UNKNOWN]),
        "dispatch-dictionary-values-control" => new(string.Empty, PICK + """
            private readonly Dictionary<string, IWork> _map = new Dictionary<string, IWork>();
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _map["k"] = _q[0]; }
            public void Set() { foreach (var work in _map.Values) work.Run(_box); }
            """, None),
        "dispatch-interface-list" => new(string.Empty, PICK + """
            private readonly IList<IWork> _list = new List<IWork>();
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _list.Add(Pick(false)[0]); }
            public void Set() => _list[0].Run(_box);
            """, [BOX_UNKNOWN]),
        "dispatch-interface-list-control" => new(string.Empty, PICK + """
            private readonly IList<IWork> _list = new List<IWork>();
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _list.Add(_q[0]); }
            public void Set() => _list[0].Run(_box);
            """, None),
        "dispatch-tcs-completion" => new(string.Empty, PICK + """
            private readonly TaskCompletionSource<IWork> _source = new TaskCompletionSource<IWork>();
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _source.SetResult(Pick(false)[0]); }
            public void Set() => _source.Task.Result.Run(_box);
            """, [BOX_UNKNOWN]),
        "dispatch-tcs-completion-control" => new(string.Empty, PICK + """
            private readonly TaskCompletionSource<IWork> _source = new TaskCompletionSource<IWork>();
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _source.SetResult(_q[0]); }
            public void Set() => _source.Task.Result.Run(_box);
            """, None),
        "dispatch-async-return" => new(string.Empty, PICK + """
            private readonly Task<IWork> _task;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _task = WorkAsync(); }
            private async Task<IWork> WorkAsync() { await Task.Yield(); return Pick(false)[0]; }
            public void Set() => _task.Result.Run(_box);
            """, [BOX_UNKNOWN]),
        "dispatch-async-return-control" => new(string.Empty, PICK + """
            private readonly Task<IWork> _task;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _task = WorkAsync(); }
            private async Task<IWork> WorkAsync() { await Task.Yield(); return _q[0]; }
            public void Set() => _task.Result.Run(_box);
            """, None),
        "dispatch-task-fromresult" => new(string.Empty, PICK + """
            private readonly Task<IWork> _task;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _task = Task.FromResult(Pick(false)[0]); }
            public void Set() => _task.Result.Run(_box);
            """, [BOX_UNKNOWN]),
        "dispatch-task-fromresult-control" => new(string.Empty, PICK + """
            private readonly Task<IWork> _task;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _task = Task.FromResult(_q[0]); }
            public void Set() => _task.Result.Run(_box);
            """, None),
        "dispatch-captured-store" => new(string.Empty, PICK + """
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); }
            public void Set() { IWork work = _q[0]; Action fill = () => work = Pick(false)[0]; fill(); work.Run(_box); }
            """, [BOX_UNKNOWN]),
        "dispatch-captured-store-control" => new(string.Empty, PICK + """
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); }
            public void Set() { IWork work = _q[0]; Action fill = () => work = _q[0]; fill(); work.Run(_box); }
            """, None),
        "dispatch-atomic-exchange" => new(string.Empty, PICK + """
            private IWork _held;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); Interlocked.Exchange(ref _held, Pick(false)[0]); }
            public void Set() => _held.Run(_box);
            """, [BOX_UNKNOWN]),
        "dispatch-atomic-exchange-control" => new(string.Empty, PICK + """
            private IWork _held;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); Interlocked.Exchange(ref _held, _q[0]); }
            public void Set() => _held.Run(_box);
            """, None),
        "dispatch-ref-local-opaque" => new(string.Empty, PICK + $$"""
            private IWork _held;
            public Registry() { ref var cell = ref _held; cell = {{ODD}} ? (IWork)Activator.CreateInstance(typeof(Loud))! : new Quiet(); }
            public void Set() => _held.Run(_box);
            """, [BOX_UNKNOWN]),
        "dispatch-library-stored" => new(string.Empty, PICK + """
            private readonly IWork[] _c = new IWork[2];
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); Stash.Store.Fill(_c, Pick(false)[0]); }
            public void Set() => _c[1].Run(_box);
            """, [BOX_UNKNOWN], UsesLibrary: true),
        "dispatch-library-stored-control" => new(string.Empty, PICK + """
            private readonly IWork[] _c = new IWork[2];
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); Stash.Store.Fill(_c, _q[0]); }
            public void Set() => _c[1].Run(_box);
            """, None, UsesLibrary: true),
        "dispatch-library-kept" => new(string.Empty, PICK + """
            private readonly Stash.Holder _holder = new Stash.Holder();
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _holder.Kept = Pick(false)[0]; }
            public void Set() => ((IWork)_holder.Kept).Run(_box);
            """, [BOX_UNKNOWN], UsesLibrary: true),
        "dispatch-library-kept-control" => new(string.Empty, PICK + """
            private readonly Stash.Holder _holder = new Stash.Holder();
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _holder.Kept = _q[0]; }
            public void Set() => ((IWork)_holder.Kept).Run(_box);
            """, None, UsesLibrary: true),
        "dispatch-task-run-sync" => new(string.Empty, PICK + """
            private readonly Task<IWork> _task;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _task = Task.Run(() => Pick(false)[0]); }
            public void Set() => _task.Result.Run(_box);
            """, [BOX_UNKNOWN]),
        "dispatch-task-run-sync-control" => new(string.Empty, PICK + """
            private readonly Task<IWork> _task;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _task = Task.Run(() => _q[0]); }
            public void Set() => _task.Result.Run(_box);
            """, None),
        "dispatch-start-new-async" => new(string.Empty, PICK + """
            private readonly Task<Task<IWork>> _outer;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _outer = Task.Factory.StartNew(async () => { await Task.Yield(); return Pick(false)[0]; }); }
            public void Set() => _outer.Result.Result.Run(_box);
            """, [BOX_UNKNOWN]),
        "dispatch-start-new-async-control" => new(string.Empty, PICK + """
            private readonly Task<Task<IWork>> _outer;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _outer = Task.Factory.StartNew(async () => { await Task.Yield(); return _q[0]; }); }
            public void Set() => _outer.Result.Result.Run(_box);
            """, None),
        "dispatch-no-receiver-delegate" => new(string.Empty, PICK + $$"""
            private readonly Func<IWork> _make;
            public static IWork Make() => new Loud();
            public Registry() { _q[0] = new Quiet(); _make = (Func<IWork>)typeof(Registry).GetMethod("Make")!.CreateDelegate(typeof(Func<IWork>)); }
            public void Set() => ({{ODD}} ? _make() : _q[0]).Run(_box);
            """, [BOX_UNKNOWN]),
        "dispatch-no-receiver-delegate-control" => new(string.Empty, PICK + $$"""
            private Func<IWork> _make;
            public Registry() { _q[0] = new Quiet(); }
            public void Set() => ({{ODD}} ? _make() : _q[0]).Run(_box);
            """, None),
        "dispatch-no-receiver-interface" => new("""
            public interface ISource { IWork Get(); }
            public sealed class Source : ISource { public IWork Get() => new Loud(); }
            """, PICK + $$"""
            private readonly ISource _source = (ISource)Activator.CreateInstance(typeof(Source))!;
            public Registry() { _q[0] = new Quiet(); }
            public void Set() => ({{ODD}} ? _source.Get() : _q[0]).Run(_box);
            """, [BOX_UNKNOWN]),
        "dispatch-no-receiver-interface-control" => new("""
            public interface ISource { IWork Get(); }
            public sealed class Source : ISource { public IWork Get() => new Loud(); }
            """, PICK + $$"""
            private ISource _source;
            public Registry() { _q[0] = new Quiet(); }
            public void Set() => ({{ODD}} ? _source.Get() : _q[0]).Run(_box);
            """, None),
        "dispatch-fate-async-return" => new(string.Empty, PICK + """
            private readonly IWork _held;
            private readonly Task<IWork> _task;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _held = Pick(false)[0]; _task = Stash.Runner.Run(async () => { await Task.Yield(); return _held; }); }
            public void Set() => _task.Result.Run(_box);
            """, [BOX_UNKNOWN], UsesLibrary: true),
        "dispatch-fate-async-return-control" => new(string.Empty, PICK + """
            private readonly IWork _held;
            private readonly Task<IWork> _task;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _held = _q[0]; _task = Stash.Runner.Run(async () => { await Task.Yield(); return _held; }); }
            public void Set() => _task.Result.Run(_box);
            """, None, UsesLibrary: true),
        "dispatch-library-output" => new(string.Empty, PICK + """
            private readonly Stash.Holder _holder = new Stash.Holder();
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); Stash.Cache.Set(_holder, Pick(false)[0]); }
            public void Set() { Stash.Cache.TryGet(_holder, out var work); ((IWork)work).Run(_box); }
            """, [BOX_UNKNOWN], UsesLibrary: true),
        "dispatch-library-output-control" => new(string.Empty, PICK + """
            private readonly Stash.Holder _holder = new Stash.Holder();
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); Stash.Cache.Set(_holder, _q[0]); }
            public void Set() { Stash.Cache.TryGet(_holder, out var work); ((IWork)work).Run(_box); }
            """, None, UsesLibrary: true),
        "dispatch-library-result-task" => new(string.Empty, PICK + """
            private readonly Task<object> _task;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _task = Stash.Wrap.FromValue(Pick(false)[0]); }
            public void Set() => ((IWork)_task.Result).Run(_box);
            """, [BOX_UNKNOWN], UsesLibrary: true),
        "dispatch-library-result-task-control" => new(string.Empty, PICK + """
            private readonly Task<object> _task;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _task = Stash.Wrap.FromValue(_q[0]); }
            public void Set() => ((IWork)_task.Result).Run(_box);
            """, None, UsesLibrary: true),
        "dispatch-awaited-async" => new(string.Empty, PICK + """
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); }
            private async Task<IWork> WorkAsync() { await Task.Yield(); return Pick(false)[0]; }
            private async Task SetAsync() => (await WorkAsync()).Run(_box);
            public void Set() => SetAsync().GetAwaiter().GetResult();
            """, [AWAITED_UNKNOWN], NaturalOrderOnly: true),
        "dispatch-awaited-async-control" => new(string.Empty, PICK + """
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); }
            private async Task<IWork> WorkAsync() { await Task.Yield(); return _q[0]; }
            private async Task SetAsync() => (await WorkAsync()).Run(_box);
            public void Set() => SetAsync().GetAwaiter().GetResult();
            """, None, NaturalOrderOnly: true),
        "dispatch-dictionary-copy-keys" => new(string.Empty, PICK + $$"""
            private readonly Dictionary<IWork, IWork> _copy;
            private IWork Get() => {{ODD}} ? (IWork)Activator.CreateInstance(typeof(Loud))! : _q[0];
            public Registry() { _q[0] = new Quiet(); var map = new Dictionary<IWork, IWork>(); map[_q[0]] = Get(); _copy = new Dictionary<IWork, IWork>(map); }
            public void Set() { foreach (var key in _copy.Keys) key.Run(_box); }
            """, None),
        "dispatch-dictionary-copy-values" => new(string.Empty, PICK + $$"""
            private readonly Dictionary<IWork, IWork> _copy;
            private IWork Get() => {{ODD}} ? (IWork)Activator.CreateInstance(typeof(Loud))! : _q[0];
            public Registry() { _q[0] = new Quiet(); var map = new Dictionary<IWork, IWork>(); map[_q[0]] = Get(); _copy = new Dictionary<IWork, IWork>(map); }
            public void Set() { foreach (var value in _copy.Values) value.Run(_box); }
            """, [BOX_UNKNOWN]),
        "dispatch-dictionary-pairs-keys" => new(string.Empty, PICK + $$"""
            private readonly List<KeyValuePair<IWork, IWork>> _pairs;
            private IWork Get() => {{ODD}} ? (IWork)Activator.CreateInstance(typeof(Loud))! : _q[0];
            public Registry() { _q[0] = new Quiet(); var map = new Dictionary<IWork, IWork>(); map[_q[0]] = Get(); _pairs = new List<KeyValuePair<IWork, IWork>>(map); }
            public void Set() => _pairs[0].Key.Run(_box);
            """, None),
        "dispatch-dictionary-pairs-values" => new(string.Empty, PICK + $$"""
            private readonly List<KeyValuePair<IWork, IWork>> _pairs;
            private IWork Get() => {{ODD}} ? (IWork)Activator.CreateInstance(typeof(Loud))! : _q[0];
            public Registry() { _q[0] = new Quiet(); var map = new Dictionary<IWork, IWork>(); map[_q[0]] = Get(); _pairs = new List<KeyValuePair<IWork, IWork>>(map); }
            public void Set() => _pairs[0].Value.Run(_box);
            """, [BOX_UNKNOWN]),
        "dispatch-keeper-resolved-late" => new(string.Empty, PICK + """
            private readonly Stash.Holder _good = new Stash.Holder();
            private Stash.Holder Next() => _good;
            private Stash.Holder GetGood() => Next();
            public Registry() { _q[0] = new Quiet(); Stash.Cache.Set((Stash.Holder)Activator.CreateInstance(typeof(Stash.Holder))!, (IWork)Activator.CreateInstance(typeof(Loud))!); Stash.Cache.Set(GetGood(), _q[0]); }
            public void Set() { Stash.Cache.TryGet(GetGood(), out var work); ((IWork)work).Run(_box); }
            """, None, UsesLibrary: true),
        "dispatch-keeper-resolved-late-in-set" => new(string.Empty, PICK + """
            private readonly Stash.Holder _good = new Stash.Holder();
            private Stash.Holder Next() => _good;
            private Stash.Holder GetGood() => Next();
            public Registry() { _q[0] = new Quiet(); Stash.Cache.Set(GetGood(), _q[0]); }
            public void Set() { Stash.Cache.Set((Stash.Holder)Activator.CreateInstance(typeof(Stash.Holder))!, (IWork)Activator.CreateInstance(typeof(Loud))!); Stash.Cache.TryGet(GetGood(), out var work); ((IWork)work).Run(_box); }
            """, None, UsesLibrary: true),
        "dispatch-keeper-resolved-late-control" => new(string.Empty, PICK + """
            private readonly Stash.Holder _good = new Stash.Holder();
            public Registry() { _q[0] = new Quiet(); Stash.Cache.Set((Stash.Holder)Activator.CreateInstance(typeof(Stash.Holder))!, (IWork)Activator.CreateInstance(typeof(Loud))!); Stash.Cache.Set(_good, _q[0]); }
            public void Set() { Stash.Cache.TryGet(_good, out var work); ((IWork)work).Run(_box); }
            """, None, UsesLibrary: true),
        "dispatch-keeper-nested-work" => new("""
            public sealed class WorkHolder { public IWork Work; }
            """, PICK + """
            private readonly Stash.Holder _good = new Stash.Holder();
            private Stash.Holder Next() => _good;
            private Stash.Holder GetGood() => Next();
            public Registry() { _q[0] = new Quiet(); Stash.Cache.Set((Stash.Holder)Activator.CreateInstance(typeof(Stash.Holder))!, new WorkHolder { Work = (IWork)Activator.CreateInstance(typeof(Loud))! }); Stash.Cache.Set(GetGood(), new WorkHolder { Work = _q[0] }); }
            public void Set() { Stash.Cache.TryGet(GetGood(), out var holder); ((WorkHolder)holder).Work.Run(_box); }
            """, [BOX_UNKNOWN], UsesLibrary: true),
        "dispatch-keeper-nested-work-control" => new("""
            public sealed class WorkHolder { public IWork Work; }
            """, PICK + """
            private readonly Stash.Holder _good = new Stash.Holder();
            public Registry() { _q[0] = new Quiet(); Stash.Cache.Set((Stash.Holder)Activator.CreateInstance(typeof(Stash.Holder))!, new WorkHolder { Work = (IWork)Activator.CreateInstance(typeof(Loud))! }); Stash.Cache.Set(_good, new WorkHolder { Work = _q[0] }); }
            public void Set() { Stash.Cache.TryGet(_good, out var holder); ((WorkHolder)holder).Work.Run(_box); }
            """, None, UsesLibrary: true),
        "locator-get-required-service" => new(string.Empty, PROVIDER + """
            public void Set() => _provider.GetRequiredService<IWork>().Run(_box);
            """, None, Registrations: "services.AddSingleton<IWork, Quiet>();"),
        "locator-get-service" => new(string.Empty, PROVIDER + """
            public void Set() => _provider.GetService<IWork>()!.Run(_box);
            """, None, Registrations: "services.AddSingleton<IWork, Quiet>();"),
        "locator-get-service-by-type" => new(string.Empty, PROVIDER + """
            public void Set() => ((IWork)_provider.GetService(typeof(IWork))!).Run(_box);
            """, None, Registrations: "services.AddSingleton<IWork, Quiet>();"),
        "locator-factory-opaque" => new(string.Empty, PROVIDER + """
            public void Set() => _provider.GetRequiredService<IWork>().Run(_box);
            """, [PROVIDER_UNKNOWN], Registrations: "services.AddSingleton<IWork>(sp => (IWork)Activator.CreateInstance(typeof(Loud))!);"),
        "locator-unregistered" => new(string.Empty, PROVIDER + """
            public void Set() => _provider.GetService<IWork>()!.Run(_box);
            """, [PROVIDER_UNKNOWN]),
        "f1-handoff-alias-release" => new(USE, LOCKS + $$"""
            private object _alias;
            public Registry() { _alias = _gate; }
            private static void Leave(object g) { if (Monitor.IsEntered(g)) Monitor.Exit(g); }
            public void Set() { IUse use = {{ODD}} ? new Ignore() : (IUse)Activator.CreateInstance(typeof(Ignore))!; use.Do(() => _alias = new object()); Monitor.Enter(_gate); Leave(_alias); _x = 2; if (Monitor.IsEntered(_gate)) Monitor.Exit(_gate); }
            """, [ALIAS_RACE]),
        "f1-base-two-region-alias" => new(string.Empty, LOCKS + $$"""
            private object _alias;
            public Registry() { _alias = _gate; }
            private static void Leave(object g) { if (Monitor.IsEntered(g)) Monitor.Exit(g); }
            public void Set() { if ({{ODD}}) _alias = new object(); Monitor.Enter(_gate); Leave(_alias); _x = 2; if (Monitor.IsEntered(_gate)) Monitor.Exit(_gate); }
            """, None),
        "f1-direct-gate-control" => new(USE, LOCKS + $$"""
            private object _alias;
            public Registry() { _alias = _gate; }
            private static void Leave(object g) { if (Monitor.IsEntered(g)) Monitor.Exit(g); }
            public void Set() { IUse use = {{ODD}} ? new Ignore() : (IUse)Activator.CreateInstance(typeof(Ignore))!; use.Do(() => _alias = new object()); Monitor.Enter(_gate); Leave(_gate); _x = 2; if (Monitor.IsEntered(_gate)) Monitor.Exit(_gate); }
            """, [X_RACE]),
        "fate-field-partial" => new(string.Empty, """
            private readonly Action<Box>[] _q = new Action<Box>[2];
            private readonly Action<Box>[] _v = new Action<Box>[2];
            private readonly Box _box = new Box();
            private readonly List<Box> _items = new List<Box>();
            private readonly Action<Box> _act;
            private Span<Action<Box>> PickAction(bool useQ) => useQ ? _q.AsSpan() : new Memory<Action<Box>>(_v, 1, 1).Span;
            public Registry() { _items.Add(_box); _q[0] = box => { }; _v[1] = box => box.Value = 2; _act = PickAction(false)[0]; }
            public void Fill() => _box.Value = 1;
            public void Set() => _items.ForEach(_act);
            """, None),
        "dispatch-captured-variable" => new(string.Empty, PICK + """
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); }
            public void Set() { IWork work = Pick(false)[0]; Action run = () => work.Run(_box); run(); }
            """, [BOX_UNKNOWN]),
        "dispatch-captured-variable-opaque" => new(string.Empty, PICK + $$"""
            public Registry() { _q[0] = new Quiet(); }
            public void Set() { IWork work = {{ODD}} ? (IWork)Activator.CreateInstance(typeof(Loud))! : _q[0]; Action run = () => work.Run(_box); run(); }
            """, [BOX_UNKNOWN]),
        "dispatch-captured-variable-control" => new(string.Empty, PICK + """
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); }
            public void Set() { IWork work = _q[0]; Action run = () => work.Run(_box); run(); }
            """, None),
        "dispatch-static-field" => new(string.Empty, PICK + """
            private static IWork s_work;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); s_work = Pick(false)[0]; }
            public void Set() => s_work.Run(_box);
            """, [BOX_UNKNOWN]),
        "dispatch-static-field-control" => new(string.Empty, PICK + """
            private static IWork s_work;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); s_work = _q[0]; }
            public void Set() => s_work.Run(_box);
            """, None),
        "dispatch-task-waitasync" => new(string.Empty, PICK + """
            private readonly Task<IWork> _task;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _task = Task.FromResult(Pick(false)[0]); }
            public void Set() => _task.WaitAsync(CancellationToken.None).Result.Run(_box);
            """, [BOX_UNKNOWN]),
        "dispatch-task-waitasync-control" => new(string.Empty, PICK + """
            private readonly Task<IWork> _task;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _task = Task.FromResult(_q[0]); }
            public void Set() => _task.WaitAsync(CancellationToken.None).Result.Run(_box);
            """, None),
        "dispatch-task-whenany-collection" => new(string.Empty, PICK + TASKS + """
            private readonly List<Task<IWork>> _tasks = new List<Task<IWork>>();
            public Registry() { _tq[0] = Task.FromResult<IWork>(new Quiet()); _tv[1] = Task.FromResult<IWork>(new Loud()); _tasks.Add(PickTask(false)[0]); }
            public void Set() => Task.WhenAny(_tasks).Result.Result.Run(_box);
            """, None),
        "dispatch-struct-place" => new(SLOT_HOLDER, HOLDERS + """
            public void Set() => PickHolder(false)[0].Slot.Work.Run(_box);
            """, [BOX_UNKNOWN]),
        "dispatch-struct-place-copy" => new(SLOT_HOLDER, HOLDERS + """
            public void Set() { var slot = PickHolder(false)[0].Slot; slot.Work.Run(_box); }
            """, None),
        "dispatch-struct-place-control" => new(SLOT_HOLDER, HOLDERS + """
            public void Set() => _hq[0].Slot.Work.Run(_box);
            """, None),
        "dispatch-library-kept-stored" => new(string.Empty, PICK + """
            private readonly Stash.Holder _holder = new Stash.Holder();
            private object _taken;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _holder.Kept = Pick(false)[0]; _taken = _holder.Kept; }
            public void Set() => ((IWork)_taken).Run(_box);
            """, [BOX_UNKNOWN], UsesLibrary: true),
        "dispatch-library-kept-stored-control" => new(string.Empty, PICK + """
            private readonly Stash.Holder _holder = new Stash.Holder();
            private object _taken;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); _holder.Kept = _q[0]; _taken = _holder.Kept; }
            public void Set() => ((IWork)_taken).Run(_box);
            """, None, UsesLibrary: true),
        "dispatch-library-output-stored" => new(string.Empty, PICK + """
            private readonly Stash.Holder _cache = new Stash.Holder();
            private object _taken;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); Stash.Cache.Set(_cache, Pick(false)[0]); Stash.Cache.TryGet(_cache, out var kept); _taken = kept; }
            public void Set() => ((IWork)_taken).Run(_box);
            """, [BOX_UNKNOWN], UsesLibrary: true),
        "dispatch-library-output-stored-control" => new(string.Empty, PICK + """
            private readonly Stash.Holder _cache = new Stash.Holder();
            private object _taken;
            public Registry() { _q[0] = new Quiet(); _v[1] = new Loud(); Stash.Cache.Set(_cache, _q[0]); Stash.Cache.TryGet(_cache, out var kept); _taken = kept; }
            public void Set() => ((IWork)_taken).Run(_box);
            """, None, UsesLibrary: true),
        "dispatch-awaiter-result" => new(string.Empty, PICK + $$"""
            public static Task<IWork> Make() => Task.FromResult<IWork>(new Loud());
            public Registry() { _q[0] = new Quiet(); }
            public void Set() { Task<IWork> task = {{ODD}} ? Task.FromResult(_q[0]) : (Task<IWork>)typeof(Registry).GetMethod("Make")!.Invoke(null, null)!; task.GetAwaiter().GetResult().Run(_box); }
            """, [BOX_UNKNOWN]),
        "dispatch-awaiter-result-control" => new(string.Empty, PICK + """
            public Registry() { _q[0] = new Quiet(); }
            public void Set() { Task<IWork> task = Task.FromResult(_q[0]); task.GetAwaiter().GetResult().Run(_box); }
            """, None),
        "dispatch-task-result-local" => new(string.Empty, PICK + $$"""
            public static Task<IWork> Make() => Task.FromResult<IWork>(new Loud());
            public Registry() { _q[0] = new Quiet(); }
            public void Set() { Task<IWork> task = {{ODD}} ? Task.FromResult(_q[0]) : (Task<IWork>)typeof(Registry).GetMethod("Make")!.Invoke(null, null)!; task.Result.Run(_box); }
            """, [BOX_UNKNOWN]),
        "dispatch-task-result-local-control" => new(string.Empty, PICK + """
            public Registry() { _q[0] = new Quiet(); }
            public void Set() { Task<IWork> task = Task.FromResult(_q[0]); task.Result.Run(_box); }
            """, None),
        "dispatch-unwrap" => new(string.Empty, PICK + $$"""
            public static Task<Task<IWork>> MakeOuter() => Task.FromResult(Task.FromResult<IWork>(new Loud()));
            public Registry() { _q[0] = new Quiet(); }
            public void Set() { Task<Task<IWork>> outer = {{ODD}} ? Task.FromResult(Task.FromResult(_q[0])) : (Task<Task<IWork>>)typeof(Registry).GetMethod("MakeOuter")!.Invoke(null, null)!; outer.Unwrap().Result.Run(_box); }
            """, [BOX_UNKNOWN]),
        "dispatch-unwrap-control" => new(string.Empty, PICK + """
            public Registry() { _q[0] = new Quiet(); }
            public void Set() { Task<Task<IWork>> outer = Task.FromResult(Task.FromResult(_q[0])); outer.Unwrap().Result.Run(_box); }
            """, None),
        "dispatch-pair-value" => new(string.Empty, PICK + $$"""
            public Registry() { _q[0] = new Quiet(); }
            public void Set() => ((IWork)({{ODD}} ? new KeyValuePair<int, object>(0, _q[0]) : Stash.Pairs.Make(new Loud())).Value).Run(_box);
            """, [BOX_UNKNOWN], UsesLibrary: true),
        "dispatch-pair-value-control" => new(string.Empty, PICK + """
            public Registry() { _q[0] = new Quiet(); }
            public void Set() => ((IWork)new KeyValuePair<int, object>(0, _q[0]).Value).Run(_box);
            """, None, UsesLibrary: true),
        "dispatch-combined-delegate" => new(string.Empty, PICK + """
            public static void LoudRun(Box box) => box.Value = 2;
            private readonly Action<Box> _quietRun = box => { };
            public void Set() { Action<Box> run = _quietRun + (Action<Box>)typeof(Registry).GetMethod("LoudRun")!.CreateDelegate(typeof(Action<Box>)); run(_box); }
            """, [BOX_UNKNOWN]),
        "dispatch-combined-delegate-control" => new(string.Empty, PICK + """
            private readonly Action<Box> _quietRun = box => { };
            public void Set() { Action<Box> run = _quietRun + (Action<Box>)(box => { }); run(_box); }
            """, None),
        _ => throw new ArgumentOutOfRangeException(nameof(input), input, null)
    };
}
