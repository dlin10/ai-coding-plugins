using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using ConcurrencyHunter.Frontend;
using ConcurrencyHunter.Ir;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace ConcurrencyHunter.Core.Tests;

/// <summary>The type the frontend makes of a symbol (ADR 0046) writes the key and the display name the IR carries beside it, character
/// for character, on the types whose text is hardest to get right, and recognizes a slice by its definition, never by its name.</summary>
public sealed class TypeRefTests
{
    private const string SOURCE = """
        using System;
        using System.Collections.Generic;

        namespace @event
        {
            public class C { }
            public class G<T> { }
            public class Outer { public class Nested { } }
        }

        namespace Shapes
        {
            public struct Point { public int X; }

            public static class Ext
            {
                extension(List<int> list) { public void Configure() { } }
                extension<T>(List<T> list) { public void Other() { } }
            }

            public class Outer<T>
            {
                public class Inner<U> { }
                public class Plain { }
            }

            public partial class Partial
            {
                partial void Run<TDefined>(TDefined value);
                partial void Run<TImplemented>(TImplemented value) { }
            }

            public unsafe class Holder<TClass>
            {
                public int[] SingleRank;
                public int[,] TwoRanks;
                public int[][,] JaggedOfTwoRanks;
                public int[,][] TwoRanksOfJagged;
                public List<int>[] ArrayOfGeneric;
                public Memory<int>[] ArrayOfSlices;
                public int* Pointer;
                public int*[] ArrayOfPointers;
                public dynamic Dynamic;
                public dynamic[] ArrayOfDynamic;
                public delegate*<int, void> FunctionPointer;
                public Missing Error;
                public Missing<int> GenericError;
                public List<Missing> GenericOfError;
                public Outer<int>.Inner<string> NestedGeneric;
                public Outer<int>.Plain NestedInGeneric;
                public Outer<TClass>.Inner<int> NestedOverParameter;
                public List<int>.Enumerator NestedInFramework;
                public (int a, string b) NamedTuple;
                public (int, string) UnnamedTuple;
                public (int a, string) PartlyNamedTuple;
                public (int, int, int, int, int, int, int, int) LongTuple;
                public (int a, int b, int c, int d, int e, int f, int g, int h, int i) LongNamedTuple;
                public ValueTuple<int> SingleTuple;
                public List<(int a, Point b)> GenericOfTuple;
                public int? NullableInt;
                public Point? NullablePoint;
                public Nullable<int> SpelledNullable;
                public (int, int)? NullableTuple;
                public nint NativeInt;
                public nuint NativeUInt;
                public IntPtr Pointer32;
                public UIntPtr UnsignedPointer32;
                public TClass ClassParameter;
                public List<TClass> GenericOfClassParameter;
                public TClass[] ArrayOfClassParameter;
                public string Text;
                public object Anything;
                public decimal Money;
                public Dictionary<string, List<int?>> Nested;
                public Span<int> Span;
                public ReadOnlySpan<byte> ReadOnlySpan;
                public Memory<int> Memory;
                public ReadOnlyMemory<char> ReadOnlyMemory;
                public Span<int>.Enumerator SpanEnumerator;
                public Memory<int>? NullableMemory;
                public List<Memory<int>> GenericOfSlice;
                public Point Struct;
                public @event.C KeywordNamespace;
                public @event.G<int> KeywordNamespaceGeneric;
                public @event.Outer.Nested KeywordNamespaceNested;
                public List<@event.C> GenericOfKeywordNamespace;

                public void Generic<TMethod>(TMethod value, TMethod[] values, List<TMethod> list) { }

                public void Locals()
                {
                    var anonymous = new { A = 1, B = "b" };
                    var empty = new { };
                    var lambda = (ref int value) => value++;
                }
            }
        }
        """;

    private const string ROOT_DIRECTORY = @"C:\fixture";

    private static readonly Lazy<CSharpCompilation> Fixture = new(() => Compile(SOURCE));

