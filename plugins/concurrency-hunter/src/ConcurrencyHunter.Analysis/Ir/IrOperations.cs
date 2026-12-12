using System.Diagnostics;

namespace ConcurrencyHunter.Ir;

public abstract record IrOperation(int Id, IrProvenance Provenance)
{
    public abstract IReadOnlyList<int> DefinedValues { get; }
    public abstract IReadOnlyList<int> Operands { get; }
}

public sealed record IrAssignOperation(int Id, int TargetValue, int SourceValue, IrProvenance Provenance)
    : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [TargetValue];
    public override IReadOnlyList<int> Operands => [SourceValue];
}

public sealed record IrPhiOperation(int Id, int TargetValue, IReadOnlyList<IrPhiInput> Inputs,
                                    IrProvenance Provenance) : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [TargetValue];
    public override IReadOnlyList<int> Operands => Inputs.Select(input => input.Value).ToArray();
}

/// <summary><see cref="SiteOrdinal"/> is the 1-based source order of this <c>new</c> among those of the same created type in
/// the containing member, initializers and nested functions included; 0 when unknown.</summary>
/// <param name="Id">The operation's identity in its body.</param>
/// <param name="ResultValue">The value receiving the new object.</param>
/// <param name="AllocatedType">The created type's display name.</param>
/// <param name="Provenance">The source location and lowering evidence.</param>
public sealed record IrAllocateOperation(int Id, int ResultValue, string AllocatedType,
                                         IrProvenance Provenance) : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [ResultValue];
    public override IReadOnlyList<int> Operands => [];
    public string? AllocatedTypeKey { get; init; }

    /// <summary>The created type (ADR 0046), whose display name is <see cref="AllocatedType"/> and whose key is
    /// <see cref="AllocatedTypeKey"/>. Null where they are <c>?</c> and null.</summary>
    public TypeRef? AllocatedTypeRef { get; init; }

    public int SiteOrdinal { get; init; }

    /// <summary>The count a synchronization primitive was constructed with, when it is a constant: a <c>SemaphoreSlim</c> excludes
    /// only at one (TD-083). Null for every other allocation and for a count that is not constant.</summary>
    public int? SynchronizationCapacity { get; init; }

    /// <summary>How the collection this <c>new</c> creates compares the keys of its cells, read from the comparer it is given
    /// (ADR 0010). Null for every other allocation.</summary>
    public IrKeyEquality? KeyEquality { get; init; }
}

/// <summary>A boxing of a struct (<see cref="StructStorage"/>): a new object of the struct's type holding a copy of the value, read
/// whole where it is taken. A <c>Nullable</c> boxes as C# boxes it: an empty one gives <c>null</c> and no object, a full one an
/// object of the struct it holds, never of <c>Nullable</c>. <see cref="SiteOrdinal"/> numbers the boxings of one struct type in the
/// containing member as <see cref="IrAllocateOperation.SiteOrdinal"/> numbers allocations.</summary>
/// <param name="Id">The operation's identity in its body.</param>
/// <param name="ResultValue">The value receiving the box.</param>
/// <param name="OperandValue">The struct value boxed.</param>
/// <param name="BoxedTypeKey">The type key of the struct the box holds.</param>
/// <param name="Provenance">The source location and lowering evidence.</param>
public sealed record IrBoxOperation(int Id, int ResultValue, int OperandValue, string BoxedTypeKey, IrProvenance Provenance)
    : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [ResultValue];
    public override IReadOnlyList<int> Operands => [OperandValue];
    public int SiteOrdinal { get; init; }
}

public sealed record IrLoadFieldOperation(int Id, int ResultValue, int? ReceiverValue, IrFieldRef Field,
                                          IrProvenance Provenance) : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [ResultValue];
    public override IReadOnlyList<int> Operands => ReceiverValue is int receiver ? [receiver] : [];
}

public sealed record IrStoreFieldOperation(int Id, int? ReceiverValue, IrFieldRef Field, int Value,
                                           int? ReadModifyWriteOf, IrProvenance Provenance)
    : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [];
    public override IReadOnlyList<int> Operands => ReceiverValue is int receiver ? [receiver, Value] : [Value];
}

/// <summary>The address of a field or element. Taking the address does not read or write its storage.</summary>
/// <param name="Id">The operation's identity in its body.</param>
/// <param name="ResultValue">The value receiving the address.</param>
/// <param name="ReceiverValue">The object whose field is addressed, null for a static field.</param>
/// <param name="Field">The field addressed.</param>
/// <param name="Provenance">The source location and lowering evidence.</param>
public sealed record IrAddressFieldOperation(int Id, int ResultValue, int? ReceiverValue, IrFieldRef Field,
                                             IrProvenance Provenance) : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [ResultValue];
    public override IReadOnlyList<int> Operands => ReceiverValue is int receiver ? [receiver] : [];
}

public sealed record IrAddressElementOperation(int Id, int ResultValue, int ReceiverValue, IReadOnlyList<int> IndexValues,
                                               IrProvenance Provenance) : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [ResultValue];
    public override IReadOnlyList<int> Operands => [ReceiverValue, .. IndexValues];
    public bool NamesOneCell { get; init; } = true;
}

public sealed record IrLoadReferenceOperation(int Id, int ResultValue, int AddressValue, IrProvenance Provenance)
    : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [ResultValue];
    public override IReadOnlyList<int> Operands => [AddressValue];
}

public sealed record IrStoreReferenceOperation(int Id, int AddressValue, int Value, int? ReadModifyWriteOf,
                                               IrProvenance Provenance) : IrOperation(Id, Provenance)
{
    /// <summary>Whether the store is a call's <c>out</c> or <c>ref</c> output that no body the run has makes: an opaque member's, or what
    /// a library model says it outputs. Struct storage it writes may hold a value whatever the stored value holds (R9).</summary>
    public bool IsUnseenOutput { get; init; }

    public override IReadOnlyList<int> DefinedValues => [];
    public override IReadOnlyList<int> Operands => [AddressValue, Value];
}

/// <summary>
/// The types whose element and slice semantics the analysis knows: an index names the cell that many places along, and a slice
/// starts at the offset it names. Every other type has to prove it — a ref-returning indexer of a foreign type may hand back one
/// cell for every index, and a <c>Slice</c> of one may ignore the offset altogether — so its cells are unknown rather than
/// numbered (TD-043). A type of the compilation under analysis is never one of these, however it is named.
/// </summary>
public static class SpanTypes
{
    private static readonly HashSet<string> Known =
        new(["System.Span", "System.ReadOnlySpan", "System.Memory", "System.ReadOnlyMemory", "System.MemoryExtensions"],
            StringComparer.Ordinal);

    /// <summary>Whether the type named here is one of them. The name may be a metadata name or a display name, with or without
    /// its type arguments (<c>System.Span`1</c>, <c>System.Span&lt;int&gt;</c>), so that one set decides for the frontend and for
    /// the summaries alike.</summary>
    /// <param name="type">The type name to check, or null.</param>
    public static bool Names(string? type)
    {
        if (type is null)
            return false;
        var generic = type.IndexOfAny(['`', '<']);
        return Known.Contains(generic < 0 ? type : type[..generic]);
    }
}

public sealed record IrLoadElementOperation(int Id, int ResultValue, int ReceiverValue,
                                            IReadOnlyList<int> IndexValues, IrProvenance Provenance)
    : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [ResultValue];
    public override IReadOnlyList<int> Operands => [ReceiverValue, .. IndexValues];

    /// <inheritdoc cref="IrStoreElementOperation.NamesOneCell"/>
    public bool NamesOneCell { get; init; } = true;
}

public sealed record IrStoreElementOperation(int Id, int ReceiverValue, IReadOnlyList<int> IndexValues,
                                             int Value, IrProvenance Provenance) : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [];
    public override IReadOnlyList<int> Operands => [ReceiverValue, .. IndexValues, Value];

    /// <summary>Whether each index names one cell of the receiver's storage, which an array does and which is proven of the types
    /// <see cref="SpanTypes"/> knows. A foreign type's ref-returning indexer is storage of its receiver all the same, but which
    /// cell it names is unknown (TD-043).</summary>
    public bool NamesOneCell { get; init; } = true;
}

