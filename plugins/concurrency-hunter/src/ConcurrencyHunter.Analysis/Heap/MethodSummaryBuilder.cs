using System.Globalization;
using System.Numerics;
using ConcurrencyHunter.Analysis;
using System.Runtime.CompilerServices;
using ConcurrencyHunter.Accesses;
using ConcurrencyHunter.CallGraph;
using ConcurrencyHunter.Ir;

namespace ConcurrencyHunter.Heap;

/// <summary>
/// Summarizes one body from its SSA IR, symbolically in its receiver, parameters, captured variables, statics, allocations and
/// call results. Values and dependencies are solved to a fixpoint over the body's definitions, so phis in loops converge; a
/// path grows to at most <see cref="AnalysisLimits.MaxAccessPathDepth"/> segments and is a wildcard beyond.
/// </summary>
public static class MethodSummaryBuilder
{
    private static readonly HashSet<string> PRIMITIVE_TYPES = new(StringComparer.Ordinal)
    {
        "bool", "byte", "sbyte", "short", "ushort", "int", "uint", "long", "ulong", "float", "double", "decimal", "char", "nint", "nuint"
    };

    private static readonly ConditionalWeakTable<ProgramIndex, HashSet<string>> DISPATCHED_WITH_BODY = new();

    /// <summary><paramref name="bodies"/> resolves a nested body id, so a delegate creation knows whether its target uses the
    /// receiver; without it a target body that is not at hand is assumed to use it.</summary>
    /// <param name="body">The body to summarize.</param>
    /// <param name="index">The program index the body's calls, methods and types are resolved against.</param>
    /// <param name="limits">The analysis limits, such as the maximum access path depth.</param>
    /// <param name="bodies">Resolves a nested body id to its body, or <see langword="null"/> when none are at hand.</param>
    /// <param name="reachable">The reachable set that decides whether a callee has a body in the run
    /// (<see cref="ReachableSetResult.HasBody"/>); <see langword="null"/> for its source body.</param>
    public static MethodSummary Build(IrBody body, ProgramIndex index, AnalysisLimits limits, Func<string, IrBody?>? bodies = null,
                                      ReachableSetResult? reachable = null)
    {
        WorkCancellation.Check();
        return new Builder(body, index, limits, bodies, reachable).Build();
    }

    /// <summary>The method ids a virtual or interface call could run a source body for: every source-bodied method, and every method
    /// such a method overrides or implements, directly or through the methods it overrides. A source body the run has not is still
    /// one: the heap decides each receiver of such a call, and sees one whose implementation has no body in the run through the type
    /// declaring that implementation (ADR 0019).</summary>
    /// <param name="index">The program whose methods are scanned; the result is cached per index.</param>
    private static HashSet<string> DispatchedWithBody(ProgramIndex index) =>
        DISPATCHED_WITH_BODY.GetValue(index, program =>
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var method in program.Methods.Where(method => method.HasSourceBody))
            {
                WorkCancellation.Check();
                ids.Add(method.MethodId);
                ids.UnionWith(method.ImplementedInterfaceMethodIds);
                var visited = new HashSet<string>(StringComparer.Ordinal);
                for (var overridden = method.OverriddenMethodId; overridden is not null && visited.Add(overridden);
                     overridden = program.Method(overridden)?.OverriddenMethodId)
                {
                    WorkCancellation.Check();
                    ids.Add(overridden);
                    ids.UnionWith(program.Method(overridden)?.ImplementedInterfaceMethodIds ?? []);
                }
            }