    [Theory]
    [InlineData("SingleRank", TypeRefKind.Array)]
    [InlineData("TwoRanks", TypeRefKind.Array)]
    [InlineData("JaggedOfTwoRanks", TypeRefKind.Array)]
    [InlineData("TwoRanksOfJagged", TypeRefKind.Array)]
    [InlineData("ArrayOfGeneric", TypeRefKind.Array)]
    [InlineData("ArrayOfSlices", TypeRefKind.Array)]
    [InlineData("Pointer", TypeRefKind.Pointer)]
    [InlineData("ArrayOfPointers", TypeRefKind.Array)]
    [InlineData("Dynamic", TypeRefKind.Other)]
    [InlineData("ArrayOfDynamic", TypeRefKind.Array)]
    [InlineData("FunctionPointer", TypeRefKind.Other)]
    [InlineData("Error", TypeRefKind.Other)]
    [InlineData("GenericError", TypeRefKind.Other)]
    [InlineData("GenericOfError", TypeRefKind.Named)]
    [InlineData("NestedGeneric", TypeRefKind.Named)]
    [InlineData("NestedInGeneric", TypeRefKind.Named)]
    [InlineData("NestedOverParameter", TypeRefKind.Named)]
    [InlineData("NestedInFramework", TypeRefKind.Named)]
    [InlineData("NamedTuple", TypeRefKind.Named)]
    [InlineData("UnnamedTuple", TypeRefKind.Named)]
    [InlineData("PartlyNamedTuple", TypeRefKind.Named)]
    [InlineData("LongTuple", TypeRefKind.Named)]
    [InlineData("LongNamedTuple", TypeRefKind.Named)]
    [InlineData("SingleTuple", TypeRefKind.Named)]
    [InlineData("GenericOfTuple", TypeRefKind.Named)]
    [InlineData("NullableInt", TypeRefKind.Named)]
    [InlineData("NullablePoint", TypeRefKind.Named)]
    [InlineData("SpelledNullable", TypeRefKind.Named)]
    [InlineData("NullableTuple", TypeRefKind.Named)]
    [InlineData("NativeInt", TypeRefKind.Named)]
    [InlineData("NativeUInt", TypeRefKind.Named)]
    [InlineData("Pointer32", TypeRefKind.Named)]
    [InlineData("UnsignedPointer32", TypeRefKind.Named)]
    [InlineData("ClassParameter", TypeRefKind.TypeParameter)]
    [InlineData("GenericOfClassParameter", TypeRefKind.Named)]
    [InlineData("ArrayOfClassParameter", TypeRefKind.Array)]
    [InlineData("Text", TypeRefKind.Named)]
    [InlineData("Anything", TypeRefKind.Named)]
    [InlineData("Money", TypeRefKind.Named)]
    [InlineData("Nested", TypeRefKind.Named)]
    [InlineData("Span", TypeRefKind.Named)]
    [InlineData("ReadOnlySpan", TypeRefKind.Named)]
    [InlineData("Memory", TypeRefKind.Named)]
    [InlineData("ReadOnlyMemory", TypeRefKind.Named)]
    [InlineData("SpanEnumerator", TypeRefKind.Named)]
    [InlineData("NullableMemory", TypeRefKind.Named)]
    [InlineData("GenericOfSlice", TypeRefKind.Named)]
    [InlineData("Struct", TypeRefKind.Named)]
    [InlineData("KeywordNamespace", TypeRefKind.Named)]
    [InlineData("KeywordNamespaceGeneric", TypeRefKind.Named)]
    [InlineData("KeywordNamespaceNested", TypeRefKind.Named)]
    [InlineData("GenericOfKeywordNamespace", TypeRefKind.Named)]
    public void A_field_type_is_written_as_its_symbol_is(string field, TypeRefKind kind)
    {
        var type = FieldType(field);

        var written = AssertWritten(Fixture.Value, type);

        Assert.Equal(kind, written.Kind);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void A_method_type_parameter_is_written_as_its_symbol_is(int parameter)
    {
        var method = Holder().GetMembers("Generic").OfType<IMethodSymbol>().Single();

        AssertWritten(Fixture.Value, method.Parameters[parameter].Type);
    }

    [Fact]
    public void A_type_parameter_of_a_partial_methods_implementing_part_is_keyed_by_the_defining_parts_and_shown_by_its_own()
    {
        var defined = Fixture.Value.GetTypeByMetadataName("Shapes.Partial")!.GetMembers("Run").OfType<IMethodSymbol>()
                             .Single(method => method.PartialImplementationPart is not null);
        var implemented = defined.PartialImplementationPart!.Parameters[0].Type;

        var written = AssertWritten(Fixture.Value, implemented);

        Assert.Equal(TypeRefKind.TypeParameter, written.Kind);
        Assert.EndsWith(":TDefined", written.Key, StringComparison.Ordinal);
        Assert.Equal("TImplemented", written.Display);
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("empty")]
    [InlineData("lambda")]
    public void A_type_the_compiler_names_by_description_is_kept_as_written(string local)
    {
        var compilation = Fixture.Value;
        var tree = compilation.SyntaxTrees.Single();
        var declarator = tree.GetRoot().DescendantNodes().OfType<VariableDeclaratorSyntax>().Single(node => node.Identifier.Text == local);
        var type = ((ILocalSymbol)compilation.GetSemanticModel(tree).GetDeclaredSymbol(declarator)!).Type;

        var written = AssertWritten(compilation, type);

        Assert.Equal(TypeRefKind.Other, written.Kind);
    }

    [Theory]
    [InlineData("System.Nullable`1")]
    [InlineData("System.Collections.Generic.List`1")]
    [InlineData("System.Collections.Generic.List`1+Enumerator")]
    [InlineData("System.Span`1")]
    [InlineData("System.ValueTuple`2")]
    public void A_generic_definition_is_written_as_its_symbol_is(string metadataName)
    {
        AssertWritten(Fixture.Value, Fixture.Value.GetTypeByMetadataName(metadataName)!);
    }

    [Fact]
    public void An_unbound_generic_is_kept_as_written()
    {
        // `typeof(Dictionary<,>)` names the definition with its arguments left out; no value has that type.
        var unbound = Fixture.Value.GetTypeByMetadataName("System.Collections.Generic.Dictionary`2")!.ConstructUnboundGenericType();

        var written = AssertWritten(Fixture.Value, unbound);

        Assert.Equal(TypeRefKind.Other, written.Kind);
    }

    [Fact]
    public void An_extension_block_is_kept_as_written()
    {
        // A member of an extension block is lowered as the block's own where the DI index reads a registration it makes.
        var blocks = Fixture.Value.GetTypeByMetadataName("Shapes.Ext")!.GetTypeMembers().Where(type => type.IsExtension).ToArray();

        Assert.Equal(2, blocks.Length);
        Assert.All(blocks, block => Assert.Equal(TypeRefKind.Other, AssertWritten(Fixture.Value, block).Kind));
    }

    [Fact]
    public void A_multidimensional_array_of_rank_one_from_metadata_is_written_as_its_symbol_is()
    {
        // C# writes no such array, `int[*]`; metadata may declare one, so the fields are encoded here by hand against the runtime's
        // core library: Cells `int[*]`, Rows `int[*][]` (a vector of them) and Columns an `int[*]` shape over `int[]`.
        var compilation = CSharpCompilation.Create("VectorReader", [CSharpSyntaxTree.ParseText("public static class Reader { }")],
                                                   [MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                                                    MetadataReference.CreateFromImage(EmitVectors())],
                                                   new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var emitted = compilation.GetTypeByMetadataName("Vectors.Holder")!;

        foreach (var field in new[] { "Cells", "Rows", "Columns" })
        {
            var type = ((IFieldSymbol)emitted.GetMembers(field).Single()).Type;
            Assert.Contains(SymbolNames.Type(type), new[] { "int[*]", "int[][*]", "int[*][]" });
            AssertWritten(compilation, type);
        }
        Assert.False(((IArrayTypeSymbol)((IFieldSymbol)emitted.GetMembers("Cells").Single()).Type).IsSZArray);
    }

    [Fact]
    public void Without_a_core_library_no_slice_is_recognized()
    {
        // Such a compilation still answers System.Object, with a type in error its own assembly contains.
        var compilation = CSharpCompilation.Create("Bare", [CSharpSyntaxTree.ParseText("""
            namespace System
            {
                public readonly struct Span<T> { }
                public readonly struct ReadOnlySpan<T> { }
                public readonly struct Memory<T> { }
                public readonly struct ReadOnlyMemory<T> { }
            }
            """)]);

        foreach (var name in new[] { "System.Span`1", "System.ReadOnlySpan`1", "System.Memory`1", "System.ReadOnlyMemory`1" })
            Assert.Equal(RecognizedType.None, TypeRefHelper.GetTypeRef(compilation, compilation.Assembly.GetTypeByMetadataName(name)!).Recognized);
    }

    [Theory]
    [InlineData("Span", RecognizedType.Span)]
    [InlineData("ReadOnlySpan", RecognizedType.ReadOnlySpan)]
    [InlineData("Memory", RecognizedType.Memory)]
    [InlineData("ReadOnlyMemory", RecognizedType.ReadOnlyMemory)]
    [InlineData("ArrayOfSlices", RecognizedType.None)]
    [InlineData("SpanEnumerator", RecognizedType.None)]
    [InlineData("NullableMemory", RecognizedType.None)]
    [InlineData("GenericOfSlice", RecognizedType.None)]
    [InlineData("Struct", RecognizedType.None)]
    public void A_slice_is_recognized_by_its_definition(string field, RecognizedType recognized)
    {
        Assert.Equal(recognized, TypeRefHelper.GetTypeRef(Fixture.Value, FieldType(field)).Recognized);
    }

    [Fact]
    public void Memory_extensions_are_recognized_where_the_framework_declares_them()
    {
        var extensions = Fixture.Value.GetTypeByMetadataName("System.MemoryExtensions")!;

        Assert.Equal(RecognizedType.MemoryExtensions, TypeRefHelper.GetTypeRef(Fixture.Value, extensions).Recognized);
    }

    [Theory]
    [InlineData("System.Span`1")]
    [InlineData("System.Memory`1")]
    [InlineData("System.MemoryExtensions")]
    public void A_type_of_the_programs_own_with_a_framework_name_is_not_recognized(string metadataName)
    {
        var compilation = Compile("""
            namespace System
            {
                public readonly struct Span<T> { }
                public readonly struct Memory<T> { }
                public static class MemoryExtensions { }
            }
            """);
        var own = compilation.Assembly.GetTypeByMetadataName(metadataName)!;
        var type = own.IsGenericType ? own.Construct(compilation.GetSpecialType(SpecialType.System_Int32)) : own;

        var written = AssertWritten(compilation, type);

        Assert.Equal(RecognizedType.None, written.Recognized);
    }

    [Fact]
    public void One_type_seen_from_two_compilations_is_one_type()
    {
        var first = Compile("public static class First { }");
        var second = Compile("public static class Second { }");

        var one = TypeRefHelper.GetTypeRef(first, first.GetTypeByMetadataName("System.Collections.Generic.List`1")!
                                                        .Construct(first.GetSpecialType(SpecialType.System_String)));
        var other = TypeRefHelper.GetTypeRef(second, second.GetTypeByMetadataName("System.Collections.Generic.List`1")!
                                                           .Construct(second.GetSpecialType(SpecialType.System_String)));

        Assert.NotSame(one, other);
        Assert.Equal(one, other);
        Assert.Equal(one.GetHashCode(), other.GetHashCode());
    }

    [Fact]
    public void Two_type_parameters_written_alike_are_still_one_type()
    {
        // The equality of a type goes by its key and display name, the two texts the IR knew a type by, until step 4 of run E-types
        // compares types by structure; ADR 0046's parameter, one generic's at one position, is a temporary limit of PLAN. The TClass
        // of two classes is one key.
        var compilation = Compile("""
            public class Box<TClass> { public TClass Field; }
            public class Other<TClass> { public TClass Field; }
            """);
        var box = TypeRefHelper.GetTypeRef(compilation, ((IFieldSymbol)compilation.GetTypeByMetadataName("Box`1")!.GetMembers("Field").Single()).Type);
        var other = TypeRefHelper.GetTypeRef(compilation, ((IFieldSymbol)compilation.GetTypeByMetadataName("Other`1")!.GetMembers("Field").Single()).Type);

        Assert.Equal(box, other);
    }

    [Fact]
    public void A_type_nested_in_a_type_kept_as_written_is_kept_as_written()
    {
        // C# forbids a type in an extension block (CS9282), but the compiler still gives the class and the frontend lowers its
        // members; the key of a type nested in a generic block keys the block's parameters, which a block kept as written has not.
        var compilation = Compile("""
            public static class Ext
            {
                extension<T>(T[] values)
                {
                    public class Child { public object Read() => this; }
                }
            }
            """);
        Assert.Contains(compilation.GetDiagnostics(), diagnostic => diagnostic.Id == "CS9282");
        var tree = compilation.SyntaxTrees.Single();
        var child = compilation.GetSemanticModel(tree)
                               .GetDeclaredSymbol(tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().Single(type => type.Identifier.Text == "Child"))!;
        var read = child.GetMembers("Read").OfType<IMethodSymbol>().Single();
        var receiver = IrLowering.Lower(read, compilation, ROOT_DIRECTORY, CancellationToken.None).Body.Values
                                 .Single(value => value.Kind == IrValueKind.Receiver);

        var written = AssertWritten(compilation, child);

        Assert.Equal(TypeRefKind.Other, written.Kind);
        Assert.Same(written, receiver.TypeRef);
        Assert.Equal(receiver.ObjectTypeKey, written.Key);
        Assert.Equal(receiver.Type, written.Display);
    }

    [Fact]
    public void Two_values_of_one_written_value_type_of_two_assemblies_are_two_values()
    {
        // A value carries the key of no value type the analysis does not follow, so its texts are one for an enum N.E of assembly A
        // and one of assembly B; the type tells the two values apart, the owner's choice of 2026-12-12 for issue 598. No stage
        // compares or hashes a value record by value.
        var first = LowerParameter(EmitEnum("A"));
        var second = LowerParameter(EmitEnum("B"));

        Assert.Equal(first with { TypeRef = null }, second with { TypeRef = null });
        Assert.Equal("A:N.E", first.TypeRef!.Key);
        Assert.Equal("B:N.E", second.TypeRef!.Key);
        Assert.Equal(first.TypeRef.Display, second.TypeRef.Display);
        Assert.NotEqual(first, second);
    }

    private static TypeRef AssertWritten(Compilation compilation, ITypeSymbol type)
    {
        var written = TypeRefHelper.GetTypeRef(compilation, type);
        Assert.Equal(SymbolNames.TypeKey(type), written.Key);
        Assert.Equal(SymbolNames.Type(type), written.Display);
        Assert.Same(written, TypeRefHelper.GetTypeRef(compilation, type));
        return written;
    }

    /// <summary>An assembly whose type <c>Vectors.Holder</c> has three fields of multidimensional arrays of rank one.</summary>
    private static byte[] EmitVectors()
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("Vectors.dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("Vectors"), new Version(1, 0, 0, 0), default, default, 0,
                             System.Reflection.AssemblyHashAlgorithm.None);
        var core = typeof(object).Assembly.GetName();
        var coreReference = metadata.AddAssemblyReference(metadata.GetOrAddString(core.Name!), core.Version!, default,
                                                          metadata.GetOrAddBlob(core.GetPublicKeyToken()!), 0, default);
        var objectType = metadata.AddTypeReference(coreReference, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
        metadata.AddTypeDefinition(default, default, metadata.GetOrAddString("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1),
                                   MetadataTokens.MethodDefinitionHandle(1));

        void Field(string name, Action<SignatureTypeEncoder> encode)
        {
            var signature = new BlobBuilder();
            encode(new BlobEncoder(signature).FieldSignature());
            metadata.AddFieldDefinition(System.Reflection.FieldAttributes.Public, metadata.GetOrAddString(name), metadata.GetOrAddBlob(signature));
        }

        static void RankOne(ArrayShapeEncoder shape) => shape.Shape(1, [], []);
        Field("Cells", type => { type.Array(out var element, out var shape); element.Int32(); RankOne(shape); });
        Field("Rows", type => { type.SZArray().Array(out var element, out var shape); element.Int32(); RankOne(shape); });
        Field("Columns", type => { type.Array(out var element, out var shape); element.SZArray().Int32(); RankOne(shape); });
        metadata.AddTypeDefinition(System.Reflection.TypeAttributes.Public | System.Reflection.TypeAttributes.Class, metadata.GetOrAddString("Vectors"),
                                   metadata.GetOrAddString("Holder"), objectType, MetadataTokens.FieldDefinitionHandle(1),
                                   MetadataTokens.MethodDefinitionHandle(1));
        var image = new BlobBuilder();
        new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(metadata), new BlobBuilder()).Serialize(image);
        return image.ToArray();
    }

    /// <summary>An assembly of the given name that declares the enum <c>N.E</c>.</summary>
    /// <param name="assembly">The name of the assembly.</param>
    private static MetadataReference EmitEnum(string assembly)
    {
        var compilation = Compile("namespace N { public enum E { X } }", assembly);
        using var image = new MemoryStream();
        var emit = compilation.Emit(image);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
        return MetadataReference.CreateFromImage(image.ToArray());
    }

    /// <summary>The value the frontend lowers for the parameter of <c>Reader.Read(N.E value)</c>, compiled against the library.</summary>
    /// <param name="library">The assembly that declares <c>N.E</c>.</param>
    private static IrValue LowerParameter(MetadataReference library)
    {
        var compilation = Compile("public static class Reader { public static void Read(N.E value) { } }", references: [library]);
        Assert.Empty(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var read = compilation.GetTypeByMetadataName("Reader")!.GetMembers("Read").OfType<IMethodSymbol>().Single();
        return IrLowering.Lower(read, compilation, ROOT_DIRECTORY, CancellationToken.None).Body.Values
                         .Single(value => value.Kind == IrValueKind.Parameter);
    }

    private static ITypeSymbol FieldType(string field) => ((IFieldSymbol)Holder().GetMembers(field).Single()).Type;

    private static INamedTypeSymbol Holder() => Fixture.Value.GetTypeByMetadataName("Shapes.Holder`1")!;

    private static CSharpCompilation Compile(string source, string assembly = "TypeRefFixture", IEnumerable<MetadataReference>? references = null)
    {
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var referencePack = Path.GetFullPath(Path.Combine(runtime, "..", "..", "..", "packs", "Microsoft.NETCore.App.Ref",
                                                          Path.GetFileName(runtime), "ref", "net10.0"));
        Assert.True(Directory.Exists(referencePack), $"No .NET 10 reference pack at {referencePack}.");
        return CSharpCompilation.Create(assembly, [CSharpSyntaxTree.ParseText(source, path: Path.Combine(ROOT_DIRECTORY, "Fixture.cs"))],
                                        Directory.GetFiles(referencePack, "*.dll").Select(path => MetadataReference.CreateFromFile(path))
                                                 .Concat(references ?? []),
                                        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
    }
}