/// <summary><see cref="ArgumentParameterOrdinals"/> names the target parameter of each of <see cref="ArgumentValues"/>;
/// <see cref="RefResults"/> maps the ordinal of a <c>ref</c> or <c>out</c> parameter to the new version of the local or
/// parameter passed there. <see cref="TargetMethodId"/> is the body id of the target's original definition, and the type
/// keys name the target as constructed at the call; all three are null or empty for a local function.</summary>
/// <param name="Id">The operation's identity in its body.</param>
/// <param name="ResultValue">The value receiving the call's result, when present.</param>
/// <param name="CallKind">The dispatch kind of the call.</param>
/// <param name="Method">The called member's display name.</param>
/// <param name="ReceiverValue">The receiver value, for an instance call.</param>
/// <param name="ArgumentValues">The arguments in evaluation order.</param>
/// <param name="Provenance">The source location and lowering evidence.</param>
public sealed record IrCallOperation(int Id, int? ResultValue, IrCallKind CallKind, string Method,
                                     int? ReceiverValue, IReadOnlyList<int> ArgumentValues,
                                     IrProvenance Provenance) : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => ResultValue is int result
        ? [result, .. RefResults.OrderBy(pair => pair.Key).Select(pair => pair.Value).Distinct()]
        : RefResults.OrderBy(pair => pair.Key).Select(pair => pair.Value).Distinct().ToArray();
    public override IReadOnlyList<int> Operands => ReceiverValue is int receiver
        ? [receiver, .. ArgumentValues]
        : ArgumentValues;
    public IReadOnlyList<int> ArgumentParameterOrdinals { get; init; } = [];
    public IReadOnlyDictionary<int, int> RefResults { get; init; } = new Dictionary<int, int>();

    /// <summary>
    /// The value bound to the parameter with this ordinal, null where the call passes none. This is the only way to read an
    /// argument of a recognized member: a named argument may be written in any order, so the value standing first in the call
    /// is whichever parameter the caller chose to name first, and reading by position names a different parameter for every
    /// caller who writes them differently.
    /// </summary>
    /// <param name="ordinal">The parameter's ordinal.</param>
    public int? ArgumentAt(int ordinal)
    {
        for (var position = 0; position < ArgumentValues.Count; position++)
        {
            WorkCancellation.Check();
            // A call the lowering recorded no ordinals for passed them in parameter order, which is what position means there.
            var bound = position < ArgumentParameterOrdinals.Count ? ArgumentParameterOrdinals[position] : position;
            if (bound == ordinal)
                return ArgumentValues[position];
        }

        return null;
    }

    /// <summary>The value bound to the last parameter this call passes one for, null where it passes none. "Last" is a fact
    /// about the parameters, not about the order the caller wrote them in.</summary>
    public int? LastArgument()
    {
        int? last = null;
        var highest = -1;
        for (var position = 0; position < ArgumentValues.Count; position++)
        {
            WorkCancellation.Check();
            var bound = position < ArgumentParameterOrdinals.Count ? ArgumentParameterOrdinals[position] : position;
            if (bound > highest)
                (highest, last) = (bound, ArgumentValues[position]);
        }

        return last;
    }

    public string? TargetMethodId { get; init; }
    public string? TargetContainingTypeKey { get; init; }

    /// <summary>The type that declares the target, as constructed at the call (ADR 0046), whose key is
    /// <see cref="TargetContainingTypeKey"/>; null where that is, for a local function.</summary>
    public TypeRef? TargetContainingTypeRef { get; init; }

    public IReadOnlyList<string> TargetMethodTypeArgumentKeys { get; init; } = [];
    public IrServiceCall? ServiceCall { get; init; }

    /// <summary>What the call does to the collection it is a member of, null for every other call (ADR 0010).</summary>
    public IrCollectionCall? Collection { get; init; }

    /// <summary>For a call of an interface member: the member of the table each kind of object implements it with, which is what
    /// the call is on an object of that kind (ADR 0010, amendment of the phase 5b third run). A kind missing here leaves the call
    /// undecided on its objects, as it is on every object for any other call.</summary>
    public IReadOnlyList<IrImplementation> Implementations { get; init; } = [];

    /// <summary>What the library model says about the target, null for a target it does not describe (TD-034a). It
    /// decides only for a call that would otherwise be opaque: one whose dispatch may reach a source body runs that body.</summary>
    public IrLibraryCall? Library { get; init; }

    /// <summary>Whether a recognizer of phases 1-4 already models the target: a member of a type one owns
    /// (<c>LibraryModels.RecognizedTypes</c>) or the creation of a framework slice. Such a call is never an unresolved one
    /// and never a semantic gap (R1).</summary>
    public bool IsRecognized { get; init; }

    /// <summary>For a call of a recognized type, what no recognizer models and the call therefore reaches with an unknown effect all the
    /// same; null where a recognizer models all of it (question 144).</summary>
    public IrUnmodelledEffect? Unmodelled { get; init; }

    /// <summary>The ordinals of the parameters whose argument is an array the call creates in its place, a <c>params</c> array or an
    /// array creation written as the argument: a semantic gap judges such an argument by its elements (R4).</summary>
    public IReadOnlyList<int> CreatedArrayArguments { get; init; } = [];

    /// <summary>The call's result is awaited in the same expression, directly or through <c>ConfigureAwait</c>.</summary>
    public bool IsAwaitedImmediately { get; init; }

    public IrEnumerationRole EnumerationRole { get; init; }
    public int? EnumerationId { get; init; }

    /// <summary>Whether the call reads <c>IGrouping&lt;TKey, TElement&gt;.Key</c>: on a grouping a known call made, what its model says
    /// the key is (R5).</summary>
    public bool IsGroupingKey { get; init; }

    /// <summary>For a call of CoreLib's default-comparer factory with a <c>typeof</c> argument, the comparer it makes, which the heap makes
    /// in its place wherever the type is closed (<see cref="ConcurrencyHunter.CallGraph.DefaultComparers"/>); null for every other call.</summary>
    public IrDefaultComparer? DefaultComparer { get; init; }
}

/// <summary>Which of CoreLib's two default comparers a factory makes: the one <c>Comparer&lt;T&gt;.Default</c> holds, or the one
/// <c>EqualityComparer&lt;T&gt;.Default</c> holds.</summary>
public enum IrComparerKind
{
    Ordering,
    Equality
}

/// <summary>A call of <c>ComparerHelpers.CreateDefaultComparer(typeof(X))</c> or <c>CreateDefaultEqualityComparer(typeof(X))</c>: the kind
/// of comparer and the type X as the calling body names it, possibly a type parameter.</summary>
/// <param name="Kind">The comparer the factory makes.</param>
/// <param name="TypeKey">The type the <c>typeof</c> names, in the calling body's own type parameters.</param>
public sealed record IrDefaultComparer(IrComparerKind Kind, string TypeKey);

public enum IrEnumerationRole
{
    None,
    GetEnumerator,
    MoveNext,
    Current,
    Dispose
}