            return ids;
        });

    private sealed class Builder
    {
        /// <summary>How far the selector proves the offsets of a chain of slices before it gives up on the cell.</summary>
        private const int SELECTOR_BUDGET = 4;

        /// <summary>How far the chain of slices is unwound to find the collection it cuts, past the budget for its offsets.</summary>
        private const int SLICE_DEPTH = 32;

        /// <summary>One copy of each guard text the summary's predicates carry: a guard is restated for every access it decides.</summary>
        private readonly StringPool _strings = new();
        private readonly IrBody _body;
        private readonly ProgramIndex _index;
        private readonly AnalysisLimits _limits;
        private readonly Func<string, IrBody?>? _bodies;
        private readonly ReachableSetResult? _reachable;
        private readonly IrOperation[] _operations;
        private readonly Dictionary<int, IrValue> _values;
        private readonly Dictionary<int, IrOperation> _definitions = [];
        private readonly Dictionary<int, int> _parameterOrdinals;

        /// <summary>The capture cells of the variables this body captures from an enclosing one, by symbol key.</summary>
        private readonly Dictionary<string, IrClosureCell> _capturedKeys;

        /// <summary>Every capture cell the body knows, by symbol key: those it captures, those it reads back (question 153), those a
        /// delegate it creates reaches, and those any lambda or local function of the ordinary member holding the body captures — the
        /// member's own body, or a lambda or a local function declaring a variable that a body nested in it captures (TD-070).</summary>
        private readonly Dictionary<string, IrClosureCell> _cells;
        private readonly Dictionary<int, HashSet<AbstractValue>> _points = [];
        private readonly Dictionary<int, HashSet<ValueDependency>> _dependencies = [];
        private readonly Dictionary<int, HashSet<UnknownSource>> _unknown = [];
        // Whether a value may be an unnamed object by what the body alone knows (SummaryValue.MayBeUnnamed).
        private readonly Dictionary<int, bool> _mayBeUnnamed = [];
        private readonly Dictionary<int, HashSet<int>> _sourceCalls = [];
        private readonly Dictionary<int, HashSet<int>> _completions = [];
        private readonly Dictionary<int, HashSet<(int Call, int Depth)>> _completedCalls = [];
        private readonly Dictionary<int, HashSet<int>> _workValues;
        private readonly HashSet<int> _modeledCalls = [];
        private readonly Dictionary<int, int> _unwrapped = [];

        /// <summary>The values that are the same task as another (<see cref="IrTaskKind.Same"/>), by value: each is that value in every
        /// respect the summary follows, its objects, its unknown sources and the calls and completions it comes from.</summary>
        private readonly Dictionary<int, int> _sameTasks = [];

        /// <summary>The values a constructor creates that are the new task of its site instead, by value: the call's.</summary>
        private readonly Dictionary<int, int> _createdTasks = [];

        /// <summary>The results of the calls of <see cref="IrJoinKind.Result"/> joins, by value: the join, whose one handle is the task
        /// the result is the completion value of, as an await's result is.</summary>
        private readonly Dictionary<int, IrJoinOperation> _resultJoins = [];

        /// <summary>What each <c>foreach</c> of the body enumerates, by its enumeration id: the receiver of its <c>GetEnumerator</c>.</summary>
        private readonly Dictionary<int, int> _enumerated = [];

        /// <summary>The <c>GetEnumerator</c> call of each <c>foreach</c> of the body, by its enumeration id.</summary>
        private readonly Dictionary<int, IrCallOperation> _enumerators = [];
        private Dictionary<int, int>? _blockOf;
        private Dictionary<int, int>? _positionOf;
        private Dictionary<int, List<IrOperation>>? _uses;
        private Dictionary<string, List<IrValue>>? _versions;
        private HashSet<int?>? _cellBindings;
        private Dictionary<int, IrCallOperation>? _constructors;

        /// <summary>The merges <see cref="Slice"/> is unwinding, so that a loop round one ends there.</summary>
        private readonly HashSet<int> _mergesUnwound = [];

        /// <summary>The slice each merge of windows is at each depth it was met at, where no loop round it decided the answer.</summary>
        private readonly Dictionary<(int Merge, int Depth), SliceOf> _mergesMet = [];

        /// <summary>How many times a walk of <see cref="Slice"/> met a merge it was already inside or ran out of budget: an answer that
        /// changed this count depends on the walk it was reached by.</summary>
        private int _mergeCycles;

        /// <summary>How many more merges the current walk of <see cref="Slice"/> may unwind (<see cref="MERGE_BUDGET"/>).</summary>
        private int _mergeBudget;
        private ulong[][]? _dominators;

        /// <summary>The state of the <see cref="Producers"/> walks, one for each depth a walk nests in another, and that depth.</summary>
        private readonly List<ProducerWalk> _producerWalks = [];
        private int _producerDepth;

        /// <summary>The guards of each block, by block ordinal: every operation of a block has its guards.</summary>
        private readonly Dictionary<int, IReadOnlyList<(int Value, bool Expected)>> _guards = [];

        /// <summary>The predicates of each block's guards, by block ordinal: every operation of a block has its guards.</summary>
        private readonly Dictionary<int, IReadOnlyList<SummaryPredicate>> _conditions = [];

        /// <summary>The predicate of each guard, by its condition and the outcome it must have: one guard decides every block it
        /// dominates.</summary>
        private readonly Dictionary<(int Value, bool Expected), SummaryPredicate> _predicates = [];

        internal Builder(IrBody body, ProgramIndex index, AnalysisLimits limits, Func<string, IrBody?>? bodies, ReachableSetResult? reachable)
        {
            _body = body;
            _index = index;
            _limits = limits;
            _bodies = bodies;
            _reachable = reachable;
            _operations = body.Blocks.SelectMany(block => block.Operations).ToArray();
            _workValues = ReachableSet.WorkOfCalls(_operations);
            _values = body.Values.ToDictionary(value => value.Id);
            foreach (var operation in _operations)
            {
                WorkCancellation.Check();
                foreach (var defined in operation.DefinedValues)
                {
                    WorkCancellation.Check();
                    _definitions[defined] = operation;
                }
            }

            _parameterOrdinals = body.Parameters.ToDictionary(parameter => parameter.Value, parameter => parameter.Ordinal);
            _capturedKeys = _operations.OfType<IrCaptureOperation>().Select(capture => capture.Cell).OfType<IrClosureCell>()
                                       .DistinctBy(cell => cell.SymbolKey, StringComparer.Ordinal)
                                       .ToDictionary(cell => cell.SymbolKey, StringComparer.Ordinal);
            // A lambda or a local function declares variables too, which a body nested in it may capture without any delegate this body
            // creates: the cells of every body of the ordinary member are known to each of its bodies, keyed by symbol, so a body sees
            // exactly the cells of its own variables and of those it captures.
            var member = body.Kind == IrBodyKind.Method ? index.Method(body.BodyId) : index.MemberOfNestedBody(body.BodyId);
            var nested = bodies is not null
                ? (member?.NestedBodyIds ?? []).Select(bodies).OfType<IrBody>()
                                               .SelectMany(inner => inner.Blocks).SelectMany(block => block.Operations)
                                               .OfType<IrCaptureOperation>().Select(capture => capture.Cell)
                : [];
            _cells = _capturedKeys.Values
                                  .Concat(_operations.OfType<IrLoadCapturedOperation>().Select(load => load.Cell))
                                  .Concat(_operations.OfType<IrCreateDelegateOperation>().SelectMany(create => create.CapturedCells))
                                  .Concat(nested)
                                  .OfType<IrClosureCell>()
                                  .DistinctBy(cell => cell.SymbolKey, StringComparer.Ordinal)
                                  .ToDictionary(cell => cell.SymbolKey, StringComparer.Ordinal);
            var callResults = _operations.OfType<IrCallOperation>().Where(call => call.ResultValue is not null)
                                         .ToDictionary(call => call.Id, call => call.ResultValue!.Value);
            foreach (var operation in _operations)
            {
                WorkCancellation.Check();
                switch (operation)
                {
                    case IrSpawnOperation { HandleValue: int handle }:
                        ModelCall(handle);
                        break;
                    case IrTimerOperation { ResultValue: int result }:
                        ModelCall(result);
                        break;
                    case IrUnwrapOperation unwrap:
                        ModelCall(unwrap.ResultValue);
                        _unwrapped[unwrap.ResultValue] = unwrap.OuterValue;
                        break;
                    case IrWhenAllOperation whenAll:
                        ModelCall(whenAll.ResultValue);
                        break;
                    case IrTaskOperation { Kind: IrTaskKind.Same, ResultValue: int same, TaskValue: int task }:
                        _sameTasks[same] = task;
                        break;
                    case IrJoinOperation { Kind: IrJoinKind.Result, HandleValues: [_] } join when callResults.TryGetValue(join.CallOperationId, out var read):
                        ModelCall(read);
                        _resultJoins[read] = join;
                        break;
                    case IrTaskOperation { ResultValue: int given } task:
                        ModelCall(given);
                        if (_definitions.GetValueOrDefault(given) is IrAllocateOperation)
                            _createdTasks[given] = task.CallOperationId;
                        break;
                    case IrCallOperation { EnumerationRole: IrEnumerationRole.GetEnumerator, EnumerationId: int enumeration, ReceiverValue: int enumerated } call:
                        _enumerated[enumeration] = enumerated;
                        _enumerators[enumeration] = call;
                        break;
                    // What a known call returns its model says, and the heap makes it so (R3).
                    case IrCallOperation { Library: { InRange: true, DeclaredOpaque: false, Result: not null }, ResultValue: int modelled }:
                        ModelCall(modelled);
                        break;
                    case IrCallOperation { Library: { InRange: true, DeclaredOpaque: false, Outputs.Count: > 0 } } outputCall:
                        _modeledCalls.Add(outputCall.Id);
                        break;
                }
            }
        }

        /// <summary>Marks the call defining <paramref name="value"/> as one whose result the heap models: a handle, a tail or a group.</summary>
        /// <param name="value">The value a call defines.</param>
        private void ModelCall(int value)
        {
            if (DefiningCall(value) is int call)
                _modeledCalls.Add(call);
        }

        private int? DefiningCall(int value) =>
            _definitions.TryGetValue(value, out var definition) && definition is IrCallOperation call && call.ResultValue == value ? call.Id : null;

        private const string UNSUPPORTED = "unsupported";

        internal MethodSummary Build()
        {
            Solve();
            var delegates = FinalDelegates();
            var held = HeldLocks();

            // The atomic marks of the body, by the load or store each one makes atomic (TD-082).
            var atomic = _operations.OfType<IrAtomicOperation>()
                                    .Where(operation => operation.TargetOperationId is not null)
                                    .ToDictionary(operation => operation.TargetOperationId!.Value, operation => operation);
            var accesses = new List<SummaryAccess>();
            var referenceAccesses = new List<SummaryReferenceAccess>();
            var referenceReturns = new List<ReferenceTarget>();
            var collectionReturns = new List<ReferenceTarget>();
            var stores = new List<StoreTransfer>();
            var elements = new List<ElementTransfer>();
            var returns = new List<ReturnTransfer>();
            var yields = new HashSet<AbstractValue>();
            var delegateTransfers = new List<DelegateTransfer>();
            var calls = new List<CallTransfer>();
            var opaqueCalls = new List<SummaryOpaqueCall>();
            var argumentEffects = new List<SummaryArgumentEffect>();
            // The standing member effects among them, by the call each stands for.
            var standingEffects = new Dictionary<int, int>();
            var dynamicOperations = new List<SummaryDynamicOperation>();
            var unsupportedOperations = new List<SummaryUnsupportedOperation>();
            var capturedStores = new List<CapturedStore>();
            // Every copy of a struct held by value is taken from what defines it (R2).
            var copies = _body.Values.Where(IsStructCopy)
                              .Select(value => (Value: value, Sources: Final(CopySources(value), delegates)))
                              .Select(copy => new StructCopy(_definitions.TryGetValue(copy.Value.Id, out var definition) ? definition.Id : -1,
                                                             new HashSet<AbstractValue> { new StructCopyValue(copy.Value.Id, copy.Value.StructTypeKey!) },
                                                             copy.Sources)
                              {
                                  Overwritten = Overwritten(copy.Value.Id),
                                  FollowsPresence = FollowsPresence(copy.Value, copy.Sources)
                              })
                              .Where(copy => copy.Sources.Count != 0)
                              .ToList();
            // A struct parameter a lambda or a local function captures is its cell's storage, which starts holding the argument the call
            // passed: what each of its reference fields holds goes there, as into any storage a struct is copied into (R2, R4).
            foreach (var (value, ordinal) in _parameterOrdinals)
            {
                WorkCancellation.Check();
                if (_values[value].StructTypeKey is { } captured && CellOf(_values[value]) is { } cell)
                    copies.Add(new StructCopy(-1, new HashSet<AbstractValue> { CellStorage(cell, captured) }, new HashSet<AbstractValue> { new ParameterValue(ordinal) }));
            }
            foreach (var operation in _operations)
            {
                WorkCancellation.Check();
                var locks = held.GetValueOrDefault(operation.Id) ?? [];
                accesses.AddRange(CellAccesses(operation, locks, delegates, copies));
                accesses.AddRange(ReceiverCopies(operation, locks));
                switch (operation)
                {
                    case IrStoreReferenceOperation store when _values[store.Value].StructTypeKey is not null:
                        referenceAccesses.Add(new SummaryReferenceAccess(store.Id, SummaryAccessKind.Store,
                                                                         References(store.AddressValue), store.Provenance, locks,
                                                                         Dependencies(store.Value))
                        {
                            ReadModifyWriteOf = store.ReadModifyWriteOf,
                            StoredValue = Value(store.Value, delegates)
                        });
                        copies.Add(new StructCopy(store.Id, Final(Points(store.AddressValue), delegates), Final(Points(store.Value), delegates))
                        {
                            IsUnseenOutput = store.IsUnseenOutput
                        });
                        break;
                    case IrBoxOperation box:
                        copies.Add(new StructCopy(box.Id, Final(Points(box.ResultValue), delegates), Final(Points(box.OperandValue), delegates)));
                        break;
                    // An unboxing reads the whole storage of each box it may unbox (R2, R3).
                    case IrConvertOperation { ConversionKind: IrConversionKind.Unboxing } unboxing
                        when _values[unboxing.ResultValue].StructTypeKey is { } unboxed:
                        accesses.Add(new SummaryAccess(unboxing.Id, SummaryAccessKind.Load, StructStorage.WholeStorage(unboxed),
                                                       AccessBases(Final(Points(unboxing.OperandValue), delegates)), unboxing.Provenance, locks, null,
                                                       new HashSet<AbstractValue>(), new HashSet<ValueDependency>()));
                        break;
                    case IrLoadReferenceOperation load:
                        referenceAccesses.Add(new SummaryReferenceAccess(load.Id, SummaryAccessKind.Load,
                                                                         References(load.AddressValue), load.Provenance, locks,
                                                                         new HashSet<ValueDependency>()));
                        break;
                    case IrStoreReferenceOperation store:
                        referenceAccesses.Add(new SummaryReferenceAccess(store.Id, SummaryAccessKind.Store,
                                                                         References(store.AddressValue), store.Provenance, locks,
                                                                         Dependencies(store.Value))
                        {
                            ReadModifyWriteOf = store.ReadModifyWriteOf
                        });
                        break;
                    case IrLoadFieldOperation load:
                        var loadStorage = StorageCell(load.ReceiverValue);
                        accesses.Add(new SummaryAccess(load.Id, SummaryAccessKind.Load, load.Field, AccessBases(Points(load.ReceiverValue)),
                                                       load.Provenance, locks, null, Final(Points(load.ResultValue), delegates),
                                                       new HashSet<ValueDependency>())
                        {
                            Atomic = atomic.TryGetValue(load.Id, out var loadMark) ? loadMark.Effect : null,
                            IsFresh = load.ReceiverValue is int loadReceiver && IsFresh(loadReceiver),
                            HandedSlot = load.ReceiverValue is int handedLoad ? HandedSlotOf(handedLoad) : null,
                            Selector = loadStorage?.Selector,
                            SelectorTerm = loadStorage?.Term,
                            SelectorParameter = loadStorage?.Parameter,
                            SelectorWidth = loadStorage?.Width
                        });
                        break;
                    case IrStoreFieldOperation store:
                        var stored = Final(Points(store.Value), delegates);
                        var bases = Final(Points(store.ReceiverValue), delegates);
                        var storeStorage = StorageCell(store.ReceiverValue);
                        accesses.Add(new SummaryAccess(store.Id, SummaryAccessKind.Store, store.Field, AccessBases(bases), store.Provenance, locks,
                                                       store.ReadModifyWriteOf, stored, Dependencies(store.Value))
                        {
                            Atomic = atomic.TryGetValue(store.Id, out var storeMark) ? storeMark.Effect : null,
                            StoredValue = Value(store.Value, delegates),
                            ComparandLoad = Comparand(atomic, store.Id),
                            StoredTerm = Term(store.Value),
                            IsFresh = store.ReceiverValue is int storeReceiver && IsFresh(storeReceiver),
                            HandedSlot = store.ReceiverValue is int handedStore ? HandedSlotOf(handedStore) : null,
                            Selector = storeStorage?.Selector,
                            SelectorTerm = storeStorage?.Term,
                            SelectorParameter = storeStorage?.Parameter,
                            SelectorWidth = storeStorage?.Width
                        });
                        // A struct stored whole is copied into the field's storage; a scalar holds no object.
                        if (_values[store.Value].StructTypeKey is { } storedStruct)
                            copies.Add(new StructCopy(store.Id, StoragePlaces(store, storedStruct), stored));
                        else if (!IsValueType(store.Field.Type))
                            stores.Add(new StoreTransfer(store.Id, store.Field, bases, stored) { Producers = Producers(store.Value), MayBeUnnamed = _mayBeUnnamed[store.Value] });
                        break;
                    case IrStoreElementOperation element when Cell(element.ReceiverValue, element.IndexValues, element.NamesOneCell) is { } storeCell:
                        accesses.Add(new SummaryAccess(element.Id, SummaryAccessKind.Store, storeCell.Field,
                                                       AccessBases(Final(Points(storeCell.BaseValue), delegates)), element.Provenance, locks, null,
                                                       Final(Points(element.Value), delegates), Dependencies(element.Value))
                        {
                            Atomic = atomic.TryGetValue(element.Id, out var storeElementMark) ? storeElementMark.Effect : null,
                            ComparandLoad = Comparand(atomic, element.Id),
                            Selector = storeCell.Selector,
                            SelectorParameter = IndexParameter(element.ReceiverValue, element.IndexValues, element.NamesOneCell).Ordinal,
                            SelectorWidth = IndexParameter(element.ReceiverValue, element.IndexValues, element.NamesOneCell).Width,
                            SelectorTerm = storeCell.Term,
                            IsOnCollection = true
                        });
                        elements.AddRange(ElementStore(element, delegates, copies));
                        break;
                    case IrLoadElementOperation loadElement when Cell(loadElement.ReceiverValue, loadElement.IndexValues, loadElement.NamesOneCell) is { } loadCell:
                        accesses.Add(new SummaryAccess(loadElement.Id, SummaryAccessKind.Load, loadCell.Field,
                                                       AccessBases(Final(Points(loadCell.BaseValue), delegates)), loadElement.Provenance, locks, null,
                                                       Final(Points(loadElement.ResultValue), delegates), new HashSet<ValueDependency>())
                        {
                            Atomic = atomic.TryGetValue(loadElement.Id, out var loadElementMark) ? loadElementMark.Effect : null,
                            Selector = loadCell.Selector,
                            SelectorParameter = IndexParameter(loadElement.ReceiverValue, loadElement.IndexValues, loadElement.NamesOneCell).Ordinal,
                            SelectorWidth = IndexParameter(loadElement.ReceiverValue, loadElement.IndexValues, loadElement.NamesOneCell).Width,
                            SelectorTerm = loadCell.Term,
                            IsOnCollection = true
                        });
                        elements.Add(new ElementTransfer(loadElement.Id, ElementOperationKind.Load, Final(Points(Slice(loadElement.ReceiverValue).Array), delegates),
                                                         Final(Points(loadElement.ResultValue), delegates)));
                        break;
                    case IrStoreElementOperation element:
                        if (ParameterElement(element.ReceiverValue, element.IndexValues, element.NamesOneCell) is { } storeCollection)
                            referenceAccesses.Add(new SummaryReferenceAccess(element.Id, SummaryAccessKind.Store, [storeCollection],
                                                                             element.Provenance, locks, Dependencies(element.Value))
                            {
                                IsCollectionElement = true
                            });
                        else if (!IsFresh(Slice(element.ReceiverValue).Array))
                            argumentEffects.Add(StandingElement(element.Id, element.ReceiverValue, element.IndexValues, element.NamesOneCell, ELEMENT_WRITE,
                                                                element.Provenance, locks, delegates, Dependencies(element.Value)));
                        elements.AddRange(ElementStore(element, delegates, copies));
                        break;
                    case IrLoadElementOperation element:
                        if (ParameterElement(element.ReceiverValue, element.IndexValues, element.NamesOneCell) is { } loadCollection)
                            referenceAccesses.Add(new SummaryReferenceAccess(element.Id, SummaryAccessKind.Load, [loadCollection],
                                                                             element.Provenance, locks, new HashSet<ValueDependency>())
                            {
                                IsCollectionElement = true
                            });
                        else if (!IsFresh(Slice(element.ReceiverValue).Array))
                            argumentEffects.Add(StandingElement(element.Id, element.ReceiverValue, element.IndexValues, element.NamesOneCell, ELEMENT_READ,
                                                                element.Provenance, locks, delegates, new HashSet<ValueDependency>()));
                        elements.Add(new ElementTransfer(element.Id, ElementOperationKind.Load, Final(Points(Slice(element.ReceiverValue).Array), delegates),
                                                         Final(Points(element.ResultValue), delegates)));
                        break;
                    case IrYieldOperation { Value: int yielded }:
                        yields.UnionWith(Final(Points(yielded), delegates));
                        break;
                    case IrReturnOperation { Value: int returned, IsByRef: true }:
                        referenceReturns.AddRange(References(returned));
                        // A struct returned by reference is its storage, which a caller's operation through the reference reaches (R1).
                        if (_values[returned].StructTypeKey is not null)
                            returns.Add(new ReturnTransfer(operation.Id, Final(Points(returned), delegates), Dependencies(returned)));
                        break;
                    case IrReturnOperation { Value: int returned } @return:
                        // What the body hands back is only ever indexed if it is a collection; a return nothing names is kept as
                        // such, so an element operation on the result never takes the returns that do name one for all of them.
                        collectionReturns.Add(Collection(returned)?.Collection ?? ReferenceUnproven.Instance);
                        var handed = Final(Points(returned), delegates);
                        // A struct returned by value is a copy: one of the storage the receiver or a captured variable names is taken
                        // here, as a load takes one out of heap storage, and what the caller does to it never reaches that storage (R2).
                        if (_values[returned].StructTypeKey is { } returnedStruct && handed.Any(point => point is ThisValue or StructPlaceValue))
                        {
                            var copy = new StructCopyValue(returned, returnedStruct);
                            copies.Add(new StructCopy(@return.Id, new HashSet<AbstractValue> { copy }, handed)
                            {
                                FollowsPresence = FollowsPresence(_values[returned], handed)
                            });
                            handed = new HashSet<AbstractValue> { copy };
                        }
                        returns.Add(new ReturnTransfer(@return.Id, handed, Dependencies(returned))
                        {
                            MayBeUnnamed = _mayBeUnnamed[returned],
                            UnknownSources = _unknown[returned],
                            SourceCalls = _sourceCalls[returned],
                            Completions = _completions[returned],
                            CompletedCalls = _completedCalls[returned],
                            Producers = Producers(returned)
                        });
                        break;
                    case IrCreateDelegateOperation create:
                        delegateTransfers.Add(new DelegateTransfer(create.Id, delegates[Site(create)], Final(Points(create.ReceiverValue), delegates),
                                                                   create.TargetContainingTypeKey, create.TargetMethodTypeArgumentKeys, create.IsNonVirtual));
                        break;
                    case IrCallOperation call when IsOpaque(call):
                        opaqueCalls.Add(new SummaryOpaqueCall(call.Id, call.Method,
                                                              call.ArgumentValues.Where(value => _workValues.GetValueOrDefault(call.Id)?.Contains(value) != true)
                                                                  .SelectMany(value => _points[value]).OfType<DelegateCreationValue>()
                                                                  .Distinct().Select(value => delegates[value.Site]).ToArray())
                        {
                            Receivers = Final(Points(call.ReceiverValue), delegates),
                            ReceiverOrigin = call.ReceiverValue is int opaqueReceiverOrigin ? Producers(opaqueReceiverOrigin) : ValueOrigin.None,
                            ReceiverIsFresh = call.ReceiverValue is int freshReceiver && IsFresh(freshReceiver),
                            ReceiverHandedSlot = call.ReceiverValue is int handedReceiver ? HandedSlotOf(handedReceiver) : null,
                            Arguments = Arguments(call, delegates),
                            ServiceCall = call.ServiceCall,
                            Library = call.Library,
                            HeldLocks = locks,
                            IsGroupingKey = call.IsGroupingKey,
                            Collection = call.Collection,
                            Implementations = call.Implementations,
                            IsRecognized = call.IsRecognized,
                            Unmodelled = call.Unmodelled,
                            DeclaringTypeKey = call.TargetContainingTypeKey,
                            IsConstructor = call.CallKind == IrCallKind.Constructor,
                            Provenance = call.Provenance,
                            Conditions = Conditions(call.Id)
                        });
                        if (call.Library is { InRange: true } library)
                        {
                            foreach (var store in library.Stores)
                            {
                                WorkCancellation.Check();
                                var target = store.Key == IrLibraryCall.RECEIVER ? call.ReceiverValue : call.ArgumentAt(store.Key);
                                elements.Add(new ElementTransfer(call.Id, ElementOperationKind.Store, Final(Points(target), delegates),
                                                                 new HashSet<AbstractValue> { new LibraryStoredValue(call.Id, store.Key) })
                                {
                                    IsCollection = true,
                                    Producers = ValueOrigin.Union(store.Value.Select(value => ModelOrigin(call, value, delegates)))
                                });
                            }
                            foreach (var keep in library.Keeps)
                            {
                                WorkCancellation.Check();
                                elements.Add(new ElementTransfer(call.Id, ElementOperationKind.Store,
                                                                 new HashSet<AbstractValue> { new LibraryKeeperValue(call.Id, keep.Key) },
                                                                 new HashSet<AbstractValue> { new LibraryKeepingValue(call.Id, keep.Key) })
                                {
                                    Slot = PathValue.KEPT,
                                    IsCollection = true,
                                    Producers = ValueOrigin.Union(keep.Value.Select(value => ModelOrigin(call, value, delegates)))
                                });
                            }
                            argumentEffects.AddRange(CollectionObjects.LibraryEffects(opaqueCalls[^1], locks, Bind));

                            IEnumerable<SummaryArgumentEffect> Bind(IrLibraryEffectKind kind, int ordinal)
                            {
                                if (kind == IrLibraryEffectKind.Enumerate)
                                {
                                    if ((ordinal == IrLibraryCall.RECEIVER ? call.ReceiverValue : call.ArgumentAt(ordinal)) is int sequence)
                                        yield return new SummaryArgumentEffect(kind, call.Id, Final(Points(sequence), delegates), Collection(sequence),
                                                                              SpanTypes.Names(_values[sequence].Type), call.Provenance, locks)
                                        {
                                            ValueId = sequence
                                        };
                                    yield break;
                                }
                                foreach (var argument in library.Effects.Where(effect => effect.Kind == kind && effect.ParameterOrdinal == ordinal)
                                                                       .SelectMany(effect => effect.Arguments))
                                {
                                    WorkCancellation.Check();
                                    yield return new SummaryArgumentEffect(kind, call.Id, Final(Points(argument.Value), delegates), Collection(argument.Value),
                                                                          argument.IsSlice, call.Provenance, locks)
                                    {
                                        IsSequence = argument.IsSequence,
                                        ValueId = argument.Value
                                    };
                                }
                            }
                        }

                        if (call is { Collection: { } member, ReceiverValue: int collection })
                            elements.AddRange(CollectionStores(call, member, collection, delegates));
                        elements.AddRange(ImplementationTransfers(call, delegates));
                        break;
                    case IrCallOperation call:
                        elements.AddRange(ImplementationTransfers(call, delegates));
                        calls.Add(new CallTransfer(call.Id, call.TargetMethodId ?? call.Method, call.CallKind, Final(Points(call.ReceiverValue), delegates),
                                                   Arguments(call, delegates), locks, call.TargetContainingTypeKey, call.TargetMethodTypeArgumentKeys)
                        {
                            ReceiverOrigin = call.ReceiverValue is int receiverOrigin ? Producers(receiverOrigin) : ValueOrigin.None,
                            Implementations = call.Implementations,
                            IsAwaitedImmediately = call.IsAwaitedImmediately,
                            ReceiverIsFresh = call.ReceiverValue is int freshCallReceiver && IsFresh(freshCallReceiver),
                            ReceiverHandedSlot = call.ReceiverValue is int handedCallReceiver ? HandedSlotOf(handedCallReceiver) : null,
                            ReceiverUnknownSources = call.ReceiverValue is int receiver ? _unknown[receiver] : new HashSet<UnknownSource>(),
                            ReceiverMayBeUnnamed = call.ReceiverValue is int unnamedReceiver && _mayBeUnnamed[unnamedReceiver],
                            ReceiverSourceCalls = call.ReceiverValue is int source ? _sourceCalls[source] : new HashSet<int>(),
                            ReceiverCompletions = call.ReceiverValue is int completed ? _completions[completed] : new HashSet<int>(),
                            // An access runs where the call that reaches it runs, so the guards of the call site travel with the
                            // edge; without them two helpers called from exclusive branches look reachable together (R8, TD-090).
                            Conditions = Conditions(call.Id),
                            Callee = call.Method,
                            Provenance = call.Provenance,
                            DefaultComparer = ComparerAllocation(call)
                        });
                        break;
                    case IrUnknownOperation { DynamicCallee: { } callee } dynamic:
                        dynamicOperations.Add(new SummaryDynamicOperation(dynamic.Id, callee,
                                                                          Final(dynamic.OperandValues.SelectMany(operand => _points[operand]), delegates))
                        {
                            Operands = dynamic.OperandValues.Select((operand, position) => new CallArgument(position, Final(Points(operand), delegates))
                            {
                                IsFresh = IsFresh(operand),
                                HandedSlot = HandedSlotOf(operand),
                                UnknownSources = _unknown[operand]
                            }).ToArray(),
                            Provenance = dynamic.Provenance,
                            Conditions = Conditions(dynamic.Id)
                        });
                        break;
                    case IrUnknownOperation { Reason: UNSUPPORTED } unsupported
                        when Final(unsupported.OperandValues.SelectMany(operand => _points[operand]), delegates) is { Count: > 0 } given:
                        unsupportedOperations.Add(new SummaryUnsupportedOperation(unsupported.Id, unsupported.OperationKind, given));
                        break;
                    case IrAssignOperation assign when _values[assign.TargetValue].SymbolKey is { } key && _capturedKeys.TryGetValue(key, out var assigned):
                        capturedStores.Add(new CapturedStore(assign.Id, assigned, Final(Points(assign.SourceValue), delegates), Dependencies(assign.SourceValue))
                        {
                            Producers = Producers(assign.SourceValue),
                            MayBeUnnamed = _mayBeUnnamed[assign.SourceValue]
                        });
                        break;
                    case IrCombineDelegatesOperation combine when _values[combine.ResultValue].SymbolKey is { } key &&
                                                                  _capturedKeys.TryGetValue(key, out var combined):
                        capturedStores.Add(new CapturedStore(combine.Id, combined,
                                                             Final(combine.ContributingOperands.SelectMany(operand => _points[operand]), delegates),
                                                             Dependencies(combine.ResultValue))
                        {
                            Producers = Producers(combine.ResultValue),
                            MayBeUnnamed = combine.ContributingOperands.Any(operand => _mayBeUnnamed[operand])
                        });
                        break;
                }

                // A `foreach` reads what it enumerates where no collection member says what that is: an array through the interface
                // it is converted to, a slice, or a collection behind an interface (ADR 0010). One that binds each cell by reference
                // reads none itself: what its body does through the reference is the access (R1).
                if (operation is IrCallOperation { EnumerationRole: IrEnumerationRole.GetEnumerator, Collection: null, ReceiverValue: int enumerated } enumeration &&
                    !BindsCells(enumeration))
                {
                    argumentEffects.Add(new SummaryArgumentEffect(IrLibraryEffectKind.Enumerate, enumeration.Id, Final(Points(enumerated), delegates),
                                                                  Collection(enumerated), SpanTypes.Names(_values[enumerated].Type),
                                                                  enumeration.Provenance, locks)
                    {
                        ValueId = enumerated
                    });
                }

                // A copy enumerates its source as a `foreach` does, and every pair, view and copy holds what it was filled with (ADR 0010,
                // phase 5b second run); a set comparison enumerates its argument the same way and holds none of it (ADR 0010, amendment
                // of 2026-10-16).
                if (operation is IrCallOperation copying)
                {
                    if ((copying.Collection?.Source ?? copying.Collection?.Enumerated) is int ordinal && copying.ArgumentAt(ordinal) is int source)
                    {
                        argumentEffects.Add(new SummaryArgumentEffect(IrLibraryEffectKind.Enumerate, copying.Id, Final(Points(source), delegates),
                                                                      Collection(source), SpanTypes.Names(_values[source].Type),
                                                                      copying.Provenance, locks)
                        {
                            ValueId = source
                        });
                    }

                    elements.AddRange(CopyStores(copying, delegates));
                }

                // A member of the table no field of this body names — a collection a caller handed over, a helper returned or another
                // collection holds, a merge of several, a capture, a node added to its list elsewhere, a view — makes its accesses on
                // each collection the heap says the receiver is or stands for (ADR 0010, phase 5b second and third runs).
                // A call through an interface is one on every object it decides, whatever holds the receiver: the heap alone says which
                // objects those are. Its enumeration by a `foreach` is the enumeration effect above (ADR 0010, amendment of the phase 5b
                // third run).
                if (operation is IrCallOperation { ReceiverValue: int stands } standingCall && EffectsOf(standingCall) is { } standing &&
                    (standing.Structure != IrCollectionEffect.None || standing.Element != IrCollectionEffect.None) &&
                    (standingCall.Collection is null
                        ? standingCall.EnumerationRole == IrEnumerationRole.None
                        : HolderLoad(stands) is null || Deferred.Contains(standingCall.Id)))
                {
                    standingEffects[standingCall.Id] = argumentEffects.Count;
                    argumentEffects.Add(new SummaryArgumentEffect(IrLibraryEffectKind.Enumerate, standingCall.Id, Final(Points(stands), delegates),
                                                                  null, false, standingCall.Provenance, locks)
                    {
                        Member = standing,
                        Implementations = standingCall.Implementations,
                        InterfaceMethod = InterfaceMethodOf(standingCall),
                        ValueId = stands
                    });
                }
            }

            var collections = CollectionAccesses(delegates, held);
            // The load that only reaches a member is no access of its own: what the member does to the collection is. The load that only
            // reaches an interface call is none where the heap decides every object the field holds as a member of the table.
            accesses.RemoveAll(access => collections.Receivers.Contains(access.OperationId));
            for (var index = 0; index < accesses.Count; index++)
            {
                WorkCancellation.Check();
                if (collections.InterfaceReceivers.TryGetValue(accesses[index].OperationId, out var receiver))
                    accesses[index] = accesses[index] with { InterfaceReceiver = receiver };
            }

            accesses.AddRange(collections.Accesses);
            // A member no field names carries its cell, its index and its checks to where the heap names its collections.
            foreach (var (callId, index) in standingEffects)
            {
                WorkCancellation.Check();
                var standing = collections.Standing[callId];
                var call = (IrCallOperation)_operations.First(operation => operation.Id == callId);
                var key = EffectsOf(call)?.KeyArgument is int ordinal ? call.ArgumentAt(ordinal) : null;
                argumentEffects[index] = argumentEffects[index] with
                {
                    MemberSelector = standing.Selector,
                    MemberSelectorTerm = key is int term ? Term(term) : null,
                    MemberSelectorParameter = key is int parameter ? ParameterOf(parameter).Ordinal : null,
                    MemberSelectorWidth = key is int width ? ParameterOf(width).Width : null,
                    MemberChecks = standing.Checks,
                    MemberValueDependencies = call.ArgumentValues.Where(value => value != key).SelectMany(Dependencies).ToHashSet()
                };
            }
            // Every access runs where its conditions hold, and they are the same for every access of one operation (TD-090).
            var conditions = accesses.Select(access => access.OperationId).Distinct()
                                     .ToDictionary(operation => operation, Conditions);
            for (var index = 0; index < accesses.Count; index++)
            {
                WorkCancellation.Check();
                accesses[index] = accesses[index] with { Conditions = conditions[accesses[index].OperationId] };
            }
            for (var index = 0; index < referenceAccesses.Count; index++)
            {
                WorkCancellation.Check();
                referenceAccesses[index] = referenceAccesses[index] with { Conditions = Conditions(referenceAccesses[index].OperationId) };
            }
            // An argument effect runs where its call runs, under the call's guards like any access there.
            for (var index = 0; index < argumentEffects.Count; index++)
            {
                WorkCancellation.Check();
                argumentEffects[index] = argumentEffects[index] with { Conditions = Conditions(argumentEffects[index].OperationId) };
            }

            var refParameters = _body.Parameters.Where(parameter => parameter.RefKind is IrRefKind.Ref or IrRefKind.Out)
                                     .Select(parameter =>
                                     {
                                         var atEnd = WrittenAtEnd(_body.Blocks.Count - 1, new WrittenVariable(parameter.Ordinal, null), parameter.Value).ToArray();
                                         return new RefParameterTransfer(parameter.Ordinal,
                                                                         Final(atEnd.SelectMany(value => _points[value]).ToHashSet(), delegates))
                                         {
                                             Dependencies = atEnd.SelectMany(value => _dependencies[value]).ToHashSet(),
                                             MayBeUnnamed = atEnd.Any(value => _mayBeUnnamed[value])
                                         };
                                     })
                                     .ToArray();
            var variables = VariableKeys().Select(key => new SummaryVariable(key, Final(VariablePoints(key), delegates), VariableDependencies(key))
                                          {
                                              UnknownSources = Versions(key).SelectMany(value => _unknown[value.Id]).ToHashSet(),
                                              MayBeUnnamed = Versions(key).Any(value => _mayBeUnnamed[value.Id]),
                                              Producers = ProducersOf(Versions(key).Select(value => value.Id).ToArray()),
                                              Cell = _cells.GetValueOrDefault(key)
                                          })
                                          .ToArray();
            var lockTransfers = _operations.Select(operation => operation switch
                                   {
                                       IrAcquireOperation acquire => new LockTransfer(acquire.Id, true, acquire.Primitive, acquire.Mode,
                                                                                      Points(acquire.LockValue), Origin(acquire.LockValue),
                                                                                      acquire.Provenance)
                                       {
                                           Producers = Producers(acquire.LockValue)
                                       },
                                       IrReleaseOperation release => new LockTransfer(release.Id, false, release.Primitive, release.Mode,
                                                                                      Points(release.LockValue), Origin(release.LockValue),
                                                                                      release.Provenance) { Permits = release.Permits },
                                       _ => null
                                   })
                                   .OfType<LockTransfer>()
                                   .ToArray();
            return new MethodSummary(_body.BodyId, accesses, stores, elements, returns, refParameters, delegateTransfers, calls, opaqueCalls,
                                     capturedStores, variables)
            {
                CallIdentities = _body.CallIdentities,
                CallInputs = _body.Blocks.SelectMany(block => block.Operations).OfType<IrCallOperation>().ToDictionary(call => call.Id,
                    call => ValueOrigin.Union(call.ArgumentValues.Select(Producers)
                        .Concat(call.ReceiverValue is { } receiver ? [Producers(receiver)] : []))),
                AllocationConstructors = calls.Where(call => call.Kind == IrCallKind.Constructor)
                                              .Select(call => (call.OperationId, Origin: call.ReceiverOrigin))
                                              .Concat(opaqueCalls.Where(call => call.IsConstructor)
                                                                 .Select(call => (call.OperationId, Origin: call.ReceiverOrigin)))
                                              .SelectMany(call => call.Origin.Allocations.Select(allocation => (Allocation: allocation, call.OperationId)))
                                              .GroupBy(call => call.Allocation)
                                              .ToDictionary(group => group.Key, group => (IReadOnlyList<int>)group.Select(call => call.OperationId).ToArray()),
                ReferenceAccesses = referenceAccesses,
                ArgumentEffects = argumentEffects,
                ReferenceReturns = referenceReturns,
                CollectionReturns = collectionReturns,
                Yields = yields,
                Locks = lockTransfers,
                Spawns = _operations.OfType<IrSpawnOperation>().Select(spawn => Spawn(spawn, delegates)).ToArray(),
                ThreadWorks = _operations.OfType<IrThreadWorkOperation>()
                                         .Select(work => new SummaryThreadWork(work.Id, Value(work.ThreadValue, delegates), Value(work.WorkValue, delegates),
                                                                               work.WorkIsAsync, work.Provenance))
                                         .ToArray(),
                Joins = _operations.Select(operation => Join(operation, delegates)).OfType<SummaryJoin>().ToArray(),
                WhenAlls = _operations.OfType<IrWhenAllOperation>()
                                      .Select(whenAll => new SummaryWhenAll(whenAll.Id, DefiningCall(whenAll.ResultValue)!.Value,
                                                                            whenAll.TaskValues.Select(task => Value(task, delegates)).ToArray(),
                                                                            whenAll.TasksKnown, whenAll.Provenance)
                                      {
                                          ArrayTypeKey = whenAll.ArrayTypeKey,
                                          Source = Value(whenAll.SourceValue, delegates)
                                      })
                                      .ToArray(),
                Unwraps = _operations.OfType<IrUnwrapOperation>()
                                     .Select(unwrap => new SummaryUnwrap(unwrap.Id, DefiningCall(unwrap.ResultValue)!.Value, Value(unwrap.OuterValue, delegates),
                                                                         unwrap.Provenance))
                                     .ToArray(),
                TaskOperations = _operations.OfType<IrTaskOperation>()
                                            .Where(task => task.Kind != IrTaskKind.Same)
                                            .Select(task => new SummaryTaskOperation(task.Id, task.Kind, task.CallOperationId, Value(task.TaskValue, delegates),
                                                                                     task.Values.Select(value => Value(value, delegates)).ToArray(),
                                                                                     task.ValuesKnown, task.Provenance))
                                            .ToArray(),
                Timers = _operations.OfType<IrTimerOperation>().Select(timer => Timer(timer, delegates)).ToArray(),
                DynamicOperations = dynamicOperations,
                UnsupportedOperations = unsupportedOperations,
                ResultStores = ResultStores(delegates),
                ReferenceStores = ReferenceStores(delegates),
                ReferenceElementStores = ReferenceElementStores(delegates),
                StructCopies = copies
            };
        }

        /// <summary>The accesses an operation makes on capture cells (R4): a write of the cell of the variable it assigns, and a read of
        /// the cell of each variable it reads, whose value it takes. A struct a field access or a member call works on in its cell is
        /// storage the operation goes through, which is no read of the whole of it. The accesses of the body declaring the variable reach
        /// the closure its own run created directly and are fresh; those of a lambda or a local function nested in it reach that closure
        /// through the capture and are not.</summary>
        /// <param name="operation">The operation.</param>
        /// <param name="locks">The locks held where it stands.</param>
        /// <param name="delegates">The final delegate creations used to resolve what it reads and writes.</param>
        /// <param name="copies">The struct copies of the body, which a struct assigned whole into its cell adds to (R2).</param>
        private IEnumerable<SummaryAccess> CellAccesses(IrOperation operation, IReadOnlyList<HeldLockValue> locks,
                                                        IReadOnlyDictionary<CreationSite, DelegateCreationValue> delegates, List<StructCopy> copies)
        {
            var written = operation switch
            {
                IrAssignOperation assign => (int?)assign.TargetValue,
                IrCombineDelegatesOperation combine => combine.ResultValue,
                _ => null
            };
            if (written is int target && _values[target].SymbolKey is { } key && _cells.TryGetValue(key, out var assigned))
            {
                var source = operation is IrAssignOperation assign ? assign.SourceValue : target;
                var stored = Final(Points(source), delegates);
                // A struct assigned whole is copied into the storage its cell is.
                if (_values[target].StructTypeKey is { } whole)
                    copies.Add(new StructCopy(operation.Id, new HashSet<AbstractValue> { CellStorage(assigned, whole) }, stored));
                yield return new SummaryAccess(operation.Id, SummaryAccessKind.Store, assigned.Field, CellBases(assigned), operation.Provenance,
                                               locks, null, stored, Dependencies(source))
                {
                    IsFresh = Declares(assigned),
                    StoredValue = Value(source, delegates)
                };
            }

            if (operation is IrPhiOperation or IrCaptureOperation)
                yield break;
            foreach (var read in operation.Operands.Distinct())
            {
                WorkCancellation.Check();
                if (WorksOnStorage(operation, read) || CellOf(_values[read]) is not { } cell)
                    continue;
                yield return new SummaryAccess(operation.Id, SummaryAccessKind.Load, cell.Field, CellBases(cell), operation.Provenance, locks, null,
                                               Final(Points(read), delegates), new HashSet<ValueDependency>())
                {
                    IsFresh = Declares(cell)
                };
            }
        }

        /// <summary>Whether this body declares the variable of a capture cell, so that its own run created the closure the cell is in (R4):
        /// the owner of that question for a lambda and a local function as for the member. The heap answers the same <see cref="IrClosureCell.Body"/>
        /// when it picks the run whose closure holds the cell (<see cref="WholeProgram.ClosureOwners"/>).</summary>
        /// <param name="cell">The capture cell.</param>
        private bool Declares(IrClosureCell cell) =>
            cell.Body is { } body ? body == _body.BodyId : _body.Kind == IrBodyKind.Method;

        /// <summary>The closure a capture cell is a slot of.</summary>
        /// <param name="cell">The capture cell.</param>
        private static HashSet<AbstractValue> CellBases(IrClosureCell cell) => [new ClosureValue(cell.Member, cell.Body)];

        /// <summary>Whether an operation goes through the storage of a struct a value names, rather than taking the value, as
        /// <see cref="StructStorage.GoesThroughStorage"/> decides for the use the operation makes of it.</summary>
        /// <param name="operation">The operation.</param>
        /// <param name="value">One of its operands.</param>
        private bool WorksOnStorage(IrOperation operation, int value) =>
            _values[value].StructTypeKey is not null && StructStorage.GoesThroughStorage(UseOf(operation, value));

        /// <summary>How an operation uses a struct operand: the receiver of a field access or of a member call, a reference taken to it,
        /// or its value taken.</summary>
        /// <param name="operation">The operation.</param>
        /// <param name="value">One of its operands.</param>
        private StructUse UseOf(IrOperation operation, int value) => operation switch
        {
            IrLoadFieldOperation load when load.ReceiverValue == value => StructUse.FieldAccess,
            IrStoreFieldOperation store when store.ReceiverValue == value => StructUse.FieldAccess,
            IrAddressFieldOperation address when address.ReceiverValue == value => StructUse.FieldAccess,
            IrCallOperation call when call.ReceiverValue == value => StructUse.MemberCall,
            IrAssignOperation assign when assign.SourceValue == value && _values[assign.TargetValue].IsReference => StructUse.ReferenceArgument,
            _ => StructUse.Copy
        };

        /// <summary>The read of the whole storage a struct member was called on that an operation makes when it takes a copy of <c>this</c>
        /// — assigns it to a variable, passes it by value, returns it, stores it, boxes it or binds a delegate to it — as a load of a struct
        /// field takes a copy out of heap storage (R2). An operation that goes through the storage, a field access, a member call or a
        /// reference, reads none of it whole, nor does a temporary that only names it.</summary>
        /// <param name="operation">The operation.</param>
        /// <param name="locks">The locks held where it stands.</param>
        private IEnumerable<SummaryAccess> ReceiverCopies(IrOperation operation, IReadOnlyList<HeldLockValue> locks)
        {
            if (operation is IrPhiOperation || operation.DefinedValues is [var defined] && NamesReceiver(defined))
                yield break;
            foreach (var read in operation.Operands.Distinct())
            {
                WorkCancellation.Check();
                if (!NamesReceiver(read) || WorksOnStorage(operation, read))
                    continue;
                yield return new SummaryAccess(operation.Id, SummaryAccessKind.Load, StructStorage.WholeStorage(_values[read].StructTypeKey!),
                                               AccessBases(Points(read)), operation.Provenance, locks, null, new HashSet<AbstractValue>(),
                                               new HashSet<ValueDependency>());
            }
        }

        /// <summary>Whether a value is the receiver of a struct member, the storage the member was called on: <c>this</c>, or a temporary an
        /// assignment or a conversion gives it.</summary>
        /// <param name="value">The value.</param>
        private bool NamesReceiver(int value)
        {
            WorkCancellation.Check();
            return _values[value] switch
                {
                    { StructTypeKey: null } => false,
                    { Kind: IrValueKind.Receiver } => true,
                    { Kind: IrValueKind.Temporary } => _definitions.GetValueOrDefault(value) switch
                    {
                        IrAssignOperation assign => NamesReceiver(assign.SourceValue),
                        IrConvertOperation { ConversionKind: not IrConversionKind.Unboxing } convert => NamesReceiver(convert.OperandValue),
                        _ => false
                    },
                    _ => false
                };
        }

        /// <summary>Whether an operation takes the value of a variable from its capture cell, which a value it computes depends on as a
        /// value computed from a field load depends on that load (R4).</summary>
        /// <param name="operation">The operation defining a value.</param>
        private bool ReadsCell(IrOperation operation) =>
            operation is not (IrPhiOperation or IrCaptureOperation) &&
            operation.Operands.Any(operand => !WorksOnStorage(operation, operand) && CellOf(_values[operand]) is not null);

        /// <summary>What an element store puts into the cells of the arrays it stores into: the value, or, for a struct, nothing — a copy
        /// of it goes into the cell's storage instead, added to <paramref name="copies"/> (R2).</summary>
        /// <param name="element">The element store.</param>
        /// <param name="delegates">The final delegate creations used to resolve the arrays and the stored value.</param>
        /// <param name="copies">The struct copies of the body, which a struct's store adds to.</param>
        private ElementTransfer[] ElementStore(IrStoreElementOperation element, IReadOnlyDictionary<CreationSite, DelegateCreationValue> delegates,
                                              List<StructCopy> copies)
        {
            if (_values[element.Value].StructTypeKey is { } stored)
            {
                copies.Add(new StructCopy(element.Id, StoragePlaces(element, stored), Final(Points(element.Value), delegates)));
                return [];
            }

            // A cell written through a slice is a cell of the storage the slice is cut from (TD-043).
            return [new ElementTransfer(element.Id, ElementOperationKind.Store, Final(Points(Slice(element.ReceiverValue).Array), delegates),
                                        Final(Points(element.Value), delegates)) { Producers = Producers(element.Value), MayBeUnnamed = _mayBeUnnamed[element.Value] }];
        }

        /// <summary>Every write of a call's or a <c>dynamic</c> operation's result into a field, an array cell or a collection that holds
        /// it, with the objects written into (R4). The result is followed through assignments, conversions, phis and awaits, and
        /// no further: what a callee does with it is the callee's.</summary>
        /// <param name="delegates">The final delegate creations used to resolve the stored objects.</param>
        private List<SummaryResultStore> ResultStores(IReadOnlyDictionary<CreationSite, DelegateCreationValue> delegates)
        {
            var stores = new List<SummaryResultStore>();
            // A store through a reference writes the field the reference names, of the objects it names, or a cell of the arrays it
            // names (R4).
            foreach (var store in ReferenceStores(delegates))
            {
                WorkCancellation.Check();
                foreach (var source in store.Producers.Calls)
                {
                    WorkCancellation.Check();
                    stores.Add(new SummaryResultStore(source, store.Bases, store.Field.IsStatic ? store.Field : null));
                }
            }

            foreach (var store in ReferenceElementStores(delegates))
            {
                WorkCancellation.Check();
                foreach (var source in store.Producers.Calls)
                {
                    WorkCancellation.Check();
                    stores.Add(new SummaryResultStore(source, store.Arrays, null));
                }
            }

            foreach (var operation in _operations)
            {
                WorkCancellation.Check();
                if (operation is IrCallOperation original)
                {
                    foreach (var (modelCall, receiverKinds) in LibraryModelCalls(original))
                    {
                        WorkCancellation.Check();
                        var model = modelCall.Library!;
                        if (!model.InRange || model.DeclaredOpaque)
                            continue;
                        foreach (var store in model.Stores)
                        {
                            WorkCancellation.Check();
                            var target = store.Key == IrLibraryCall.RECEIVER ? modelCall.ReceiverValue : modelCall.ArgumentAt(store.Key);
                            foreach (var source in ValueOrigin.Union(store.Value.Select(value => ModelOrigin(modelCall, value, delegates))).Calls)
                            {
                                WorkCancellation.Check();
                                stores.Add(new SummaryResultStore(source, Final(Points(target), delegates), null)
                                {
                                    Receivers = Final(Points(original.ReceiverValue), delegates),
                                    ReceiverKinds = receiverKinds,
                                    InterfaceMethod = receiverKinds is null ? null : InterfaceMethodOf(original)
                                });
                            }
                        }

                        foreach (var keep in model.Keeps)
                        {
                            WorkCancellation.Check();
                            foreach (var source in ValueOrigin.Union(keep.Value.Select(value => ModelOrigin(modelCall, value, delegates))).Calls)
                            {
                                WorkCancellation.Check();
                                stores.Add(new SummaryResultStore(source, new HashSet<AbstractValue> { new LibraryKeeperValue(modelCall.Id, keep.Key) }, null));
                            }
                        }

                        foreach (var output in model.Outputs)
                        {
                            WorkCancellation.Check();
                            if (modelCall.ArgumentAt(output.Key) is not int argument)
                                continue;
                            foreach (var reference in References(argument))
                            {
                                WorkCancellation.Check();
                                foreach (var source in ValueOrigin.Union(output.Value.Values.Select(value => ModelOrigin(modelCall, value, delegates))).Calls)
                                {
                                    WorkCancellation.Check();
                                    stores.Add(new SummaryResultStore(source, new HashSet<AbstractValue> { new ReferenceLocationValue(reference, Read: false) },
                                                                      null));
                                }
                            }
                        }
                    }
                }

                (int Value, int? Target, IrFieldRef? Field, IReadOnlySet<string>? Kinds)[] written = operation switch
                {
                    IrStoreFieldOperation store => [(store.Value, store.ReceiverValue, store.Field.IsStatic ? store.Field : null, null)],
                    IrStoreElementOperation element => [(element.Value, element.ReceiverValue, null, null)],
                    IrCallOperation call when call.Collection is not null || call.Implementations.Count != 0 =>
                        call.ArgumentValues.Select((value, position) => (value, call.ReceiverValue, (IrFieldRef?)null, HoldingKinds(
                                                   call, position < call.ArgumentParameterOrdinals.Count ? call.ArgumentParameterOrdinals[position] : position)))
                            .Where(write => write.Item4 is not { Count: 0 })
                            .ToArray(),
                    _ => []
                };

                foreach (var (value, target, field, kinds) in written)
                {
                    WorkCancellation.Check();
                    foreach (var source in Producers(value).Calls)
                    {
                        WorkCancellation.Check();
                        stores.Add(new SummaryResultStore(source, Final(Points(target), delegates), field)
                        {
                            TargetKinds = kinds,
                            InterfaceMethod = kinds is null ? null : InterfaceMethodOf((IrCallOperation)operation)
                        });
                    }
                }
            }

            return stores;
        }

        private static IEnumerable<(IrCallOperation Call, IReadOnlySet<string>? Kinds)> LibraryModelCalls(IrCallOperation call)
        {
            if (call.Library is not null)
                yield return (call, null);
            foreach (var implementation in call.Implementations.Where(implementation => implementation.Library is not null))
            {
                WorkCancellation.Check();
                yield return (call with
                {
                    Library = implementation.Library,
                    ReceiverValue = implementation.ReceiverParameterOrdinal is null ? call.ReceiverValue : null,
                    ArgumentValues = implementation.ReceiverParameterOrdinal is not null && call.ReceiverValue is int receiver ? [receiver] : call.ArgumentValues,
                    ArgumentParameterOrdinals = implementation.ReceiverParameterOrdinal is int ordinal ? [ordinal] : call.ArgumentParameterOrdinals
                }, new HashSet<string> { implementation.Kind });
            }
        }

        private ValueOrigin ModelOrigin(IrCallOperation call, IrModelValue value, IReadOnlyDictionary<CreationSite, DelegateCreationValue> delegates)
        {
            WorkCancellation.Check();
            return value switch
            {
                IrModelNew => ValueOrigin.None,
                IrModelArgument argument => call.ArgumentAt(argument.ParameterOrdinal) is int input ? Producers(input) : ValueOrigin.None,
                IrModelThis => call.ReceiverValue is int receiver ? Producers(receiver) : ValueOrigin.None,
                IrModelElements { Source: IrModelArgument argument } => call.ArgumentAt(argument.ParameterOrdinal) is int input
                    ? new ValueOrigin(new HashSet<int>(), new HashSet<int>(), []) { Elements = [Final(Points(input), delegates)] } : ValueOrigin.None,
                IrModelElements { Source: IrModelThis } => new ValueOrigin(new HashSet<int>(), new HashSet<int>(), []) { Elements = [Final(Points(call.ReceiverValue), delegates)] },
                IrModelElements elements => ModelOrigin(call, elements.Source, delegates),
                // What a task completes with comes from wherever the task's own value does, as an argument's comes from its producers.
                IrModelCompletion completion => ModelOrigin(call, completion.Source, delegates),
                IrModelSequence sequence => ValueOrigin.Union(sequence.Values.Select(item => ModelOrigin(call, item, delegates))),
                IrModelGrouping grouping => ValueOrigin.Union([ModelOrigin(call, grouping.Key, delegates), ModelOrigin(call, grouping.Values, delegates)]),
                IrModelReturns => new ValueOrigin(new HashSet<int> { call.Id }, new HashSet<int>(), []),
                IrModelKept kept => new ValueOrigin(new HashSet<int>(), new HashSet<int>(), [])
                {
                    Kept = [new HashSet<AbstractValue> { new LibraryKeeperValue(call.Id, kept.KeeperOrdinal, Read: true) }]
                },
                IrModelHolderArgument => ValueOrigin.None,
                _ => throw new System.Diagnostics.UnreachableException($"Unknown value kind {value.GetType().Name}.")
            };
        }

        /// <summary>Which objects a call puts the argument of <paramref name="ordinal"/> into: for its own member, every object it is on
        /// where that member holds it (null) and none where it does not (empty); for a call through an interface, the kinds of objects it
        /// decides whose member holds it, and those alone (ADR 0010, amendment of the phase 5b third run). The index of an array's element
        /// is no such argument, as it is none of an element store.</summary>
        /// <param name="call">The collection member call or interface call.</param>
        /// <param name="ordinal">The parameter ordinal of the argument.</param>
        private static IReadOnlySet<string>? HoldingKinds(IrCallOperation call, int ordinal) =>
            call.Collection is { } own
                ? InterproceduralAccesses.IsHeldArgument(own, ordinal) ? null : new HashSet<string>()
                : call.Implementations.Where(implementation => implementation.Member is var member && !Refused(member) &&
                                                               InterproceduralAccesses.IsHeldArgument(member, ordinal) &&
                                                               !(member.Member.StartsWith(ARRAY_MEMBER, StringComparison.Ordinal) && ordinal == member.KeyArgument))
                      .Select(implementation => implementation.Kind)
                      .ToHashSet(StringComparer.Ordinal);

        private const string ARRAY_MEMBER = "System.Array.";

        /// <summary>What a collection member puts into the collection it is called on, as an element store puts a value into an array's
        /// cells: each argument it holds, into the storage that argument goes to (ADR 0010, phase 5b second run). A node handed to a
        /// list is no element of it: what the node holds goes into the list's cells, and the node becomes a cell of that list.</summary>
        /// <param name="call">The collection member call.</param>
        /// <param name="member">The collection member the call is, which says which arguments it holds and where.</param>
        /// <param name="collection">The value the call is made on, whose objects receive the stores.</param>
        /// <param name="delegates">The final delegate creations used to resolve stored and target objects.</param>
        /// <param name="takesPair">Whether the call hands a whole key-value pair, which a dictionary splits into its key and value.</param>
        private IEnumerable<ElementTransfer> CollectionStores(IrCallOperation call, IrCollectionCall member, int collection,
                                                              IReadOnlyDictionary<CreationSite, DelegateCreationValue> delegates,
                                                              bool takesPair = false)
        {
            var targets = Final(Points(collection), delegates);
            for (var position = 0; position < call.ArgumentValues.Count; position++)
            {
                WorkCancellation.Check();
                var ordinal = position < call.ArgumentParameterOrdinals.Count ? call.ArgumentParameterOrdinals[position] : position;
                if (!InterproceduralAccesses.IsHeldArgument(member, ordinal))
                    continue;

                var value = call.ArgumentValues[position];
                if (member.Member.StartsWith(LINKED_LIST, StringComparison.Ordinal) && _values[value].Type.StartsWith(LINKED_LIST_NODE, StringComparison.Ordinal))
                {
                    yield return new ElementTransfer(call.Id, ElementOperationKind.Store, targets, Final(Extend(_points[value], PathValue.ELEMENT), delegates))
                    {
                        IsCollection = true
                    };
                    // Once added, the node and the list's cells are one storage, as there is one per collection: what either is given,
                    // through the node or through a node the list hands out, is what both hold.
                    yield return new ElementTransfer(call.Id, ElementOperationKind.Store, Final(Points(value), delegates),
                                                     Final(Extend(targets, PathValue.ELEMENT), delegates))
                    {
                        IsCollection = true
                    };
                    yield return new ElementTransfer(call.Id, ElementOperationKind.Store, Final(Points(value), delegates), targets)
                    {
                        Slot = PathValue.NODE_LIST,
                        IsCollection = true
                    };
                    continue;
                }

                // A pair handed to a dictionary, as `ICollection<KeyValuePair<TKey, TValue>>.Add` hands one, puts its key among the keys and
                // its value into the cells, as `Add(key, value)` does; the pair itself is held by nothing (ADR 0010, amendment of the phase
                // 5b third run). It is the form of the call that says so, never the type the argument is declared as: a pair that is a
                // dictionary's value is held whole, and the argument of a generic `ICollection<T>.Add` is the pair on a dictionary.
                if (takesPair && IsDictionaryMember(member))
                {
                    yield return Copy(call, Points(collection), value, [PathValue.KEYS], PathValue.KEYS, delegates);
                    yield return Copy(call, Points(collection), value, [PathValue.ELEMENT], PathValue.ELEMENT, delegates);
                    continue;
                }

                yield return new ElementTransfer(call.Id, ElementOperationKind.Store, targets, Final(Points(value), delegates))
                {
                    Producers = Producers(value),
                    Slot = InterproceduralAccesses.HeldSlot(member, ordinal),
                    IsCollection = true
                };
            }
        }

        private const string KEY_VALUE_PAIR_TYPE = "System.Collections.Generic.KeyValuePair<";

        /// <summary>What a call does to a collection: its own member's effects, or, for a call through an interface, those of every member
        /// it is on the objects it decides together, which is what decides whether it reads or changes the collection a check before it
        /// is on. Null for every other call.</summary>
        /// <param name="call">The call whose collection effects are combined.</param>
        private static IrCollectionCall? EffectsOf(IrCallOperation call)
        {
            if (call.Collection is not null || call.Implementations.Count == 0)
                return call.Collection;

            var members = call.Implementations.Select(implementation => implementation.Member).ToArray();
            // The cell the key names is the cell of every member that takes one: a member that takes none, as a multi-dimensional array
            // refuses the indexer, reaches no cell of its own, and each object is still decided by its own member.
            var keys = members.Select(member => member.KeyArgument).OfType<int>().Distinct().Cast<int?>().ToArray();
            return new IrCollectionCall(members[0].Member, members.Select(member => member.Structure).Aggregate(Join),
                                        members.Select(member => member.Element).Aggregate(Join), keys.Length == 1 ? keys[0] : null, false);
        }

        private static IrCollectionEffect Join(IrCollectionEffect first, IrCollectionEffect second) =>
            first == second || second == IrCollectionEffect.None ? first
            : first == IrCollectionEffect.None ? second
            : IrCollectionEffect.ReadWrite;

        /// <summary>The members an interface call is on the objects it decides, each with the kinds of objects it is that member on.</summary>
        /// <param name="call">The interface call whose implementations are grouped by member.</param>
        private static IEnumerable<(IrImplementation Implementation, IReadOnlySet<string> Kinds)> ImplementationGroups(IrCallOperation call) =>
            call.Implementations.GroupBy(implementation => implementation.Member)
                .Select(group => (group.First(), (IReadOnlySet<string>)group.Select(implementation => implementation.Kind).ToHashSet(StringComparer.Ordinal)));

        /// <summary>Whether a member touches nothing and hands out nothing: what an array does with a member it refuses by throwing, and with
        /// one it answers without touching the array. A view touches nothing either, and still hands itself out.</summary>
        /// <param name="member">The collection member to test.</param>
        private static bool Refused(IrCollectionCall member) =>
            member is { Structure: IrCollectionEffect.None, Element: IrCollectionEffect.None, View: null };

        /// <summary>
        /// What an interface call does on each object it decides, as the member it is on that object does it there, and on no other
        /// object (ADR 0010, amendment of the phase 5b third run): each held argument goes into the objects of the kinds whose member
        /// holds it; what a member hands out, and the view a member makes, go into a storage of this call site on each object of those
        /// kinds, which is what the call's result and <c>out</c> arguments are. A member the object refuses holds and hands out nothing.
        /// </summary>
        /// <param name="call">The interface call whose implementations supply transfers.</param>
        /// <param name="delegates">The delegate creations used to resolve receiver values.</param>
        private IEnumerable<ElementTransfer> ImplementationTransfers(IrCallOperation call, IReadOnlyDictionary<CreationSite, DelegateCreationValue> delegates)
        {
            if (call is not { Collection: null, ReceiverValue: int collection } || InterfaceMethodOf(call) is not { } method)
                yield break;

            var receivers = Final(Points(collection), delegates);
            foreach (var (modelCall, kinds) in LibraryModelCalls(call).Where(item => item.Kinds is not null))
            {
                WorkCancellation.Check();
                foreach (var keep in modelCall.Library!.Keeps)
                {
                    WorkCancellation.Check();
                    yield return new ElementTransfer(call.Id, ElementOperationKind.Store,
                                                     new HashSet<AbstractValue> { new LibraryKeeperValue(call.Id, keep.Key) },
                                                     new HashSet<AbstractValue> { new LibraryKeepingValue(call.Id, keep.Key) })
                    {
                        Slot = PathValue.KEPT,
                        IsCollection = true,
                        Producers = ValueOrigin.Union(keep.Value.Select(value => ModelOrigin(modelCall, value, delegates))),
                        ArrayKinds = keep.Key == IrLibraryCall.RECEIVER ? kinds : null,
                        InterfaceMethod = method
                    };
                }
            }

            foreach (var (implementation, kinds) in ImplementationGroups(call))
            {
                WorkCancellation.Check();
                var member = implementation.Member;
                if (member.View is not null)
                {
                    if (call.ResultValue is not int result)
                        continue;
                    var region = Final([Synthesized(call, ViewType(member, implementation.ViewType ?? _values[result].Type))], delegates);
                    yield return new ElementTransfer(call.Id, ElementOperationKind.Store, receivers, region)
                    {
                        Slot = DecidedSlot(call, null),
                        IsCollection = true,
                        ArrayKinds = kinds,
                        InterfaceMethod = method
                    };
                    // The view holds what the storage it views holds in each object it is made of; a live one stands for that object.
                    yield return new ElementTransfer(call.Id, ElementOperationKind.Store, region, new HashSet<AbstractValue>())
                    {
                        IsCollection = true,
                        CopiedFrom = receivers,
                        ViewOf = member.View,
                        ValueKinds = kinds,
                        InterfaceMethod = method
                    };
                    if (!member.IsAtomic)
                    {
                        yield return new ElementTransfer(call.Id, ElementOperationKind.Store, region, receivers)
                        {
                            Slot = PathValue.VIEWED,
                            IsCollection = true,
                            ValueKinds = kinds,
                            InterfaceMethod = method
                        };
                    }

                    continue;
                }

                if (Refused(member))
                    continue;
                foreach (var store in CollectionStores(call, member, collection, delegates, implementation.TakesPair))
                {
                    WorkCancellation.Check();
                    yield return store with { ArrayKinds = kinds, InterfaceMethod = method };
                }

                var (handsOut, handsOutByOut) = InterproceduralAccesses.HandsOutHeld(member);
                var handedOut = (handsOut && call.ResultValue is not null ? new int?[] { null } : [])
                    .Concat(handsOutByOut ? call.RefResults.Keys.Select(ordinal => (int?)ordinal) : []);
                foreach (var ordinal in handedOut)
                {
                    WorkCancellation.Check();
                    yield return new ElementTransfer(call.Id, ElementOperationKind.Store, receivers, new HashSet<AbstractValue>())
                    {
                        Slot = DecidedSlot(call, ordinal),
                        FromSlot = InterproceduralAccesses.HandedOutSlot(member, ordinal),
                        IsCollection = true,
                        ArrayKinds = kinds,
                        InterfaceMethod = method
                    };
                }
            }
        }

        /// <summary>The storage of an interface call's site on the objects it decides that holds what it hands out through its result, or
        /// through the <c>out</c> argument of <paramref name="ordinal"/>.</summary>
        /// <param name="call">The interface call whose site names the storage.</param>
        /// <param name="ordinal">The ordinal of the <c>out</c> argument, or null for the call's result.</param>
        private string DecidedSlot(IrCallOperation call, int? ordinal) =>
            $"{PathValue.DECIDED}{_body.BodyId}#{call.Id}{(ordinal is int argument ? $":{argument}" : "")}]";

        /// <summary>Whether an interface call hands anything out through its result, or through the <c>out</c> argument of
        /// <paramref name="ordinal"/>, on some object it decides.</summary>
        /// <param name="call">The call to test; only an interface call with implementations can qualify.</param>
        /// <param name="ordinal">The ordinal of the <c>out</c> argument, or null for the call's result.</param>
        private static bool HandsOutDecided(IrCallOperation call, int? ordinal) =>
            call is { Collection: null, Implementations.Count: > 0 } &&
            call.Implementations.Any(implementation => ordinal is null && implementation.Member.View is not null ||
                                                       !Refused(implementation.Member) &&
                                                       (ordinal is null ? InterproceduralAccesses.HandsOutHeld(implementation.Member).Result
                                                                        : InterproceduralAccesses.HandsOutHeld(implementation.Member).Out));

        /// <summary>What a view, a pair a dictionary's enumeration hands out, and a copy from a collection put into the collection
        /// they fill: a view holds the storage of its dictionary it hands out, a pair the key and the value it yields, and a copy
        /// what enumerating its source yields, keys and values apart where both ends are dictionaries, as the heap decides for each
        /// object the source may be (ADR 0010, phase 5b second run).</summary>
        /// <param name="call">The call that may make a view, hand out an enumerated pair, or copy a collection.</param>
        /// <param name="delegates">The final delegate creations used to resolve target and source objects.</param>
        private IEnumerable<ElementTransfer> CopyStores(IrCallOperation call, IReadOnlyDictionary<CreationSite, DelegateCreationValue> delegates)
        {
            if (call is { EnumerationRole: IrEnumerationRole.Current, EnumerationId: int enumeration, ResultValue: int pair } &&
                EnumeratesDictionary(enumeration, _values[pair].Type) && _enumerated.TryGetValue(enumeration, out var enumerated))
            {
                var enumerator = _enumerators[enumeration];
                return enumerator.Collection is not null
                    ? PairStores(call, Synthesized(call, _values[pair].Type), enumerated, delegates)
                    : DecidedPairStores(call, Synthesized(call, _values[pair].Type), enumerated, enumerator, delegates);
            }
            if (call.ReceiverValue is int dictionary && Views(call).ToArray() is { Length: > 0 } views)
            {
                return views.SelectMany(view =>
                {
                    var region = Synthesized(call, view.Type);
                    var held = Copy(call, [region], dictionary, [view.Member.View!], PathValue.ELEMENT, delegates);
                    // A live view stands for its dictionary wherever it is kept or handed, as a node stands for its list; one an interface
                    // call hands out stands for the dictionaries of the kinds whose member hands out a live view.
                    return view.Member.IsAtomic
                        ? [held]
                        : new[]
                        {
                            held,
                            new ElementTransfer(call.Id, ElementOperationKind.Store, Final([region], delegates), Final(Points(dictionary), delegates))
                            {
                                Slot = PathValue.VIEWED,
                                IsCollection = true,
                                ValueKinds = view.Kinds
                            }
                        };
                }).ToArray();
            }
            if (call is not { Collection: { Source: int ordinal } member, ReceiverValue: int target } || call.ArgumentAt(ordinal) is not int source)
                return [];

            // Whether the source is a dictionary is a question about the objects it may be, whatever type the argument is declared as:
            // the heap answers it for each of them (ElementTransfer.CopiedFrom). A dictionary copied from a dictionary keeps its keys
            // and values apart and one built from pairs takes each pair's own; a collection copied from a dictionary holds its pairs.
            var targets = Final(Points(target), delegates);
            var sources = Final(Points(source), delegates);
            var holders = _points[source].ToHashSet();
            var origin = new ValueOrigin(new HashSet<int>(), new HashSet<int>(), []);
            if (IsDictionaryMember(member))
            {
                return new[] { PathValue.KEYS, PathValue.ELEMENT }.Select(slot => new ElementTransfer(
                    call.Id, ElementOperationKind.Store, targets,
                    Final(Extend(holders, slot).Concat(Extend(Extend(holders, PathValue.ELEMENT), slot)), delegates))
                {
                    Producers = slot == PathValue.KEYS ? origin with { Keys = [holders] } : origin with { Elements = [holders] },
                    Slot = slot,
                    IsCollection = true,
                    CopiedFrom = sources
                }).ToArray();
            }

            var pairs = Synthesized(call, PairTypeOf(_values[Origin(source)].Type));
            return
            [
                new ElementTransfer(call.Id, ElementOperationKind.Store, targets, Final(Extend(holders, PathValue.ELEMENT), delegates))
                {
                    Producers = origin with { Elements = [holders] },
                    IsCollection = true,
                    CopiedFrom = sources,
                    Pair = pairs
                }
            ];
        }

        /// <summary>A pair's two storages, filled from those of the dictionary it is enumerated out of.</summary>
        /// <param name="call">The <c>Current</c> call that hands out the pair.</param>
        /// <param name="pair">The object synthesized for the pair at the call site.</param>
        /// <param name="dictionary">The value of the enumerated dictionary.</param>
        /// <param name="delegates">The final delegate creations used to resolve objects.</param>
        private IEnumerable<ElementTransfer> PairStores(IrCallOperation call, AllocationValue pair, int dictionary,
                                                        IReadOnlyDictionary<CreationSite, DelegateCreationValue> delegates) =>
        [
            Copy(call, [pair], dictionary, [PathValue.KEYS], PathValue.KEYS, delegates),
            Copy(call, [pair], dictionary, [PathValue.ELEMENT], PathValue.ELEMENT, delegates)
        ];

        /// <summary>The pair an interface call's enumeration hands out on each object it decides as a dictionary, and on those alone: the
        /// object keeps it for the site of the <c>Current</c> call, and its two storages are filled from those of each such object, as
        /// the dictionary's own enumeration fills them (ADR 0010, amendment of the phase 5b third run). Every other object keeps for that
        /// site what its cells hold, and never a dictionary's values beside its pairs.</summary>
        /// <param name="call">The <c>Current</c> call that hands out the pair.</param>
        /// <param name="pair">The object synthesized for the pair at the call site.</param>
        /// <param name="collection">The value the <c>foreach</c> enumerates.</param>
        /// <param name="enumerator">The interface <c>GetEnumerator</c> call of the enumeration, which decides the dictionary kinds.</param>
        /// <param name="delegates">The final delegate creations used to resolve objects.</param>
        private IEnumerable<ElementTransfer> DecidedPairStores(IrCallOperation call, AllocationValue pair, int collection, IrCallOperation enumerator,
                                                               IReadOnlyDictionary<CreationSite, DelegateCreationValue> delegates)
        {
            var holders = _points[collection].ToHashSet();
            var kinds = DictionaryKinds(enumerator);
            var method = InterfaceMethodOf(enumerator);
            var origin = new ValueOrigin(new HashSet<int>(), new HashSet<int>(), []);
            return new[] { PathValue.KEYS, PathValue.ELEMENT }.Select(slot => new ElementTransfer(call.Id, ElementOperationKind.Store,
                                                                                                    Final([pair], delegates), new HashSet<AbstractValue>())
            {
                Producers = slot == PathValue.KEYS ? origin with { Keys = [holders] } : origin with { Elements = [holders] },
                Slot = slot,
                IsCollection = true,
                CopiedFrom = Final(holders, delegates),
                ViewOf = slot,
                ValueKinds = kinds,
                InterfaceMethod = method
            }).Prepend(new ElementTransfer(call.Id, ElementOperationKind.Store, Final(holders, delegates), Final([pair], delegates))
            {
                Slot = DecidedSlot(call, null),
                IsCollection = true,
                ArrayKinds = kinds,
                InterfaceMethod = method
            }).Append(new ElementTransfer(call.Id, ElementOperationKind.Store, Final(holders, delegates), new HashSet<AbstractValue>())
            {
                Slot = DecidedSlot(call, null),
                FromSlot = PathValue.ELEMENT,
                IsCollection = true,
                ExceptKinds = kinds,
                InterfaceMethod = method
            }).ToArray();
        }

        /// <summary>A transfer into one storage of <paramref name="targets"/> of what <paramref name="source"/> holds along
        /// <paramref name="path"/>; its origin is the storage it was read from, so a gap's result is followed through it.</summary>
        /// <param name="call">The call the transfer belongs to.</param>
        /// <param name="targets">The objects whose storage receives the copy.</param>
        /// <param name="source">The value whose objects are read from.</param>
        /// <param name="path">The storage segments followed from the source's objects to what is copied.</param>
        /// <param name="slot">The storage of the targets the copy goes into.</param>
        /// <param name="delegates">The final delegate creations used to resolve objects.</param>
        private ElementTransfer Copy(IrCallOperation call, IEnumerable<AbstractValue> targets, int source, string[] path, string slot,
                                     IReadOnlyDictionary<CreationSite, DelegateCreationValue> delegates)
        {
            var holders = path[..^1].Aggregate((IEnumerable<AbstractValue>)_points[source], (values, segment) => Extend(values, segment)).ToHashSet();
            var origin = new ValueOrigin(new HashSet<int>(), new HashSet<int>(), []);
            return new ElementTransfer(call.Id, ElementOperationKind.Store, Final(targets, delegates), Final(Extend(holders, path[^1]), delegates))
            {
                Producers = path[^1] == PathValue.KEYS ? origin with { Keys = [holders] } : origin with { Elements = [holders] },
                Slot = slot,
                IsCollection = true
            };
        }

        /// <summary>An object a collection member makes at its own call: a pair, a view, or the pairs a copy enumerates out of a
        /// dictionary. It is one per call site, as an allocation is.</summary>
        /// <param name="call">The call whose site the object is made at.</param>
        /// <param name="type">The type of the object made.</param>
        private AllocationValue Synthesized(IrCallOperation call, string type) => new(new CreationSite(_body.BodyId, call.Id, type, 1));

        /// <summary>Whether a <c>foreach</c> enumerates a dictionary through the dictionary's own enumerator, which hands out pairs, or
        /// through an interface call that is that enumerator on some object it decides, where what it hands out, of type
        /// <paramref name="current"/>, may be a pair: one typed as a pair, or as an object, as a non-generic enumeration hands them out.</summary>
        /// <param name="enumeration">The enumeration id of the <c>foreach</c>.</param>
        /// <param name="current">The type of what the enumeration's <c>Current</c> hands out.</param>
        private bool EnumeratesDictionary(int enumeration, string current) =>
            _enumerators.TryGetValue(enumeration, out var call) &&
            (call.Collection is { } member
                ? IsDictionaryMember(member)
                : DictionaryKinds(call).Count != 0 &&
                  (current.StartsWith(KEY_VALUE_PAIR_TYPE, StringComparison.Ordinal) || current.TrimEnd('?') is "object" or "System.Object"));

        /// <summary>The kinds of objects an interface call is a member of a dictionary on.</summary>
        /// <param name="call">The interface call whose implementations are inspected.</param>
        private static IReadOnlySet<string> DictionaryKinds(IrCallOperation call) =>
            call.Implementations.Where(implementation => IsDictionaryMember(implementation.Member))
                .Select(implementation => implementation.Kind)
                .ToHashSet(StringComparer.Ordinal);

        private static bool IsDictionaryMember(IrCollectionCall member) =>
            member.Member.StartsWith(DICTIONARY, StringComparison.Ordinal) || member.Member.StartsWith(CONCURRENT_DICTIONARY, StringComparison.Ordinal);

        private static bool IsDictionaryType(string type) =>
            type.StartsWith("System.Collections.Generic.Dictionary<", StringComparison.Ordinal) &&
            !type.EndsWith(".KeyCollection", StringComparison.Ordinal) && !type.EndsWith(".ValueCollection", StringComparison.Ordinal) ||
            type.StartsWith("System.Collections.Concurrent.ConcurrentDictionary<", StringComparison.Ordinal) ||
            type.StartsWith("System.Collections.Generic.IDictionary<", StringComparison.Ordinal) ||
            type.StartsWith("System.Collections.Generic.IReadOnlyDictionary<", StringComparison.Ordinal);

        /// <summary>The type of the collection a view is: the view type of a live one, a list of what it holds for a snapshot.</summary>
        /// <param name="member">The member that makes the view; an atomic one makes a snapshot.</param>
        /// <param name="resultType">The type of the view the call hands out.</param>
        private static string ViewType(IrCollectionCall member, string resultType) =>
            member.IsAtomic ? $"System.Collections.Generic.List<{TypeArguments(resultType)}>" : resultType;

        /// <summary>The view a call of a member of the table hands out, with its type; an interface call's views are the transfers of the
        /// objects it decides (<see cref="ImplementationTransfers"/>).</summary>
        /// <param name="call">The call whose result may be a view.</param>
        private IEnumerable<(IrCollectionCall Member, string Type, IReadOnlySet<string>? Kinds)> Views(IrCallOperation call)
        {
            if (call.ResultValue is not int view)
                yield break;
            if (call.Collection is { View: not null } member)
                yield return (member, ViewType(member, _values[view].Type), null);
        }

        /// <summary>The storages a call hands a held value out of, for its result or for the <c>out</c> parameter with this ordinal: its own
        /// member's, or those of every member an interface call is on the objects it decides, which is where the value came from; which
        /// object's storage it is, only the heap says (<see cref="ImplementationTransfers"/>).</summary>
        /// <param name="call">The call that hands the value out.</param>
        /// <param name="ordinal">The ordinal of the <c>out</c> parameter, or null for the call's result.</param>
        private static IReadOnlyList<string> HandedOut(IrCallOperation call, int? ordinal) =>
            (call.Collection is { } own ? [own] : call.Implementations.Select(implementation => implementation.Member).Where(member => !Refused(member)))
                .Where(member => ordinal is null ? InterproceduralAccesses.HandsOutHeld(member).Result : InterproceduralAccesses.HandsOutHeld(member).Out)
                .Select(member => InterproceduralAccesses.HandedOutSlot(member, ordinal))
                .Distinct(StringComparer.Ordinal)
                .ToArray();

        /// <summary>The pair type a sequence declared as <paramref name="type"/> yields when it is a dictionary: that of a dictionary type,
        /// the element type of a sequence of pairs, and a pair of objects where the declaration names neither.</summary>
        /// <param name="type">The declared type of the sequence.</param>
        private static string PairTypeOf(string type) =>
            IsDictionaryType(type) ? $"System.Collections.Generic.KeyValuePair<{TypeArguments(type)}>"
            : TypeArguments(type) is var element && element.StartsWith("System.Collections.Generic.KeyValuePair<", StringComparison.Ordinal) ? element
            : "System.Collections.Generic.KeyValuePair<object, object>";

        private static string TypeArguments(string type) =>
            type.IndexOf('<') is var open and >= 0 && type.LastIndexOf('>') is var close && close > open ? type[(open + 1)..close] : "object";

        /// <summary>The storage an element of a deconstructed pair comes from: its key for the first, its value for the second; null for
        /// any other operation.</summary>
        /// <param name="compute">The operation that may read a tuple element of the pair.</param>
        /// <param name="pair">The value the operation reads from, which counts only when it is a key-value pair.</param>
        private string? PairElement(IrComputeOperation compute, int pair) =>
            _values[pair].Type.StartsWith("System.Collections.Generic.KeyValuePair<", StringComparison.Ordinal)
                ? compute.Operator switch
                {
                    "tuple-element:Item1" => PathValue.KEYS,
                    "tuple-element:Item2" => PathValue.ELEMENT,
                    _ => null
                }
                : null;

        private const string DICTIONARY = "System.Collections.Generic.Dictionary`2.";
        private const string CONCURRENT_DICTIONARY = "System.Collections.Concurrent.ConcurrentDictionary`2.";
        private const string LINKED_LIST = "System.Collections.Generic.LinkedList`1.";
        private const string LINKED_LIST_NODE = "System.Collections.Generic.LinkedListNode<";

        /// <summary>The stores through a reference into a field of the objects the reference names.</summary>
        /// <param name="delegates">The final delegate creations used to resolve bases and stored objects.</param>
        private List<StoreTransfer> ReferenceStores(IReadOnlyDictionary<CreationSite, DelegateCreationValue> delegates) =>
            _operations.OfType<IrStoreReferenceOperation>()
                       .Where(store => _values[store.Value].StructTypeKey is null)
                       .SelectMany(store => References(store.AddressValue).OfType<ReferenceCell>().Where(cell => !IsCellItself(cell))
                                                .Select(cell => cell.Leaf())
                                                .Select(leaf => new StoreTransfer(store.Id, leaf.Field, Final(leaf.Bases, delegates),
                                                                                  Final(Points(store.Value), delegates))
                                                {
                                                    Producers = Producers(store.Value),
                                                    MayBeUnnamed = _mayBeUnnamed[store.Value]
                                                }))
                       .ToList();

        /// <summary>Whether a reference names a cell of a collection itself, and not a field of a struct kept in one.</summary>
        /// <param name="cell">The place the reference names.</param>
        private static bool IsCellItself(ReferenceCell cell) => cell is { IsOnCollection: true, StructPath.Count: 0 };

        /// <summary>The stores through a reference into a cell of the arrays the reference names: the arrays are what its field holds.</summary>
        /// <param name="delegates">The final delegate creations used to resolve arrays and stored objects.</param>
        private List<ElementTransfer> ReferenceElementStores(IReadOnlyDictionary<CreationSite, DelegateCreationValue> delegates) =>
            _operations.OfType<IrStoreReferenceOperation>()
                       .Where(store => _values[store.Value].StructTypeKey is null)
                       .SelectMany(store => References(store.AddressValue).OfType<ReferenceCell>().Where(IsCellItself)
                                                .Select(cell => new ElementTransfer(store.Id, ElementOperationKind.Store,
                                                                                    Final(Extend(cell.Bases, FieldSlot.Key(cell.Field)), delegates),
                                                                                    Final(Points(store.Value), delegates))
                                                {
                                                    Producers = Producers(store.Value),
                                                    MayBeUnnamed = _mayBeUnnamed[store.Value]
                                                }))
                       .ToList();

        /// <summary>Where a value comes from in the body: the calls and <c>dynamic</c> operations whose result it is, the parameters it
        /// is, and the fields it is read from (<see cref="ValueOrigin"/>).</summary>
        /// <param name="value">The IR value whose origins are followed.</param>
        private ValueOrigin Producers(int value) => ProducersOf([value]);

        /// <summary>Where any of several values comes from in the body, found by one walk back from all of them: each origin once,
        /// however many of the values it reaches, in the order of the walk. A variable's versions are walked together, since a
        /// version reached through phis reaches the earlier ones again.</summary>
        /// <param name="values">The IR values whose origins are followed.</param>
        private ValueOrigin ProducersOf(IReadOnlyList<int> values)
        {
            // A walk starts another through a library model's argument, and each depth of walks keeps its own marks and stack.
            if (_producerWalks.Count == _producerDepth)
                _producerWalks.Add(new ProducerWalk(_body.Values));
            var walk = _producerWalks[_producerDepth++];
            try
            {
                return WalkProducers(values, walk);
            }
            finally
            {
                _producerDepth--;
            }
        }

        /// <summary>What <see cref="ProducersOf"/> returns, found by one walk back from the values.</summary>
        /// <param name="values">The IR values whose origins are followed.</param>
        /// <param name="walk">The marks and the stack of the walk, which no walk in progress uses.</param>
        private ValueOrigin WalkProducers(IReadOnlyList<int> values, ProducerWalk walk)
        {
            var calls = new HashSet<int>();
            var allocations = new HashSet<int>();
            var producingCalls = new HashSet<int>();
            var parameters = new HashSet<int>();
            var fields = new List<FieldOrigin>();
            var captured = new HashSet<IrClosureCell>();
            var elements = new List<IReadOnlySet<AbstractValue>>();
            var keys = new List<IReadOnlySet<AbstractValue>>();
            var kept = new List<IReadOnlySet<AbstractValue>>();
            var pending = walk.Start(values);
            while (pending.TryPop(out var current))
            {
                WorkCancellation.Check();
                if (!walk.Visit(current))
                    continue;
                // A parameter is what the caller handed over, and a field what some store put there: the origin goes on there (R6).
                if (_parameterOrdinals.TryGetValue(current, out var ordinal))
                {
                    parameters.Add(ordinal);
                    continue;
                }

                if (!_definitions.TryGetValue(current, out var definition))
                {
                    // A captured variable read where no assignment of this body defines it holds what its owner or a lambda put there.
                    if (_values[current].SymbolKey is { } key && _capturedKeys.TryGetValue(key, out var cell))
                        captured.Add(cell);
                    continue;
                }

                // A Result join's call gives what its task completes with, as an await does.
                if (_resultJoins.TryGetValue(current, out var read))
                {
                    pending.Push(read.HandleValues[0]);
                    continue;
                }

                if (definition is IrCallOperation producing && (producing.ResultValue == current || producing.RefResults.Values.Contains(current)))
                    producingCalls.Add(producing.Id);

                switch (definition)
                {
                    case IrAllocateOperation allocation:
                        allocations.Add(allocation.Id);
                        break;
                    // An owner's read of its variable's capture cell holds what it or a nested body put there (question 153).
                    case IrLoadCapturedOperation { Cell: { } readBack }:
                        captured.Add(readBack);
                        break;
                    case IrLoadElementOperation load:
                        elements.Add(_points[load.ReceiverValue].ToHashSet());
                        break;
                    // The current value comes from the enumerated storage, as it does in OwnPoints; the enumerator itself holds no cells.
                    case IrCallOperation { EnumerationRole: IrEnumerationRole.Current, EnumerationId: int enumeration } call
                        when call.ResultValue == current && !EnumeratesDictionary(enumeration, _values[current].Type) &&
                             _enumerated.TryGetValue(enumeration, out var enumerated):
                        calls.Add(call.Id);
                        elements.Add(_points[Slice(enumerated).Array].ToHashSet());
                        break;
                    // What a collection member hands out is what any store put into its collection's cells, as an element load's is.
                    case IrCallOperation { ReceiverValue: int held } call
                        when (call.ResultValue == current ? HandedOut(call, null)
                                  : call.RefResults.Where(pair => pair.Value == current).Select(pair => (int?)pair.Key).FirstOrDefault() is int outOrdinal
                                      ? HandedOut(call, outOrdinal)
                                      : []) is { Count: > 0 } handedOut:
                        foreach (var slot in handedOut)
                        {
                            WorkCancellation.Check();
                            (slot == PathValue.KEYS ? keys : elements).Add(_points[held].ToHashSet());
                        }
                        break;
                    // An element of a deconstructed pair is read from the pair's key or value storage.
                    case IrComputeOperation { OperandValues: [var deconstructed] } compute when PairElement(compute, deconstructed) is { } slot:
                        (slot == PathValue.KEYS ? keys : elements).Add(_points[deconstructed].ToHashSet());
                        break;
                    // A read through a reference reads the field it names, or a cell of the arrays that field holds.
                    case IrLoadReferenceOperation load:
                        foreach (var cell in References(load.AddressValue).OfType<ReferenceCell>())
                        {
                            WorkCancellation.Check();
                            if (IsCellItself(cell))
                                elements.Add(Extend(cell.Bases, FieldSlot.Key(cell.Field)));
                            else if (cell.Leaf() is var (field, holders))
                                fields.Add(new FieldOrigin(field, holders));
                        }

                        break;
                    case IrLoadFieldOperation { Field.IsStatic: true } load:
                        fields.Add(new FieldOrigin(load.Field, new HashSet<AbstractValue>()));
                        break;
                    case IrLoadFieldOperation { ReceiverValue: int receiver } load:
                        fields.Add(new FieldOrigin(load.Field, _points[receiver].ToHashSet()));
                        break;
                    case IrAssignOperation assign:
                        pending.Push(assign.SourceValue);
                        break;
                    // A combined delegate comes from wherever the delegates it may run come from (R3).
                    case IrCombineDelegatesOperation combine:
                        foreach (var operand in combine.ContributingOperands)
                        {
                            WorkCancellation.Check();
                            pending.Push(operand);
                        }
                        break;
                    case IrConvertOperation convert:
                        pending.Push(convert.OperandValue);
                        break;
                    case IrPhiOperation phi:
                        foreach (var input in phi.Inputs)
                        {
                            WorkCancellation.Check();
                            pending.Push(input.Value);
                        }
                        break;
                    case IrAwaitOperation awaited:
                        pending.Push(awaited.TaskValue ?? awaited.AwaitableValue);
                        break;
                    case IrCallOperation { Library: { InRange: true, DeclaredOpaque: false } model } call
                        when call.RefResults.Any(pair => pair.Value == current && model.Outputs.ContainsKey(pair.Key)):
                    {
                        var outputOrigin = ValueOrigin.Union(call.RefResults.Where(pair => pair.Value == current && model.Outputs.ContainsKey(pair.Key))
                                                           .SelectMany(pair => model.Outputs[pair.Key].Values)
                                                           .Select(value => ModelOrigin(call, value, new Dictionary<CreationSite, DelegateCreationValue>())));
                        calls.UnionWith(outputOrigin.Calls);
                        parameters.UnionWith(outputOrigin.Parameters);
                        fields.AddRange(outputOrigin.Fields);
                        captured.UnionWith(outputOrigin.Captured);
                        elements.AddRange(outputOrigin.Elements);
                        keys.AddRange(outputOrigin.Keys);
                        kept.AddRange(outputOrigin.Kept);
                        allocations.UnionWith(outputOrigin.Allocations);
                        producingCalls.UnionWith(outputOrigin.ProducingCalls);
                        break;
                    }
                    case IrCallOperation call when call.ResultValue == current:
                        calls.Add(call.Id);
                        if (call.Library is { InRange: true, DeclaredOpaque: false, Result: { } form })
                            kept.AddRange(ValueOrigin.Union(form.Leaf.Values.Select(item => ModelOrigin(call, item, new Dictionary<CreationSite, DelegateCreationValue>()))).Kept);
                        break;
                    case IrUnknownOperation { DynamicCallee: not null } dynamic:
                        calls.Add(dynamic.Id);
                        break;
                }
            }

            var origin = new ValueOrigin(calls, parameters, fields)
            {
                Captured = captured, Elements = elements, Keys = keys, Kept = kept, Allocations = allocations, ProducingCalls = producingCalls
            };
            return origin.IsNone ? ValueOrigin.None : origin;
        }

        /// <summary>What one depth of <see cref="Producers"/> walks reuses from walk to walk: the stack of values still to visit, and a
        /// mark for each value of the body, which is the number of the last walk that visited it. A walk starts by taking a new number,
        /// so it forgets every earlier walk's visits without clearing anything.</summary>
        private sealed class ProducerWalk
        {
            private readonly int _first;
            private readonly int[] _marks;
            private readonly Stack<int> _pending = new();
            private int _walk;

            /// <summary>No walk yet, and a mark for every id from the lowest of the body's values to the highest.</summary>
            /// <param name="values">The values of the body, whose ids the marks are kept by.</param>
            internal ProducerWalk(IReadOnlyList<IrValue> values)
            {
                _first = values.Min(value => value.Id);
                _marks = new int[values.Max(value => value.Id) - _first + 1];
            }

            /// <summary>Starts a walk from values: a new number, and a stack holding the values, the first on top.</summary>
            /// <param name="values">The values the walk starts from.</param>
            internal Stack<int> Start(IReadOnlyList<int> values)
            {
                _walk++;
                _pending.Clear();
                for (var index = values.Count - 1; index >= 0; index--)
                {
                    WorkCancellation.Check();
                    _pending.Push(values[index]);
                }

                return _pending;
            }

            /// <summary>Whether this walk has not visited a value yet; it has from now on.</summary>
            /// <param name="value">The value reached.</param>
            internal bool Visit(int value)
            {
                ref var mark = ref _marks[value - _first];
                if (mark == _walk)
                    return false;
                mark = _walk;
                return true;
            }
        }

        private SummarySpawn Spawn(IrSpawnOperation spawn, IReadOnlyDictionary<CreationSite, DelegateCreationValue> delegates) =>
            new(spawn.Id, spawn.CallOperationId, spawn.Kind, Value(spawn.HandleValue, delegates),
                spawn.WorkValues.Select(work => Value(work, delegates)).ToArray(), spawn.Provenance)
            {
                State = Value(spawn.StateValue, delegates),
                Antecedent = Value(spawn.AntecedentValue, delegates),
                WorkMethod = spawn.WorkMethod,
                WorkIsAsync = spawn.WorkIsAsync,
                AwaitsWorkTask = spawn.AwaitsWorkTask,
                JoinsOnReturn = spawn.JoinsOnReturn,
                SchedulerArgument = spawn.SchedulerArgument,
                OnSeparateFactory = spawn.OnSeparateFactory
            };

        private SummaryJoin? Join(IrOperation operation, IReadOnlyDictionary<CreationSite, DelegateCreationValue> delegates) => operation switch
        {
            IrAwaitOperation awaited => new SummaryJoin(awaited.Id, SummaryJoinKind.Await, null,
                                                        [Value(awaited.TaskValue ?? awaited.AwaitableValue, delegates)], true, true, awaited.Provenance),
            IrJoinOperation join => new SummaryJoin(join.Id, join.Kind switch
                                                    {
                                                        IrJoinKind.Wait => SummaryJoinKind.Wait,
                                                        IrJoinKind.Join => SummaryJoinKind.Join,
                                                        IrJoinKind.WaitAll => SummaryJoinKind.WaitAll,
                                                        IrJoinKind.WaitOne => SummaryJoinKind.WaitOne,
                                                        IrJoinKind.Result => SummaryJoinKind.Result,
                                                        _ => throw new ArgumentOutOfRangeException(nameof(operation), join.Kind, null)
                                                    },
                                                    join.CallOperationId, join.HandleValues.Select(handle => Value(handle, delegates)).ToArray(),
                                                    join.HandlesKnown, join.ThrowsOnlyAfterCompletion, join.Provenance),
            _ => null
        };

        private SummaryTimer Timer(IrTimerOperation timer, IReadOnlyDictionary<CreationSite, DelegateCreationValue> delegates) =>
            new(timer.Id, timer.Action, Value(timer.TimerValue, delegates), timer.Provenance)
            {
                Callback = Value(timer.CallbackValue, delegates),
                State = Value(timer.StateValue, delegates),
                DueTime = timer.DueTime,
                Period = timer.Period,
                WaitHandle = Value(timer.WaitHandleValue, delegates),
                Result = Value(timer.ResultValue, delegates),
                Flag = timer.Flag
            };

        private SummaryValue Value(int value, IReadOnlyDictionary<CreationSite, DelegateCreationValue> delegates) =>
            new(Final(_points[value], delegates), _unknown[value])
            {
                MayBeUnnamed = _mayBeUnnamed[value],
                SourceCalls = _sourceCalls[value], Completions = _completions[value], CompletedCalls = _completedCalls[value], Producers = Producers(value)
            };

        private SummaryValue? Value(int? value, IReadOnlyDictionary<CreationSite, DelegateCreationValue> delegates)
        {
            WorkCancellation.Check();
            return value is int id ? Value(id, delegates) : null;
        }

        private CallArgument[] Arguments(IrCallOperation call, IReadOnlyDictionary<CreationSite, DelegateCreationValue> delegates) =>
            call.ArgumentValues.Select((value, position) => new CallArgument(
                    position < call.ArgumentParameterOrdinals.Count ? call.ArgumentParameterOrdinals[position] : position,
                    Final(Points(value), delegates))
                {
                    Dependencies = Dependencies(value),
                    Term = Term(value),
                    References = References(value),
                    Collection = Collection(value),
                    CreatedElements = call.CreatedArrayArguments.Contains(position < call.ArgumentParameterOrdinals.Count ? call.ArgumentParameterOrdinals[position] : position)
                        ? CreatedElements(value, delegates).ToArray()
                        : null,
                    Producers = Producers(value),
                    IsFresh = IsFresh(value),
                    HandedSlot = HandedSlotOf(value),
                    UnknownSources = _unknown[value],
                    MayBeUnnamed = _mayBeUnnamed[value],
                    SourceCalls = _sourceCalls[value],
                    Completions = _completions[value],
                    CompletedCalls = _completedCalls[value]
                })
                .ToArray();

        private HandedSlot? HandedSlotOf(int value)
        {
            HandedSlot? slot = null;
            var visited = new HashSet<int>();
            var pending = new Stack<int>([value]);
            while (pending.TryPop(out var current))
            {
                WorkCancellation.Check();
                if (!visited.Add(current))
                    continue;
                var irValue = _values[current];
                if (CapturedCell(irValue) is not null)
                    return null;
                var candidate = _parameterOrdinals.TryGetValue(current, out var ordinal) ? new HandedSlot(ordinal)
                    : irValue.Kind == IrValueKind.Receiver ? new HandedSlot(null) : null;
                if (candidate is not null)
                {
                    if (slot is not null && slot != candidate)
                        return null;
                    slot = candidate;
                    continue;
                }
                if (!_definitions.TryGetValue(current, out var definition))
                    return null;
                switch (definition)
                {
                    case IrAssignOperation assign:
                        pending.Push(assign.SourceValue);
                        break;
                    case IrConvertOperation convert:
                        pending.Push(convert.OperandValue);
                        break;
                    case IrPhiOperation { Inputs.Count: > 0 } phi:
                        foreach (var input in phi.Inputs)
                        {
                            WorkCancellation.Check();
                            pending.Push(input.Value);
                        }
                        break;
                    default:
                        return null;
                }
            }
            return slot;
        }

        /// <summary>Whether every definition of a value, through assignments, phis and conversions, is an allocation of this body: an
        /// object two invocations of the body never share (R12). A parameter, a capture, the receiver and anything loaded or returned
        /// are not. The completion value of a task this body completes itself and hands nowhere is what it completed the task with, as
        /// that value handed over directly is (R2).</summary>
        /// <param name="value">The value.</param>
        private bool IsFresh(int value)
        {
            var visited = new HashSet<int>();
            var pending = new Stack<int>([value]);
            while (pending.TryPop(out var current))
            {
                WorkCancellation.Check();
                if (!visited.Add(current))
                    continue;
                var irValue = _values[current];
                // A struct the body declaring it keeps in a capture cell is in the closure its own run creates, whatever kind of body
                // declares it (R4).
                if (irValue.StructTypeKey is not null && CellOf(irValue) is { } cell && Declares(cell))
                    continue;
                if (irValue.Kind == IrValueKind.Receiver || CapturedCell(irValue) is not null ||
                    _parameterOrdinals.ContainsKey(current) || !_definitions.TryGetValue(current, out var definition))
                {
                    return false;
                }

                var task = _resultJoins.TryGetValue(current, out var read) ? read.HandleValues[0]
                    : definition is IrAwaitOperation awaited && AwaitsCompletion(awaited, irValue) ? awaited.TaskValue ?? awaited.AwaitableValue
                    : (int?)null;
                if (task is int completed)
                {
                    if (CompletedWith(completed) is not { } values)
                        return false;
                    foreach (var completion in values)
                    {
                        WorkCancellation.Check();
                        pending.Push(completion);
                    }
                    continue;
                }

                switch (definition)
                {
                    case IrAllocateOperation:
                        break;
                    case IrAssignOperation assign:
                        pending.Push(assign.SourceValue);
                        break;
                    case IrPhiOperation phi:
                        foreach (var input in phi.Inputs)
                        {
                            WorkCancellation.Check();
                            pending.Push(input.Value);
                        }
                        break;
                    case IrConvertOperation convert:
                        pending.Push(convert.OperandValue);
                        break;
                    default:
                        return false;
                }
            }

            return true;
        }

        /// <summary>The values a task completes with when this body alone completes it, or null: through assignments, phis, conversions
        /// and the same task, every task it may be is one a task member of this body completed with one value — <c>FromResult</c>, a value
        /// task of a value, or a <c>TaskCompletionSource</c> this body creates and uses for nothing but its own completion and task.</summary>
        /// <param name="task">The task value.</param>
        private List<int>? CompletedWith(int task)
        {
            var values = new List<int>();
            var visited = new HashSet<int>();
            var pending = new Stack<int>([task]);
            while (pending.TryPop(out var current))
            {
                WorkCancellation.Check();
                if (!visited.Add(current))
                    continue;
                if (_sameTasks.TryGetValue(current, out var same))
                {
                    pending.Push(same);
                    continue;
                }

                switch (_definitions.GetValueOrDefault(current))
                {
                    case null:
                        return null;
                    case IrAssignOperation assign:
                        pending.Push(assign.SourceValue);
                        continue;
                    case IrPhiOperation phi:
                        foreach (var input in phi.Inputs)
                        {
                            WorkCancellation.Check();
                            pending.Push(input.Value);
                        }
                        continue;
                    case IrConvertOperation convert:
                        pending.Push(convert.OperandValue);
                        continue;
                    case var definition:
                        var operations = _operations.OfType<IrTaskOperation>()
                                                    .Where(operation => operation.ResultValue == current ||
                                                                        operation.TaskValue is int target && Origin(target) == current)
                                                    .ToArray();
                        // A same task over this one only reads it; what completes it is a completion that gives it or names it.
                        var completing = operations.Where(operation => operation.Kind == IrTaskKind.Completed).ToArray();
                        if (completing.Length == 0 || completing.Any(operation => operation.Values.Count != 1) ||
                            operations.Any(operation => operation.Kind is not (IrTaskKind.Completed or IrTaskKind.Same)))
                            return null;
                        if (definition is IrAllocateOperation && !_createdTasks.ContainsKey(current) && !OnlyCompletes(current, operations))
                            return null;
                        values.AddRange(completing.Select(operation => operation.Values[0]));
                        continue;
                }
            }

            return values;
        }

        /// <summary>Whether this body uses an object it creates, a <c>TaskCompletionSource</c>, for nothing but its construction and the
        /// task members of <paramref name="operations"/>: no other call, store, capture or merge hands it to code that could complete it
        /// with another value.</summary>
        /// <param name="created">The value its allocation defines.</param>
        /// <param name="operations">The task operations over it.</param>
        private bool OnlyCompletes(int created, IReadOnlyList<IrTaskOperation> operations)
        {
            var aliases = _definitions.Keys.Where(value => Origin(value) == created).Append(created).ToHashSet();
            if (aliases.Any(alias => CapturedCell(_values[alias]) is not null))
                return false;
            var calls = operations.Select(operation => operation.CallOperationId).ToHashSet();
            return _operations.Where(operation => operation.Operands.Any(aliases.Contains)).All(operation => operation switch
            {
                IrAssignOperation or IrConvertOperation { ConversionKind: not IrConversionKind.Numeric } => true,
                IrTaskOperation task => operations.Contains(task),
                IrCallOperation call => (call.CallKind == IrCallKind.Constructor || calls.Contains(call.Id)) && !call.ArgumentValues.Any(aliases.Contains),
                _ => false
            });
        }

        /// <summary>The elements of an array or collection expression created in an argument's place: the values stored into the
        /// allocated array, or the operands of the collection expression, each with the value and static type it has before the
        /// conversion into the element type (<see cref="CreatedElement"/>).</summary>
        /// <param name="value">The argument value whose creating operation is inspected.</param>
        /// <param name="delegates">The final delegate creations, by site.</param>
        private IEnumerable<CreatedElement> CreatedElements(int value, IReadOnlyDictionary<CreationSite, DelegateCreationValue> delegates) =>
            (Definition(Origin(value)) switch
            {
                IrAllocateOperation => _operations.OfType<IrStoreElementOperation>().Where(store => Origin(store.ReceiverValue) == Origin(value))
                                                  .Select(store => store.Value),
                IrUnknownOperation collection => collection.OperandValues,
                _ => [value]
            }).Select(element =>
            {
                var origin = _values[Origin(element)];
                return new CreatedElement(origin.Id, origin.ObjectTypeKey, origin.IsReference, Final(_points[element], delegates));
            });

        /// <summary>Solves the values and the dependencies of every IR value until neither changes.</summary>
        private void Solve()
        {
            foreach (var value in _body.Values)
            {
                WorkCancellation.Check();
                _points[value.Id] = [];
                _dependencies[value.Id] = [];
                _unknown[value.Id] = [];
                _mayBeUnnamed[value.Id] = false;
                _sourceCalls[value.Id] = [];
                _completions[value.Id] = [];
                _completedCalls[value.Id] = [];
            }

            var changed = true;
            while (changed)
            {
                WorkCancellation.Check();
                changed = false;
                foreach (var value in _body.Values)
                {
                    WorkCancellation.Check();
                    var points = EvaluatePoints(value);
                    if (!points.SetEquals(_points[value.Id]))
                    {
                        _points[value.Id] = points;
                        changed = true;
                    }

                    var dependencies = EvaluateDependencies(value);
                    if (!dependencies.SetEquals(_dependencies[value.Id]))
                    {
                        _dependencies[value.Id] = dependencies;
                        changed = true;
                    }

                    var unknown = EvaluateUnknown(value);
                    if (!unknown.SetEquals(_unknown[value.Id]))
                    {
                        _unknown[value.Id] = unknown;
                        changed = true;
                    }

                    var unnamed = EvaluateMayBeUnnamed(value);
                    if (unnamed != _mayBeUnnamed[value.Id])
                    {
                        _mayBeUnnamed[value.Id] = unnamed;
                        changed = true;
                    }

                    var sourceCalls = EvaluateSourceCalls(value);
                    if (!sourceCalls.SetEquals(_sourceCalls[value.Id]))
                    {
                        _sourceCalls[value.Id] = sourceCalls;
                        changed = true;
                    }

                    var completions = EvaluateCompletions(value);
                    if (!completions.SetEquals(_completions[value.Id]))
                    {
                        _completions[value.Id] = completions;
                        changed = true;
                    }

                    var completedCalls = EvaluateCompletedCalls(value);
                    if (!completedCalls.SetEquals(_completedCalls[value.Id]))
                    {
                        _completedCalls[value.Id] = completedCalls;
                        changed = true;
                    }
                }
            }
        }

        /// <summary>The unknown sources a value may come from: <c>null</c> and defaults, parameters, captured variables, field loads
        /// (a field holds its default before its first write), call results other than the handles, tails and groups the heap models,
        /// and every operation the summary does not follow.</summary>
        /// <param name="value">The value.</param>
        private HashSet<UnknownSource> EvaluateUnknown(IrValue value)
        {
            if (value.Kind == IrValueKind.Receiver)
                return [];
            if (CapturedCell(value) is not null)
                return [UnknownSource.Captured];
            if (_parameterOrdinals.ContainsKey(value.Id))
                return [UnknownSource.Parameter];
            // A copy of a struct the body makes is a region of its own, whatever it was taken from (R2): a call on it runs the member its
            // struct declares, on that copy, and no object points-to does not follow stands in its place.
            if (IsStructCopy(value))
                return [];
            if (!_definitions.TryGetValue(value.Id, out var definition))
            {
                return value switch
                {
                    { Kind: IrValueKind.Constant, Name: "null" or "default" } => [UnknownSource.Null],
                    { Kind: IrValueKind.Constant, Name: not "exceptional" } => [],
                    _ => [UnknownSource.Other]
                };
            }

            return definition switch
            {
                _ when _sameTasks.TryGetValue(value.Id, out var same) => [.. _unknown[same]],
                _ when _resultJoins.TryGetValue(value.Id, out var read) => [.. _unknown[read.HandleValues[0]]],
                IrAssignOperation assign => [.. _unknown[assign.SourceValue]],
                IrCombineDelegatesOperation combine => combine.ContributingOperands.SelectMany(operand => _unknown[operand]).ToHashSet(),
                IrPhiOperation phi => phi.Inputs.SelectMany(input => _unknown[input.Value]).ToHashSet(),
                IrConvertOperation convert => [.. _unknown[convert.OperandValue]],
                // A box is a new object of its own wherever its struct came from (R2), as an allocation is.
                IrAllocateOperation or IrBoxOperation or IrCreateDelegateOperation or IrComputeOperation or IrCompareOperation => [],
                IrLoadFieldOperation => [UnknownSource.FieldBeforeWrite],
                IrCallOperation call when call.ResultValue == value.Id && _unwrapped.TryGetValue(value.Id, out var outer) => [.. _unknown[outer]],
                IrCallOperation { Library.CreatesCallTask: true } call when call.ResultValue == value.Id => [UnknownSource.SourceCall],
                IrCallOperation call when call.ResultValue == value.Id && _modeledCalls.Contains(call.Id) => [],
                IrCallOperation call when PairPartOf(call, value.Id) is int pair => [.. _unknown[pair]],
                IrCallOperation call => [IsOpaque(call) ? UnknownSource.OpaqueCall : UnknownSource.SourceCall],
                IrAwaitOperation awaited when AwaitsCompletion(awaited, value) => [.. _unknown[awaited.TaskValue ?? awaited.AwaitableValue]],
                _ => [UnknownSource.Other]
            };
        }

        /// <summary>Whether a value may be an unnamed object by what the body alone knows: the result of an opaque call other than a
        /// window over a whole array, a window that starts inside its array, or an operation the summary does not model, and what an
        /// assignment, a conversion, a merge or an await carries from such a value. A load, a parameter, a capture, the receiver and the
        /// result of a call into a body are the heap's to decide; an allocation, a delegate, a computed value and what a collection, an
        /// enumerator, a view or a decided interface call hands out are objects the heap names.</summary>
        /// <param name="value">The value.</param>
        private bool EvaluateMayBeUnnamed(IrValue value)
        {
            if (value.Kind == IrValueKind.Receiver || CapturedCell(value) is not null || _parameterOrdinals.ContainsKey(value.Id) || IsStructCopy(value))
                return false;
            // A value without a definition names no object of its own: a constant, the version of a local before its first assignment,
            // which definite assignment never lets a read see, or the `exceptional` stand-in for what a variable held when an exception
            // left a try, which is one of the variable's own versions.
            if (!_definitions.TryGetValue(value.Id, out var definition))
                return false;

            return definition switch
            {
                _ when _sameTasks.TryGetValue(value.Id, out var sameTask) => _mayBeUnnamed[sameTask],
                _ when _resultJoins.TryGetValue(value.Id, out var resultJoin) => _mayBeUnnamed[resultJoin.HandleValues[0]],
                IrAssignOperation assign => _mayBeUnnamed[assign.SourceValue],
                IrCombineDelegatesOperation combine => combine.ContributingOperands.Any(operand => _mayBeUnnamed[operand]),
                IrPhiOperation phi => phi.Inputs.Any(input => _mayBeUnnamed[input.Value]),
                IrConvertOperation convert => _mayBeUnnamed[convert.OperandValue],
                // A span or a memory the framework declares, made other than over a whole array, is a window whose start the heap does
                // not follow: the object in a cell it hands out may be one the heap does not name.
                IrAllocateOperation allocate => Constructors.GetValueOrDefault(allocate.ResultValue) is { } constructor &&
                                                DeclaresKnownSlices(constructor, frameworkOnly: true) && !CoversWholeArray(constructor),
                IrBoxOperation or IrCreateDelegateOperation or IrComputeOperation or IrCompareOperation => false,
                IrLoadFieldOperation or IrLoadElementOperation or IrLoadReferenceOperation or IrLoadCapturedOperation or IrAtomicOperation => false,
                IrCallOperation call when call.ResultValue == value.Id && _unwrapped.TryGetValue(value.Id, out var outer) => _mayBeUnnamed[outer],
                IrCallOperation { Library.CreatesCallTask: true } call when call.ResultValue == value.Id => false,
                IrCallOperation call when call.ResultValue == value.Id && _modeledCalls.Contains(call.Id) => false,
                // What a DI locator hands out is what the container resolves, which the heap decides.
                IrCallOperation { ServiceCall: not null } call when call.ResultValue == value.Id => false,
                IrCallOperation call when PairPartOf(call, value.Id) is int pair => _mayBeUnnamed[pair],
                IrCallOperation call when call.ResultValue == value.Id && IsWindowOfWholeArray(call) is bool whole => !whole,
                // What a collection member, an enumerator, a view or a decided interface call hands out is what the heap's storage holds.
                IrCallOperation call when call.ResultValue == value.Id &&
                                          (call.EnumerationRole != IrEnumerationRole.None || call.DefaultComparer is not null || call.Collection is not null ||
                                           call.ReceiverValue is not null && HandsOutDecided(call, null) || Views(call).Any()) => false,
                IrCallOperation call => call.ResultValue == value.Id && IsOpaque(call),
                IrAwaitOperation awaited when AwaitsCompletion(awaited, value) => _mayBeUnnamed[awaited.TaskValue ?? awaited.AwaitableValue],
                IrTaskOperation or IrUnwrapOperation or IrJoinOperation or IrWhenAllOperation or IrSpawnOperation or IrTimerOperation or IrAwaitOperation => false,
                _ => true
            };
        }

        /// <summary>For a recognized call of a span or a memory the framework declares, whether the window it gives covers a whole array
        /// that is no unnamed object, or is the span of a memory that is none: the heap reads such a window as the array itself. A call
        /// of such a type that gives any other window is false; any other call is null. The members are recognized as
        /// <see cref="Slice"/> recognizes them, by the declaring type and the name.</summary>
        /// <param name="call">The call.</param>
        private bool? IsWindowOfWholeArray(IrCallOperation call)
        {
            if (!call.IsRecognized || !DeclaresKnownSlices(call, frameworkOnly: true))
                return null;
            var member = MemberOf(call.Method);
            if (member is "AsSpan" or "AsMemory")
                return CoversWholeArray(call) && call.ArgumentAt(0) is int array && !_mayBeUnnamed[array];
            if (member == "get_Span" && call is { ReceiverValue: int memory, ArgumentValues.Count: 0 })
                return !_mayBeUnnamed[memory];
            return false;
        }

        /// <summary>The pair a value is a part of where a call gives it back — the key or the value <c>Key</c>, <c>Value</c> or
        /// <c>Deconstruct</c> hands out —, which the pair holds as a struct holds its fields: the part comes from wherever the pair came
        /// from and from nothing else (R1, R2); null for any other value of the call.</summary>
        /// <param name="call">The call defining the value.</param>
        /// <param name="value">The value.</param>
        private static int? PairPartOf(IrCallOperation call, int value) =>
            call is { ReceiverValue: int pair } && HandsOutPairPart(call) && (call.ResultValue == value || call.RefResults.Values.Contains(value))
                ? pair
                : null;

        /// <summary>Whether a call hands out a part of the pair it is called on — its key or its value, by <c>Key</c>, <c>Value</c> or
        /// <c>Deconstruct</c> —, which it takes as a copy from the whole pair: the part comes from the pair (<see cref="PairPartOf"/>), and
        /// the load of the field holding the pair is a read of that whole field, which the member, touching no collection, does not
        /// replace (<see cref="CollectionAccesses"/>) (R2).</summary>
        /// <param name="call">The call.</param>
        private static bool HandsOutPairPart(IrCallOperation call) => call.Collection?.Member is PAIR_KEY or PAIR_VALUE or PAIR_DECONSTRUCT;

        private const string PAIR_KEY = "System.Collections.Generic.KeyValuePair`2.get_Key";
        private const string PAIR_VALUE = "System.Collections.Generic.KeyValuePair`2.get_Value";
        private const string PAIR_DECONSTRUCT = "System.Collections.Generic.KeyValuePair`2.Deconstruct";

        /// <summary>The calls a value comes from as <see cref="UnknownSource.SourceCall"/>, followed over the same steps as the unknown
        /// sources themselves, so that a value merging two calls keeps both.</summary>
        /// <param name="value">The value.</param>
        private HashSet<int> EvaluateSourceCalls(IrValue value)
        {
            if (value.Kind == IrValueKind.Receiver || CapturedCell(value) is not null ||
                _parameterOrdinals.ContainsKey(value.Id) || !_definitions.TryGetValue(value.Id, out var definition))
            {
                return [];
            }

            return definition switch
            {
                _ when _sameTasks.TryGetValue(value.Id, out var same) => [.. _sourceCalls[same]],
                _ when _resultJoins.TryGetValue(value.Id, out var read) => [.. _sourceCalls[read.HandleValues[0]]],
                IrAssignOperation assign => [.. _sourceCalls[assign.SourceValue]],
                IrCombineDelegatesOperation combine => combine.ContributingOperands.SelectMany(operand => _sourceCalls[operand]).ToHashSet(),
                IrPhiOperation phi => phi.Inputs.SelectMany(input => _sourceCalls[input.Value]).ToHashSet(),
                IrConvertOperation convert => [.. _sourceCalls[convert.OperandValue]],
                IrCallOperation call when call.ResultValue == value.Id && _unwrapped.TryGetValue(value.Id, out var outer) => [.. _sourceCalls[outer]],
                IrCallOperation { Library.CreatesCallTask: true } call when call.ResultValue == value.Id => [call.Id],
                IrCallOperation call when call.ResultValue == value.Id && _modeledCalls.Contains(call.Id) => [],
                IrCallOperation call when PairPartOf(call, value.Id) is int pair => [.. _sourceCalls[pair]],
                IrCallOperation call => IsOpaque(call) ? [] : [call.Id],
                IrAwaitOperation awaited when AwaitsCompletion(awaited, value) => [.. _sourceCalls[awaited.TaskValue ?? awaited.AwaitableValue]],
                _ => []
            };
        }

        /// <summary>The awaits, <c>Result</c> joins and <c>Unwrap()</c> calls whose task's completion a value may be, followed over the same
        /// steps as its source calls; an await of a completion keeps the completions of the task it awaits.</summary>
        /// <param name="value">The value.</param>
        private HashSet<int> EvaluateCompletions(IrValue value)
        {
            if (value.Kind == IrValueKind.Receiver || CapturedCell(value) is not null ||
                _parameterOrdinals.ContainsKey(value.Id) || !_definitions.TryGetValue(value.Id, out var definition))
            {
                return [];
            }

            return definition switch
            {
                _ when _sameTasks.TryGetValue(value.Id, out var same) => [.. _completions[same]],
                _ when _resultJoins.TryGetValue(value.Id, out var read) => [.. _completions[read.HandleValues[0]], read.Id],
                IrAssignOperation assign => [.. _completions[assign.SourceValue]],
                IrCombineDelegatesOperation combine => combine.ContributingOperands.SelectMany(operand => _completions[operand]).ToHashSet(),
                IrPhiOperation phi => phi.Inputs.SelectMany(input => _completions[input.Value]).ToHashSet(),
                IrConvertOperation convert => [.. _completions[convert.OperandValue]],
                IrCallOperation call when call.ResultValue == value.Id && _unwrapped.TryGetValue(value.Id, out var outer) => [.. _completions[outer], call.Id],
                IrAwaitOperation awaited when AwaitsCompletion(awaited, value) => [.. _completions[awaited.TaskValue ?? awaited.AwaitableValue], awaited.Id],
                // A known call with no task around its result, whose result may be a completion value — directly or kept by a keeper —,
                // is that value's completion, which the heap marks where it may be an object it does not follow (R2).
                IrCallOperation { Library: { InRange: true, DeclaredOpaque: false, Result: { TaskDepth: 0 } form } } call
                    when call.ResultValue == value.Id && form.Values.Any(CarriesCompletion) => [call.Id],
                _ => []
            };
        }

        /// <summary>Whether a model value may deliver a <c>completion(…)</c> value: one itself, what a keeper keeps, or one inside it.</summary>
        /// <param name="value">The model value.</param>
        private static bool CarriesCompletion(IrModelValue value)
        {
            WorkCancellation.Check();
            return value switch
            {
                IrModelCompletion or IrModelKept => true,
                IrModelElements elements => CarriesCompletion(elements.Source),
                IrModelSequence sequence => sequence.Values.Any(CarriesCompletion),
                IrModelGrouping grouping => CarriesCompletion(grouping.Key) || CarriesCompletion(grouping.Values),
                _ => false
            };
        }

        /// <summary>The source calls a value comes from through the completion of the task a call gave, each with how many times the
        /// value consumed that call's task (<see cref="SummaryValue.CompletedCalls"/>), followed over the same steps as its source calls.</summary>
        /// <param name="value">The value.</param>
        private HashSet<(int Call, int Depth)> EvaluateCompletedCalls(IrValue value)
        {
            if (value.Kind == IrValueKind.Receiver || CapturedCell(value) is not null ||
                _parameterOrdinals.ContainsKey(value.Id) || !_definitions.TryGetValue(value.Id, out var definition))
            {
                return [];
            }

            return definition switch
            {
                _ when _sameTasks.TryGetValue(value.Id, out var same) => [.. _completedCalls[same]],
                _ when _resultJoins.TryGetValue(value.Id, out var read) => Consumed(read.HandleValues[0]),
                IrAssignOperation assign => [.. _completedCalls[assign.SourceValue]],
                IrCombineDelegatesOperation combine => combine.ContributingOperands.SelectMany(operand => _completedCalls[operand]).ToHashSet(),
                IrPhiOperation phi => phi.Inputs.SelectMany(input => _completedCalls[input.Value]).ToHashSet(),
                IrConvertOperation convert => [.. _completedCalls[convert.OperandValue]],
                IrCallOperation call when call.ResultValue == value.Id && _unwrapped.TryGetValue(value.Id, out var outer) => Consumed(outer),
                IrAwaitOperation awaited when AwaitsCompletion(awaited, value) => Consumed(awaited.TaskValue ?? awaited.AwaitableValue),
                _ => []
            };

            // One consumption more of every call the task comes from: once of the calls that gave it, once more of those it is the
            // completion of. A depth stops at SummaryValue.MAX_COMPLETION_DEPTH, which no decider follows.
            HashSet<(int Call, int Depth)> Consumed(int task) =>
                _sourceCalls[task].SelectMany(call => SummaryValue.Depths(_completedCalls[task], call)
                                                                  .Select(depth => (call, Math.Min(depth + 1, SummaryValue.MAX_COMPLETION_DEPTH))))
                                  .ToHashSet();
        }

        /// <summary>Whether a value is the result of an await that gives its task's completion value: the awaited value, or the task behind
        /// its <c>ConfigureAwait</c>, is a <c>Task&lt;T&gt;</c> or a <c>ValueTask&lt;T&gt;</c>, or a configured awaitable of one kept
        /// before it is awaited, which is the same task (<see cref="IrTaskKind.Same"/>), whatever the result's own type. An await of any
        /// other awaitable gives nothing the heap follows.</summary>
        /// <param name="awaited">The await.</param>
        /// <param name="value">The value it may define.</param>
        private bool AwaitsCompletion(IrAwaitOperation awaited, IrValue value) =>
            awaited.ResultValue == value.Id && _values[awaited.TaskValue ?? awaited.AwaitableValue].Type is var type &&
            (type.StartsWith("System.Threading.Tasks.Task<", StringComparison.Ordinal) ||
             type.StartsWith("System.Threading.Tasks.ValueTask<", StringComparison.Ordinal) ||
             type.StartsWith("System.Runtime.CompilerServices.ConfiguredTaskAwaitable<", StringComparison.Ordinal) ||
             type.StartsWith("System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable<", StringComparison.Ordinal));

        /// <summary>The capture cell of the captured variable a value reads: a version of a variable of an enclosing body, or an owner's
        /// read of its own variable's capture cell (question 153); null for every other value.</summary>
        /// <param name="value">The value.</param>
        private IrClosureCell? CapturedCell(IrValue value) =>
            value.SymbolKey is { } key && _capturedKeys.TryGetValue(key, out var cell) ? cell
            : _definitions.GetValueOrDefault(value.Id) is IrLoadCapturedOperation load ? load.Cell : null;

        /// <summary>The capture cell a value is a version of, or reads back (R4): of a variable this body captures, or of one it declares
        /// that a lambda or a local function captures; null for every other value.</summary>
        /// <param name="value">The value.</param>
        private IrClosureCell? CellOf(IrValue value) =>
            _definitions.GetValueOrDefault(value.Id) is IrLoadCapturedOperation { Cell: { } read } ? read
            : value.SymbolKey is { } key && _cells.TryGetValue(key, out var cell) ? cell
            : null;

        /// <summary>The storage a struct kept in a capture cell occupies: the cell's slot of the closure (R1, R4).</summary>
        /// <param name="cell">The capture cell.</param>
        /// <param name="typeKey">The struct's type key.</param>
        private static StructPlaceValue CellStorage(IrClosureCell cell, string typeKey) =>
            new(new ClosureValue(cell.Member, cell.Body), FieldSlot.Key(cell.Field), typeKey);

        /// <summary>What names a struct value of the body, in the terms <see cref="StructStorage"/> decides on: a reference, a captured
        /// variable and the receiver name storage; any other value is a local's, a parameter's, a new value or a result.</summary>
        /// <param name="value">A value whose type is a struct the analysis follows.</param>
        private StructOperand StructOperandOf(IrValue value) =>
            value.IsReference ? StructOperand.ReferenceLocal
            : CellOf(value) is not null ? StructOperand.Capture
            : value.Kind == IrValueKind.Receiver ? StructOperand.Receiver
            : _parameterOrdinals.ContainsKey(value.Id) ? StructOperand.Parameter
            : value.Kind == IrValueKind.Local ? StructOperand.Local
            : _definitions.GetValueOrDefault(value.Id) is IrAllocateOperation || value.Kind == IrValueKind.Constant ? StructOperand.Creation
            : StructOperand.Result;

        /// <summary>Whether a value is a copy of a struct held by value that the body makes, a region of its own
        /// (<see cref="StructCopyValue"/>). A call's result, a <c>ref</c> or <c>out</c> one and an await's are copies too, but the ones
        /// the callee or the task hands back: the body takes them as they are. A temporary an assignment, a phi or a conversion defines
        /// is no variable that could change apart from what it was given: it is that value. An empty <c>Nullable</c>, a <c>null</c>,
        /// holds no struct at all.</summary>
        /// <param name="value">The value.</param>
        private bool IsStructCopy(IrValue value) =>
            value.StructTypeKey is not null && !StructStorage.IsStorage(StructOperandOf(value)) &&
            value is not { Kind: IrValueKind.Constant, Name: "null" } &&
            _definitions.GetValueOrDefault(value.Id) switch
            {
                IrCallOperation or IrAwaitOperation => false,
                IrAssignOperation or IrPhiOperation or IrConvertOperation { ConversionKind: not IrConversionKind.Unboxing } =>
                    value.Kind != IrValueKind.Temporary,
                _ => true
            };

        /// <summary>Whether a struct value is a <c>Nullable</c> of the struct, which may hold none.</summary>
        /// <param name="value">A value whose type is a struct the analysis follows.</param>
        private static bool IsNullable(IrValue value) => value.Type.EndsWith('?');

        /// <summary>Whether a copy held by value holds a struct only where one of what it is taken from does
        /// (<see cref="StructCopy.FollowsPresence"/>): a <c>Nullable</c> taken only from storage, other copies or boxes, whose presence the
        /// heap follows, so one taken from storage nothing was stored into is as empty as that storage (R2).</summary>
        /// <param name="value">The value holding the copy.</param>
        /// <param name="sources">What the copy is taken from.</param>
        private static bool FollowsPresence(IrValue value, IReadOnlySet<AbstractValue> sources) =>
            IsNullable(value) && sources.All(source => source is StructPlaceValue or StructCopyValue or AllocationValue);

        /// <summary>The values that hold the struct a <c>Nullable</c> value holds, where one reaches it: through every assignment, phi,
        /// conversion and copy it was taken from, down to a value the body cannot tell empty — a parameter, a call's or an await's result,
        /// a load — which holds one only where something reaches it in the heap (R2). A <c>null</c> and a <c>new S?()</c> hold none. Null
        /// where a struct that is no <c>Nullable</c> reaches it, which is always there.</summary>
        /// <param name="value">The value.</param>
        /// <param name="seen">The values already followed, which a cycle of phis does not follow again.</param>
        private HashSet<AbstractValue>? Present(int value, HashSet<int> seen)
        {
            WorkCancellation.Check();
            if (!seen.Add(value))
                return [];
            if (_values[value] is var irValue && irValue.StructTypeKey is not null && !IsNullable(irValue))
                return null;
            if (_parameterOrdinals.TryGetValue(value, out var ordinal))
                return [new ParameterValue(ordinal)];
            IEnumerable<int> from = _definitions.GetValueOrDefault(value) switch
            {
                IrAssignOperation assign => [assign.SourceValue],
                IrPhiOperation phi => phi.Inputs.Select(input => input.Value),
                IrConvertOperation { ConversionKind: not IrConversionKind.Unboxing } convert => [convert.OperandValue],
                _ => []
            };
            if (!from.Any())
                return IsStructCopy(irValue) ? CopySources(irValue) : [.. _points[value]];

            var present = new HashSet<AbstractValue>();
            foreach (var source in from.ToArray())
            {
                WorkCancellation.Check();
                if (Present(source, seen) is not { } reached)
                    return null;
                present.UnionWith(reached);
            }
            return present;
        }

        /// <summary>The storage a struct occupies at <paramref name="slot"/> of each holder <paramref name="holders"/> point to, or of
        /// the static storage of a static field's type.</summary>
        /// <param name="holders">The holders, ignored for a static field.</param>
        /// <param name="field">The static field, or null.</param>
        /// <param name="slot">The slot the struct occupies.</param>
        /// <param name="typeKey">The struct's type key.</param>
        private static HashSet<AbstractValue> Places(IEnumerable<AbstractValue> holders, IrFieldRef? field, string slot, string typeKey) =>
            field is { IsStatic: true }
                ? [new StructPlaceValue(new StaticHolderValue(field), slot, typeKey)]
                : holders.Select(holder => (AbstractValue)new StructPlaceValue(holder, slot, typeKey)).ToHashSet();

        /// <summary>The storage of a struct a field or element operation names: the field's slot in each object its receiver points to,
        /// or the cell's in each array it is — the cell of the collection a <c>foreach</c> enumerates, for the reference its
        /// <c>Current</c> hands back (R1).</summary>
        /// <param name="operation">An address, a load or a store of a field or an element, or the <c>Current</c> of an enumeration.</param>
        /// <param name="typeKey">The struct's type key.</param>
        private HashSet<AbstractValue> StoragePlaces(IrOperation operation, string typeKey) => operation switch
        {
            IrCallOperation { EnumerationRole: IrEnumerationRole.Current, EnumerationId: int enumeration }
                when _enumerated.TryGetValue(enumeration, out var enumerated) => Places(Points(Slice(enumerated).Array), null, PathValue.ELEMENT, typeKey),
            IrAddressFieldOperation field => Places(Points(field.ReceiverValue), field.Field, FieldSlot.Key(field.Field), typeKey),
            IrLoadFieldOperation field => Places(Points(field.ReceiverValue), field.Field, FieldSlot.Key(field.Field), typeKey),
            IrStoreFieldOperation field => Places(Points(field.ReceiverValue), field.Field, FieldSlot.Key(field.Field), typeKey),
            IrAddressElementOperation element => Places(Points(Slice(element.ReceiverValue).Array), null, PathValue.ELEMENT, typeKey),
            IrLoadElementOperation element => Places(Points(Slice(element.ReceiverValue).Array), null, PathValue.ELEMENT, typeKey),
            IrStoreElementOperation element => Places(Points(Slice(element.ReceiverValue).Array), null, PathValue.ELEMENT, typeKey),
            _ => []
        };

        /// <summary>What a copy of a struct held by value is taken from: the storage a load reads whole, the struct an assignment, a phi
        /// or a conversion takes, the box an unboxing reads — the cell a <c>foreach</c> enumerates where the box is what its
        /// <c>Current</c> hands out —, what a by-value parameter is handed, what a captured variable holds. A new value and a default are
        /// taken from nothing.</summary>
        /// <param name="value">A value <see cref="IsStructCopy"/> holds a copy in.</param>
        private HashSet<AbstractValue> CopySources(IrValue value)
        {
            if (_parameterOrdinals.TryGetValue(value.Id, out var ordinal))
                return [new ParameterValue(ordinal)];
            return _definitions.GetValueOrDefault(value.Id) switch
            {
                IrLoadFieldOperation or IrLoadElementOperation => StoragePlaces(_definitions[value.Id], value.StructTypeKey!),
                IrLoadReferenceOperation load => [.. _points[load.AddressValue], .. WrittenBefore(load).SelectMany(written => _points[written])],
                IrAssignOperation assign => [.. _points[assign.SourceValue]],
                IrPhiOperation phi => phi.Inputs.SelectMany(input => _points[input.Value]).ToHashSet(),
                // The struct a foreach's Current hands out boxed is a copy of the cell it enumerates: taken from that cell's storage (R2).
                IrConvertOperation { ConversionKind: IrConversionKind.Unboxing } convert
                    when _definitions.GetValueOrDefault(convert.OperandValue) is IrCallOperation { EnumerationRole: IrEnumerationRole.Current } current =>
                    [.. _points[convert.OperandValue], .. StoragePlaces(current, value.StructTypeKey!)],
                IrConvertOperation convert => [.. _points[convert.OperandValue]],
                IrLoadCapturedOperation { Cell: { } read } => [new CapturedValue(read)],
                IrAllocateOperation or null => [],
                // Any other operation hands over what it points to, which is nothing the analysis follows.
                _ => OwnPoints(value)
            };
        }

        private HashSet<AbstractValue> EvaluatePoints(IrValue value)
        {
            if (value.Kind == IrValueKind.Receiver)
                return [ThisValue.Instance];
            // A struct kept in a capture cell is the cell's storage in the closure, to the body that declares it and to every lambda
            // and local function that captures it (R1, R4).
            if (value.StructTypeKey is { } kept && CellOf(value) is { } storage)
                return [CellStorage(storage, kept)];
            if (CapturedCell(value) is { } cell)
                return [new CapturedValue(cell)];
            // A struct held by value is a copy of its own, filled from what it was taken from (R2); one in storage is that storage (R1).
            // A Nullable copied from nothing that holds a struct is empty, as the null it was taken from.
            if (IsStructCopy(value))
                return IsNullable(value) && CopySources(value).Count == 0 ? [] : [new StructCopyValue(value.Id, value.StructTypeKey!)];
            if (value.StructTypeKey is { } stored && StructStorage.IsStorage(StructOperandOf(value)) &&
                _definitions.GetValueOrDefault(value.Id) is IrAddressFieldOperation or IrAddressElementOperation or
                    IrCallOperation { EnumerationRole: IrEnumerationRole.Current })
                return StoragePlaces(_definitions[value.Id], stored);
            return OwnPoints(value);
        }

        /// <summary>The comparer a call of CoreLib's default-comparer factory makes, as the allocation it is: its site is the call, its type
        /// the type the <c>typeof</c> names (<see cref="CallGraph.DefaultComparers"/>). Null for every other call.</summary>
        /// <param name="call">The call.</param>
        private AllocationValue? ComparerAllocation(IrCallOperation call) =>
            call.DefaultComparer is { } mark
                ? new AllocationValue(new CreationSite(_body.BodyId, call.Id, mark.TypeKey, 0)) { DefaultComparer = mark.Kind }
                : null;

        /// <summary>The points of a value other than a struct's copy or storage: what it is, through the operation defining it.</summary>
        /// <param name="value">The value.</param>
        private HashSet<AbstractValue> OwnPoints(IrValue value)
        {
            if (_parameterOrdinals.TryGetValue(value.Id, out var ordinal))
                return [new ParameterValue(ordinal)];
            if (!_definitions.TryGetValue(value.Id, out var definition))
                return [];

            return definition switch
            {
                // A box is a new object holding a copy of the struct, where there is a struct to box: an empty Nullable boxes to null,
                // which the heap decides where what reaches the boxing is not known here (R2).
                IrBoxOperation box => _points[box.OperandValue].Count == 0
                    ? []
                    : [new AllocationValue(new CreationSite(_body.BodyId, box.Id, box.BoxedTypeKey, box.SiteOrdinal))
                    {
                        Present = IsNullable(_values[box.OperandValue]) ? Present(box.OperandValue, []) : null
                    }],
                _ when _sameTasks.TryGetValue(value.Id, out var same) => [.. _points[same]],
                // What a Result join's call gives is the completion value of the task it waits for, as an await's result is (R1).
                _ when _resultJoins.TryGetValue(value.Id, out var read) => [new AwaitResultValue(read.Id)],
                IrAssignOperation assign => [.. _points[assign.SourceValue]],
                IrCombineDelegatesOperation combine => combine.ContributingOperands.SelectMany(operand => _points[operand]).ToHashSet(),
                IrPhiOperation phi => phi.Inputs.SelectMany(input => _points[input.Value]).ToHashSet(),
                IrConvertOperation convert => [.. _points[convert.OperandValue]],
                // A value task a constructor creates is the new task of its site, which the heap gives the call's result.
                IrAllocateOperation when _createdTasks.TryGetValue(value.Id, out var created) => [new CallResultValue(created)],
                IrAllocateOperation allocate => WindowConstructorPoints(allocate),
                IrLoadFieldOperation { Field.IsStatic: true } load => [new StaticFieldValue(load.Field)],
                IrLoadFieldOperation { ReceiverValue: int receiver } load => Extend(_points[receiver], FieldSlot.Key(load.Field)),
                // What a cell holds is held by the storage a slice of it is cut from (TD-043).
                IrLoadElementOperation load => Extend(_points[Slice(load.ReceiverValue).Array], PathValue.ELEMENT),
                // A load through a reference reads the place it names, and, through a `ref` or `out` parameter, also what a write through it
                // left on the way there: what the caller passed is a local as often as not, whose storage the heap does not hold (R6).
                IrLoadReferenceOperation load => [.. References(load.AddressValue).Select(target => (AbstractValue)new ReferenceLocationValue(target, Read: true)),
                                                  .. WrittenBefore(load).SelectMany(written => _points[written])],
                // The object a `foreach` is at is one the storage it enumerates holds, whichever enumerator hands it out; a slice is
                // the storage it is cut from (ADR 0010, TD-043).
                // A dictionary's enumeration hands out pairs, each an object of its own holding a key and a value apart (ADR 0010,
                // phase 5b second run).
                // Through an interface, a pair is handed out only by the objects the call decides as a dictionary and the others hand out
                // what their cells hold; each object keeps what it hands out for this site.
                IrCallOperation { EnumerationRole: IrEnumerationRole.Current, EnumerationId: int enumeration } call
                    when call.ResultValue == value.Id && EnumeratesDictionary(enumeration, value.Type) && _enumerators[enumeration].Collection is not null =>
                    [new CallResultValue(call.Id), Synthesized(call, value.Type)],
                IrCallOperation { EnumerationRole: IrEnumerationRole.Current, EnumerationId: int enumeration } call
                    when call.ResultValue == value.Id && EnumeratesDictionary(enumeration, value.Type) && _enumerated.TryGetValue(enumeration, out var decided) =>
                    [new CallResultValue(call.Id), .. Extend(_points[decided], DecidedSlot(call, null))],
                IrCallOperation { EnumerationRole: IrEnumerationRole.Current, EnumerationId: int enumeration } call
                    when call.ResultValue == value.Id && _enumerated.TryGetValue(enumeration, out var enumerated) =>
                    [new CallResultValue(call.Id), .. Extend(_points[Slice(enumerated).Array], PathValue.ELEMENT)],
                // What a call through an interface hands out, a value or a view, is what each object it decides hands out, which that
                // object keeps for the call's site (ADR 0010, amendment of the phase 5b third run).
                IrCallOperation { ReceiverValue: int decided } call when call.ResultValue == value.Id && HandsOutDecided(call, null) =>
                    [new CallResultValue(call.Id), .. Extend(_points[decided], DecidedSlot(call, null))],
                IrCallOperation { ReceiverValue: int decided } call
                    when call.RefResults.Any(pair => pair.Value == value.Id && HandsOutDecided(call, pair.Key)) =>
                    [.. call.RefResults.Where(pair => pair.Value == value.Id).Select(pair => (AbstractValue)new RefResultValue(call.Id, pair.Key)),
                     .. call.RefResults.Where(pair => pair.Value == value.Id).SelectMany(pair => Extend(_points[decided], DecidedSlot(call, pair.Key)))],
                // A view of a dictionary is a collection holding its keys or its values: a live one what the dictionary holds, a
                // snapshot what it held when taken.
                IrCallOperation call when call.ResultValue == value.Id && Views(call).ToArray() is { Length: > 0 } views =>
                    [new CallResultValue(call.Id), .. views.Select(view => (AbstractValue)Synthesized(call, view.Type))],
                // A node a linked list hands out is a cell of that list, so it stands for the list (ADR 0010, phase 5b).
                IrCallOperation { Collection.HandsOutCell: true, ReceiverValue: int list } call when call.ResultValue == value.Id =>
                    [new CallResultValue(call.Id), .. _points[list]],
                // What a collection member hands out is what the collection's cells hold, as an element load's is, and a pair's key
                // what its key storage holds (ADR 0010, phase 5b second run).
                IrCallOperation { Collection: not null, ReceiverValue: int held } call when call.ResultValue == value.Id && HandedOut(call, null) is { Count: > 0 } slots =>
                    [new CallResultValue(call.Id), .. slots.SelectMany(slot => Extend(_points[held], slot))],
                IrCallOperation { Collection: not null, ReceiverValue: int held } call
                    when call.RefResults.Any(pair => pair.Value == value.Id && HandedOut(call, pair.Key).Count > 0) =>
                    [.. call.RefResults.Where(pair => pair.Value == value.Id).Select(pair => (AbstractValue)new RefResultValue(call.Id, pair.Key)),
                     .. call.RefResults.Where(pair => pair.Value == value.Id)
                            .SelectMany(pair => HandedOut(call, pair.Key).SelectMany(slot => Extend(_points[held], slot)))],
                // Deconstructing a pair hands out its key and its value, each from its own storage.
                IrComputeOperation { OperandValues: [var pair] } compute when PairElement(compute, pair) is { } slot =>
                    Extend(_points[pair], slot),
                // The default-comparer factory's result is the comparer the heap makes in its place where the type is closed, and the
                // call's own result where it is not.
                IrCallOperation { DefaultComparer: not null } call when call.ResultValue == value.Id =>
                    [new CallResultValue(call.Id), ComparerAllocation(call)!],
                IrCallOperation call when call.ResultValue == value.Id => WindowCallPoints(call),
                IrCallOperation call => call.RefResults.Where(pair => pair.Value == value.Id)
                                            .Select(pair => (AbstractValue)new RefResultValue(call.Id, pair.Key))
                                            .ToHashSet(),
                IrCreateDelegateOperation create => [new DelegateCreationValue(Site(create), Target(create), new Dictionary<string, IReadOnlySet<AbstractValue>>())],
                IrAwaitOperation awaited when AwaitsCompletion(awaited, value) => [new AwaitResultValue(awaited.Id)],
                _ => []
            };
        }

        /// <summary>The points of a call result always include its <see cref="CallResultValue"/>. A recognized framework
        /// window call without a start also takes the points of its immediate source: the whole array passed to
        /// <c>AsSpan</c> or <c>AsMemory</c>, or the <c>Memory&lt;T&gt;</c> or <c>ReadOnlyMemory&lt;T&gt;</c> whose
        /// <c>Span</c> getter is called.</summary>
        /// <param name="call">The call that produces the result.</param>
        private HashSet<AbstractValue> WindowCallPoints(IrCallOperation call)
        {
            var result = new CallResultValue(call.Id);
            if (!call.IsRecognized || !DeclaresKnownSlices(call, frameworkOnly: true))
                return [result];

            var member = MemberOf(call.Method);
            if (member is "AsSpan" or "AsMemory" && CoversWholeArray(call) && call.ArgumentAt(0) is int array)
                return [result, .. _points[array]];

            if (member == "get_Span" && call is { ReceiverValue: int memory, ArgumentValues.Count: 0 })
            {
                var key = call.TargetContainingTypeKey!;
                var type = key.AsSpan(key.IndexOf(':') + 1);
                if (type.StartsWith("System.Memory<", StringComparison.Ordinal) ||
                    type.StartsWith("System.ReadOnlyMemory<", StringComparison.Ordinal))
                    return [result, .. _points[memory]];
            }

            return [result];
        }

        /// <summary>The points of the array for a recognized <c>Span&lt;T&gt;</c>, <c>ReadOnlySpan&lt;T&gt;</c>,
        /// <c>Memory&lt;T&gt;</c> or <c>ReadOnlyMemory&lt;T&gt;</c> constructor over a whole array,
        /// or the site's own allocation otherwise.</summary>
        /// <param name="allocate">The allocation operation for the constructor's temporary.</param>
        private HashSet<AbstractValue> WindowConstructorPoints(IrAllocateOperation allocate)
        {
            if (SpanTypes.Names(allocate.AllocatedType) &&
                Constructors.GetValueOrDefault(allocate.ResultValue) is { IsRecognized: true } constructor &&
                CoversWholeArray(constructor) && constructor.ArgumentAt(0) is int array)
                return [.. _points[array]];

            return [new AllocationValue(new CreationSite(_body.BodyId, allocate.Id, allocate.AllocatedTypeKey ?? allocate.AllocatedType,
                                                         allocate.SiteOrdinal))];
        }

        private HashSet<ValueDependency> EvaluateDependencies(IrValue value)
        {
            if (CapturedCell(value) is { } cell)
                return [new CapturedDependency(cell)];
            if (_parameterOrdinals.TryGetValue(value.Id, out var ordinal))
                return [new ParameterDependency(ordinal)];
            if (!_definitions.TryGetValue(value.Id, out var definition))
                return [];

            var dependencies = OperationDependencies(value, definition);
            // A value computed from a variable taken from its capture cell depends on that read of the cell (R4).
            if (ReadsCell(definition))
                dependencies.Add(new LoadDependency(definition.Id));
            return dependencies;
        }

        /// <summary>What a value depends on through the operation defining it.</summary>
        /// <param name="value">The value.</param>
        /// <param name="definition">The operation defining it.</param>
        private HashSet<ValueDependency> OperationDependencies(IrValue value, IrOperation definition)
        {
            return definition switch
            {
                IrAssignOperation assign => [.. _dependencies[assign.SourceValue]],
                IrPhiOperation phi => phi.Inputs.SelectMany(input => _dependencies[input.Value]).ToHashSet(),
                IrConvertOperation convert => [.. _dependencies[convert.OperandValue]],
                IrComputeOperation compute => compute.OperandValues.SelectMany(operand => _dependencies[operand]).ToHashSet(),
                // What a removal removes decides its result as much as what it removes from, so every operand is a dependency (R3).
                IrCombineDelegatesOperation combine => combine.OperandValues.SelectMany(operand => _dependencies[operand]).ToHashSet(),
                IrCompareOperation compare => compare.Operands.SelectMany(operand => _dependencies[operand]).ToHashSet(),
                IrAwaitOperation awaited => [.. _dependencies[awaited.TaskValue ?? awaited.AwaitableValue]],
                IrUnknownOperation unknown => unknown.OperandValues.SelectMany(operand => _dependencies[operand]).ToHashSet(),
                IrLoadFieldOperation load => [new LoadDependency(load.Id)],
                IrLoadReferenceOperation load => [new LoadDependency(load.Id)],
                // A read of the element itself feeds a write of it as a read through any reference to it does (R1).
                IrLoadElementOperation load => [new LoadDependency(load.Id)],
                // What a collection member returns is what it read from the collection, so the member itself is the dependency:
                // that is what makes a change decided by an earlier read of the same collection one compound operation.
                IrCallOperation { Collection: not null } collection when collection.ResultValue == value.Id ||
                                                                         collection.RefResults.Any(pair => pair.Value == value.Id) =>
                    [new LoadDependency(collection.Id)],
                // A call through an interface is such a member on the objects it decides, and a body it dispatches to on the others.
                IrCallOperation { Implementations.Count: > 0 } decided when decided.ResultValue == value.Id ||
                                                                          decided.RefResults.Any(pair => pair.Value == value.Id) =>
                    [new LoadDependency(decided.Id), .. IsOpaque(decided) ? [] : Dispatched(decided, value)],
                // Nothing is known about a call without a source body, so its results keep the receiver's and the arguments'
                // dependencies; a call the analysis can follow says what its return and each ref or out parameter depend on.
                IrCallOperation call when IsOpaque(call) => call.Operands.SelectMany(operand => _dependencies[operand]).ToHashSet(),
                IrCallOperation call => Dispatched(call, value),
                _ => []
            };
        }

        /// <summary>What a value a call the analysis can follow hands back depends on: the callee's return, or its ref or out parameter.</summary>
        /// <param name="call">The call the value comes from.</param>
        /// <param name="value">The call's result or one of its ref or out results.</param>
        private static HashSet<ValueDependency> Dispatched(IrCallOperation call, IrValue value) =>
            call.ResultValue == value.Id
                ? [new CallDependency(call.Id)]
                : call.RefResults.Where(pair => pair.Value == value.Id)
                      .Select(pair => (ValueDependency)new RefResultDependency(call.Id, pair.Key))
                      .ToHashSet();

        /// <summary>The bases of an access: the limit is on the access path, the base path and the accessed field together, so a base
        /// the field would grow past the limit is the wildcard of the region its path starts from (R5). The fields of the structs a
        /// struct's storage is reached through count as segments of that path (R1).</summary>
        /// <param name="bases">The objects the access is made on.</param>
        private HashSet<AbstractValue> AccessBases(IEnumerable<AbstractValue> bases) =>
            bases.Select(value => value switch
                 {
                     PathValue { IsWildcard: false } path when path.Segments.Count >= _limits.MaxAccessPathDepth =>
                         new PathValue(path.Base, [PathValue.WILDCARD]),
                     StructPlaceValue when PlaceDepth(value) is var (root, depth) && depth >= _limits.MaxAccessPathDepth =>
                         root is PathValue { IsWildcard: true } ? root : new PathValue(root, [PathValue.WILDCARD]),
                     _ => value
                 })
                 .ToHashSet();

        /// <summary>What a struct's storage is reached from, past every struct field and the path of the object holding it, and how many
        /// field segments lead there: those of the object's path and those of the struct fields, a cell not among them.</summary>
        /// <param name="value">A base of an access.</param>
        private static (AbstractValue Root, int Depth) PlaceDepth(AbstractValue value)
        {
            WorkCancellation.Check();
            return value switch
            {
                StructPlaceValue place when PlaceDepth(place.Base) is var (root, depth) =>
                    (root, depth + place.Slot.Split(FieldSlot.PATH_SEPARATOR).Count(segment => segment != PathValue.ELEMENT)),
                PathValue { IsWildcard: false } path => (path.Base, path.Segments.Count),
                _ => (value, 0)
            };
        }

        /// <summary>The cell of a collection a field access's struct storage stands in, where the body names it: the cell whose address
        /// the receiver is, through the struct fields between them (R1). Its selector names the cell the access touches a field of the
        /// struct in. Null where the storage is in no cell the body names.</summary>
        /// <param name="receiver">The receiver of the field access.</param>
        private StorageCellOf? StorageCell(int? receiver) =>
            StorageCells(receiver, []).Distinct().ToArray() is [{ } one] ? one : null;

        /// <summary>The cells each alternative of a field access's struct storage stands in (<see cref="StorageCell"/>), null for one in
        /// no cell the body names. A value already followed adds nothing: a <c>ref</c> local reassigned in a loop reaches its own phi
        /// back, and what that phi names comes from its other inputs.</summary>
        /// <param name="receiver">The receiver of the field access.</param>
        /// <param name="seen">The values already followed.</param>
        private IEnumerable<StorageCellOf?> StorageCells(int? receiver, HashSet<int> seen)
        {
            WorkCancellation.Check();
            for (var value = receiver; value is int current && _values[current].StructTypeKey is not null;)
            {
                WorkCancellation.Check();
                if (!seen.Add(current))
                    return [];
                switch (Definition(current))
                {
                    case IrAddressElementOperation element when Cell(element.ReceiverValue, element.IndexValues, element.NamesOneCell) is { } cell:
                        var (parameter, width) = IndexParameter(element.ReceiverValue, element.IndexValues, element.NamesOneCell);
                        return [new StorageCellOf(cell.Selector, cell.Term, parameter, width)];
                    case IrAddressFieldOperation { ReceiverValue: int holder }:
                        value = holder;
                        break;
                    case IrAssignOperation assign:
                        value = assign.SourceValue;
                        break;
                    // A conditional `ref` names the cell its branches name, where every branch naming storage names the same one; a
                    // branch taking a copy names no location (R2).
                    case IrPhiOperation phi:
                        return phi.Inputs.Where(input => !IsCopyReference(input.Value)).SelectMany(input => StorageCells(input.Value, seen)).ToArray();
                    default:
                        return [null];
                }
            }

            return [null];
        }

        /// <summary>The cell a struct's storage stands in (<see cref="StorageCell"/>).</summary>
        /// <param name="Selector">Which cell it is.</param>
        /// <param name="Term">The expression naming the cell, or null where none is kept.</param>
        /// <param name="Parameter">The ordinal of the parameter naming the cell, where one does.</param>
        /// <param name="Width">The narrowest width the index passes through from that parameter.</param>
        private sealed record StorageCellOf(ElementSelector Selector, ValueTerm? Term, int? Parameter, int? Width);

        private HashSet<AbstractValue> Extend(IEnumerable<AbstractValue> bases, string segment)
        {
            WorkCancellation.Check();
            return bases.Select(@base => Extend(@base, segment)).ToHashSet();
        }

        private AbstractValue Extend(AbstractValue @base, string segment)
        {
            if (@base is PathValue { IsWildcard: true })
                return @base;
            var (root, segments) = @base is PathValue path ? (path.Base, path.Segments.Append(segment).ToArray()) : (@base, new[] { segment });
            return new PathValue(root, segments.Length > _limits.MaxAccessPathDepth ? [PathValue.WILDCARD] : segments);
        }

        /// <summary>Every delegate creation of the body with its captured values: each captured symbol key's variable, and
        /// <c>this</c> when the method group is bound to a receiver or the target body uses the receiver of this body.</summary>
        private Dictionary<CreationSite, DelegateCreationValue> FinalDelegates()
        {
            var receiver = _body.Values.FirstOrDefault(value => value.Kind == IrValueKind.Receiver);
            var delegates = new Dictionary<CreationSite, DelegateCreationValue>();
            foreach (var create in _operations.OfType<IrCreateDelegateOperation>())
            {
                WorkCancellation.Check();
                var captured = create.CapturedSymbolKeys.Distinct(StringComparer.Ordinal)
                                     .ToDictionary(key => key, key => (IReadOnlySet<AbstractValue>)VariablePoints(key), StringComparer.Ordinal);
                if (create.ReceiverValue is int bound)
                    captured["this"] = _points[bound];
                else if (create.TargetBodyId is { } target && receiver is not null && UsesReceiver(target, []))
                    captured["this"] = new HashSet<AbstractValue> { ThisValue.Instance };
                delegates[Site(create)] = new DelegateCreationValue(Site(create), Target(create), captured) { CapturedCells = create.CapturedCells };
            }

            return delegates;
        }

        /// <summary>Whether a lambda or local function touches the receiver it closes over, itself, through a delegate it creates or
        /// through a local function it calls; a body that is not at hand may, so it counts as using it.</summary>
        /// <param name="bodyId">The id of the lambda or local function body to inspect.</param>
        /// <param name="visited">The body ids already inspected, so recursion through nested bodies stops.</param>
        private bool UsesReceiver(string bodyId, HashSet<string> visited)
        {
            WorkCancellation.Check();
            if (!visited.Add(bodyId))
                return false;
            if ((_bodies?.Invoke(bodyId) ?? (bodyId == _body.BodyId ? _body : null)) is not { } body)
                return true;

            var operations = body.Blocks.SelectMany(block => block.Operations).ToArray();
            var nested = operations.OfType<IrCreateDelegateOperation>().Select(create => create.TargetBodyId)
                                   .Concat(operations.OfType<IrCallOperation>()
                                                     .Where(call => call.CallKind == IrCallKind.LocalFunction)
                                                     .Select(call => call.Method))
                                   .OfType<string>();
            if (body.Values.FirstOrDefault(value => value.Kind == IrValueKind.Receiver) is { } receiver &&
                operations.Any(operation => operation.Operands.Contains(receiver.Id)))
            {
                return true;
            }

            return nested.Any(target => UsesReceiver(target, visited));
        }

        /// <summary>A value set with each delegate creation replaced by its final value carrying what it captured.</summary>
        /// <param name="values">The value set to finalize.</param>
        /// <param name="delegates">The final delegate creations, by creation site.</param>
        private static HashSet<AbstractValue> Final(IEnumerable<AbstractValue> values, IReadOnlyDictionary<CreationSite, DelegateCreationValue> delegates) =>
            values.Select(value => value is DelegateCreationValue created && delegates.TryGetValue(created.Site, out var final) ? final : value)
                  .ToHashSet();

        private Dictionary<int, IReadOnlyList<HeldLockValue>> HeldLocks()
        {
            var lockValues = new Dictionary<string, IReadOnlySet<AbstractValue>>(StringComparer.Ordinal);
            var held = MustHeldLocks.Compute(_body, operation =>
            {
                var (kind, lockValue, primitive, mode) = operation switch
                {
                    IrAcquireOperation acquire => (LockEffectKind.Acquire, acquire.LockValue, acquire.Primitive, acquire.Mode),
                    IrReleaseOperation release => (LockEffectKind.Release, release.LockValue, release.Primitive, release.Mode),
                    _ => (LockEffectKind.None, -1, default, default)
                };
                if (kind == LockEffectKind.None)
                    return LockEffect.None;

                var values = _points[lockValue];
                var known = values.Count == 1;
                // Two mechanisms on one object are independent, so the kind is part of what a release matches.
                var key = $"{primitive}:{(known ? values.Single().ToString() : $"value:{Origin(lockValue)}")}";
                lockValues[key] = known ? values : new HashSet<AbstractValue>();
                return new LockEffect(kind, new LockObject(key, key, null, !known) { Primitive = primitive, Mode = mode });
            });
            return held.Operations.ToDictionary(pair => pair.Key,
                                     pair => (IReadOnlyList<HeldLockValue>)pair.Value.Values
                                                                              .OrderBy(lockHeld => lockHeld.AcquisitionId)
                                                                              .Select(lockHeld => new HeldLockValue(lockValues[lockHeld.Lock.Key], lockHeld.AcquisitionId))
                                                                              .ToArray());
        }

        /// <summary>The cell an element operation touches: the field the collection was read from, the object holding that field,
        /// and which cell of it (TD-043). A collection the body did not read from a field — a local array, a parameter — is no
        /// resource of its own here, so it has no cell.</summary>
        /// <param name="receiver">The collection value the element operation is on.</param>
        /// <param name="indices">The index values of the element operation.</param>
        /// <param name="namesOneCell">Whether the indices name one cell; otherwise which cell stays unknown.</param>
        private ElementCell? Cell(int receiver, IReadOnlyList<int> indices, bool namesOneCell = true)
        {
            var slice = Slice(receiver);
            if (Definition(slice.Array) is not IrLoadFieldOperation load)
                return null;

            // A cell of storage nothing numbers is still that storage: it stays an access of the collection, and only which cell
            // it is stays unknown, so two indices of it are never proven disjoint (TD-043).
            var selector = indices.Count == 1 && namesOneCell ? Selector(indices[0]) : ElementSelector.Unknown;
            return new ElementCell(load.Field, load.ReceiverValue ?? slice.Array, selector.InSlice(slice.Shift, slice.Length),
                                   indices.Count == 1 && namesOneCell ? Shifted(Term(indices[0]), slice) : null);
        }

        /// <summary>The cell an element address takes of a collection this body got by value: which cell, in the coordinates of the
        /// collection its caller handed over. Only the value the parameter has on entry is that collection.</summary>
        /// <param name="receiver">The collection value the element address is taken of.</param>
        /// <param name="indices">The index values of the element address.</param>
        /// <param name="namesOneCell">Whether the indices name one cell; otherwise which cell stays unknown.</param>
        private ReferenceParameterElement? ParameterElement(int receiver, IReadOnlyList<int> indices, bool namesOneCell)
        {
            var slice = Slice(receiver);
            if (!_parameterOrdinals.TryGetValue(slice.Array, out var ordinal) ||
                !_body.Parameters.Any(parameter => parameter.Ordinal == ordinal && parameter.RefKind == IrRefKind.None))
                return null;

            var oneCell = indices.Count == 1 && namesOneCell;
            var selector = oneCell ? Selector(indices[0]) : ElementSelector.Unknown;
            return new ReferenceParameterElement(ordinal, selector.InSlice(slice.Shift, slice.Length),
                                                 oneCell ? Shifted(Term(indices[0]), slice) : null);
        }

        /// <summary>An element read of an array, as the member of the table an interface call on the array is.</summary>
        private static readonly IrCollectionCall ELEMENT_READ = new($"{ARRAY_MEMBER}get_Item", IrCollectionEffect.None, IrCollectionEffect.Read, 0, false);

        /// <summary>An element write of an array, as the member of the table an interface call on the array is.</summary>
        private static readonly IrCollectionCall ELEMENT_WRITE = new($"{ARRAY_MEMBER}set_Item", IrCollectionEffect.None, IrCollectionEffect.Write, 0, false);

        /// <summary>The element access of an array no field of this body names and no parameter brings — a merge, a cell of another
        /// collection, a capture, a helper's result: an access on each array the heap says the value is, named by the field holding it,
        /// with the cell its index names, as the same access through an interface makes (TD-070, question 34). A write carries what its
        /// value depends on, which makes it the read-modify-write the same code on the field is. An array this body allocated itself
        /// gets none, as before: an initializer writes thousands of cells of an array only this body has yet.</summary>
        /// <param name="operation">The element operation.</param>
        /// <param name="receiver">The array value the operation is on.</param>
        /// <param name="indices">The index values of the operation.</param>
        /// <param name="namesOneCell">Whether the indices name one cell; otherwise which cell stays unknown.</param>
        /// <param name="member">The element read or write.</param>
        /// <param name="provenance">Where the operation is in source.</param>
        /// <param name="locks">The locks held at the operation.</param>
        /// <param name="delegates">The final delegate creations used to resolve the arrays.</param>
        /// <param name="dependencies">What a written value depends on; empty for a read.</param>
        private SummaryArgumentEffect StandingElement(int operation, int receiver, IReadOnlyList<int> indices, bool namesOneCell, IrCollectionCall member,
                                                      IrProvenance provenance, IReadOnlyList<HeldLockValue> locks,
                                                      IReadOnlyDictionary<CreationSite, DelegateCreationValue> delegates,
                                                      IReadOnlySet<ValueDependency> dependencies)
        {
            var slice = Slice(receiver);
            var oneCell = indices.Count == 1 && namesOneCell;
            return new SummaryArgumentEffect(IrLibraryEffectKind.Enumerate, operation, Final(Points(slice.Array), delegates), null, false, provenance, locks)
            {
                Member = member,
                MemberSelector = (oneCell ? Selector(indices[0]) : ElementSelector.Unknown).InSlice(slice.Shift, slice.Length),
                MemberSelectorTerm = oneCell ? Shifted(Term(indices[0]), slice) : null,
                MemberSelectorParameter = IndexParameter(receiver, indices, namesOneCell).Ordinal,
                MemberSelectorWidth = IndexParameter(receiver, indices, namesOneCell).Width,
                MemberValueDependencies = dependencies,
                ValueId = slice.Array
            };
        }

        /// <summary>The collection an element operation is on when a call with a body returned it: which cell of it is left
        /// unknown, since only the callee's returns say what storage that is (R3).</summary>
        /// <param name="receiver">The collection value the element operation is on.</param>
        private ReferenceCallCollection? CallCollection(int receiver)
        {
            var array = Slice(receiver).Array;
            return Definition(array) is IrCallOperation call && call.ResultValue == array && !IsOpaque(call)
                ? new ReferenceCallCollection(call.Id)
                : null;
        }

        /// <summary>The collection a value is, as a caller hands it to a callee or a callee hands it back: the field it was read
        /// from, the parameter it came in as, or the call that returned it, with the slice cut from it.</summary>
        /// <param name="value">The value whose collection is sought.</param>
        private ArgumentCollection? Collection(int value)
        {
            WorkCancellation.Check();
            var slice = Slice(value);
            if (Definition(slice.Array) is IrCallOperation { ReceiverValue: int dictionary } view && IsLiveView(view) && view.ResultValue == slice.Array)
                return Collection(dictionary);
            if (Definition(slice.Array) is IrLoadFieldOperation load)
                return new ArgumentCollection(new ReferenceCell(load.Field, AccessBases(Points(load.ReceiverValue ?? slice.Array)), null, null, true),
                                              slice.Shift, slice.Length) { Offset = slice.Offset };
            if (ParameterElement(value, [], false) is { } parameter)
                return new ArgumentCollection(parameter with { Selector = ElementSelector.Unknown }, slice.Shift, slice.Length) { Offset = slice.Offset };
            return CallCollection(value) is { } call ? new ArgumentCollection(call, slice.Shift, slice.Length) { Offset = slice.Offset } : null;
        }

        private IReadOnlyList<ReferenceTarget> References(int value, int depth = 0)
        {
            WorkCancellation.Check();
            return References(value, depth, []) ?? [];
        }

        /// <summary>The places a reference may point to (<see cref="References(int, int)"/>), null for a value the walk is already
        /// following: a <c>ref</c> local reassigned in a loop reaches its own phi back, which names nothing its other inputs do not.</summary>
        /// <param name="value">The reference value.</param>
        /// <param name="depth">How many definitions the walk has followed to reach it.</param>
        /// <param name="following">The values on the walk's path to it.</param>
        private IReadOnlyList<ReferenceTarget>? References(int value, int depth, HashSet<int> following)
        {
            if (!following.Add(value))
                return null;
            try
            {
                return FollowedReferences(value, depth, following);
            }
            finally
            {
                following.Remove(value);
            }
        }

        /// <summary>The places a reference the walk has just reached may point to (<see cref="References(int, int, HashSet{int})"/>).</summary>
        /// <param name="value">The reference value.</param>
        /// <param name="depth">How many definitions the walk has followed to reach it.</param>
        /// <param name="following">The values on the walk's path to it, itself included.</param>
        private IReadOnlyList<ReferenceTarget>? FollowedReferences(int value, int depth, HashSet<int> following)
        {
            if (depth >= _limits.MaxAccessPathDepth)
                return [];
            if (_parameterOrdinals.TryGetValue(value, out var ordinal) &&
                _body.Parameters.Any(parameter => parameter.Ordinal == ordinal && parameter.RefKind != IrRefKind.None))
                return [new ReferenceParameter(ordinal)];
            // A struct a capture cell holds is the cell's storage, which a reference to the variable names (R1, R4).
            if (_values[value].StructTypeKey is not null && CellOf(_values[value]) is { } captured)
                return [new ReferenceCell(captured.Field, CellBases(captured), null, null, false)];
            if (!_definitions.TryGetValue(value, out var definition))
                return [];

            return definition switch
            {
                // A field of a struct a reference names is the place that reference names, one field further along its path (R1).
                IrAddressFieldOperation { ReceiverValue: int holder } field
                    when _values[holder] is { IsReference: true, StructTypeKey: not null } &&
                         References(holder, depth + 1, following) is { Count: > 0 } outer && outer.All(target => target is ReferenceCell) =>
                    outer.Cast<ReferenceCell>().Select(cell => (ReferenceTarget)(cell with { StructPath = [.. cell.StructPath, field.Field] })).ToArray(),
                IrAddressFieldOperation field =>
                    [new ReferenceCell(field.Field, AccessBases(Points(field.ReceiverValue)), null, null, false)],
                IrAddressElementOperation element => ElementReferences(element.ReceiverValue, element.IndexValues, element.NamesOneCell),
                // The reference the `Current` of a `foreach` hands back names a cell of the collection enumerated, which no index names (R1).
                IrCallOperation { EnumerationRole: IrEnumerationRole.Current, EnumerationId: int enumeration } current
                    when current.ResultValue == value && _enumerated.TryGetValue(enumeration, out var enumerated) => ElementReferences(enumerated, [], false),
                IrAssignOperation assign => References(assign.SourceValue, depth + 1, following),
                // A reference to a struct copy names no location, which is no place left unproven either (R2). An input the walk is
                // already following is no alternative of its own; a phi whose every input is one adds nothing.
                IrPhiOperation phi when phi.Inputs.Where(input => !IsCopyReference(input.Value)).ToArray() is var inputs =>
                    inputs.Select(input => References(input.Value, depth + 1, following)).ToArray() is var alternatives &&
                    inputs.Length > 0 && alternatives.All(targets => targets is null)
                        ? null
                        : Alternatives(alternatives.OfType<IReadOnlyList<ReferenceTarget>>().ToArray()),
                IrConvertOperation convert => References(convert.OperandValue, depth + 1, following),
                // A reference a call with no body returns points where nothing says (`Unsafe.As<TFrom, TTo>(ref …)`): a place
                // nothing proves, counted rather than read as no reference at all (R3).
                IrCallOperation call when call.ResultValue == value => IsOpaque(call) ? [ReferenceUnproven.Instance] : [new ReferenceCall(call.Id)],
                _ => []
            };
        }

        /// <summary>Whether a <c>foreach</c> binds its iteration variable to each cell by reference: the <c>Current</c> of its enumeration
        /// hands back a reference (R1).</summary>
        /// <param name="enumerator">The <c>GetEnumerator</c> call of the <c>foreach</c>.</param>
        private bool BindsCells(IrCallOperation enumerator) => CellBindings.Contains(enumerator.EnumerationId);

        /// <summary>The enumeration ids of the <c>Current</c> calls that hand back a reference, built once per body for
        /// <see cref="BindsCells"/>.</summary>
        private HashSet<int?> CellBindings =>
            _cellBindings ??= _operations.OfType<IrCallOperation>()
                                         .Where(call => call is { EnumerationRole: IrEnumerationRole.Current, ResultValue: int current } && _values[current].IsReference)
                                         .Select(call => call.EnumerationId)
                                         .ToHashSet();

        /// <summary>The places a reference to a cell of a collection may point to: the cell of the field the collection was read from, the
        /// cell of a collection the body got by value, or one of a collection a call returned; none for any other collection.</summary>
        /// <param name="receiver">The collection value.</param>
        /// <param name="indices">The index values naming the cell.</param>
        /// <param name="namesOneCell">Whether the indices name one cell; otherwise which cell stays unknown.</param>
        private IReadOnlyList<ReferenceTarget> ElementReferences(int receiver, IReadOnlyList<int> indices, bool namesOneCell) =>
            Cell(receiver, indices, namesOneCell) is { } cell ? [new ReferenceCell(cell.Field, AccessBases(Points(cell.BaseValue)), cell.Selector, cell.Term, true)]
            : ParameterElement(receiver, indices, namesOneCell) is { } parameter ? [parameter]
            : CallCollection(receiver) is { } call ? [call]
            : [];

        /// <summary>Whether a value refers to nothing but copies of a struct held by value, which are no location.</summary>
        /// <param name="value">A value a reference is joined from.</param>
        private bool IsCopyReference(int value) =>
            _values[value].StructTypeKey is not null && Points(value) is { Count: > 0 } points && points.All(point => point is StructCopyValue);

        /// <summary>The places a reference that joins several may point to. Where some alternative names a place and another names
        /// none, the unnamed one is a place nothing proves: it is kept as such, so it is counted rather than lost behind the others
        /// (R3). Alternatives that all name nothing are a value that is no reference at all.</summary>
        /// <param name="alternatives">The places each joined reference may point to.</param>
        private static IReadOnlyList<ReferenceTarget> Alternatives(IReadOnlyList<ReferenceTarget>[] alternatives) =>
            alternatives.Any(targets => targets.Count != 0) && alternatives.Any(targets => targets.Count == 0)
                ? [.. alternatives.SelectMany(targets => targets), ReferenceUnproven.Instance]
                : alternatives.SelectMany(targets => targets).ToArray();

        /// <summary>The cell's expression in the coordinates of the collection it is cut from, which is where the selector already
        /// is: an index of a slice names the cell that many places further along, and handing the solver the index of the window
        /// would make <c>span(4, 8)[1]</c> and <c>array[5]</c> two cells although they are one. An offset that is no constant is
        /// added as the expression it is, so that it binds where the call stands as an index does and two windows a caller cuts
        /// at different places stay two; an offset with no expression keeps the unknown it is rather than passing the window's
        /// own index off as the array's (TD-092).</summary>
        /// <param name="term">The index expression in the slice's coordinates.</param>
        /// <param name="slice">The slice the index is of.</param>
        private static ValueTerm? Shifted(ValueTerm term, SliceOf slice) => slice.Shift switch
        {
            0 => term,
            { } offset => new SumTerm(term, new ConstantTerm(offset, term.Width)),
            null => slice.Offset is { } expression && expression.Width == term.Width && expression.Signed == term.Signed
                ? new SumTerm(term, expression)
                : null
        };

        /// <summary>The member a call names, without the type that declares it, its generic arguments or its parameters:
        /// <c>System.MemoryExtensions.AsSpan&lt;T&gt;(int[], int, int)</c> is <c>AsSpan</c>. A member is recognised by its name and
        /// never by a substring of the whole signature, which a generic argument list is enough to defeat.</summary>
        /// <param name="method">The method signature a call names.</param>
        private static string MemberOf(string method)
        {
            var parameters = method.IndexOf('(', StringComparison.Ordinal);
            var name = parameters < 0 ? method : method[..parameters];
            var declaring = name.LastIndexOf('.');
            name = declaring < 0 ? name : name[(declaring + 1)..];
            var generic = name.IndexOf('<', StringComparison.Ordinal);
            return generic < 0 ? name : name[..generic];
        }

        /// <summary>Whether the type that declares the member is one whose slices start where they say they do. A member is
        /// matched by its declaring type together with its name and never by the name alone: a foreign <c>Slice</c> may ignore the
        /// offset it is given, and reading it as a window would place its cells where nothing put them (TD-043).</summary>
        /// <param name="call">The slicing call whose declaring type is checked.</param>
        /// <param name="frameworkOnly">Whether the declaring type must carry a framework assembly key.</param>
        private static bool DeclaresKnownSlices(IrCallOperation call, bool frameworkOnly = false)
        {
            if (call.TargetContainingTypeKey is not { } key)
                return false;

            var separator = key.IndexOf(':');
            if (frameworkOnly && (separator < 0 || key[..separator] is not ("System.Memory" or "System.Runtime" or "System.Private.CoreLib")))
                return false;

            return SpanTypes.Names(key[(separator + 1)..]);
        }

        /// <summary>Whether the first parameter of the original framework window overload is an array passed by value.
        /// Its documentation ID writes the array as <c>`0[]</c> for a type parameter of the declaring type
        /// and <c>``0[]</c> for a method type parameter. An <c>@</c> before the delimiter marks a
        /// <c>ref</c>, <c>in</c> or <c>out</c> parameter and excludes the overload.</summary>
        /// <param name="call">The call whose target documentation ID identifies the overload.</param>
        /// <param name="wholeArray">Whether the array must be the overload's only parameter.</param>
        private bool CoversArray(IrCallOperation call, bool wholeArray = false)
        {
            if (!DeclaresKnownSlices(call, frameworkOnly: true) ||
                call.TargetMethodId is not { } id || !id.StartsWith("body:", StringComparison.Ordinal))
                return false;

            var assemblyEnd = id.IndexOf(':', "body:".Length);
            if (assemblyEnd < 0 || !id.AsSpan(assemblyEnd + 1).StartsWith("M:", StringComparison.Ordinal))
                return false;

            var start = id.IndexOf('(', assemblyEnd);
            if (start < 0)
                return false;

            var parameters = id.AsSpan(start + 1);
            if (parameters.StartsWith("``0[]", StringComparison.Ordinal))
                parameters = parameters[5..];
            else if (parameters.StartsWith("`0[]", StringComparison.Ordinal))
                parameters = parameters[4..];
            else
                return false;

            return wholeArray ? parameters.SequenceEqual(")") : parameters is [')' or ',', ..];
        }

        /// <summary>Whether <see cref="CoversArray"/> admits the whole array to the heap because it is the
        /// overload's only parameter.</summary>
        /// <param name="call">The call whose overload may cover a whole array.</param>
        private bool CoversWholeArray(IrCallOperation call)
        {
            return CoversArray(call, wholeArray: true);
        }

        /// <summary>A slice reduces to the region it is cut from and the offset it starts at, so two slices are compared by those
        /// and never by the slice objects (TD-043). A slice is cut by <c>AsSpan</c> or <c>AsMemory</c> of an array, by the
        /// <c>Slice</c> of a span or a memory, or by the constructor of a span or a memory over an array; the <c>Span</c> of a
        /// memory is the window that memory is, from its first cell.</summary>
        /// <param name="value">The value that may be a slice.</param>
        /// <param name="depth">How many calls of the chain have been unwound so far.</param>
        private SliceOf Slice(int value, int depth = 0)
        {
            WorkCancellation.Check();
            var origin = Origin(value);
            if (depth >= SLICE_DEPTH)
                return new SliceOf(origin, 0, null);

            switch (Definition(origin))
            {
                case IrCallOperation { Method: var method, ReceiverValue: int memory, ArgumentValues.Count: 0 } span
                    when span.ResultValue == origin && MemberOf(method) == "get_Span" && DeclaresKnownSlices(span):
                    return Slice(memory, depth + 1);
                // `AsSpan(array, start, ...)` and `AsMemory(array, start, ...)` are static extensions whose array is their first
                // parameter, `Slice(start, ...)` an instance member of the span or the memory it cuts.
                case IrCallOperation { Method: var method } call
                    when call.ResultValue == origin && MemberOf(method) is "AsSpan" or "AsMemory" or "Slice" && DeclaresKnownSlices(call) &&
                         call.ArgumentValues.Count != 0:
                    return call.ReceiverValue is null
                        ? call.ArgumentAt(0) is { } array ? Window(call, array, 1, depth) : new SliceOf(origin, 0, null)
                        : Window(call, call.ReceiverValue.Value, 0, depth);
                // `new Span<T>(array, start, length)` and `new Memory<T>(array, start, length)` take the array they cover first; a
                // span made from a pointer or a reference covers no array.
                case IrAllocateOperation when Constructors.GetValueOrDefault(origin) is { } constructor &&
                                              constructor.ArgumentAt(0) is { } covered && CoversArray(constructor):
                    return Window(constructor, covered, 1, depth);
                // A merge of arrays is the array each of its values is, from its first cell; only a merge of windows can start
                // anywhere else.
                case IrPhiOperation phi when SpanTypes.Names(TypeOf(origin)):
                    return Merged(phi, origin, depth);
                default:
                    return new SliceOf(origin, 0, null);
            }
        }

        /// <summary>The slice a merge of windows is: every value it joins, unwound. Where each reaches the same field of the same
        /// object, the merge is a slice of that collection, and a value cut from this very merge round a loop is one too, at an offset
        /// the loop moves; the offset and the length are each the one every value agrees on, and one they do not agree on is unknown
        /// rather than the first cell or the whole collection. A value that only carries the merge round a loop adds nothing. A merge
        /// is unwound once for every depth it is met at, unless a loop round it decided the answer, and past a budget of merges for
        /// one walk its offset is unknown.</summary>
        /// <param name="phi">The merge.</param>
        /// <param name="origin">The value the merge defines.</param>
        /// <param name="depth">How many calls of the chain have been unwound so far.</param>
        private SliceOf Merged(IrPhiOperation phi, int origin, int depth)
        {
            if (_mergesMet.TryGetValue((origin, depth), out var met))
                return met;
            if (_mergesUnwound.Count == 0)
                _mergeBudget = MERGE_BUDGET;
            if (_mergeBudget-- <= 0 || !_mergesUnwound.Add(origin))
            {
                _mergeCycles++;
                return new SliceOf(origin, null, null);
            }

            var cycles = _mergeCycles;
            SliceOf merged;
            try
            {
                var joined = phi.Inputs.Select(input => input.Value).Where(input => !_mergesUnwound.Contains(Origin(input))).ToArray();
                if (joined.Length != phi.Inputs.Count)
                    _mergeCycles++;
                merged = joined.Length is 0 or > MERGE_INPUTS ? new SliceOf(origin, null, null) : Joined(joined, origin, depth);
            }
            finally
            {
                _mergesUnwound.Remove(origin);
            }

            if (cycles == _mergeCycles)
                _mergesMet[(origin, depth)] = merged;
            return merged;
        }

        /// <summary>The slice the values a merge joins are together (<see cref="Merged"/>).</summary>
        /// <param name="joined">The values the merge joins, those that only carry it round a loop left out.</param>
        /// <param name="origin">The value the merge defines.</param>
        /// <param name="depth">How many calls of the chain have been unwound so far.</param>
        private SliceOf Joined(int[] joined, int origin, int depth)
        {
            var inputs = joined.Select(input => Slice(input, depth + 1)).ToArray();
            var cut = inputs.Where(input => input.Array != origin).ToArray();
            if (cut.Length == 0)
                return new SliceOf(origin, null, null);

            var first = cut[0];
            var array = cut.All(input => IsSameCollection(input.Array, first.Array)) ? first.Array : origin;
            if (cut.Length != inputs.Length)
                return new SliceOf(array, null, null);
            var shift = inputs.All(input => input.Shift == first.Shift) ? first.Shift : null;
            return new SliceOf(array, shift, inputs.All(input => input.Length == first.Length) ? first.Length : null,
                               shift is null && inputs.All(input => Equals(input.Offset, first.Offset)) ? first.Offset : null);
        }

        /// <summary>How many values a merge may join for <see cref="Merged"/> to unwind each of them.</summary>
        private const int MERGE_INPUTS = 8;

        /// <summary>How many merges one walk of <see cref="Slice"/> unwinds before the offset of the rest is unknown.</summary>
        private const int MERGE_BUDGET = 64;

        /// <summary>Whether two values are one collection: one value, or loads of one field of one object.</summary>
        /// <param name="first">The first collection value.</param>
        /// <param name="second">The second collection value.</param>
        private bool IsSameCollection(int first, int second) =>
            first == second ||
            Definition(first) is IrLoadFieldOperation one && Definition(second) is IrLoadFieldOperation two && one.Field == two.Field &&
            (one.ReceiverValue is { } receiver ? two.ReceiverValue is { } other && Origin(receiver) == Origin(other) : two.ReceiverValue is null);

        /// <summary>The slice a call cuts from <paramref name="cut"/> at the start and for the length its parameters name. Each is
        /// read by the parameter it is bound to: a named argument may stand anywhere in the call, and a position names a different
        /// parameter for every caller who writes them differently.</summary>
        /// <param name="call">The call that cuts the slice.</param>
        /// <param name="cut">The value of the collection or the slice it is cut from.</param>
        /// <param name="startOrdinal">The ordinal of the parameter naming the start; the length's is the next one.</param>
        /// <param name="depth">How many calls of the chain have been unwound so far.</param>
        private SliceOf Window(IrCallOperation call, int cut, int startOrdinal, int depth)
        {
            var written = call.ArgumentAt(startOrdinal);
            var start = depth < SELECTOR_BUDGET
                ? written is { } given ? Constant(given) : 0
                : null;
            var inner = Slice(cut, depth + 1);
            // Past the budget, and where an offset is not a constant, the chain is still unwound to the collection it cuts; only
            // the offset's number is given up, so the cell widens to unknown rather than falling away (TD-043). An offset that is
            // an integer keeps its expression within the budget, to be bound where the call stands (TD-092).
            if (start is not { } offset || inner.Shift is not { } shift)
                return new SliceOf(inner.Array, null, null, depth < SELECTOR_BUDGET ? OffsetTerm(inner, written) : null);

            var length = call.ArgumentAt(startOrdinal + 1) is { } counted
                ? Constant(counted)
                : inner.Length is { } outer ? outer - offset : null;
            return new SliceOf(inner.Array, shift + offset, length);
        }

        /// <summary>The expression of the offset a slice starts at when it is no constant: the offset of what it is cut from plus
        /// its own start, where both are integers. A start of another type, an <c>Index</c> or a <c>Range</c>, has none.</summary>
        /// <param name="inner">The slice it is cut from.</param>
        /// <param name="start">The start value, or null where the call names none.</param>
        private ValueTerm? OffsetTerm(SliceOf inner, int? start)
        {
            ValueTerm? own = start is not { } written ? new ConstantTerm(0, INDEX_WIDTH)
                : TypeOf(written) is "int" or "System.Int32" ? Term(written)
                : null;
            var cut = inner.Shift is { } shift ? new ConstantTerm(shift, INDEX_WIDTH) : inner.Offset;
            return own is null || cut is null ? null
                : cut is ConstantTerm { Value: 0 } ? own
                : new SumTerm(cut, own);
        }

        /// <summary>The width of the <c>int</c> a span or a memory is indexed and cut with.</summary>
        private const int INDEX_WIDTH = 32;

        /// <summary>The constructor call of each value this body allocates, by the value it allocates, built once per body for
        /// <see cref="Slice"/>.</summary>
        private Dictionary<int, IrCallOperation> Constructors =>
            _constructors ??= _operations.OfType<IrCallOperation>()
                                         .Where(call => call is { CallKind: IrCallKind.Constructor, ReceiverValue: int })
                                         .GroupBy(call => call.ReceiverValue!.Value)
                                         .ToDictionary(group => group.Key, group => group.First());

        /// <summary>What an index or a key names: a proven constant, a constant key, or the value's own identity, which proves
        /// nothing until a solver reads it but keeps two indices apart from a third.</summary>
        /// <param name="index">The index or key value.</param>
        private ElementSelector Selector(int index)
        {
            var value = Origin(index);
            if (Constant(value) is { } constant)
                return ElementSelector.Exact(constant);
            return Literal(value) is { } literal ? ElementSelector.Key(literal) : ElementSelector.Symbol($"{_body.BodyId}:{value}");
        }

        /// <summary>How far the expression of a cell is followed before it is taken as a value of its own (TD-092).</summary>
        private const int TERM_DEPTH = 4;

        /// <summary>The expression a cell's index is, in the width of its own type: constants, sums and conversions as far as
        /// the budget goes, and a value of this body's own beyond it. The solver compares two of these, so a conversion kept
        /// here is a conversion decided there (TD-094).</summary>
        /// <param name="value">The index value.</param>
        /// <param name="depth">How deep into the expression the term already is.</param>
        private ValueTerm Term(int value, int depth = 0)
        {
            WorkCancellation.Check();
            var origin = Origin(value);
            var type = _values.TryGetValue(origin, out var named) ? named.Type : null;
            // A value carries the signedness of its own type: it is what decides how the value reaches a wider one, and reading
            // it off the type a conversion produces would widen an unsigned byte by a sign it does not have (TD-094).
            var (width, signed) = (Width(type), IsSigned(type));
            if (Constant(origin) is { } constant)
                return new ConstantTerm(constant, width, signed);
            if (depth >= TERM_DEPTH)
                return new VariableTerm($"{_body.BodyId}:{origin}", width, signed);

            return Definition(origin) switch
            {
                IrLoadReferenceOperation load when ForwardedReferenceValue(load) is int stored => Term(stored, depth + 1),
                IrConvertOperation convert => new ConvertTerm(Term(convert.OperandValue, depth + 1), Width(convert.Type),
                                                              IsSigned(convert.Type)),
                IrComputeOperation { Operator: "Add", OperandValues.Count: 2 } compute =>
                    new SumTerm(Term(compute.OperandValues[0], depth + 1), Term(compute.OperandValues[1], depth + 1)),
                IrLoadFieldOperation load => new VariableTerm($"{_body.BodyId}#{load.Id}", width, signed),
                _ => new VariableTerm($"{_body.BodyId}:{origin}", width, signed)
            };
        }

        /// <summary>The width of a numeric type in bits; anything else is taken as the width of an <c>int</c>, which is what an
        /// index is unless the source says otherwise.</summary>
        /// <param name="type">The type name, or null when unknown.</param>
        private static int Width(string? type) => type switch
        {
            "byte" or "sbyte" or "System.Byte" or "System.SByte" => 8,
            "short" or "ushort" or "char" or "System.Int16" or "System.UInt16" or "System.Char" => 16,
            "long" or "ulong" or "System.Int64" or "System.UInt64" => 64,
            // A native integer is as wide as the process the analysis runs for, which is the 64-bit one this ships as: read as
            // 32 bits, a guard over one is truncated and a satisfiable range becomes empty (R9).
            "nint" or "nuint" or "System.IntPtr" or "System.UIntPtr" => NATIVE_WIDTH,
            _ => 32
        };

        /// <summary>The width of a native integer, which is the width of the process the analysis is built for.</summary>
        private static readonly int NATIVE_WIDTH = IntPtr.Size * 8;

        /// <summary>Whether a type is signed. Every unsigned integral type of the language is named here, <c>char</c> among them:
        /// it is a 16-bit unsigned number, and widening one by a sign it does not have turns a high code point negative (R9).</summary>
        /// <param name="type">The type name, or null when unknown.</param>
        private static bool IsSigned(string? type) =>
            type is not ("byte" or "ushort" or "uint" or "ulong" or "char" or "nuint" or
                         "System.Byte" or "System.UInt16" or "System.UInt32" or "System.UInt64" or "System.Char" or "System.UIntPtr");

        /// <summary>The text of a constant that is not a number, <c>null</c> and the frontend's own placeholders aside.</summary>
        /// <param name="value">The value whose constant text is read.</param>
        private string? Literal(int value) =>
            _values.GetValueOrDefault(NumericOrigin(value)) is { Kind: IrValueKind.Constant } constant &&
            constant.Name is not ("null" or "default" or "exceptional")
                ? constant.Name
                : null;

        /// <summary>The accesses of the modelled collection members this body calls (ADR 0010). Every member touches the
        /// collection's structure, and a member that reaches cells touches the cell its key names or every cell at once. A change
        /// that depends on an earlier read of the same collection is one compound operation, reported where the change is, over
        /// the resource the dependency crosses: the cell when both ends prove the same one, the structure otherwise, because a
        /// dependency between two cells nothing proves the same is only contained by the whole collection.</summary>
        /// <param name="delegates">The final delegate creations used to resolve the bases of the accesses.</param>
        /// <param name="held">The locks held at each operation, by operation id.</param>
        /// <remarks>A member whose receiver no field of this body names makes no access here: its cell and the reads its change depends
        /// on are handed back as standing, for the collections the heap names both to be, which decides whether they are one
        /// collection (ADR 0010, phase 5b third run). It still takes part in the checks of the others, as they do in its own.</remarks>
        private (IReadOnlyList<SummaryAccess> Accesses, IReadOnlySet<int> Receivers,
                 IReadOnlyDictionary<int, (IReadOnlyList<IrImplementation> Implementations, string Method)> InterfaceReceivers,
                 IReadOnlyDictionary<int, (ElementSelector? Selector, IReadOnlyList<SummaryMemberCheck> Checks)> Standing)
            CollectionAccesses(IReadOnlyDictionary<CreationSite, DelegateCreationValue> delegates,
                               IReadOnlyDictionary<int, IReadOnlyList<HeldLockValue>> held)
        {
            var named = Members();
            var members = named.Select(member => Deferred.Contains(member.Call.Id) ? member with { Load = null } : member).ToArray();
            // The load that only reaches a member through an interface is decided with the objects the field holds.
            var interfaceReceivers = new Dictionary<int, (IReadOnlyList<IrImplementation>, string)>();
            foreach (var member in members.Where(member => member.Call.Collection is null))
            {
                WorkCancellation.Check();
                if (HolderLoad(member.Call.ReceiverValue!.Value) is { } load)
                    interfaceReceivers.TryAdd(load.Id, (member.Call.Implementations, InterfaceMethodOf(member.Call)!));
            }

            var accesses = new List<SummaryAccess>();
            var standing = new Dictionary<int, (ElementSelector?, IReadOnlyList<SummaryMemberCheck>)>();
            foreach (var member in members)
            {
                WorkCancellation.Check();
                if (member.Load is null)
                {
                    standing[member.Call.Id] = (member.Selector, Checks(member, members, sameCollectionUndecided: true)
                                                                     .Select(check => new SummaryMemberCheck(check.Call.Id, check.Selector))
                                                                     .ToArray());
                    continue;
                }

                var memberChecks = Checks(member, members);
                // The sequence is contained by one cell only where every read it depends on is that cell: a read of the
                // collection's own structure, of another key or of a key nothing proves the same crosses cells, and only the
                // whole collection contains a dependency that crosses them. What the changing member does to the structure does
                // not decide this — a member that only reads the structure, an update in place among them, still makes a
                // sequence whose two ends only the whole collection holds (ADR 0010).
                var onCell = member.Selector is { } selector && memberChecks.All(check => check.Selector?.IsProvenSameAs(selector) == true);
                var onElement = memberChecks.Count != 0 && onCell && Changes(member.Effects.Element);
                var onStructure = memberChecks.Count != 0 && !onElement;
                // Only the access the sequence is reported on carries its checks; the other resource keeps its own operation.
                var dependencies = memberChecks.Select(check => (ValueDependency)new LoadDependency(check.Call.Id)).ToHashSet();
                if (member.Effects.Structure != IrCollectionEffect.None)
                {
                    accesses.Add(Access(member, member.Effects.Structure, null, onStructure,
                                        onStructure ? dependencies : [], delegates, held));
                }

                if (member.Effects.Element != IrCollectionEffect.None)
                {
                    accesses.Add(Access(member, member.Effects.Element, member.Selector ?? ElementSelector.Unknown, onElement,
                                        onElement ? dependencies : [], delegates, held));
                }
            }

            // A pair's part is taken from the whole pair its field holds: that load stays the read it is (HandsOutPairPart).
            return (accesses, named.Where(member => !HandsOutPairPart(member.Call)).Select(member => member.Load?.Id).OfType<int>().ToHashSet(),
                    interfaceReceivers, standing);
        }

        /// <summary>The calls of the body that are members of the table, each with the load of the field naming its receiver where one does.
        /// A call through an interface names no field of its own, whichever holds its receiver: what it does is decided for each object.</summary>
        private CollectionMember[] Members() =>
            _operations.OfType<IrCallOperation>()
                       .Select(call => EffectsOf(call) is { } effects && call.ReceiverValue is { } receiver
                                   ? new CollectionMember(call, effects, call.Collection is null ? null : HolderLoad(receiver), Key(call, effects))
                                   : null)
                       .OfType<CollectionMember>()
                       .ToArray();

        private IReadOnlySet<int>? _deferred;

        /// <summary>The members a field of this body names whose change depends on a read only the heap can tell is of the same collection: a
        /// member no field names, or a call through an interface, which is a member only on the objects it decides and reads nothing on
        /// the others. Such a member makes its accesses where the heap names its collections, as a member no field names does, so that
        /// the heap decides the compound operation (ADR 0010, phase 5b third run). A <c>foreach</c> through an interface is no such read:
        /// it makes no member effect for the heap to decide, and stays a check of the collection its receiver names here.</summary>
        private IReadOnlySet<int> Deferred => _deferred ??= DeferredMembers();

        private HashSet<int> DeferredMembers()
        {
            var members = Members();
            return members.Where(member => member.Load is not null &&
                                           Checks(member, members, sameCollectionUndecided: true)
                                               .Any(check => check.Load is null && check.Call.EnumerationRole == IrEnumerationRole.None))
                          .Select(member => member.Call.Id)
                          .ToHashSet();
        }

        /// <summary>The interface member a call of one is, for deciding its objects; null for every other call.</summary>
        /// <param name="call">The call to inspect.</param>
        private static string? InterfaceMethodOf(IrCallOperation call) =>
            call is { Collection: null, Implementations.Count: > 0 } ? call.TargetMethodId ?? call.Method : null;

        /// <summary>The load of the field holding the collection a receiver is: the receiver itself, or, for a <c>LinkedListNode</c>,
        /// the list the members handing it out were called on, since a node is a cell of its list (ADR 0010, phase 5b).</summary>
        /// <param name="receiver">The receiver value of a collection member call.</param>
        private IrLoadFieldOperation? HolderLoad(int receiver)
        {
            var visited = new HashSet<int>();
            while (visited.Add(receiver))
            {
                WorkCancellation.Check();
                switch (Definition(receiver))
                {
                    case IrLoadFieldOperation load:
                        return load;
                    case IrCallOperation { Collection.HandsOutCell: true, ReceiverValue: int list } call when call.ResultValue == Origin(receiver):
                        receiver = list;
                        break;
                    // A live view of a dictionary stands for the dictionary it views (ADR 0010, phase 5b second run).
                    case IrCallOperation { ReceiverValue: int dictionary } call when IsLiveView(call) && call.ResultValue == Origin(receiver):
                        receiver = dictionary;
                        break;
                    // A node created in the body is a cell of the list the body adds it to.
                    case IrAllocateOperation when AddedTo(Origin(receiver)) is int list:
                        receiver = list;
                        break;
                    default:
                        return null;
                }
            }

            return null;
        }

        /// <summary>Whether a call takes a live view of a <c>Dictionary</c>: a snapshot of a <c>ConcurrentDictionary</c> is a collection of
        /// its own.</summary>
        /// <param name="call">The call to test.</param>
        private static bool IsLiveView(IrCallOperation call) => call.Collection is { View: not null, IsAtomic: false };

        /// <summary>The list a linked list member of the body adds a node to, where the body adds it to one.</summary>
        /// <param name="node">The value of the node created in the body.</param>
        private int? AddedTo(int node) =>
            _operations.OfType<IrCallOperation>()
                       .FirstOrDefault(call => call.Collection is { HandsOutCell: true, Structure: IrCollectionEffect.Write } && call.ReceiverValue is not null &&
                                               call.ArgumentValues.Any(argument => Origin(argument) == node))?.ReceiverValue;

        /// <summary>The reads of the same collection that the change of <paramref name="member"/> depends on: through the
        /// conditions that decide it runs, and through the values it is given.</summary>
        /// <param name="member">The changing member whose checks are sought.</param>
        /// <param name="members">The collection members of the body the checks are chosen from.</param>
        /// <param name="sameCollectionUndecided">Whether to leave to the heap whether a read is of the same collection.</param>
        /// <remarks>Where <paramref name="sameCollectionUndecided"/>, whether a read is of the same collection is left to the heap: a
        /// member on a parameter and one on another parameter may be one collection, which only the arguments of a call say.</remarks>
        private IReadOnlyList<CollectionMember> Checks(CollectionMember member, IReadOnlyList<CollectionMember> members, bool sameCollectionUndecided = false)
        {
            if (!Changes(member.Effects.Structure) && !Changes(member.Effects.Element))
                return [];

            var dependencies = Guards(member.Call.Id).Select(guard => guard.Value).Concat(member.Call.ArgumentValues)
                                                     .SelectMany(value => _dependencies[value])
                                                     .OfType<LoadDependency>()
                                                     .Select(load => load.OperationId)
                                                     .ToHashSet();
            return members.Where(candidate => candidate.Call.Id != member.Call.Id && dependencies.Contains(candidate.Call.Id) &&
                                              Reads(candidate.Effects) && (sameCollectionUndecided || IsSameCollection(candidate, member)))
                          .ToArray();
        }

        private static bool Changes(IrCollectionEffect effect) => effect is IrCollectionEffect.Write or IrCollectionEffect.ReadWrite;

        private static bool Reads(IrCollectionCall effects) =>
            effects.Structure is IrCollectionEffect.Read or IrCollectionEffect.ReadWrite ||
            effects.Element is IrCollectionEffect.Read or IrCollectionEffect.ReadWrite;

        /// <summary>
        /// Whether two members may work on one collection, which is a question about the collection objects and not about the
        /// names they were reached by: the objects their receivers may be have to meet. Two fields holding one dictionary hold
        /// one dictionary, and a receiver that may be either of two collections may be the one the other member holds — an
        /// ambiguity is no proof that the two touch different collections (ADR 0010). Where neither receiver resolves to an
        /// object at all, the field that names it is the only thing left to compare, and where no field names one of them, the
        /// value each receiver is.
        /// </summary>
        /// <param name="first">One of the two members.</param>
        /// <param name="second">The other member.</param>
        private bool IsSameCollection(CollectionMember first, CollectionMember second)
        {
            var ours = Points(first.Call.ReceiverValue);
            var theirs = Points(second.Call.ReceiverValue);
            if (ours.Count != 0 && theirs.Count != 0)
                return ours.Overlaps(theirs);
            if (first.Load is null || second.Load is null)
                return Origin(first.Call.ReceiverValue!.Value) == Origin(second.Call.ReceiverValue!.Value);

            return FieldSlot.Key(first.Load.Field) == FieldSlot.Key(second.Load.Field) &&
                   Points(first.Load.ReceiverValue).Overlaps(Points(second.Load.ReceiverValue));
        }

        /// <summary>The cell a member names, read from the parameter that declares the key and never from the position the
        /// caller wrote it at.</summary>
        /// <param name="call">The collection member call.</param>
        /// <param name="effects">The member's effects, which name the key parameter.</param>
        private ElementSelector? Key(IrCallOperation call, IrCollectionCall effects) =>
            effects.KeyArgument is { } ordinal && call.ArgumentAt(ordinal) is { } key ? Selector(key) : null;

        private SummaryAccess Access(CollectionMember member, IrCollectionEffect effect, ElementSelector? selector, bool compound,
                                     IReadOnlySet<ValueDependency> dependencies,
                                     IReadOnlyDictionary<CreationSite, DelegateCreationValue> delegates,
                                     IReadOnlyDictionary<int, IReadOnlyList<HeldLockValue>> held) =>
            new(member.Call.Id, effect == IrCollectionEffect.Read ? SummaryAccessKind.Load : SummaryAccessKind.Store, member.Load!.Field,
                AccessBases(Final(Points(member.Load.ReceiverValue), delegates)), member.Call.Provenance,
                held.GetValueOrDefault(member.Call.Id) ?? [], null, new HashSet<AbstractValue>(), dependencies)
            {
                // A thread-safe collection performs each of its members atomically on both of its resources; the sequence of two
                // of them is still not atomic, which is what the compound operation says.
                Atomic = member.Effects.IsAtomic ? Atomic(effect) : null,
                Selector = selector,
                IsCompound = compound,
                IsOnCollection = true
            };

        private static IrAtomicEffect Atomic(IrCollectionEffect effect) => effect switch
        {
            IrCollectionEffect.Read => IrAtomicEffect.Read,
            IrCollectionEffect.Write => IrAtomicEffect.Write,
            _ => IrAtomicEffect.ReadModifyWrite
        };

        /// <summary>The conditions whose outcome decides that an operation runs, each with the value it must have there: the
        /// branch of every block that dominates the operation and reaches it through one of its two edges only. Reaching the
        /// destination a branch jumps to means the condition holds as the branch tests it; reaching the other means it does not.
        /// It is the edge that has to stand on every path, not only its destination: the block after an <c>if</c> without an
        /// <c>else</c> is the destination of the branch that skips the <c>if</c>, and is reached from its body as well.</summary>
        /// <param name="operationId">The id of the operation whose guards are sought.</param>
        /// <remarks>The candidates are the bits of the block's dominator set, which are block ordinals and so indices into the body's
        /// blocks: read in ascending order, they come in the order of the blocks. The guards depend on the block alone, and are
        /// built once for each.</remarks>
        private IReadOnlyList<(int Value, bool Expected)> Guards(int operationId)
        {
            if (!BlockOf.TryGetValue(operationId, out var block))
                return [];
            if (_guards.TryGetValue(block, out var known))
                return known;

            var guards = new List<(int, bool)>();
            var dominators = Dominators[block];
            for (var word = 0; word < dominators.Length; word++)
            {
                WorkCancellation.Check();
                for (var bits = dominators[word]; bits != 0; bits &= bits - 1)
                {
                    WorkCancellation.Check();
                    var candidate = _body.Blocks[word * 64 + BitOperations.TrailingZeroCount(bits)];
                    if (candidate.Ordinal == block || candidate.ConditionalBranch is not { ConditionValue: int condition, Destination: int taken } branch ||
                        candidate.FallThroughBranch?.Destination is not { } skipped)
                    {
                        continue;
                    }

                    var jumped = EdgeDominates(candidate.Ordinal, taken, block);
                    if (jumped != EdgeDominates(candidate.Ordinal, skipped, block))
                        guards.Add((condition, jumped == (branch.JumpIfTrue ?? true)));
                }
            }

            _guards.Add(block, guards);
            return guards;
        }

        /// <summary>Whether every path to <paramref name="block"/> takes the edge from <paramref name="from"/> to
        /// <paramref name="to"/>: <paramref name="to"/> dominates it, and nothing enters <paramref name="to"/> but that edge and
        /// paths that already passed through <paramref name="to"/> itself.</summary>
        /// <param name="from">The ordinal of the block the edge leaves.</param>
        /// <param name="to">The ordinal of the block the edge enters.</param>
        /// <param name="block">The ordinal of the block every path to which is checked.</param>
        private bool EdgeDominates(int from, int to, int block) =>
            DominatedBy(block, to) &&
            _body.Blocks[to].Predecessors.All(predecessor => predecessor == from || DominatedBy(predecessor, to));

        /// <summary>The predicates that must hold where an operation runs (TD-090): one per condition that decides it, read as
        /// far as the bounded forms go. Everything else is kept as an unsupported predicate, which constrains nothing and is
        /// reported as an uncertainty rather than dropped (TD-095). Every operation of a block gets the same list, and every list
        /// the same predicate for one guard; neither is ever changed, and the access collection tells lists apart by reference.</summary>
        /// <param name="operationId">The id of the operation whose conditions are sought.</param>
        private IReadOnlyList<SummaryPredicate> Conditions(int operationId)
        {
            if (!BlockOf.TryGetValue(operationId, out var block))
                return [];
            if (_conditions.TryGetValue(block, out var conditions))
                return conditions;

            conditions = Guards(operationId).Select(guard =>
            {
                if (!_predicates.TryGetValue(guard, out var predicate))
                    _predicates.Add(guard, predicate = Predicate(guard.Value, guard.Expected));
                return predicate;
            }).ToArray();
            _conditions.Add(block, conditions);
            return conditions;
        }

        private SummaryPredicate Predicate(int value, bool expected)
        {
            WorkCancellation.Check();
            var origin = Origin(value);
            switch (Definition(origin))
            {
                case IrConvertOperation convert:
                    return Predicate(convert.OperandValue, expected);
                // A condition that is the value itself tests a boolean, and the branch says which one it must be.
                case IrLoadFieldOperation load when load.Field.Type is "bool" or "System.Boolean":
                    return new SummaryPredicate(load.Id, origin, PathRelation.Equal, expected ? "true" : "false",
                                                _strings.Get($"{load.Field.ContainingType}.{load.Field.Name}"));
                case IrCompareOperation { Operator: { } comparison } compare when Compare(compare, comparison, expected) is { } predicate:
                    return predicate;
                default:
                    return new SummaryPredicate(null, null, PathRelation.Unsupported, null, _strings.Get(Describe(origin)));
            }
        }

        /// <summary>A comparison as a predicate on the side of it that is not a constant. A comparison of two values the
        /// analysis cannot reduce to a constant is unsupported, as is one whose operator the lowering did not record.</summary>
        /// <param name="compare">The comparison operation.</param>
        /// <param name="comparison">The operator the comparison applies.</param>
        /// <param name="expected">The outcome the branch requires of the comparison where the operation runs.</param>
        private SummaryPredicate? Compare(IrCompareOperation compare, IrComparisonOperator comparison, bool expected)
        {
            // Whether what the branch tests holds where the access runs: an inequality holds exactly where its equality does not.
            var holds = comparison is IrComparisonOperator.NotEqual ? !expected : expected;
            if (compare.Comparison == IrComparisonKind.Null)
                return Subject(compare.LeftValue, holds ? PathRelation.Null : PathRelation.NotNull, null);
            if (compare.Comparison == IrComparisonKind.Type)
                return Subject(compare.LeftValue, holds ? PathRelation.Type : PathRelation.NotType, compare.Type);
            if (compare.RightValue is not { } right)
                return null;

            var (subject, constant, mirrored) = ConstantText(compare.LeftValue) is { } left
                ? (right, left, true)
                : ConstantText(right) is { } value ? (compare.LeftValue, value, false) : (0, null!, false);
            if (constant is null)
                return null;

            var relation = compare.Comparison == IrComparisonKind.Equality
                ? holds ? PathRelation.Equal : PathRelation.NotEqual
                : Ordering(mirrored ? Mirror(comparison) : comparison, expected);
            return relation is null ? null : Subject(subject, relation.Value, constant);
        }

        /// <summary>The predicate on a value: on the field it loads, so that another execution reading the same field of the
        /// same object states the same subject, or on the value itself, which is this execution's own.</summary>
        /// <param name="value">The compared value.</param>
        /// <param name="relation">The relation the value must stand in to the constant.</param>
        /// <param name="constant">The constant text, or type, the value is compared against; null where there is none.</param>
        private SummaryPredicate Subject(int value, PathRelation relation, string? constant)
        {
            var origin = Origin(value);
            // The subject is decided in the width of its own type: a guard over a `long` read as an `int` is another guard.
            var type = Definition(origin) is IrLoadFieldOperation field ? field.Field.Type : TypeOf(origin);
            return Definition(origin) is IrLoadFieldOperation load
                ? new SummaryPredicate(load.Id, origin, relation, _strings.GetOrNull(constant), _strings.Get($"{load.Field.ContainingType}.{load.Field.Name}"))
                    { Width = Width(type), Signed = IsSigned(type) }
                : new SummaryPredicate(null, origin, relation, _strings.GetOrNull(constant), _strings.Get(Describe(origin)))
                    { Width = Width(type), Signed = IsSigned(type) };
        }

        /// <summary>What an ordering leaves its subject on the branch it decides: the comparison itself where it holds, and its
        /// negation where it does not.</summary>
        /// <param name="comparison">The ordering operator.</param>
        /// <param name="expected">Whether the comparison holds on the branch.</param>
        private static PathRelation? Ordering(IrComparisonOperator comparison, bool expected) => (comparison, expected) switch
        {
            (IrComparisonOperator.Less, true) or (IrComparisonOperator.GreaterOrEqual, false) => PathRelation.Less,
            (IrComparisonOperator.LessOrEqual, true) or (IrComparisonOperator.Greater, false) => PathRelation.LessOrEqual,
            (IrComparisonOperator.Greater, true) or (IrComparisonOperator.LessOrEqual, false) => PathRelation.Greater,
            (IrComparisonOperator.GreaterOrEqual, true) or (IrComparisonOperator.Less, false) => PathRelation.GreaterOrEqual,
            _ => null
        };

        /// <summary>The comparison as the other side states it: <c>5 &lt; x</c> is <c>x &gt; 5</c>.</summary>
        /// <param name="comparison">The operator to mirror.</param>
        private static IrComparisonOperator Mirror(IrComparisonOperator comparison) => comparison switch
        {
            IrComparisonOperator.Less => IrComparisonOperator.Greater,
            IrComparisonOperator.LessOrEqual => IrComparisonOperator.GreaterOrEqual,
            IrComparisonOperator.Greater => IrComparisonOperator.Less,
            IrComparisonOperator.GreaterOrEqual => IrComparisonOperator.LessOrEqual,
            _ => comparison
        };

        /// <summary>The text of a value a predicate compares against, which is a literal or nothing at all. The name of a static
        /// field is not one: two names are two fields and never proof of two values, and a field whose value the analysis has not
        /// read leaves a predicate that constrains nothing rather than one that decides on a spelling (TD-090, TD-095). A
        /// constant reaches here as its own value, an enum member's number among them.</summary>
        /// <param name="value">The value compared against.</param>
        private string? ConstantText(int value) => Literal(value);

        /// <summary>What an unsupported predicate is called in the uncertainties.</summary>
        /// <param name="value">The value the predicate is on.</param>
        private string Describe(int value) => Definition(value) switch
        {
            IrCallOperation call => call.Method,
            IrCompareOperation compare => $"{compare.Comparison} comparison at {compare.Provenance.Span.StartLine}",
            IrComputeOperation compute => compute.Operator,
            { } operation => $"{operation.Provenance.SyntaxKind} at {operation.Provenance.Span.StartLine}",
            _ => _values.TryGetValue(value, out var named) ? named.Name : $"%{value}"
        };

        /// <summary>The parameter the one index of an element operation comes from (<see cref="ParameterOf"/>), where that index names
        /// the cell itself: two iterations that differ in it touch two cells. In a slice that starts anywhere but the first cell the
        /// cell is the index plus the offset, and the shortcut that skips a pair of two iterations compares the indices alone, so two
        /// windows cut at different places would be taken apart where they meet.</summary>
        /// <param name="receiver">The collection value the element operation is on.</param>
        /// <param name="indices">The index values of the element operation.</param>
        /// <param name="namesOneCell">Whether the indices name one cell.</param>
        private (int? Ordinal, int? Width) IndexParameter(int receiver, IReadOnlyList<int> indices, bool namesOneCell) =>
            indices.Count == 1 && namesOneCell && Slice(receiver).Shift == 0 ? ParameterOf(indices[0]) : (null, null);

        /// <summary>The parameter a value comes from, when it comes from one, through the numeric conversions on the way, with
        /// the narrowest width it passes through — null where it passes through none. A conversion narrower than the range of the
        /// values the parameter takes maps two of them to one cell, and a cell two iterations may share proves nothing about
        /// either of them (TD-068).</summary>
        /// <param name="value">The value, typically an index.</param>
        private (int? Ordinal, int? Width) ParameterOf(int value)
        {
            var origin = Origin(value);
            int? narrowest = null;
            var visited = new HashSet<int>();
            while (visited.Add(origin) && Definition(origin) is IrConvertOperation { ConversionKind: IrConversionKind.Numeric } convert)
            {
                WorkCancellation.Check();
                narrowest = Math.Min(narrowest ?? int.MaxValue, Width(TypeOf(origin)));
                origin = Origin(convert.OperandValue);
            }

            return (_parameterOrdinals.TryGetValue(origin, out var ordinal) ? ordinal : null, narrowest);
        }

        /// <summary>The type the body records for a value, null where it records none.</summary>
        /// <param name="value">The value whose type is read.</param>
        private string? TypeOf(int value) => _values.TryGetValue(Origin(value), out var named) ? named.Type : null;

        /// <summary>The fields of a struct copy a store overwrites before anything else uses the copy (<see cref="StructCopy.Overwritten"/>):
        /// a store of the field on the copy itself that dominates every other operation taking the copy as an operand, so no path reads the
        /// field, takes the copy whole or a reference to it before the store (R2). A loop or a handler the store does not dominate keeps
        /// the field.</summary>
        /// <param name="value">The value holding the copy.</param>
        private HashSet<string> Overwritten(int value)
        {
            var overwritten = new HashSet<string>(StringComparer.Ordinal);
            var uses = Uses.GetValueOrDefault(value) ?? [];
            foreach (var store in uses.OfType<IrStoreFieldOperation>().Where(store => store.ReceiverValue == value))
            {
                WorkCancellation.Check();
                if (uses.All(use => use == store || Dominates(store.Id, use.Id)))
                    overwritten.Add(FieldSlot.Key(store.Field));
            }

            return overwritten;
        }

        /// <summary>Whether every path to one operation passes another first: an earlier one of the same block, or one in a block that
        /// dominates it.</summary>
        /// <param name="first">The operation that must come first.</param>
        /// <param name="second">The operation reached.</param>
        private bool Dominates(int first, int second)
        {
            if (!BlockOf.TryGetValue(first, out var from) || !BlockOf.TryGetValue(second, out var to))
                return false;
            return from != to ? DominatedBy(to, from) : PositionOf[first] < PositionOf[second];
        }

        private IReadOnlyDictionary<int, int> BlockOf =>
            _blockOf ??= _body.Blocks.SelectMany(block => block.Operations.Select(operation => (operation.Id, block.Ordinal)))
                              .ToDictionary(pair => pair.Id, pair => pair.Ordinal);

        /// <summary>Each operation's index among the operations of its block, by operation id.</summary>
        private IReadOnlyDictionary<int, int> PositionOf =>
            _positionOf ??= _body.Blocks.SelectMany(block => block.Operations.Select((operation, position) => (operation.Id, Position: position)))
                                 .ToDictionary(pair => pair.Id, pair => pair.Position);

        /// <summary>The operations that take each value as an operand, by value, in the order of <see cref="_operations"/>: each once,
        /// however many of its operands name the value.</summary>
        private IReadOnlyDictionary<int, List<IrOperation>> Uses
        {
            get
            {
                if (_uses is not null)
                    return _uses;

                var uses = new Dictionary<int, List<IrOperation>>();
                foreach (var operation in _operations)
                {
                    WorkCancellation.Check();
                    foreach (var operand in operation.Operands)
                    {
                        WorkCancellation.Check();
                        if (!uses.TryGetValue(operand, out var users))
                            uses[operand] = users = [];
                        // An operation naming the value twice, as a phi with two equal inputs does, is added once.
                        if (users.Count == 0 || !ReferenceEquals(users[^1], operation))
                            users.Add(operation);
                    }
                }

                return _uses = uses;
            }
        }

        /// <summary>Which blocks every block is reached only through, by the usual fixpoint over the predecessors: by block ordinal,
        /// one bit per block ordinal, which is the block's index in the body. Each set is narrowed in place, so a pass allocates
        /// nothing; read them through <see cref="DominatedBy"/>.</summary>
        private ulong[][] Dominators
        {
            get
            {
                if (_dominators is not null)
                    return _dominators;

                var blocks = _body.Blocks;
                var all = new ulong[(blocks.Count + 63) / 64];
                Array.Fill(all, ulong.MaxValue);
                if (blocks.Count % 64 != 0)
                    all[^1] = (1UL << (blocks.Count % 64)) - 1;
                var dominators = new ulong[blocks.Count][];
                foreach (var block in blocks)
                {
                    WorkCancellation.Check();
                    if (block.Predecessors.Count != 0)
                        dominators[block.Ordinal] = (ulong[])all.Clone();
                    else
                    {
                        dominators[block.Ordinal] = new ulong[all.Length];
                        dominators[block.Ordinal][block.Ordinal / 64] = 1UL << (block.Ordinal % 64);
                    }
                }

                var common = new ulong[all.Length];
                for (var changed = true; changed;)
                {
                    WorkCancellation.Check();
                    changed = false;
                    foreach (var block in blocks)
                    {
                        WorkCancellation.Check();
                        if (block.Predecessors.Count == 0)
                            continue;

                        all.CopyTo(common, 0);
                        foreach (var predecessor in block.Predecessors)
                        {
                            WorkCancellation.Check();
                            var other = dominators[predecessor];
                            for (var word = 0; word < common.Length; word++)
                            {
                                WorkCancellation.Check();
                                common[word] &= other[word];
                            }
                        }

                        common[block.Ordinal / 64] |= 1UL << (block.Ordinal % 64);
                        if (common.AsSpan().SequenceEqual(dominators[block.Ordinal]))
                            continue;
                        common.CopyTo(dominators[block.Ordinal], 0);
                        changed = true;
                    }
                }

                return _dominators = dominators;
            }
        }

        /// <summary>Whether every path to a block passes through another, as <see cref="Dominators"/> holds it: a block is reached
        /// only through itself.</summary>
        /// <param name="block">The ordinal of the block reached.</param>
        /// <param name="dominator">The ordinal of the block every path to it may pass through.</param>
        private bool DominatedBy(int block, int dominator) =>
            (Dominators[block][dominator / 64] & (1UL << (dominator % 64))) != 0;

        /// <summary>One call of a modelled collection member: the call, what it does, the load of the collection it works on — null
        /// where no field of this body names it — and the cell its key names.</summary>
        /// <param name="Call">The member call.</param>
        /// <param name="Effects">What the call does to the collection.</param>
        /// <param name="Load">The load of the field holding the collection, or null where no field of this body names it.</param>
        /// <param name="Selector">The cell the call's key names, or null where it takes no key.</param>
        private sealed record CollectionMember(IrCallOperation Call, IrCollectionCall Effects, IrLoadFieldOperation? Load,
                                               ElementSelector? Selector);

        private long? Constant(int value) =>
            _values.GetValueOrDefault(NumericOrigin(value)) is { Kind: IrValueKind.Constant } constant &&
            long.TryParse(constant.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
                ? number
                : null;

        /// <summary>The value a number is read from, through the widening conversions the language inserts to compare or index
        /// with two numeric types, and through an immediately preceding definite reference write that ForwardedReferenceValue proves.
        /// A widening conversion hands on the number it is given, so a constant behind one is the same
        /// constant; a narrowing one the compiler has not already folded is a number of its own and stops the walk.</summary>
        /// <param name="value">The value the number is read through.</param>
        private int NumericOrigin(int value)
        {
            var origin = Origin(value);
            var visited = new HashSet<int>();
            while (visited.Add(origin))
            {
                WorkCancellation.Check();
                if (Definition(origin) is IrLoadReferenceOperation load && ForwardedReferenceValue(load) is int stored)
                    origin = Origin(stored);
                else if (Definition(origin) is IrConvertOperation { ConversionKind: IrConversionKind.Numeric } convert &&
                         Width(TypeOf(origin)) >= Width(TypeOf(convert.OperandValue)))
                    origin = Origin(convert.OperandValue);
                else
                    break;
            }

            return origin;
        }

        private IrOperation? Definition(int value) => _definitions.GetValueOrDefault(Origin(value));

        /// <summary>A slice reduced to what it cuts: the value of the underlying collection, the offset it starts at when that is
        /// proven, and its length when that is a constant.</summary>
        /// <param name="Array">The value of the underlying collection.</param>
        /// <param name="Shift">The offset the slice starts at, or null when not proven.</param>
        /// <param name="Length">The slice's length, or null when it is not a constant.</param>
        /// <param name="Offset">The expression of the offset where <paramref name="Shift"/> is null and one is kept (TD-092).</param>
        private readonly record struct SliceOf(int Array, long? Shift, long? Length, ValueTerm? Offset = null);

        /// <summary>One cell of one collection: the field it was read from, the object holding that field, which cell, and the
        /// expression naming that cell in the collection's own coordinates (TD-092).</summary>
        /// <param name="Field">The field the collection was read from.</param>
        /// <param name="BaseValue">The value of the object holding that field.</param>
        /// <param name="Selector">Which cell of the collection it is.</param>
        /// <param name="Term">The expression naming the cell in the collection's coordinates, or null where none is kept.</param>
        private readonly record struct ElementCell(IrFieldRef Field, int BaseValue, ElementSelector Selector, ValueTerm? Term);

        /// <summary>The value a lock object comes from through assigns and the conversions that keep it the same value, so a lock
        /// statement's release matches its acquisition when the object's values are unknown. A numeric conversion is not one of
        /// them: <c>(byte)i</c> is a number of its own, and following it through would hand the index of <c>i</c> to a cell it
        /// does not name (TD-094).</summary>
        /// <param name="value">The value to follow back.</param>
        private int Origin(int value)
        {
            var visited = new HashSet<int>();
            while (visited.Add(value) && _definitions.TryGetValue(value, out var definition))
            {
                WorkCancellation.Check();
                if (definition is IrAssignOperation assign)
                    value = assign.SourceValue;
                else if (definition is IrConvertOperation { ConversionKind: not IrConversionKind.Numeric } convert)
                    value = convert.OperandValue;
                else
                    break;
            }

            return value;
        }

        /// <summary>Whether a call runs no body the run has. A call of CoreLib's default-comparer factory the lowering marks is none, whether
        /// or not the reachable set reached the factory's body: it is the comparer it makes where the type is closed, and the factory's call,
        /// reached there, only where the type can stay open (<see cref="CallGraph.DefaultComparers"/>).</summary>
        /// <param name="call">The call.</param>
        private bool IsOpaque(IrCallOperation call)
        {
            if (call.CallKind is IrCallKind.LocalFunction or IrCallKind.Delegate || call.TargetMethodId is not { } methodId || call.DefaultComparer is not null)
                return false;
            if (_index.Method(methodId) is not { } method)
                return true;
            var route = call.CallKind is IrCallKind.Virtual or IrCallKind.Interface ? AdmissionRoute.Dispatch : AdmissionRoute.Direct;
            if (_reachable?.HasBody(method, _body.BodyId, route, call.Id) ?? method.HasSourceBody)
                return false;
            if (_reachable?.Admission is not null)
                return route != AdmissionRoute.Dispatch || !_index.Methods.Any(target =>
                    _reachable.HasBody(target, _body.BodyId, route, call.Id) &&
                    (target.ImplementedInterfaceMethodIds.Contains(methodId, StringComparer.Ordinal) || Overrides(target)));
            return call.CallKind is not (IrCallKind.Virtual or IrCallKind.Interface) || !DispatchedWithBody(_index).Contains(methodId);

            bool Overrides(ProgramMethod target)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (var id = target.OverriddenMethodId; id is not null && seen.Add(id); id = _index.Method(id)?.OverriddenMethodId)
                {
                    WorkCancellation.Check();
                    if (id == methodId || _index.Method(id)?.ImplementedInterfaceMethodIds.Contains(methodId, StringComparer.Ordinal) == true)
                        return true;
                }
                return false;
            }
        }

        private bool IsValueType(string type)
        {
            var underlying = type.EndsWith('?') ? type[..^1] : type;
            return PRIMITIVE_TYPES.Contains(underlying) ||
                   _index.Types.Any(candidate => candidate.IsValueType && candidate.DisplayName == underlying);
        }

        /// <summary>A variable whose writes the summary tracks: a ref parameter by ordinal, or ordinary local/by-value parameter storage by symbol key.</summary>
        /// <param name="ParameterOrdinal">The ref parameter's ordinal, or null for an ordinary variable.</param>
        /// <param name="SymbolKey">The ordinary local or by-value parameter's symbol key, or null for a ref parameter.</param>
        private sealed record WrittenVariable(int? ParameterOrdinal, string? SymbolKey);

        /// <summary>The variables a reference names. Heap locations stay in References; local-backed references retain their source
        /// variable's symbol identity before following its value definition. WrittenBefore and WrittenThrough share this walk.</summary>
        /// <param name="address">The reference whose bindings are followed.</param>
        private HashSet<WrittenVariable> WrittenVariables(int address)
        {
            var variables = References(address).OfType<ReferenceParameter>()
                                               .Select(parameter => new WrittenVariable(parameter.Ordinal, null)).ToHashSet();
            var seen = new HashSet<int>();
            var pending = new Stack<int>([address]);
            while (pending.TryPop(out var value))
            {
                WorkCancellation.Check();
                if (!seen.Add(value))
                    continue;
                if (_values[value] is { IsReference: false, SymbolKey: { } key })
                {
                    variables.Add(new WrittenVariable(null, key));
                    continue;
                }
                switch (_definitions.GetValueOrDefault(value))
                {
                    case IrAssignOperation assign:
                        pending.Push(assign.SourceValue);
                        break;
                    case IrPhiOperation phi:
                        foreach (var input in phi.Inputs)
                        {
                            WorkCancellation.Check();
                            pending.Push(input.Value);
                        }
                        break;
                    case IrConvertOperation convert:
                        pending.Push(convert.OperandValue);
                        break;
                }
            }
            return variables;
        }

        /// <summary>The IR values a variable may hold at the end of a block, including writes made through its aliases: the last value written through
        /// it there, joined with earlier and incoming values for a reference that may name other storage, or its values at the end of
        /// every flow predecessor, or its incoming value at the entry. A write through the
        /// parameter is no version of it (the lowering's <c>SsaPlan.DefinesVersion</c>), so what reaches its caller is read from the
        /// writes themselves (<see cref="WrittenThrough"/>).</summary>
        /// <param name="ordinal">The ordinal of the block whose end is considered.</param>
        /// <param name="variable">The variable whose storage is read or written.</param>
        /// <param name="incoming">The parameter's value on entry to the body, or null where only the writes count.</param>
        private HashSet<int> WrittenAtEnd(int ordinal, WrittenVariable variable, int? incoming)
        {
            var result = new HashSet<int>();
            var visited = new HashSet<int>();
            var pending = new Stack<int>([ordinal]);
            while (pending.TryPop(out var current))
            {
                WorkCancellation.Check();
                if (!visited.Add(current))
                    continue;

                var block = _body.Blocks[current];
                var written = LastWritten(block.Operations, variable);
                if (written is { } writes)
                    result.UnionWith(writes.Values);
                if (written is { Definite: true })
                    continue;
                if (block.FlowPredecessors.Count == 0)
                {
                    if (incoming is int value)
                        result.Add(value);
                }
                else
                    foreach (var predecessor in block.FlowPredecessors)
                    {
                        WorkCancellation.Check();
                        pending.Push(predecessor.BlockOrdinal);
                    }
            }

            return result;
        }

        /// <summary>The definite value written immediately before a reference read, across operations that cannot change storage.
        /// NumericOrigin and Term retain its numeric fact without removing the read itself. WrittenThrough owns the variable identity,
        /// as it does for points-to propagation; a weak write or any intervening effect leaves the read's numeric value unknown.</summary>
        /// <param name="load">The load whose numeric value is considered.</param>
        private int? ForwardedReferenceValue(IrLoadReferenceOperation load)
        {
            var variables = WrittenVariables(load.AddressValue);
            if (variables.Count != 1 || !BlockOf.TryGetValue(load.Id, out var block))
                return null;
            foreach (var operation in _body.Blocks[block].Operations.TakeWhile(operation => operation.Id != load.Id).Reverse())
            {
                WorkCancellation.Check();
                var writes = WrittenThrough(operation, variables.Single()).ToArray();
                if (writes is [{ Value: var value, Definite: true }])
                    return value;
                if (writes.Length != 0 || operation is not (IrAssignOperation or IrComputeOperation or IrConvertOperation or
                    IrLoadFieldOperation or IrLoadElementOperation or IrLoadReferenceOperation or IrAddressFieldOperation or IrAddressElementOperation))
                    return null;
            }
            return null;
        }

        /// <summary>The IR values written into a variable, directly or through an alias, that may reach a load through its reference: the last write
        /// before the load in its block, or what each flow predecessor leaves at its end (<see cref="WrittenAtEnd"/>), a loop's back edge
        /// included, for each variable the loaded reference may name. OwnPoints and CopySources use this owner; WrittenAtEnd
        /// also supplies outgoing parameter transfers. A possible write joins what was there before it; a definite
        /// write kills earlier writes. A write through the parameter is no version of it
        /// (the lowering's <c>SsaPlan.DefinesVersion</c>), so the load finds what it reads in the writes themselves, whatever separates
        /// them: a branch join, a call, a loop. The answer depends on the body alone and is worked out once per load.</summary>
        /// <param name="load">The load through a reference.</param>
        private HashSet<int> WrittenBefore(IrLoadReferenceOperation load)
        {
            if (_writtenBefore.TryGetValue(load.Id, out var known))
                return known;
            var written = new HashSet<int>();
            if (BlockOf.TryGetValue(load.Id, out var ordinalOfBlock))
            {
                var block = _body.Blocks[ordinalOfBlock];
                foreach (var variable in WrittenVariables(load.AddressValue))
                {
                    WorkCancellation.Check();
                    var inBlock = LastWritten(block.Operations.TakeWhile(operation => operation.Id != load.Id), variable);
                    if (inBlock is { } writes)
                        written.UnionWith(writes.Values);
                    if (inBlock is not { Definite: true })
                    {
                        var incoming = variable.SymbolKey is { } key
                            ? _body.Parameters.FirstOrDefault(parameter => parameter.RefKind == IrRefKind.None &&
                                                                           _values[parameter.Value].SymbolKey == key)?.Value
                            : null;
                        if (block.FlowPredecessors.Count == 0 && incoming is int value)
                            written.Add(value);
                        foreach (var predecessor in block.FlowPredecessors)
                        {
                            WorkCancellation.Check();
                            written.UnionWith(WrittenAtEnd(predecessor.BlockOrdinal, variable, incoming));
                        }
                    }
                }
            }

            _writtenBefore.Add(load.Id, written);
            return written;
        }

        /// <summary>What <see cref="WrittenBefore"/> found for each load, by the load's id.</summary>
        private readonly Dictionary<int, HashSet<int>> _writtenBefore = [];

        /// <summary>The values the last write into a variable among a block's operations may leave there, directly or through an alias, null
        /// where they write none. One call is one write, whichever of its arguments it is handed the reference by; the stores of its outputs
        /// through the reference that follow it (an opaque call's <c>out</c> arguments) are that write again. A reference that may name other
        /// storage makes a weak update: its values join earlier writes, and flow predecessors still contribute unless a definite write
        /// killed them. Both <see cref="WrittenBefore"/> and <see cref="WrittenAtEnd"/> use this answer.</summary>
        /// <param name="operations">The block's operations, or those before a point in it.</param>
        /// <param name="variable">The variable whose storage is read or written.</param>
        private (HashSet<int> Values, bool Definite)? LastWritten(IEnumerable<IrOperation> operations, WrittenVariable variable)
        {
            HashSet<int>? last = null;
            var definite = false;
            IrCallOperation? lastCall = null;
            foreach (var operation in operations)
            {
                WorkCancellation.Check();
                var written = WrittenThrough(operation, variable).ToArray();
                if (written.Length == 0 ||
                    operation is IrStoreReferenceOperation store && lastCall is not null && lastCall.RefResults.Values.Contains(store.Value))
                {
                    continue;
                }
                last ??= [];
                if (written.Any(write => write.Definite))
                {
                    last.Clear();
                    definite = true;
                }
                last.UnionWith(written.Select(write => write.Value));
                lastCall = operation as IrCallOperation;
            }
            return last is null ? null : (last, definite);
        }

        /// <summary>The values an operation writes into a variable, directly or through a reference: what a store through a reference naming
        /// that parameter among any other locations stores, and what a call handed such a reference by <c>ref</c> or <c>out</c> writes
        /// there. The update is definite only where the reference names that parameter alone; otherwise it is weak.</summary>
        /// <param name="operation">The operation.</param>
        /// <param name="variable">The variable whose storage is read or written.</param>
        private IEnumerable<(int Value, bool Definite)> WrittenThrough(IrOperation operation, WrittenVariable variable)
        {
            IEnumerable<(int Value, bool Definite)> Write(int address, int value)
            {
                var references = References(address);
                var variables = WrittenVariables(address);
                return variables.Contains(variable)
                    ? [(value, references.Count + variables.Count(candidate => candidate.SymbolKey is not null) == 1)] : [];
            }
            return operation switch
            {
                IrAssignOperation assign when variable.SymbolKey is { } key && !_values[assign.TargetValue].IsReference &&
                                              _values[assign.TargetValue].SymbolKey == key => [(assign.SourceValue, true)],
                IrStoreReferenceOperation store => Write(store.AddressValue, store.Value),
                IrCallOperation call => call.RefResults.SelectMany(pair => call.ArgumentAt(pair.Key) is int argument ? Write(argument, pair.Value) : []),
                _ => []
            };
        }

        private IEnumerable<string> VariableKeys() =>
            _body.Values.Where(value => value.Kind is IrValueKind.Local or IrValueKind.Parameter)
                 .Select(value => value.SymbolKey)
                 .OfType<string>()
                 .Distinct(StringComparer.Ordinal);

        private HashSet<AbstractValue> VariablePoints(string key) =>
            Versions(key).SelectMany(value => _points[value.Id]).ToHashSet();

        private HashSet<ValueDependency> VariableDependencies(string key) =>
            Versions(key).SelectMany(value => _dependencies[value.Id]).ToHashSet();

        /// <summary>The values of a symbol key, the versions of one variable, in the order of the body's values.</summary>
        /// <param name="key">The symbol key of the variable.</param>
        private IReadOnlyList<IrValue> Versions(string key)
        {
            if (_versions is null)
            {
                var versions = new Dictionary<string, List<IrValue>>(StringComparer.Ordinal);
                foreach (var value in _body.Values)
                {
                    WorkCancellation.Check();
                    if (value.SymbolKey is not { } symbol)
                        continue;
                    if (!versions.TryGetValue(symbol, out var values))
                        versions[symbol] = values = [];
                    values.Add(value);
                }

                _versions = versions;
            }

            return _versions.TryGetValue(key, out var found) ? found : [];
        }

        private HashSet<AbstractValue> Points(int? value) => value is int id ? _points[id] : [];

        private HashSet<ValueDependency> Dependencies(int value) => _dependencies[value];

        /// <summary>The load whose own value a compare-and-swap checks the cell against, null where it checks anything else. It
        /// is the value that must match, not the reads it was computed from: <c>old</c> is the value the sequence observed and
        /// <c>old + 2</c> is a value nobody observed, however plainly it depends on <c>old</c> (R1).</summary>
        /// <param name="atomic">The atomic marks of the body, by the operation each makes atomic.</param>
        /// <param name="operationId">The id of the store whose comparand is sought.</param>
        private int? Comparand(IReadOnlyDictionary<int, IrAtomicOperation> atomic, int operationId)
        {
            if (!atomic.TryGetValue(operationId, out var mark) || mark.ComparandValue is not { } comparand)
                return null;

            var origin = Origin(comparand);
            return Definition(origin) switch
            {
                IrLoadFieldOperation load when load.ResultValue == origin => load.Id,
                IrLoadElementOperation element when element.ResultValue == origin => element.Id,
                _ => null
            };
        }

        private CreationSite Site(IrCreateDelegateOperation create) =>
            new(_body.BodyId, create.Id, _values[create.ResultValue].Type, create.SiteOrdinal);

        private static string Target(IrCreateDelegateOperation create) =>
            create.TargetBodyId ?? create.TargetMethodId ?? create.TargetMethod ?? "?";
    }
}
