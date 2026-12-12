using System.Text;
using ConcurrencyHunter.Di;

namespace ConcurrencyHunter.Ir;

/// <summary>Writes the texts of a <see cref="TypeRef"/> from its parts (ADR 0046): the key, which a resource's identity and a fingerprint
/// carry, and the display name a report shows. Each is written as the frontend writes the type's symbol, character for character.</summary>
public static class TypeRefExtensions
{
    /// <summary>Writes the type's key: an array's is its element's key with its rank after it, so that a jagged array writes its
    /// outermost rank last; a pointer's its target's with a star; a type parameter's and a named type's the declaring assembly, a colon
    /// and the type's identity (<see cref="DiIndex.TypeKey"/>).</summary>
    /// <param name="type">The type whose key is written.</param>
    public static string WriteKey(this TypeRef type) => type.Kind switch
    {
        TypeRefKind.Array => $"{type.Element!.Key}[{new string(',', type.Rank - 1)}]",
        TypeRefKind.Pointer => $"{type.Element!.Key}*",
        TypeRefKind.TypeParameter => QualifyByAssembly(type.Assembly, type.Name),
        TypeRefKind.Named => QualifyByAssembly(type.Assembly, type.WriteIdentity()),
        _ => type.VerbatimKey ?? string.Empty
    };

    /// <summary>Writes the type's display name, as C# writes the type with its namespaces and containing types: a special type by its
    /// keyword, a tuple in tuple syntax, a <c>Nullable</c> with a question mark, an array with its element first and its ranks from the
    /// outermost in, a type parameter by its own name.</summary>
    /// <param name="type">The type whose display name is written.</param>
    public static string WriteDisplay(this TypeRef type) => type.Kind switch
    {
        TypeRefKind.Array => WriteArrayDisplay(type),
        TypeRefKind.Pointer => $"{type.Element!.Display}*",
        TypeRefKind.TypeParameter => type.DisplayName ?? type.Name,
        TypeRefKind.Named => WriteNamedDisplay(type),
        _ => type.VerbatimDisplay ?? string.Empty
    };

    /// <summary>Writes a named type's identity beside its assembly: its display name where neither it nor a type it is nested in is
    /// generic, otherwise its containing type's identity or its namespace, its name and each of its own type arguments keyed.</summary>
    /// <param name="type">The named type.</param>
    private static string WriteIdentity(this TypeRef type)
    {
        WorkCancellation.Check();
        if (!IsOrIsInGeneric(type))
            return type.Display;

        var argumentsText = type.Arguments.Count == 0 ? string.Empty : $"<{string.Join(", ", type.Arguments.Select(argument => argument.Key))}>";
        var container = type.ContainingType is { } containing ? containing.WriteIdentity() : type.KeyNamespace;
        return container is null ? type.Name + argumentsText : $"{container}.{type.Name}{argumentsText}";
    }

    /// <summary>Writes a named type's display name.</summary>
    /// <param name="type">The named type.</param>
    private static string WriteNamedDisplay(TypeRef type)
    {
        if (type.Keyword is { } keyword)
            return keyword;
        if (type.TupleElements is { } elements)
            return $"({string.Join(", ", elements.Select(element => element.Name is null ? element.Type.Display : $"{element.Type.Display} {element.Name}"))})";
        if (type.IsNullable)
            return $"{type.Arguments[0].Display}?";

        var argumentsText = type.Arguments.Count == 0 ? string.Empty : $"<{string.Join(", ", type.Arguments.Select(argument => argument.Display))}>";
        var container = type.ContainingType?.Display ?? type.Namespace;
        return container is null ? type.Name + argumentsText : $"{container}.{type.Name}{argumentsText}";
    }

    /// <summary>Writes an array's display name: the element type that is no array, then the rank of each array from the outermost in.</summary>
    /// <param name="type">The array.</param>
    private static string WriteArrayDisplay(TypeRef type)
    {
        var ranksBuilder = new StringBuilder();
        var element = type;
        while (element.Kind == TypeRefKind.Array)
        {
            WorkCancellation.Check();
            ranksBuilder.Append(element is { Rank: 1, IsMultiDimensional: true } ? "[*]" : $"[{new string(',', element.Rank - 1)}]");
            element = element.Element!;
        }

        return element.Display + ranksBuilder;
    }

    /// <summary>Whether a named type, or a type it is nested in, has type arguments.</summary>
    /// <param name="type">The named type.</param>
    private static bool IsOrIsInGeneric(TypeRef type)
    {
        for (var current = type; current is not null; current = current.ContainingType)
        {
            WorkCancellation.Check();
            if (current.Arguments.Count != 0)
                return true;
        }

        return false;
    }

    /// <summary>Qualifies a type's identity by the assembly that declares it, where it has one.</summary>
    /// <param name="assembly">The assembly's name, or null.</param>
    /// <param name="identity">The type's identity.</param>
    private static string QualifyByAssembly(string? assembly, string identity) =>
        assembly is null ? identity : DiIndex.TypeKey(assembly, identity);
}