/// <summary>What a member of a modelled collection does to the collection's two resources (ADR 0010): its structure, which is the
/// collection's own path, and the storage of its cells. <see cref="KeyArgument"/> is the ordinal of the argument naming the one
/// cell the member touches; without it a member that touches cells touches all of them. <see cref="IsAtomic"/> is the
/// collection's own guarantee: a thread-safe collection performs each of its members atomically on both resources.</summary>
/// <param name="Member">The collection member called.</param>
/// <param name="Structure">What the member does to the collection's structure.</param>
/// <param name="Element">What the member does to the storage of its cells.</param>
/// <param name="KeyArgument">The ordinal of the argument naming the one cell the member touches, null when it names none.</param>
/// <param name="IsAtomic">Whether the collection performs the member atomically on both resources.</param>
public sealed record IrCollectionCall(string Member, IrCollectionEffect Structure, IrCollectionEffect Element, int? KeyArgument,
                                      bool IsAtomic)
{
    /// <summary>Whether the member hands out a <c>LinkedListNode&lt;T&gt;</c> of its list: a node is a cell of that list, so what is
    /// done to the node is done to the list the call was made on (ADR 0010, phase 5b).</summary>
    public bool HandsOutCell { get; init; }

    /// <summary>The ordinals of the parameters of this overload that take a delegate, such as the factory of <c>GetOrAdd</c>: what a
    /// factory makes is held, the delegate never is (ADR 0010, phase 5b second run). A value of a delegate type the collection
    /// holds is a type argument of its own, and no such parameter.</summary>
    public IReadOnlyList<int> Factories { get; init; } = [];

    /// <summary>What each factory of <see cref="Factories"/>, in the same order, is handed for each of its parameters: the key, the
    /// value the dictionary holds, or the argument of an overload that takes one (R11).</summary>
    public IReadOnlyList<IReadOnlyList<IrFactoryInput>> FactoryInputs { get; init; } = [];

    /// <summary>The ordinal of the parameter whose argument an overload hands its factories, null where it takes none.</summary>
    public int? FactoryArgument { get; init; }

    /// <summary>The type of the list of its own a member creates and returns, <c>FindAll</c> and <c>ConvertAll</c> of a <c>List</c>
    /// (ADR 0010, phase 5c); null for every other member.</summary>
    public string? ResultTypeKey { get; init; }

    /// <summary>The storage a <c>Keys</c> or <c>Values</c> view of a dictionary hands out, <c>[keys]</c> or <c>[]</c>; null for every
    /// other member. A view of a <c>Dictionary</c> is live and stands for the dictionary; one of a <c>ConcurrentDictionary</c>
    /// (<see cref="IsAtomic"/>) is a snapshot, a collection of its own (ADR 0010, phase 5b second run).</summary>
    public string? View { get; init; }

    /// <summary>The ordinal of the parameter whose collection the member copies, <c>AddRange</c> and a constructor from a collection:
    /// it enumerates that argument and holds what the enumeration yields. Null for every other member and overload.</summary>
    public int? Source { get; init; }

    /// <summary>The ordinal of the parameter whose collection the member enumerates without holding what it yields, a set comparison,
    /// <c>IntersectWith</c> or <c>ExceptWith</c> (ADR 0010, amendment of 2026-10-16). Null for every other member.</summary>
    public int? Enumerated { get; init; }
}

/// <summary>What the unknown effect of a call of a recognized type no recognizer models reaches (question 144): a collection's
/// member sees what the collection holds and its arguments, a member of a task, a thread, a timer or a lock only the arguments that
/// can carry the program's own objects.</summary>
/// <param name="Receiver">Whether the effect reaches what the receiver holds.</param>
/// <param name="Arguments">The ordinals of the parameters whose argument the effect reaches.</param>
public sealed record IrUnmodelledEffect(bool Receiver, IReadOnlyList<int> Arguments);

/// <summary>What an interface call is on an object of one kind (<c>CollectionObjects</c>): the member of the table
/// that kind implements it with, an explicit implementation taken as the public member it stands for, or, for an array, what the same
/// code does to the array directly. A member that touches nothing is decided all the same: an array's <c>Count</c>, or a member it
/// refuses by throwing. <see cref="ViewType"/> is the type of the view a <c>Keys</c> or <c>Values</c> member hands out.</summary>
/// <param name="Kind">The receiver kind the implementation applies to.</param>
/// <param name="Member">The direct collection or array member.</param>
public sealed record IrImplementation(string Kind, IrCollectionCall Member)
{
    /// <summary>The scoped model of the direct array member, including an explicit project refusal; null for a table member.</summary>
    public IrLibraryCall? Library { get; init; }

    /// <summary>The declaring type of the direct library member.</summary>
    public string? DeclaringTypeKey { get; init; }

    /// <summary>The direct static member's array parameter supplied by the interface receiver; null for an instance member.</summary>
    public int? ReceiverParameterOrdinal { get; init; }

    public string? ViewType { get; init; }

    /// <summary>Whether the interface member takes a dictionary's entry as one pair where the member it is takes the key and the value
    /// apart, as <c>ICollection&lt;KeyValuePair&lt;TKey, TValue&gt;&gt;.Add</c> is <c>Add(key, value)</c>: the argument it is handed is that
    /// pair, whatever type the call declares it as.</summary>
    public bool TakesPair { get; init; }
}

/// <summary>What a delegate a member of the table takes is handed for one of its parameters (R11): the key, what the element storage
/// holds, or the overload's argument.</summary>
public enum IrFactoryInput
{
    Key,
    Held,
    Argument
}

/// <summary>A member the library model describes (TD-034a): its documentation id, whether the assembly it was found in
/// is inside the library model's version range, and its effects on its arguments. Out of range the call stays opaque and is counted
/// apart.</summary>
public enum IrModelLayer { BuiltIn, Project, Generated }

