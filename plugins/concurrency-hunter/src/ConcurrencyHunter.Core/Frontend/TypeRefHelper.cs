using System.Runtime.CompilerServices;
using ConcurrencyHunter.Ir;
using Microsoft.CodeAnalysis;

namespace ConcurrencyHunter.Frontend;

/// <summary>
/// Makes the <see cref="TypeRef"/> of a type symbol (ADR 0046), once for each symbol of a compilation: its parts read from the symbol,
/// the way <see cref="SymbolNames"/> walks it, so that the texts written from them are the key and the display name that
/// <see cref="SymbolNames"/> gives the symbol.
/// <para>The recognized type is read from the symbol by the rules the code applies to slices today, both temporary: a slice type is
/// the definition of <c>Span&lt;T&gt;</c>, <c>ReadOnlySpan&lt;T&gt;</c>, <c>Memory&lt;T&gt;</c> or <c>ReadOnlyMemory&lt;T&gt;</c> that the
/// compilation's core library declares — the assembly that declares <c>System.Object</c> —, and <c>MemoryExtensions</c> is the one
/// that <c>System.Memory</c>, <c>System.Runtime</c> or <c>System.Private.CoreLib</c> declares. Both give way to the rule of TD-122,
/// a definition the framework declares by the name and key of its assembly. A type of another assembly with one of these names is not
/// recognized, nor is an array of a slice, a type nested in one or a type that takes one as an argument.</para>
/// </summary>
public static class TypeRefHelper
{
    private const string MEMORY_EXTENSIONS = "System.MemoryExtensions";

    /// <summary>How the display name of a type writes its namespace: in full, a keyword unescaped, as <see cref="SymbolNames.Type"/>
    /// writes it.</summary>
    private static readonly SymbolDisplayFormat NAMESPACE_FORMAT = new(typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces);

    /// <summary>The tuple position whose argument is the rest of a long tuple.</summary>
    private const int TUPLE_REST_ARITY = 8;

    /// <summary>The assemblies whose <c>MemoryExtensions</c> are recognized.</summary>
    private static readonly HashSet<string> MEMORY_EXTENSIONS_ASSEMBLIES = new(["System.Memory", "System.Runtime", "System.Private.CoreLib"],
                                                                               StringComparer.Ordinal);

    /// <summary>What each compilation the frontend lowers keeps for its types, while the compilation lives.</summary>
    private static readonly ConditionalWeakTable<Compilation, CompilationTypes> COMPILATION_TYPES = new();

    /// <summary>Gets the type of a symbol in a compilation, made the first time it is asked for.</summary>
    /// <param name="compilation">The compilation the symbol is bound in.</param>
    /// <param name="type">The type symbol.</param>
    public static TypeRef GetTypeRef(Compilation compilation, ITypeSymbol type)
    {
        WorkCancellation.Check();
        if (!COMPILATION_TYPES.TryGetValue(compilation, out var compilationTypes))
            compilationTypes = COMPILATION_TYPES.GetValue(compilation, CreateCompilationTypes);
        return compilationTypes.TypeRefs.TryGetValue(type, out var made)
            ? made
            : compilationTypes.TypeRefs.GetValue(type, symbol => BuildTypeRef(compilation, compilationTypes, symbol));
    }

    /// <summary>Builds the type of a symbol from its parts. A type nested in one that is kept as written, such as a class the compiler
    /// recovers inside an extension block, is kept as written too: its key writes the parts the container keeps no record of.</summary>
    /// <param name="compilation">The compilation the symbol is bound in.</param>
    /// <param name="compilationTypes">What the compilation keeps for its types.</param>
    /// <param name="type">The type symbol.</param>
    private static TypeRef BuildTypeRef(Compilation compilation, CompilationTypes compilationTypes, ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol array => new TypeRef
        {
            Kind = TypeRefKind.Array, Element = GetTypeRef(compilation, array.ElementType), Rank = array.Rank, IsMultiDimensional = !array.IsSZArray
        },
        IPointerTypeSymbol pointer => new TypeRef { Kind = TypeRefKind.Pointer, Element = GetTypeRef(compilation, pointer.PointedAtType) },
        ITypeParameterSymbol parameter => BuildTypeParameter(parameter),
        INamedTypeSymbol { TypeKind: not TypeKind.Error, IsAnonymousType: false, IsUnboundGenericType: false, IsExtension: false } named
            when named.ContainingType is null || GetTypeRef(compilation, named.ContainingType).Kind != TypeRefKind.Other =>
            BuildNamedType(compilation, compilationTypes, named),
        _ => new TypeRef { Kind = TypeRefKind.Other, VerbatimKey = SymbolNames.TypeKey(type), VerbatimDisplay = SymbolNames.Type(type) }
    };

