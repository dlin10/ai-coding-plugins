namespace ConcurrencyHunter.Ir;

/// <summary>
/// A .NET type as the analysis holds it (ADR 0046): an object made by the frontend from the compiler's symbol, whose texts — the key a
/// resource's identity carries and the name a report shows — are written from its parts (<see cref="TypeRefExtensions"/>), character
/// for character as the frontend writes them beside it. A type the compiler names by description or cannot name — <c>dynamic</c>, a
/// function pointer, an anonymous type or delegate, an extension block, an unbound generic such as <c>Dictionary&lt;,&gt;</c>, a type
/// in error — is <see cref="TypeRefKind.Other"/>, and so is a type nested in one; it keeps the two texts the frontend gives it.
/// <para>Two types are equal when their key and their display name are, ordinal, the two texts the IR knew a type by, and not yet
/// by structure (ADR 0046): two type parameters written alike are therefore one type here, as they are one key. A record that
/// carries a type compares by it as it does by the type's key, except a value: an <see cref="IrValue"/> carries the key of the
/// object it refers to and of a struct the analysis follows, and of no other value type, so two values whose value types share a
/// display name and come from two assemblies — constants of an enum <c>N.E</c> that assemblies <c>A</c> and <c>B</c> each
/// declare — are two values by their type alone, which their texts do not tell apart. No stage compares or hashes an IR value by
/// value, so no answer sees it.</para>
/// </summary>
public sealed class TypeRef : IEquatable<TypeRef>
{
    /// <summary>Which of the kinds of type this is; the other properties are read by kind.</summary>
    public required TypeRefKind Kind { get; init; }

    /// <summary>For a named type or a type parameter, the name of the assembly that declares it, as the key writes it: without its
    /// version. Null where the compiler gives it none.</summary>
    public string? Assembly { get; init; }

    /// <summary>For a named type that is nested in no other, its namespace as its display name writes it, a keyword unescaped
    /// (<c>event</c>), null in the global namespace; null for a nested type, whose <see cref="ContainingType"/> carries it.</summary>
    public string? Namespace { get; init; }

    /// <summary>The same namespace as the key of a generic type writes it beside its keyed arguments, a keyword escaped
    /// (<c>@event</c>); a type that neither is nor is nested in a generic one has the display name in its key, and so
    /// <see cref="Namespace"/>.</summary>
    public string? KeyNamespace { get; init; }

    /// <summary>For a named type, its name without its arity (<c>List</c>); for a type parameter, the name its key carries, which is
    /// the defining part's where it is a parameter of a partial method's implementing part.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>For a type parameter, the name it is shown under, its own; null for every other kind.</summary>
    public string? DisplayName { get; init; }

    /// <summary>For a nested named type, the type it is nested in, with that type's own type arguments.</summary>
    public TypeRef? ContainingType { get; init; }

    /// <summary>For a named type, its own type arguments, in order, without those of the type it is nested in; the type parameters
    /// themselves for a generic definition.</summary>
    public IReadOnlyList<TypeRef> Arguments { get; init; } = [];

    /// <summary>For a special type of the language, the keyword it is written as (<c>int</c>, <c>string</c>, <c>nint</c>); null for
    /// every other type.</summary>
    public string? Keyword { get; init; }

    /// <summary>For a tuple written in tuple syntax, its elements in order with the names written for them; null for every other type,
    /// a tuple of one element and a tuple that cannot be written so among them.</summary>
    public IReadOnlyList<TupleElementRef>? TupleElements { get; init; }

    /// <summary>Whether the named type is <c>Nullable&lt;S&gt;</c> over a type argument, which is written <c>S?</c>; false for the generic
    /// definition, which is written as itself.</summary>
    public bool IsNullable { get; init; }

    /// <summary>For an array, the type of its elements; for a pointer, the type it points at.</summary>
    public TypeRef? Element { get; init; }

    /// <summary>For an array, its rank.</summary>
    public int Rank { get; init; }

    /// <summary>For an array, whether it is a multidimensional one rather than C#'s <c>T[]</c>: of a rank above one, or of rank one
    /// as metadata may declare it, which its display name writes <c>[*]</c> and its key <c>[]</c>.</summary>
    public bool IsMultiDimensional { get; init; }

    /// <summary>The <see cref="RecognizedType"/> the named type is, by its definition; <see cref="RecognizedType.None"/> for any other
    /// type, an array, a nested type or a type argument of a recognized type among them.</summary>
    public RecognizedType Recognized { get; init; }

    /// <summary>For <see cref="TypeRefKind.Other"/>, the key as the frontend writes it.</summary>
    public string? VerbatimKey { get; init; }

    /// <summary>For <see cref="TypeRefKind.Other"/>, the display name as the frontend writes it.</summary>
    public string? VerbatimDisplay { get; init; }

    /// <summary>The type's key: the assembly that declares it, then its name with each type argument keyed in turn, written once.</summary>
    public string Key => field ??= this.WriteKey();

    /// <summary>The name a report shows for the type, written once.</summary>
    public string Display => field ??= this.WriteDisplay();

    /// <summary>Whether the other type has this one's key and display name.</summary>
    /// <param name="other">The other type, or null.</param>
    // bounded: compares two pairs of strings once; the Equals it calls is string's.
    public bool Equals(TypeRef? other) =>
        other is not null && (ReferenceEquals(this, other) ||
                              string.Equals(Key, other.Key, StringComparison.Ordinal) && string.Equals(Display, other.Display, StringComparison.Ordinal));

    /// <summary>Whether the object is a type with this one's key and display name.</summary>
    /// <param name="obj">The object, or null.</param>
    // bounded: forwards once to the typed overload.
    public override bool Equals(object? obj) => obj is TypeRef other && Equals(other);

    /// <summary>The hash of the type's key, which equal types share.</summary>
    // bounded: hashes one string once; the GetHashCode it calls is the comparer's.
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Key);

    /// <summary>The type's key.</summary>
    public override string ToString() => Key;
}

/// <summary>The kinds of <see cref="TypeRef"/>.</summary>
public enum TypeRefKind
{
    /// <summary>A class, struct, interface, enum or delegate, constructed or a generic definition.</summary>
    Named,

    /// <summary>An array of an element type, with its rank.</summary>
    Array,

    /// <summary>A pointer to a type.</summary>
    Pointer,

    /// <summary>A type parameter of a generic type or method.</summary>
    TypeParameter,

    /// <summary>A type the compiler names by description or cannot name, or a type nested in one, kept as the frontend writes it.</summary>
    Other
}

/// <summary>The recognized types a <see cref="TypeRef"/> may be, by its definition: the slices and their extensions, which the frontend
/// recognizes by symbol.</summary>
public enum RecognizedType
{
    /// <summary>No recognized type.</summary>
    None,

    /// <summary><c>System.Span&lt;T&gt;</c>.</summary>
    Span,

    /// <summary><c>System.ReadOnlySpan&lt;T&gt;</c>.</summary>
    ReadOnlySpan,

    /// <summary><c>System.Memory&lt;T&gt;</c>.</summary>
    Memory,

    /// <summary><c>System.ReadOnlyMemory&lt;T&gt;</c>.</summary>
    ReadOnlyMemory,

    /// <summary><c>System.MemoryExtensions</c>, whose extensions cut slices of arrays.</summary>
    MemoryExtensions
}

/// <summary>An element of a tuple written in tuple syntax.</summary>
/// <param name="Type">The element's type.</param>
/// <param name="Name">The name written for the element, null where none is.</param>
public sealed record TupleElementRef(TypeRef Type, string? Name);