public sealed record IrLibraryCall(string MemberId, bool InRange, IReadOnlyList<IrLibraryEffect> Effects,
                                   IrModelLayer Layer = IrModelLayer.BuiltIn, bool DeclaredOpaque = false)
{
    public const int RECEIVER = -1;
    public const int RESULT = -2;

    public IReadOnlyDictionary<int, IReadOnlyList<IrModelValue>> Keeps { get; init; } = new Dictionary<int, IReadOnlyList<IrModelValue>>();
    public IReadOnlyDictionary<int, string> KeeperTypeKeys { get; init; } = new Dictionary<int, string>();

    public IReadOnlyDictionary<int, IReadOnlyList<IrModelValue>> Stores { get; init; } = new Dictionary<int, IReadOnlyList<IrModelValue>>();
    public IReadOnlyDictionary<int, IrLibraryResult> Outputs { get; init; } = new Dictionary<int, IrLibraryResult>();
    public IReadOnlyDictionary<int, string> OutputTypeKeys { get; init; } = new Dictionary<int, string>();
    /// <summary>Where each delegate the call receives runs and what it is handed (ADR 0012).</summary>
    public IReadOnlyList<IrLibraryFate> Fates { get; init; } = [];

    /// <summary>The members of the user's objects the call runs where it stands: their equality, hash and ordering members.</summary>
    public IReadOnlyList<IrModelCall> Calls { get; init; } = [];

    /// <summary>What the call returns, null where the model says nothing: the result is then linked to nothing.</summary>
    public IrLibraryResult? Result { get; init; }

    /// <summary>The type key of what the call returns: the type of a new collection a <c>collection(…)</c> or <c>dictionary(…)</c>
    /// result creates. Under <c>task(…)</c> it is the type of what the innermost task completes with, the result's leaf; for a holder of
    /// the result on a task member, the innermost type the member returns.</summary>
    public string? ResultTypeKey { get; init; }

    /// <summary>How many <c>Task&lt;…&gt;</c> or <c>ValueTask&lt;…&gt;</c> levels stand around what the member returns: the tasks
    /// a holder of the result stands inside.</summary>
    public int ReturnTaskDepth { get; init; }

    /// <summary>Whether the member returns a Task or ValueTask, including the non-generic forms.</summary>
    public bool ReturnsTask { get; init; }

    /// <summary>Whether the curated record makes the call's own task, with or without a model result.</summary>
    public bool CreatesCallTask => InRange && !DeclaredOpaque && ReturnsTask && Layer is IrModelLayer.BuiltIn or IrModelLayer.Project &&
                                   Fates.Any(fate => fate is { Kind: IrFateKind.InvokeNow, Runs: RunRelation.SequentialAwaited });

    /// <summary>The ordinals of the parameters whose argument the model names the elements of in its inputs or its result, outside a
    /// <c>sequence(…)</c> a value builds: the call enumerates each once (R3). What a built sequence names the elements of, that sequence
    /// enumerates where it is enumerated (R5).</summary>
    public IEnumerable<int> EnumeratedArguments()
    {
        WorkCancellation.Check();
        return EnumeratedArguments(Values());
    }

    /// <summary>The argument ordinals enumerated once at the selected moment, including the receiver ordinal.</summary>
    /// <param name="deferred">Whether the enumerations belong to the sequence result instead of the call.</param>
    public IEnumerable<int> EnumeratedArguments(bool deferred) =>
        Enumerations(deferred).Select(Ordinal).Where(ordinal => ordinal is not null).Select(ordinal => ordinal!.Value).Distinct();

    /// <summary>The ordinals of the parameters whose argument the model names the elements of anywhere, a built sequence included: the
    /// call enumerates each or keeps it for a sequence that will.</summary>
    public IEnumerable<int> NamedArguments() => Values().SelectMany(value => Enumerated(value, intoSequences: true))
                                                        .Select(value => value is IrModelCompletion completion ? CompletedOrdinal(completion) : Ordinal(value))
                                                        .Where(ordinal => ordinal is not null).Select(ordinal => ordinal!.Value).Distinct();

    /// <summary>The completions enumerated once at the selected moment: what the tasks each names complete with is enumerated there, as
    /// the argument <c>elements(…)</c> names directly is (R2).</summary>
    /// <param name="deferred">Whether the enumerations belong to the sequence result instead of the call.</param>
    public IEnumerable<IrModelCompletion> EnumeratedCompletions(bool deferred) => Enumerations(deferred).OfType<IrModelCompletion>().Distinct();

    /// <summary>The completions <paramref name="values"/> name the elements of, outside a built sequence.</summary>
    /// <param name="values">The model values that name the enumerated completions.</param>
    public static IEnumerable<IrModelCompletion> EnumeratedCompletions(IEnumerable<IrModelValue> values) =>
        values.SelectMany(value => Enumerated(value, intoSequences: false)).OfType<IrModelCompletion>().Distinct();

    /// <summary>The value a completion's tasks come from under every nested <c>completion(…)</c>, and how many completions stand
    /// around it.</summary>
    /// <param name="completion">The completion.</param>
    public static (IrModelValue Source, int Depth) CompletedSource(IrModelCompletion completion)
    {
        var depth = 1;
        var source = completion.Source;
        for (; source is IrModelCompletion inner; depth++)
        {
            WorkCancellation.Check();
            source = inner.Source;
        }
        return (source, depth);
    }

    /// <summary>Whether a value reaches what it names from the call's own values, an argument, the receiver or a keeper, through any
    /// <c>elements(…)</c> and <c>completion(…)</c>: the call's effects enumerate such a completion's values; the heap enumerates any other,
    /// what a delegate gives back among them (R2).</summary>
    /// <param name="value">The model value.</param>
    public static bool ReachesCallValues(IrModelValue value) => Root(value) is IrModelArgument or IrModelThis or IrModelKept;

    /// <summary>The value a value reaches what it names from, under every <c>elements(…)</c> and <c>completion(…)</c>.</summary>
    /// <param name="value">The model value.</param>
    private static IrModelValue Root(IrModelValue value)
    {
        WorkCancellation.Check();
        return value switch
        {
            IrModelElements elements => Root(elements.Source),
            IrModelCompletion completion => Root(completion.Source),
            _ => value
        };
    }

    /// <summary>The values holding the tasks a completion reaches through <c>elements(…)</c>: enumerating the completion values enumerates
    /// each, as its synchronous twin <c>elements(…)</c> of it does (R2).</summary>
    /// <param name="completion">The completion.</param>
    public static IEnumerable<IrModelValue> CompletionHolders(IrModelCompletion completion)
    {
        for (var inner = completion.Source; inner is IrModelElements or IrModelCompletion;
             inner = inner is IrModelElements elements ? elements.Source : ((IrModelCompletion)inner).Source)
        {
            WorkCancellation.Check();
            if (inner is IrModelElements { Source: var holder })
                yield return holder;
        }
    }

    private static int? CompletedOrdinal(IrModelCompletion completion) => Root(completion) switch
    {
        IrModelArgument argument => argument.ParameterOrdinal,
        IrModelThis => RECEIVER,
        _ => null
    };

    /// <summary>The ordinals of the delegate parameters whose returns the model names the elements of, outside a built sequence.</summary>
    public IEnumerable<int> EnumeratedReturns()
    {
        WorkCancellation.Check();
        return EnumeratedReturns(Values());
    }

    /// <summary>The delegate-return ordinals enumerated once at the selected moment.</summary>
    /// <param name="deferred">Whether the enumerations belong to the sequence result instead of the call.</param>
    public IEnumerable<int> EnumeratedReturns(bool deferred) => Enumerations(deferred).OfType<IrModelReturns>().Select(value => value.ParameterOrdinal).Distinct();

    /// <summary>The ordinals of the parameters whose argument <paramref name="values"/> name the elements of, outside a built sequence.</summary>
    /// <param name="values">The model values that name the enumerated arguments.</param>
    public static IEnumerable<int> EnumeratedArguments(IEnumerable<IrModelValue> values) =>
        values.SelectMany(value => Enumerated(value, intoSequences: false)).Select(Ordinal).Where(ordinal => ordinal is not null).Select(ordinal => ordinal!.Value).Distinct();

    /// <summary>The ordinals of the delegate parameters whose returns <paramref name="values"/> name the elements of, outside a built
    /// sequence.</summary>
    /// <param name="values">The model values that name the enumerated returns.</param>
    public static IEnumerable<int> EnumeratedReturns(IEnumerable<IrModelValue> values) =>
        values.SelectMany(value => Enumerated(value, intoSequences: false)).OfType<IrModelReturns>().Select(returned => returned.ParameterOrdinal).Distinct();

    public IEnumerable<IrModelValue> Values() => Fates.SelectMany(fate => fate.Inputs).SelectMany(input => input)
                                                      .Concat(Result?.Leaf.Values ?? []).Concat(Stores.Values.SelectMany(values => values))
                                                      .Concat(Outputs.Values.SelectMany(output => output.Values)).Concat(Keeps.Values.SelectMany(values => values))
                                                      .Concat(CallValues());

    private IEnumerable<IrModelValue> CallValues() => Calls.SelectMany(call => call.Inputs.SelectMany(input => input).Prepend(call.On));

    /// <summary>The kept sources enumerated once at the selected moment.</summary>
    /// <param name="deferred">Whether the sources belong to the result sequence's enumeration.</param>
    public IEnumerable<IrModelKept> EnumeratedKeepers(bool deferred) => Enumerations(deferred).OfType<IrModelKept>().Distinct();

    /// <summary>The kept sources named by these values outside a nested sequence.</summary>
    /// <param name="values">The values that enumerate sources.</param>
    public static IEnumerable<IrModelKept> EnumeratedKeepers(IEnumerable<IrModelValue> values) =>
        values.SelectMany(value => Enumerated(value, intoSequences: false)).OfType<IrModelKept>().Distinct();

    private IEnumerable<IrModelValue> Enumerations(bool deferred) =>
        Fates.Where(fate => (Result?.Leaf.Kind == IrResultKind.Sequence && fate.Kind == IrFateKind.Iterator) == deferred)
             .SelectMany(fate => fate.Inputs.SelectMany(input => input).SelectMany(value => Enumerated(value, intoSequences: fate.Kind == IrFateKind.InvokeNow)))
             .Concat((Result?.Leaf.Kind == IrResultKind.Sequence) == deferred ? (Result?.Leaf.Values ?? []).SelectMany(value => Enumerated(value, intoSequences: false)) : [])
             .Concat(deferred ? [] : Keeps.Values.SelectMany(values => values).SelectMany(value => Enumerated(value, intoSequences: true)))
             .Concat(deferred ? [] : Stores.Values.SelectMany(values => values).SelectMany(value => Enumerated(value, intoSequences: true)))
             .Concat(deferred ? [] : CallValues().SelectMany(value => Enumerated(value, intoSequences: true)))
             .Concat(deferred ? [] : Outputs.Values.Where(output => output.Kind != IrResultKind.Sequence)
                                           .SelectMany(output => output.Values).SelectMany(value => Enumerated(value, intoSequences: true)));

    private static int? Ordinal(IrModelValue value) => value switch
    {
        IrModelArgument argument => argument.ParameterOrdinal,
        IrModelThis => RECEIVER,
        IrModelReturns or IrModelKept or IrModelNew or IrModelCompletion => null,
        _ => throw new UnreachableException($"Unexpected enumerated value kind {value.GetType().Name}.")
    };

    /// <summary>The arguments, delegate returns and completions a value names the elements of. A grouping holds its values from the moment it is built;
    /// a built sequence yields its own only where it is enumerated, which the elements of it are.</summary>
    /// <param name="value">The model value to inspect.</param>
    /// <param name="intoSequences">Whether nested sequence values belong to this enumeration moment.</param>
    private static IEnumerable<IrModelValue> Enumerated(IrModelValue value, bool intoSequences)
    {
        WorkCancellation.Check();
        return value switch
        {
            IrModelElements { Source: IrModelArgument or IrModelReturns or IrModelThis or IrModelKept or IrModelCompletion } elements => [elements.Source],
            IrModelElements { Source: IrModelSequence sequence } => sequence.Values.SelectMany(item => Enumerated(item, intoSequences)),
            IrModelElements elements => Enumerated(elements.Source, intoSequences),
            IrModelSequence sequence when intoSequences => sequence.Values.SelectMany(item => Enumerated(item, intoSequences)),
            IrModelGrouping grouping => Enumerated(grouping.Key, intoSequences).Concat(Enumerated(grouping.Values, intoSequences)),
            IrModelSequence or IrModelArgument or IrModelReturns or IrModelHolderArgument or IrModelThis or IrModelKept or IrModelNew or IrModelCompletion => [],
            _ => throw new UnreachableException($"Unknown value kind {value.GetType().Name}.")
        };
    }
}