    /// <summary>Builds a type parameter. A parameter of a partial method's implementing part is keyed as the defining part's of the
    /// same ordinal, whatever its name, as <see cref="SymbolNames.TypeKey"/> keys it, and shown under its own name.</summary>
    /// <param name="parameter">The type parameter.</param>
    private static TypeRef BuildTypeParameter(ITypeParameterSymbol parameter)
    {
        var keyedParameter = parameter.DeclaringMethod?.PartialDefinitionPart is { } definition ? definition.TypeParameters[parameter.Ordinal] : parameter;
        return new TypeRef
        {
            Kind = TypeRefKind.TypeParameter, Assembly = keyedParameter.ContainingAssembly?.Name, Name = keyedParameter.Name, DisplayName = parameter.Name
        };
    }

    /// <summary>Builds a named type: its definition, its own type arguments, the keyword of a special type, the elements of a tuple
    /// written in tuple syntax, whether it is a <c>Nullable</c> over an argument, and which recognized type it is.</summary>
    /// <param name="compilation">The compilation the symbol is bound in.</param>
    /// <param name="compilationTypes">What the compilation keeps for its types.</param>
    /// <param name="named">The named type symbol.</param>
    private static TypeRef BuildNamedType(Compilation compilation, CompilationTypes compilationTypes, INamedTypeSymbol named) => new()
    {
        Kind = TypeRefKind.Named,
        Assembly = named.ContainingAssembly?.Name,
        Namespace = GetTopLevelNamespace(named)?.ToDisplayString(NAMESPACE_FORMAT),
        KeyNamespace = GetTopLevelNamespace(named)?.ToDisplayString(),
        Name = named.Name,
        ContainingType = named.ContainingType is { } containing ? GetTypeRef(compilation, containing) : null,
        Arguments = named.TypeArguments.Select(argument => GetTypeRef(compilation, argument)).ToArray(),
        Keyword = GetKeyword(named),
        TupleElements = IsWrittenAsTuple(named)
            ? named.TupleElements.Select(element => new TupleElementRef(GetTypeRef(compilation, element.Type),
                                                                        element.IsExplicitlyNamedTupleElement ? element.Name : null)).ToArray()
            : null,
        IsNullable = named is { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, IsDefinition: false },
        Recognized = GetRecognizedType(compilationTypes, named)
    };

    /// <summary>Gets the namespace of a named type that is nested in no other, null in the global namespace and for a nested type.</summary>
    /// <param name="named">The named type symbol.</param>
    private static INamespaceSymbol? GetTopLevelNamespace(INamedTypeSymbol named) =>
        named.ContainingType is null && named.ContainingNamespace is { IsGlobalNamespace: false } @namespace ? @namespace : null;

    /// <summary>Gets the keyword a special type is written as: a native integer's, or one of C#'s predefined types'; null for any
    /// other type.</summary>
    /// <param name="named">The named type symbol.</param>
    private static string? GetKeyword(INamedTypeSymbol named) => named.IsNativeIntegerType
        ? named.SpecialType == SpecialType.System_UIntPtr ? "nuint" : "nint"
        : named.SpecialType switch
        {
            SpecialType.System_Boolean => "bool",
            SpecialType.System_Byte => "byte",
            SpecialType.System_SByte => "sbyte",
            SpecialType.System_Int16 => "short",
            SpecialType.System_UInt16 => "ushort",
            SpecialType.System_Int32 => "int",
            SpecialType.System_UInt32 => "uint",
            SpecialType.System_Int64 => "long",
            SpecialType.System_UInt64 => "ulong",
            SpecialType.System_Single => "float",
            SpecialType.System_Double => "double",
            SpecialType.System_Decimal => "decimal",
            SpecialType.System_Char => "char",
            SpecialType.System_String => "string",
            SpecialType.System_Object => "object",
            SpecialType.System_Void => "void",
            _ => null
        };