public enum IrFateKind { InvokeNow, Iterator, Holder, Startup, UnknownExecution, NotRun }

public enum IrHolderKind { Result, This }

/// <summary>How the runs of a delegate relate to one another and to the call that invokes them.</summary>
public enum RunRelation { Concurrent, Sequential, SequentialAwaited }

/// <summary>The fate of the delegate bound to the parameter with <see cref="ParameterOrdinal"/>: one input list per parameter of its
/// <c>Invoke</c>, each the values that parameter is handed, possibly none.</summary>
/// <param name="ParameterOrdinal">The ordinal of the parameter the delegate is bound to.</param>
/// <param name="Kind">Where the delegate runs.</param>
/// <param name="Holder">What holds the delegate for a <see cref="IrFateKind.Holder"/> fate, otherwise null.</param>
/// <param name="Inputs">The values each parameter of the delegate's <c>Invoke</c> is handed.</param>
/// <param name="Runs">The relation between the delegate's runs.</param>
public sealed record IrLibraryFate(int ParameterOrdinal, IrFateKind Kind, IrHolderKind? Holder, IReadOnlyList<IReadOnlyList<IrModelValue>> Inputs,
                                   RunRelation Runs = RunRelation.Concurrent);

/// <summary>A member a known call runs on the objects <see cref="On"/> names, in the caller's execution: each method of
/// <see cref="MethodIds"/>, dispatched on those objects, runs where a source type implements it, its parameters handed the values of
/// <see cref="Inputs"/>; a type with no such implementation runs nothing the analysis has, which the call's deep read stands for.</summary>
/// <param name="MethodIds">The framework members the call runs: an object's or a comparer's member of one name and parameter count.</param>
/// <param name="On">The objects whose member runs.</param>
/// <param name="Inputs">The values each parameter of the member is handed.</param>
public sealed record IrModelCall(IReadOnlyList<string> MethodIds, IrModelValue On, IReadOnlyList<IReadOnlyList<IrModelValue>> Inputs);

/// <summary>A value of a library model, with the parameters it names by ordinal: a set of objects a delegate is handed or the call
/// returns.</summary>
public abstract record IrModelValue;

/// <summary>A fresh object of <see cref="TypeKey"/> made for one run of a modelled delegate.</summary>
/// <param name="TypeKey">The delegate parameter's type key.</param>
public sealed record IrModelNew(string TypeKey) : IrModelValue;

/// <summary>What the argument of a parameter points to.</summary>
/// <param name="ParameterOrdinal">The parameter's ordinal.</param>
public sealed record IrModelArgument(int ParameterOrdinal) : IrModelValue;

/// <summary>The receiver's objects, or the object a constructor creates.</summary>
public sealed record IrModelThis : IrModelValue;

/// <summary>Everything the receiver or parameter keeps.</summary>
/// <param name="KeeperOrdinal">The keeper's parameter ordinal, or the receiver ordinal.</param>
public sealed record IrModelKept(int KeeperOrdinal) : IrModelValue;

/// <summary>Every object any run of the delegate bound to a parameter returns.</summary>
/// <param name="ParameterOrdinal">The ordinal of the parameter the delegate is bound to.</param>
public sealed record IrModelReturns(int ParameterOrdinal) : IrModelValue;

/// <summary>The argument of a call of a holder's member at an index.</summary>
/// <param name="Index">The argument's index in the holder member's call.</param>
public sealed record IrModelHolderArgument(int Index) : IrModelValue;

/// <summary>What enumerating a value yields. <see cref="ElementTypeKey"/> is the type of what it yields where that type narrows it, null
/// where it may be anything: a sequence the analysis cannot enumerate yields every object it reaches of that type.</summary>
/// <param name="Source">The value enumerated.</param>
/// <param name="ElementTypeKey">The type of what it yields where that narrows it, otherwise null.</param>
public sealed record IrModelElements(IrModelValue Source, string? ElementTypeKey) : IrModelValue;

/// <summary>A new library sequence yielding the values.</summary>
/// <param name="Values">The values the sequence yields.</param>
public sealed record IrModelSequence(IReadOnlyList<IrModelValue> Values) : IrModelValue;

/// <summary>A new grouping whose key is <see cref="Key"/> and which yields <see cref="Values"/>.</summary>
/// <param name="Key">The grouping's key.</param>
/// <param name="Values">The values the grouping yields.</param>
public sealed record IrModelGrouping(IrModelValue Key, IrModelValue Values) : IrModelValue;

/// <summary>The completion value of the tasks a value names.</summary>
/// <param name="Source">The value naming the tasks.</param>
public sealed record IrModelCompletion(IrModelValue Source) : IrModelValue;

public enum IrResultKind { Sequence, Collection, Dictionary, OneOf, New, Task }

/// <summary>What a known call returns: a new library sequence, a new collection holding the values, a new dictionary holding keys and
/// values apart, one of the objects the values name, a new object graph of the destination's type, or a task completing with an inner
/// result.</summary>
/// <param name="Kind">The result form.</param>
/// <param name="Values">The values the form names; empty for new and for a task.</param>
/// <param name="Inner">The result a task completes with, otherwise null.</param>
public sealed record IrLibraryResult(IrResultKind Kind, IReadOnlyList<IrModelValue> Values, IrLibraryResult? Inner = null)
{
    /// <summary>The innermost result that is not a task: the one owner of looking through <c>task(…)</c> in the run.</summary>
    public IrLibraryResult Leaf => Kind == IrResultKind.Task ? Inner!.Leaf : this;

    /// <summary>How many tasks stand around <see cref="Leaf"/>.</summary>
    public int TaskDepth => Kind == IrResultKind.Task ? 1 + Inner!.TaskDepth : 0;
}

/// <summary>What a known call does to the argument bound to the parameter with <see cref="ParameterOrdinal"/>.
/// <see cref="Arguments"/> are the values it does it to: the argument itself, or each element of a <c>params</c> array or slice
/// the call creates, without those whose type is immutable, since an effect on them touches nothing (R3).</summary>
/// <param name="Kind">What the call does to the argument.</param>
/// <param name="ParameterOrdinal">The ordinal of the parameter the argument binds.</param>
public sealed record IrLibraryEffect(IrLibraryEffectKind Kind, int ParameterOrdinal)
{
    public IReadOnlyList<IrLibraryArgument> Arguments { get; init; } = [];
}

/// <summary>One value an effect applies to; a framework slice handed over ready is the storage it is cut from.</summary>
/// <param name="Value">The IR value the effect applies to.</param>
/// <param name="IsSlice">Whether the value is a framework slice, which stands for the storage it is cut from.</param>
public sealed record IrLibraryArgument(int Value, bool IsSlice)
{
    /// <summary>Whether the parameter takes a sequence of objects rather than one: <c>entities</c> and not <c>entity</c>. An effect
    /// on it is an effect on the objects the sequence holds, and none on the sequence itself (R3).</summary>
    public bool IsSequence { get; init; }
}

public enum IrLibraryEffectKind
{
    /// <summary>A read of every field of every region reachable from the argument.</summary>
    DeepRead,

    /// <summary>A write of every field of the argument's own regions, one level deep.</summary>
    WriteArgument,

    /// <summary>An ordinary write of every cell of each target array, without changing what its storage holds.</summary>
    WriteCells,

    /// <summary>A <c>foreach</c>'s read of what it enumerates where no member of a collection type models it: the structure and every
    /// cell of each collection or array the value may be, as that collection's own enumeration reads them, and nothing they hold
    /// (ADR 0010).</summary>
    Enumerate
}

/// <summary>What a locator or scope-creation call names: the constant service type key (null when the type is not a constant)
/// and the kind of provider its receiver is (null when its origin is none of <see cref="IrProviderKind"/>).</summary>
/// <param name="Kind">The kind of locator or scope-creation call.</param>
/// <param name="ServiceTypeKey">The constant service type key, null when the type is not a constant.</param>
/// <param name="Provider">The kind of provider the receiver is, null when it is none of them.</param>
public sealed record IrServiceCall(IrServiceCallKind Kind, string? ServiceTypeKey, IrProviderKind? Provider)
{
    public string? Locator => ServiceTypeKey is null ? null : $"locator:{ServiceTypeKey}";
}

/// <summary>The capture cell of a variable a lambda or a local function captures (R4): a slot of a closure named after its declaring member,
/// the ordinary member whose body holds it, which every run of the body declaring the variable creates anew — the member's, or that of
/// the lambda or the local function declaring it (<see cref="Body"/>). The lowering decides all of them once, and every reader takes them
/// from here.</summary>
/// <param name="SymbolKey">The captured variable's symbol key.</param>
/// <param name="Member">The declaring member, as an allocation region names its member.</param>
/// <param name="Slot">The slot the variable is in its closure: its name, and <c>#n</c> for the n-th variable of that name the member
/// declares in source order, the first one unnumbered.</param>
public sealed record IrClosureCell(string SymbolKey, string Member, string Slot)
{
    /// <summary>The lambda or local function declaring the variable, whose every run creates the closure the cell is in, as an allocation
    /// made there is created; null for a variable the ordinary member declares, whose closure each run of the member creates.</summary>
    public string? Body { get; init; }

    /// <summary>What a closure's slot names as its declaring type: no type of the program, only the closure itself.</summary>
    public const string CLOSURE_TYPE = "closure";

    /// <summary>The prefix of a closure region's name, before its declaring member.</summary>
    public const string REGION_PREFIX = "closure:";

    /// <summary>The cell as a field of its closure, as an access names it: its name is the slot.</summary>
    public IrFieldRef Field => new("", CLOSURE_TYPE, Slot, IrFieldKind.Field, false, false, "");

    /// <summary>The name of the closure region the cell is in.</summary>
    public string Region => REGION_PREFIX + Member;
}

/// <summary><see cref="CapturedSymbolKeys"/> are the variables the target body captures; the target members are as on
/// <see cref="IrCallOperation"/>, null for a lambda or a local function. <see cref="CapturedCells"/> are the capture cells the delegate
/// reaches of the variables the creating body declares or captures: those the target body captures and those any body nested in it
/// captures from outside it.</summary>
/// <param name="Id">The operation's identity in its body.</param>
/// <param name="ResultValue">The value receiving the delegate.</param>
/// <param name="TargetBodyId">The nested body the delegate runs, for a lambda or a local function.</param>
/// <param name="TargetMethod">The method group's display name, null for a lambda or a local function.</param>
/// <param name="ReceiverValue">The object the method group is bound to, for an instance method.</param>
/// <param name="Provenance">The source location and lowering evidence.</param>
public sealed record IrCreateDelegateOperation(int Id, int ResultValue, string? TargetBodyId,
                                               string? TargetMethod, int? ReceiverValue,
                                               IrProvenance Provenance) : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [ResultValue];
    public override IReadOnlyList<int> Operands => ReceiverValue is int receiver ? [receiver] : [];
    public IReadOnlyList<string> CapturedSymbolKeys { get; init; } = [];
    public IReadOnlyList<IrClosureCell> CapturedCells { get; init; } = [];
    public int SiteOrdinal { get; init; }
    public string? TargetMethodId { get; init; }
    public string? TargetContainingTypeKey { get; init; }
    public IReadOnlyList<string> TargetMethodTypeArgumentKeys { get; init; } = [];

    /// <summary>The method group names a virtual member through <c>base</c>: the delegate runs <see cref="TargetMethodId"/> itself,
    /// never an override of it, as a base call does.</summary>
    public bool IsNonVirtual { get; init; }
}

public sealed record IrCaptureOperation(int Id, int Value, string TargetBodyId, IrProvenance Provenance)
    : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [];
    public override IReadOnlyList<int> Operands => [Value];
    public string? SymbolKey { get; init; }

    /// <summary>The capture cell of the variable captured.</summary>
    public IrClosureCell? Cell { get; init; }
}

/// <summary>A read, by the body that owns it, of a variable a nested body assigns, where that body may have run since the owner last
/// assigned it: the value is whatever the variable's capture cell holds, the owner's own versions among it (question 153).</summary>
/// <param name="Id">The operation's identity in its body.</param>
/// <param name="ResultValue">The value read.</param>
/// <param name="SymbolKey">The key of the variable read.</param>
/// <param name="Provenance">The source location and lowering evidence.</param>
public sealed record IrLoadCapturedOperation(int Id, int ResultValue, string SymbolKey, IrProvenance Provenance)
    : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [ResultValue];
    public override IReadOnlyList<int> Operands => [];

    /// <summary>The capture cell read.</summary>
    public IrClosureCell? Cell { get; init; }
}

public sealed record IrEscapeOperation(int Id, int Value, string Destination, IrProvenance Provenance)
    : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [];
    public override IReadOnlyList<int> Operands => [Value];
}

public sealed record IrReturnOperation(int Id, int? Value, IrProvenance Provenance)
    : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [];
    public override IReadOnlyList<int> Operands => Value is int value ? [value] : [];
    public bool IsByRef { get; init; }
}

/// <summary>
/// An operation at which the thread running this body may change. Everything that suspends is one: the continuation after an
/// <c>await</c> and the resumption of an iterator after a <c>yield return</c> may each run on a thread other than the one that
/// reached it, which breaks every primitive owned by the thread that took it. An analysis asking "does this hold across a
/// suspension" asks for this, never for one kind of it, so a suspension the lowering learns later is counted without any
/// consumer changing (R3, TD-083).
/// </summary>
public interface IIrSuspension
{
}

/// <summary>An await joins the task it awaits and throws only once that task is complete. <see cref="TaskValue"/> is the task
/// when the awaitable is its <c>ConfigureAwait</c> result; otherwise the awaitable itself is the task.</summary>
/// <param name="Id">The operation's identity in its body.</param>
/// <param name="ResultValue">The value receiving the await's result, when present.</param>
/// <param name="AwaitableValue">The awaited value.</param>
/// <param name="Provenance">The source location and lowering evidence.</param>
public sealed record IrAwaitOperation(int Id, int? ResultValue, int AwaitableValue, IrProvenance Provenance)
    : IrOperation(Id, Provenance), IIrSuspension
{
    public override IReadOnlyList<int> DefinedValues => ResultValue is int result ? [result] : [];
    public override IReadOnlyList<int> Operands => TaskValue is int task ? [AwaitableValue, task] : [AwaitableValue];
    public int? TaskValue { get; init; }
}

/// <summary>A <c>yield return</c>: the iterator hands a value to whoever is enumerating it and stops there until asked for the
/// next one, which that caller may ask for from another thread.</summary>
/// <param name="Id">The operation's identity in its body.</param>
/// <param name="Value">The value handed out, when present.</param>
/// <param name="Provenance">The source location and lowering evidence.</param>
public sealed record IrYieldOperation(int Id, int? Value, IrProvenance Provenance)
    : IrOperation(Id, Provenance), IIrSuspension
{
    public override IReadOnlyList<int> DefinedValues => [];
    public override IReadOnlyList<int> Operands => Value is int value ? [value] : [];
}