    /// <summary>Whether a tuple is written in tuple syntax: one of at least two elements, whose rest, where it has one, is a tuple of
    /// the same kind with no element named.</summary>
    /// <param name="named">The named type symbol.</param>
    private static bool IsWrittenAsTuple(INamedTypeSymbol named)
    {
        if (!named.IsTupleType)
            return false;

        var underlying = named.TupleUnderlyingType ?? named;
        if (underlying.Arity <= 1)
            return false;
        while (underlying.Arity == TUPLE_REST_ARITY)
        {
            WorkCancellation.Check();
            if (underlying.TypeArguments[TUPLE_REST_ARITY - 1] is not INamedTypeSymbol { IsTupleType: true, TypeKind: not TypeKind.Error } rest ||
                rest.TupleElements.Any(element => element.IsExplicitlyNamedTupleElement))
                return false;
            underlying = rest.TupleUnderlyingType ?? rest;
        }

        return true;
    }

    /// <summary>Gets the recognized type a named type is, by its definition.</summary>
    /// <param name="compilationTypes">What the compilation keeps for its types.</param>
    /// <param name="named">The named type symbol.</param>
    private static RecognizedType GetRecognizedType(CompilationTypes compilationTypes, INamedTypeSymbol named)
    {
        var definition = named.OriginalDefinition;
        if (SymbolEqualityComparer.Default.Equals(definition, compilationTypes.Span))
            return RecognizedType.Span;
        if (SymbolEqualityComparer.Default.Equals(definition, compilationTypes.ReadOnlySpan))
            return RecognizedType.ReadOnlySpan;
        if (SymbolEqualityComparer.Default.Equals(definition, compilationTypes.Memory))
            return RecognizedType.Memory;
        if (SymbolEqualityComparer.Default.Equals(definition, compilationTypes.ReadOnlyMemory))
            return RecognizedType.ReadOnlyMemory;
        return definition.ContainingAssembly is { } assembly && MEMORY_EXTENSIONS_ASSEMBLIES.Contains(assembly.Identity.Name) &&
               SymbolEqualityComparer.Default.Equals(definition, assembly.GetTypeByMetadataName(MEMORY_EXTENSIONS))
            ? RecognizedType.MemoryExtensions
            : RecognizedType.None;
    }

    /// <summary>Creates what a compilation keeps for its types: the slice definitions of its core library and the table of the types
    /// made of its symbols.</summary>
    /// <param name="compilation">The compilation.</param>
    private static CompilationTypes CreateCompilationTypes(Compilation compilation)
    {
        // A compilation without a core library still answers System.Object, with a type in error its own assembly contains.
        var core = compilation.GetSpecialType(SpecialType.System_Object) is { TypeKind: not TypeKind.Error } objectType ? objectType.ContainingAssembly : null;
        return new CompilationTypes(core?.GetTypeByMetadataName("System.Span`1"), core?.GetTypeByMetadataName("System.ReadOnlySpan`1"),
                                    core?.GetTypeByMetadataName("System.Memory`1"), core?.GetTypeByMetadataName("System.ReadOnlyMemory`1"),
                                    new ConditionalWeakTable<ITypeSymbol, TypeRef>());
    }

    /// <summary>What one compilation keeps for its types.</summary>
    /// <param name="Span">The core library's definition of <c>Span&lt;T&gt;</c>, null where it declares none.</param>
    /// <param name="ReadOnlySpan">The core library's definition of <c>ReadOnlySpan&lt;T&gt;</c>, null where it declares none.</param>
    /// <param name="Memory">The core library's definition of <c>Memory&lt;T&gt;</c>, null where it declares none.</param>
    /// <param name="ReadOnlyMemory">The core library's definition of <c>ReadOnlyMemory&lt;T&gt;</c>, null where it declares none.</param>
    /// <param name="TypeRefs">The type made of each symbol, kept while the symbol lives.</param>
    private sealed record CompilationTypes(INamedTypeSymbol? Span, INamedTypeSymbol? ReadOnlySpan, INamedTypeSymbol? Memory,
                                           INamedTypeSymbol? ReadOnlyMemory, ConditionalWeakTable<ITypeSymbol, TypeRef> TypeRefs);
}