/// <summary>Work a BCL call starts; it follows its call, <see cref="CallOperationId"/>, and defines nothing: the handle is the
/// call's result or, for <see cref="IrSpawnKind.ThreadStart"/>, the started <c>Thread</c>, whose work an
/// <see cref="IrThreadWorkOperation"/> binds. Each work value is a delegate the spawn invokes, an array of such delegates
/// the call does not list, or, with <see cref="WorkMethod"/>, an object the spawn calls that method on. <see cref="AwaitsWorkTask"/> (set by the overload, whatever the work's body) says the call's handle
/// completes only after the task an async work returns; <see cref="JoinsOnReturn"/> says the call itself returns, and throws,
/// only after every iteration is complete. <see cref="SchedulerArgument"/> is the <c>TaskScheduler</c> argument of a <c>StartNew</c> or
/// <c>ContinueWith</c>, and <see cref="OnSeparateFactory"/> says a <c>StartNew</c> is called on a factory other than
/// <c>Task.Factory</c> or <c>Task&lt;T&gt;.Factory</c>.</summary>
/// <param name="Id">The operation's identity in its body.</param>
/// <param name="Kind">The kind of spawn.</param>
/// <param name="CallOperationId">The BCL call that starts the work.</param>
/// <param name="HandleValue">The call's result or the started thread, when present.</param>
/// <param name="WorkValues">The work the spawn runs.</param>
/// <param name="Provenance">The source location and lowering evidence.</param>
public sealed record IrSpawnOperation(int Id, IrSpawnKind Kind, int CallOperationId, int? HandleValue,
                                      IReadOnlyList<int> WorkValues, IrProvenance Provenance)
    : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [];
    public override IReadOnlyList<int> Operands =>
        [.. new[] { HandleValue }.OfType<int>(), .. WorkValues, .. new[] { StateValue, AntecedentValue }.OfType<int>()];
    public int? StateValue { get; init; }
    public int? AntecedentValue { get; init; }
    public string? WorkMethod { get; init; }
    public bool WorkIsAsync { get; init; }
    public bool AwaitsWorkTask { get; init; }
    public bool JoinsOnReturn { get; init; }
    public IrSchedulerArgument SchedulerArgument { get; init; }
    public bool OnSeparateFactory { get; init; }
}

/// <summary>The <c>TaskScheduler</c> argument a <c>StartNew</c> or <c>ContinueWith</c> is given: none, a read of
/// <c>TaskScheduler.Default</c>, or any other scheduler.</summary>
public enum IrSchedulerArgument
{
    None,
    Default,
    Other
}

/// <summary>A <c>Thread</c> constructor binding the work its <c>Start</c> runs; a thread never waits for the task an async
/// work returns.</summary>
/// <param name="Id">The operation's identity in its body.</param>
/// <param name="ThreadValue">The constructed thread.</param>
/// <param name="WorkValue">The delegate its <c>Start</c> runs.</param>
/// <param name="Provenance">The source location and lowering evidence.</param>
public sealed record IrThreadWorkOperation(int Id, int ThreadValue, int WorkValue, IrProvenance Provenance)
    : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [];
    public override IReadOnlyList<int> Operands => [ThreadValue, WorkValue];
    public bool WorkIsAsync { get; init; }
}

/// <summary>A BCL call, <see cref="CallOperationId"/>, that returns only after its handles complete; unlike an await it may
/// throw before they do, unless <see cref="ThrowsOnlyAfterCompletion"/> says otherwise. Handles are unknown when the call's tasks
/// are not listed in the call itself. A <see cref="IrJoinKind.Result"/> join defines nothing: its call keeps defining its own result,
/// which is the completion value of its one handle.</summary>
/// <param name="Id">The operation's id.</param>
/// <param name="Kind">The kind of joining call.</param>
/// <param name="CallOperationId">The call that joins.</param>
/// <param name="HandleValues">The handles it waits for.</param>
/// <param name="HandlesKnown">Whether the call names its handles.</param>
/// <param name="Provenance">Where the call is in source.</param>
public sealed record IrJoinOperation(int Id, IrJoinKind Kind, int CallOperationId, IReadOnlyList<int> HandleValues,
                                     bool HandlesKnown, IrProvenance Provenance) : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [];
    public override IReadOnlyList<int> Operands => HandleValues;

    /// <summary>Whether the call's form throws only after its handles complete, as an await does: <c>Wait()</c>, the <c>Result</c> or
    /// <c>GetResult()</c> of a <c>Task</c> or a <c>Task&lt;T&gt;</c> and <c>Task.WaitAll(tasks)</c>, which the environment may still
    /// deny (ADR 0030). That of a <c>ValueTask</c> may throw before, when an <c>IValueTaskSource</c> backs it, as every other join may
    /// (R3).</summary>
    public bool ThrowsOnlyAfterCompletion { get; init; }
}

/// <summary>The task <c>Task.WhenAll</c> returned, <see cref="ResultValue"/>, completes after <see cref="TaskValues"/>;
/// those are unknown when the tasks are not listed in the call itself. Over <c>Task&lt;T&gt;</c> it completes with a new array of
/// type <see cref="ArrayTypeKey"/> holding every task's completion value: the listed tasks', or, when they are not listed, those of
/// the tasks <see cref="SourceValue"/>, the argument, holds. Over <c>Task</c> it completes with nothing and both are null.</summary>
/// <param name="Id">The operation's id.</param>
/// <param name="ResultValue">The task the call returns.</param>
/// <param name="TaskValues">The tasks the call lists.</param>
/// <param name="TasksKnown">Whether the call lists its tasks.</param>
/// <param name="Provenance">Where the call is in source.</param>
public sealed record IrWhenAllOperation(int Id, int ResultValue, IReadOnlyList<int> TaskValues, bool TasksKnown,
                                        IrProvenance Provenance) : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [];
    public override IReadOnlyList<int> Operands => [ResultValue, .. TaskValues, .. new[] { SourceValue }.OfType<int>()];
    public string? ArrayTypeKey { get; init; }
    public int? SourceValue { get; init; }
}

/// <summary>What a BCL task member, <see cref="CallOperationId"/>, makes of a task's completion value (<see cref="IrTaskKind"/>). It
/// gives a new task of its site as <see cref="ResultValue"/> — the call's result, or the value task a constructor creates — or
/// completes the existing tasks <see cref="TaskValue"/> names: a <c>TaskCompletionSource</c>, which stands for its own task, or the
/// task a constructor creates. A <see cref="IrTaskKind.Same"/> operation does neither: <see cref="ResultValue"/> is the task
/// <see cref="TaskValue"/> names.</summary>
/// <param name="Id">The operation's id.</param>
/// <param name="Kind">What the task completes with.</param>
/// <param name="CallOperationId">The call of the task member, an earlier call of the block.</param>
/// <param name="Values">The values the kind reads: the value it completes with, the tasks whose completion or which one of it is.</param>
/// <param name="Provenance">Where the call is in source.</param>
public sealed record IrTaskOperation(int Id, IrTaskKind Kind, int CallOperationId, IReadOnlyList<int> Values, IrProvenance Provenance)
    : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [];
    public override IReadOnlyList<int> Operands => [.. new[] { ResultValue, TaskValue }.OfType<int>(), .. Values];
    public int? ResultValue { get; init; }
    public int? TaskValue { get; init; }

    /// <summary>Whether <see cref="Values"/> lists the tasks of an <see cref="IrTaskKind.AnyOf"/> itself; otherwise its one value is
    /// a collection holding them.</summary>
    public bool ValuesKnown { get; init; } = true;
}

/// <summary>What the task of an <see cref="IrTaskOperation"/> completes with.</summary>
public enum IrTaskKind
{
    /// <summary>The same task as another value: awaiting it is awaiting that task (<c>AsTask</c>, <c>ConfigureAwait</c>, a
    /// <c>TaskCompletionSource</c>'s <c>Task</c>).</summary>
    Same,

    /// <summary>The one value it names, or a default with no object when it names none (<c>FromResult</c>, <c>SetResult</c>).</summary>
    Completed,

    /// <summary>A value the heap does not follow: a member the plan does not name, or an <c>IValueTaskSource</c>.</summary>
    Unfollowed,

    /// <summary>What the tasks its one value names complete with (<c>WaitAsync</c>, <c>SetFromTask</c>): a value, never a join.</summary>
    CompletionOf,

    /// <summary>One of the tasks its values name (<c>WhenAny</c>).</summary>
    AnyOf
}

/// <summary><c>Unwrap()</c>: <see cref="ResultValue"/> is the handle of the task the outer task's work returned.</summary>
/// <param name="Id">The operation's identity in its body.</param>
/// <param name="ResultValue">The unwrapped task.</param>
/// <param name="OuterValue">The outer task being unwrapped.</param>
/// <param name="Provenance">The source location and lowering evidence.</param>
public sealed record IrUnwrapOperation(int Id, int ResultValue, int OuterValue, IrProvenance Provenance)
    : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [];
    public override IReadOnlyList<int> Operands => [ResultValue, OuterValue];
}

/// <summary>A step in a timer's life. <c>System.Threading.Timer</c>: <see cref="IrTimerAction.Create"/> with callback, state,
/// due time and period, <see cref="IrTimerAction.Change"/>, the disposals; <c>System.Timers.Timer</c>: the <c>Elapsed</c>
/// subscription with its handler as callback, <c>AutoReset</c> and <c>Enabled</c> writes with their flag, <c>Start</c>,
/// <c>Stop</c>. <see cref="ResultValue"/> is the task <c>DisposeAsync</c> returns.</summary>
/// <param name="Id">The operation's identity in its body.</param>
/// <param name="Action">The step in the timer's life.</param>
/// <param name="TimerValue">The timer.</param>
/// <param name="Provenance">The source location and lowering evidence.</param>
public sealed record IrTimerOperation(int Id, IrTimerAction Action, int TimerValue, IrProvenance Provenance)
    : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [];
    public override IReadOnlyList<int> Operands =>
        new int?[] { TimerValue, CallbackValue, StateValue, WaitHandleValue, ResultValue }.OfType<int>().ToArray();
    public int? CallbackValue { get; init; }
    public int? StateValue { get; init; }
    public IrTimerInterval? DueTime { get; init; }
    public IrTimerInterval? Period { get; init; }
    public int? WaitHandleValue { get; init; }
    public int? ResultValue { get; init; }
    public IrTimerFlag? Flag { get; init; }
}

/// <summary>An entry into a synchronization primitive. An unconditional entry holds the primitive once control goes on normally;
/// a conditional one, which is every entry with a timeout, holds it only where <see cref="ConditionValue"/> is true (TD-083).</summary>
/// <param name="Id">The operation's identity in its body.</param>
/// <param name="LockValue">The lock object entered.</param>
/// <param name="Primitive">The synchronization primitive.</param>
/// <param name="Mode">The mode the primitive is entered in.</param>
/// <param name="Provenance">The source location and lowering evidence.</param>
public sealed record IrAcquireOperation(int Id, int LockValue, IrSynchronizationPrimitive Primitive,
                                        IrLockMode Mode, IrProvenance Provenance) : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [];
    public override IReadOnlyList<int> Operands => ConditionValue is int condition ? [LockValue, condition] : [LockValue];

    /// <summary>The value whose truth proves the entry succeeded; null for an unconditional entry.</summary>
    public int? ConditionValue { get; init; }
}

public sealed record IrReleaseOperation(int Id, int LockValue, IrSynchronizationPrimitive Primitive,
                                        IrLockMode Mode, IrProvenance Provenance) : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [];
    public override IReadOnlyList<int> Operands => [LockValue];

    /// <summary>How many permits the exit gives back. Every primitive that is taken and given back once gives back one, and so
    /// does a <c>SemaphoreSlim.Release()</c>; <c>Release(n)</c> gives back the count it names, and null is a count that is not a
    /// constant. An exit that gives back more than it took leaves the primitive open to more than one holder (TD-083).</summary>
    public int? Permits { get; init; } = 1;
}

/// <summary>The mark that makes a field load or store atomic on its cell (TD-082), added after it the way the BCL marks follow a
/// call. <see cref="OperationKind"/> names what it came from, <see cref="Effect"/> what it does to the cell, and
/// <see cref="TargetOperationId"/> is the load or store it marks; a mark without one names no cell and is no access.</summary>
/// <param name="Id">The operation's identity in its body.</param>
/// <param name="ResultValue">The value receiving the operation's result, when present.</param>
/// <param name="OperationKind">What the mark came from.</param>
/// <param name="OperandValues">The operation's operands.</param>
/// <param name="Provenance">The source location and lowering evidence.</param>
public sealed record IrAtomicOperation(int Id, int? ResultValue, string OperationKind,
                                       IReadOnlyList<int> OperandValues, IrProvenance Provenance)
    : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => ResultValue is int result ? [result] : [];
    public override IReadOnlyList<int> Operands => ComparandValue is int comparand ? [.. OperandValues, comparand] : OperandValues;
    public IrAtomicEffect Effect { get; init; }
    public int? TargetOperationId { get; init; }

    /// <summary>The value the cell must still hold for a <see cref="IrAtomicEffect.CompareAndSwap"/> to write, null for every
    /// other effect. What that value was read from is what says whether the operation verifies the read its own value was built
    /// from, which is the only thing that makes a sequence around it atomic (R1).</summary>
    public int? ComparandValue { get; init; }
}

public sealed record IrComputeOperation(int Id, int ResultValue, string Operator,
                                        IReadOnlyList<int> OperandValues, IrProvenance Provenance)
    : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [ResultValue];
    public override IReadOnlyList<int> Operands => OperandValues;
}

/// <summary>A predefined combination or removal of delegates (R3): <c>a + b</c>, <c>a - b</c>, their compound forms and
/// <c>Delegate.Combine</c>, <c>Remove</c> and <c>RemoveAll</c>. The result is a new delegate that may run every delegate a
/// contributing operand may run; it is computed from every operand all the same.</summary>
/// <param name="Id">The operation's identity in its body.</param>
/// <param name="ResultValue">The combined delegate.</param>
/// <param name="Removes">Whether the operation removes its later operand from its first rather than combining them.</param>
/// <param name="OperandValues">The operands in parameter order: the left operand or <c>source</c> first.</param>
/// <param name="Provenance">The source location and lowering evidence.</param>
public sealed record IrCombineDelegatesOperation(int Id, int ResultValue, bool Removes, IReadOnlyList<int> OperandValues,
                                                 IrProvenance Provenance) : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [ResultValue];
    public override IReadOnlyList<int> Operands => OperandValues;

    /// <summary>The operands whose objects and origins the result may hold: every operand of a combination, the first of a removal,
    /// since what a removal removes is not in its result.</summary>
    public IReadOnlyList<int> ContributingOperands => Removes ? OperandValues.Take(1).ToArray() : OperandValues;
}

public sealed record IrCompareOperation(int Id, int ResultValue, IrComparisonKind Comparison,
                                        int LeftValue, int? RightValue, string? Type,
                                        IrProvenance Provenance)
    : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [ResultValue];
    public override IReadOnlyList<int> Operands => RightValue is int right ? [LeftValue, right] : [LeftValue];

    /// <summary>Which way the comparison runs, null where the lowering does not record it. A predicate is built only from a
    /// comparison that says it (TD-090).</summary>
    public IrComparisonOperator? Operator { get; init; }
}

public sealed record IrConvertOperation(int Id, int ResultValue, int OperandValue, string Type,
                                        IrConversionKind ConversionKind, IrProvenance Provenance)
    : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => [ResultValue];
    public override IReadOnlyList<int> Operands => [OperandValue];

    /// <summary>Whether the language makes the conversion implicitly, as an identity conversion or one to a base type or interface is:
    /// an implicit reference conversion never throws, while an explicit one, such as a downcast, may. False where the lowering does not
    /// record it.</summary>
    public bool IsImplicit { get; init; }
}

public sealed record IrUnknownOperation(int Id, int? ResultValue, string OperationKind, string Reason,
                                        IReadOnlyList<int> OperandValues, IrProvenance Provenance)
    : IrOperation(Id, Provenance)
{
    public override IReadOnlyList<int> DefinedValues => ResultValue is int result ? [result] : [];
    public override IReadOnlyList<int> Operands => OperandValues;

    /// <summary>What a <c>dynamic</c> operation is called as a semantic gap's callee: its kind and member (<c>dynamic invoke Record</c>,
    /// <c>dynamic get Name</c>, <c>dynamic set Name</c>) or, for an indexer, its kind alone (<c>dynamic index get</c>). Its operands
    /// are the receiver, the arguments and the assigned value. Null for every other unknown operation (R4).</summary>
    public string? DynamicCallee { get; init; }
}
