namespace ConcurrencyHunter.Core.Tests.Engine;

/// <summary>Each probe shares one singleton <c>Registry</c> between two hosted services. The first calls <c>Fill</c>
/// with a choice whose value can vary between runs. The second calls <c>Set</c>. Their accesses can overlap.
/// <para>The expected findings use the .NET window semantics documented by Microsoft Learn. <c>AsSpan</c>,
/// <c>AsMemory</c>, the implicit array-to-span conversion and the array constructors of <c>Span&lt;T&gt;</c> and
/// <c>Memory&lt;T&gt;</c> view the original array without copying it. <c>Slice</c> selects a portion
/// of its receiver and <c>Memory&lt;T&gt;.Span</c> covers the same storage as the memory. Cell <c>k</c> of a window
/// is array cell <c>start + k</c>. Returning, passing or storing a window preserves that storage. A span
/// constructed over <c>ref T</c> covers the referenced variable itself. A span over a string can only read its characters.</para>
/// <para>A conditional selects one of its alternatives. Array elements at different indices are separate storage locations
/// and casting an object reference back to its array type preserves the array (C# specification, expressions, arrays,
/// conversions and types). <c>Span&lt;T&gt;.Fill</c> writes each cell of its span. <c>Span&lt;T&gt;.CopyTo</c> and
/// <c>Memory&lt;T&gt;.CopyTo</c> read the whole source and write the same number of cells starting at the destination's
/// first cell. <c>BitConverter.ToInt32(ReadOnlySpan&lt;byte&gt;)</c> reads the first four bytes of its span.
/// <c>Task.Run</c> queues the delegate for execution on the thread pool. Waiting for it in <c>Fill</c> leaves
/// <c>Set</c> free to overlap it. Two accesses race when they can overlap on the same storage location without
/// synchronization and at least one writes.</para></summary>
public sealed partial class WindowHeapProbeTests
{
    private const string ARRAY_FIELDS = """
        private readonly int[] _cells = new int[4];
        private readonly int[] _other = new int[4];
        private readonly int[] _source = new int[2];
        private readonly int[] _sink = new int[4];
        private readonly byte[] _bytes = new byte[4];
        """;
    private const string FILL = "_registry.Fill(Environment.TickCount % 2 == 0);";
    private const string SET = "_registry.Set();";

    /// <summary>Each probe by name with the findings its fixture calls for, as <see cref="HostedServiceProbe.Describe"/> writes them.</summary>
    private static readonly Dictionary<string, (HostedServiceProbe Probe, string[] Truth)> Probes = new(StringComparer.Ordinal)
    {
        ["merged-span-cell"] = (Registry("""
            public void Fill(bool choose)
            {
                Span<int> w = choose ? _cells.AsSpan() : _other.AsSpan();
                /*@w*/w[0] = 1;
            }
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set"]),
        ["merged-span-other"] = (Registry("""
            public void Fill(bool choose)
            {
                Span<int> w = choose ? _cells.AsSpan() : _other.AsSpan();
                /*@w*/w[0] = 1;
            }
            public void Set() => _other[0] = 2;
            """), ["DCA1001 unprotected _other.[0]: Write Registry.Fill @w | Write Registry.Set"]),
        ["merged-span-outside"] = (Registry("""
            public void Fill(bool choose)
            {
                Span<int> w = choose ? _cells.AsSpan() : _other.AsSpan();
                /*@w*/w[0] = 1;
            }
            public void Set() => _cells[3] = 2;
            """), []),
        ["merged-span-at-1-cell"] = (Registry("""
            public void Fill(bool choose)
            {
                Span<int> w = choose ? _cells.AsSpan(1, 2) : _other.AsSpan(1, 2);
                /*@w*/w[0] = 1;
            }
            public void Set() => _cells[1] = 2;
            """), ["DCA1001 unprotected _cells.[1]: Write Registry.Fill @w | Write Registry.Set"]),
        ["merged-span-at-1-other"] = (Registry("""
            public void Fill(bool choose)
            {
                Span<int> w = choose ? _cells.AsSpan(1, 2) : _other.AsSpan(1, 2);
                /*@w*/w[0] = 1;
            }
            public void Set() => _other[1] = 2;
            """), ["DCA1001 unprotected _other.[1]: Write Registry.Fill @w | Write Registry.Set"]),
        ["merged-span-at-1-outside"] = (Registry("""
            public void Fill(bool choose)
            {
                Span<int> w = choose ? _cells.AsSpan(1, 2) : _other.AsSpan(1, 2);
                /*@w*/w[0] = 1;
            }
            public void Set() => _cells[3] = 2;
            """), []),
        ["merged-memory-cell"] = (Registry("""
            public void Fill(bool choose)
            {
                Memory<int> w = choose ? _cells.AsMemory() : _other.AsMemory();
                /*@w*/w.Span[0] = 1;
            }
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set"]),
        ["merged-memory-other"] = (Registry("""
            public void Fill(bool choose)
            {
                Memory<int> w = choose ? _cells.AsMemory() : _other.AsMemory();
                /*@w*/w.Span[0] = 1;
            }
            public void Set() => _other[0] = 2;
            """), ["DCA1001 unprotected _other.[0]: Write Registry.Fill @w | Write Registry.Set"]),
        ["merged-memory-outside"] = (Registry("""
            public void Fill(bool choose)
            {
                Memory<int> w = choose ? _cells.AsMemory() : _other.AsMemory();
                /*@w*/w.Span[0] = 1;
            }
            public void Set() => _cells[3] = 2;
            """), []),
        ["merged-memory-at-1-cell"] = (Registry("""
            public void Fill(bool choose)
            {
                Memory<int> w = choose ? _cells.AsMemory(1, 2) : _other.AsMemory(1, 2);
                /*@w*/w.Span[0] = 1;
            }
            public void Set() => _cells[1] = 2;
            """), ["DCA1001 unprotected _cells.[1]: Write Registry.Fill @w | Write Registry.Set"]),
        ["merged-memory-at-1-other"] = (Registry("""
            public void Fill(bool choose)
            {
                Memory<int> w = choose ? _cells.AsMemory(1, 2) : _other.AsMemory(1, 2);
                /*@w*/w.Span[0] = 1;
            }
            public void Set() => _other[1] = 2;
            """), ["DCA1001 unprotected _other.[1]: Write Registry.Fill @w | Write Registry.Set"]),
        ["merged-memory-at-1-outside"] = (Registry("""
            public void Fill(bool choose)
            {
                Memory<int> w = choose ? _cells.AsMemory(1, 2) : _other.AsMemory(1, 2);
                /*@w*/w.Span[0] = 1;
            }
            public void Set() => _cells[3] = 2;
            """), []),
        ["merged-span-ctor-cell"] = (Registry("""
            public void Fill(bool choose)
            {
                Span<int> w = choose ? new Span<int>(_cells) : new Span<int>(_other);
                /*@w*/w[0] = 1;
            }
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set"]),
        ["merged-span-ctor-other"] = (Registry("""
            public void Fill(bool choose)
            {
                Span<int> w = choose ? new Span<int>(_cells) : new Span<int>(_other);
                /*@w*/w[0] = 1;
            }
            public void Set() => _other[0] = 2;
            """), ["DCA1001 unprotected _other.[0]: Write Registry.Fill @w | Write Registry.Set"]),
        ["merged-span-ctor-outside"] = (Registry("""
            public void Fill(bool choose)
            {
                Span<int> w = choose ? new Span<int>(_cells) : new Span<int>(_other);
                /*@w*/w[0] = 1;
            }
            public void Set() => _cells[3] = 2;
            """), []),
        ["merged-memory-ctor-cell"] = (Registry("""
            public void Fill(bool choose)
            {
                Memory<int> w = choose ? new Memory<int>(_cells) : new Memory<int>(_other);
                /*@w*/w.Span[0] = 1;
            }
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set"]),
        ["merged-memory-ctor-other"] = (Registry("""
            public void Fill(bool choose)
            {
                Memory<int> w = choose ? new Memory<int>(_cells) : new Memory<int>(_other);
                /*@w*/w.Span[0] = 1;
            }
            public void Set() => _other[0] = 2;
            """), ["DCA1001 unprotected _other.[0]: Write Registry.Fill @w | Write Registry.Set"]),
        ["merged-memory-ctor-outside"] = (Registry("""
            public void Fill(bool choose)
            {
                Memory<int> w = choose ? new Memory<int>(_cells) : new Memory<int>(_other);
                /*@w*/w.Span[0] = 1;
            }
            public void Set() => _cells[3] = 2;
            """), []),
        ["merged-memory-ctor-at-1-cell"] = (Registry("""
            public void Fill(bool choose)
            {
                Memory<int> w = choose ? new Memory<int>(_cells, 1, 2) : new Memory<int>(_other, 1, 2);
                /*@w*/w.Span[0] = 1;
            }
            public void Set() => _cells[1] = 2;
            """), ["DCA1001 unprotected _cells.[1]: Write Registry.Fill @w | Write Registry.Set"]),
        ["merged-memory-ctor-at-1-other"] = (Registry("""
            public void Fill(bool choose)
            {
                Memory<int> w = choose ? new Memory<int>(_cells, 1, 2) : new Memory<int>(_other, 1, 2);
                /*@w*/w.Span[0] = 1;
            }
            public void Set() => _other[1] = 2;
            """), ["DCA1001 unprotected _other.[1]: Write Registry.Fill @w | Write Registry.Set"]),
        ["merged-memory-ctor-at-1-outside"] = (Registry("""
            public void Fill(bool choose)
            {
                Memory<int> w = choose ? new Memory<int>(_cells, 1, 2) : new Memory<int>(_other, 1, 2);
                /*@w*/w.Span[0] = 1;
            }
            public void Set() => _cells[3] = 2;
            """), []),
        ["merged-slice-at-1-cell"] = (Registry("""
            public void Fill(bool choose)
            {
                Span<int> w = choose ? _cells.AsSpan().Slice(1, 2) : _other.AsSpan().Slice(1, 2);
                /*@w*/w[0] = 1;
            }
            public void Set() => _cells[1] = 2;
            """), ["DCA1001 unprotected _cells.[1]: Write Registry.Fill @w | Write Registry.Set"]),
        ["merged-slice-at-1-other"] = (Registry("""
            public void Fill(bool choose)
            {
                Span<int> w = choose ? _cells.AsSpan().Slice(1, 2) : _other.AsSpan().Slice(1, 2);
                /*@w*/w[0] = 1;
            }
            public void Set() => _other[1] = 2;
            """), ["DCA1001 unprotected _other.[1]: Write Registry.Fill @w | Write Registry.Set"]),
        ["merged-slice-at-1-outside"] = (Registry("""
            public void Fill(bool choose)
            {
                Span<int> w = choose ? _cells.AsSpan().Slice(1, 2) : _other.AsSpan().Slice(1, 2);
                /*@w*/w[0] = 1;
            }
            public void Set() => _cells[3] = 2;
            """), []),
        ["merged-shifts-cell"] = (Registry("""
            public void Fill(bool choose)
            {
                Span<int> w = choose ? _cells.AsSpan(1, 2) : _other.AsSpan(2, 2);
                /*@w*/w[0] = 1;
            }
            public void Set() => _cells[1] = 2;
            """), ["DCA1001 unprotected _cells.[1]: Write Registry.Fill @w | Write Registry.Set"]),
        ["merged-shifts-other"] = (Registry("""
            public void Fill(bool choose)
            {
                Span<int> w = choose ? _cells.AsSpan(1, 2) : _other.AsSpan(2, 2);
                /*@w*/w[0] = 1;
            }
            public void Set() => _other[2] = 2;
            """), ["DCA1001 unprotected _other.[2]: Write Registry.Fill @w | Write Registry.Set"]),
        ["merged-shifts-outside"] = (Registry("""
            public void Fill(bool choose)
            {
                Span<int> w = choose ? _cells.AsSpan(1, 2) : _other.AsSpan(2, 2);
                /*@w*/w[0] = 1;
            }
            public void Set() => _cells[2] = 2;
            """), []),
        ["merged-conversion-cell"] = (Registry("""
            public void Fill(bool choose)
            {
                Span<int> w = choose ? _cells : _other;
                /*@w*/w[0] = 1;
            }
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set"]),

        ["returned-span-cell"] = (Registry("""
            private Span<int> Cut() => _cells.AsSpan();
            public void Fill(bool choose) => /*@w*/Cut()[0] = 1;
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set"]),
        ["returned-span-at-1-cell"] = (Registry("""
            private Span<int> Cut() => _cells.AsSpan(1, 2);
            public void Fill(bool choose) => /*@w*/Cut()[0] = 1;
            public void Set() => _cells[1] = 2;
            """), ["DCA1001 unprotected _cells.[1]: Write Registry.Fill @w | Write Registry.Set"]),
        ["returned-memory-cell"] = (Registry("""
            private Memory<int> Cut() => _cells.AsMemory();
            public void Fill(bool choose) => /*@w*/Cut().Span[0] = 1;
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set"]),
        ["returned-memory-at-1-cell"] = (Registry("""
            private Memory<int> Cut() => _cells.AsMemory(1, 2);
            public void Fill(bool choose) => /*@w*/Cut().Span[0] = 1;
            public void Set() => _cells[1] = 2;
            """), ["DCA1001 unprotected _cells.[1]: Write Registry.Fill @w | Write Registry.Set"]),
        ["returned-span-ctor-cell"] = (Registry("""
            private Span<int> Cut() => new Span<int>(_cells);
            public void Fill(bool choose) => /*@w*/Cut()[0] = 1;
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set"]),
        ["returned-memory-ctor-cell"] = (Registry("""
            private Memory<int> Cut() => new Memory<int>(_cells);
            public void Fill(bool choose) => /*@w*/Cut().Span[0] = 1;
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set"]),
        ["returned-memory-ctor-at-1-cell"] = (Registry("""
            private Memory<int> Cut() => new Memory<int>(_cells, 1, 2);
            public void Fill(bool choose) => /*@w*/Cut().Span[0] = 1;
            public void Set() => _cells[1] = 2;
            """), ["DCA1001 unprotected _cells.[1]: Write Registry.Fill @w | Write Registry.Set"]),
        ["returned-slice-at-1-cell"] = (Registry("""
            private Span<int> Cut() => _cells.AsSpan().Slice(1, 2);
            public void Fill(bool choose) => /*@w*/Cut()[0] = 1;
            public void Set() => _cells[1] = 2;
            """), ["DCA1001 unprotected _cells.[1]: Write Registry.Fill @w | Write Registry.Set"]),
        ["returned-span-outside"] = (Registry("""
            private Span<int> Cut() => _cells.AsSpan();
            public void Fill(bool choose) => /*@w*/Cut()[0] = 1;
            public void Set() => _cells[3] = 2;
            """), []),
        ["returned-memory-ctor-at-1-outside"] = (Registry("""
            private Memory<int> Cut() => new Memory<int>(_cells, 1, 2);
            public void Fill(bool choose) => /*@w*/Cut().Span[0] = 1;
            public void Set() => _cells[3] = 2;
            """), []),
        ["returned-span-at-1-before"] = (Registry("""
            private Span<int> Cut() => _cells.AsSpan(1, 2);
            public void Fill(bool choose) => /*@w*/Cut()[0] = 1;
            public void Set() => _cells[0] = 2;
            """), []),
        ["returned-memory-ctor-at-1-before"] = (Registry("""
            private Memory<int> Cut() => new Memory<int>(_cells, 1, 2);
            public void Fill(bool choose) => /*@w*/Cut().Span[0] = 1;
            public void Set() => _cells[0] = 2;
            """), []),

        ["returned-merged-span-cell"] = (Registry("""
            private Span<int> Cut(bool choose) => choose ? _cells.AsSpan() : _other.AsSpan();
            public void Fill(bool choose) => /*@w*/Cut(choose)[0] = 1;
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set"]),
        ["returned-merged-span-other"] = (Registry("""
            private Span<int> Cut(bool choose) => choose ? _cells.AsSpan() : _other.AsSpan();
            public void Fill(bool choose) => /*@w*/Cut(choose)[0] = 1;
            public void Set() => _other[0] = 2;
            """), ["DCA1001 unprotected _other.[0]: Write Registry.Fill @w | Write Registry.Set"]),
        ["returned-merged-memory-cell"] = (Registry("""
            private Memory<int> Cut(bool choose) => choose ? _cells.AsMemory() : _other.AsMemory();
            public void Fill(bool choose) => /*@w*/Cut(choose).Span[0] = 1;
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set"]),
        ["returned-merged-memory-other"] = (Registry("""
            private Memory<int> Cut(bool choose) => choose ? _cells.AsMemory() : _other.AsMemory();
            public void Fill(bool choose) => /*@w*/Cut(choose).Span[0] = 1;
            public void Set() => _other[0] = 2;
            """), ["DCA1001 unprotected _other.[0]: Write Registry.Fill @w | Write Registry.Set"]),
        ["returned-merged-memory-ctor-cell"] = (Registry("""
            private Memory<int> Cut(bool choose) => choose ? new Memory<int>(_cells) : new Memory<int>(_other);
            public void Fill(bool choose) => /*@w*/Cut(choose).Span[0] = 1;
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set"]),
        ["returned-merged-memory-ctor-other"] = (Registry("""
            private Memory<int> Cut(bool choose) => choose ? new Memory<int>(_cells) : new Memory<int>(_other);
            public void Fill(bool choose) => /*@w*/Cut(choose).Span[0] = 1;
            public void Set() => _other[0] = 2;
            """), ["DCA1001 unprotected _other.[0]: Write Registry.Fill @w | Write Registry.Set"]),

        ["callee-merged-span-cell"] = (Registry("""
            public void Fill(bool choose) => /*@use*/Write(choose ? _cells.AsSpan() : _other.AsSpan());
            private static void Write(Span<int> w) => /*@w*/w[0] = 1;
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Set | Write Registry.Write @w"]),
        ["callee-merged-span-other"] = (Registry("""
            public void Fill(bool choose) => /*@use*/Write(choose ? _cells.AsSpan() : _other.AsSpan());
            private static void Write(Span<int> w) => /*@w*/w[0] = 1;
            public void Set() => _other[0] = 2;
            """), ["DCA1001 unprotected _other.[0]: Write Registry.Set | Write Registry.Write @w"]),
        ["callee-merged-memory-cell"] = (Registry("""
            public void Fill(bool choose) => /*@use*/Write(choose ? _cells.AsMemory() : _other.AsMemory());
            private static void Write(Memory<int> w) => /*@w*/w.Span[0] = 1;
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Set | Write Registry.Write @w"]),
        ["callee-merged-memory-other"] = (Registry("""
            public void Fill(bool choose) => /*@use*/Write(choose ? _cells.AsMemory() : _other.AsMemory());
            private static void Write(Memory<int> w) => /*@w*/w.Span[0] = 1;
            public void Set() => _other[0] = 2;
            """), ["DCA1001 unprotected _other.[0]: Write Registry.Set | Write Registry.Write @w"]),
        ["callee-merged-memory-ctor-cell"] = (Registry("""
            public void Fill(bool choose) => /*@use*/Write(choose ? new Memory<int>(_cells) : new Memory<int>(_other));
            private static void Write(Memory<int> w) => /*@w*/w.Span[0] = 1;
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Set | Write Registry.Write @w"]),
        ["callee-merged-memory-ctor-other"] = (Registry("""
            public void Fill(bool choose) => /*@use*/Write(choose ? new Memory<int>(_cells) : new Memory<int>(_other));
            private static void Write(Memory<int> w) => /*@w*/w.Span[0] = 1;
            public void Set() => _other[0] = 2;
            """), ["DCA1001 unprotected _other.[0]: Write Registry.Set | Write Registry.Write @w"]),

        ["fill-span-cell"] = (Registry("""
            public void Fill(bool choose) => /*@use*/_cells.AsSpan().Fill(1);
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Fill @use | Write Registry.Set"]),
        ["fill-span-at-1-cell"] = (Registry("""
            public void Fill(bool choose) => /*@use*/_cells.AsSpan(1, 2).Fill(1);
            public void Set() => _cells[1] = 2;
            """), ["DCA1001 unprotected _cells.[1]: Write Registry.Fill @use | Write Registry.Set"]),
        ["fill-memory-cell"] = (Registry("""
            public void Fill(bool choose) => /*@use*/_cells.AsMemory().Span.Fill(1);
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Fill @use | Write Registry.Set"]),
        ["fill-memory-at-1-cell"] = (Registry("""
            public void Fill(bool choose) => /*@use*/_cells.AsMemory(1, 2).Span.Fill(1);
            public void Set() => _cells[1] = 2;
            """), ["DCA1001 unprotected _cells.[1]: Write Registry.Fill @use | Write Registry.Set"]),
        ["fill-span-ctor-cell"] = (Registry("""
            public void Fill(bool choose) => /*@use*/new Span<int>(_cells).Fill(1);
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Fill @use | Write Registry.Set"]),
        ["fill-memory-ctor-cell"] = (Registry("""
            public void Fill(bool choose) => /*@use*/new Memory<int>(_cells).Span.Fill(1);
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Fill @use | Write Registry.Set"]),
        ["fill-memory-ctor-at-1-cell"] = (Registry("""
            public void Fill(bool choose) => /*@use*/new Memory<int>(_cells, 1, 2).Span.Fill(1);
            public void Set() => _cells[1] = 2;
            """), ["DCA1001 unprotected _cells.[1]: Write Registry.Fill @use | Write Registry.Set"]),
        ["fill-slice-at-1-cell"] = (Registry("""
            public void Fill(bool choose) => /*@use*/_cells.AsSpan().Slice(1, 2).Fill(1);
            public void Set() => _cells[1] = 2;
            """), ["DCA1001 unprotected _cells.[1]: Write Registry.Fill @use | Write Registry.Set"]),
        ["fill-span-outside"] = (Registry("""
            public void Fill(bool choose) => /*@use*/_cells.AsSpan().Fill(1);
            public void Set() => _cells[3] = 2;
            """), ["DCA1001 unprotected _cells.[3]: Write Registry.Fill @use | Write Registry.Set"]),
        ["fill-span-at-1-outside"] = (Registry("""
            public void Fill(bool choose) => /*@use*/_cells.AsSpan(1, 2).Fill(1);
            public void Set() => _cells[3] = 2;
            """), []),

        ["copy-into-span-cell"] = (Registry("""
            public void Fill(bool choose) => /*@use*/_source.AsSpan().CopyTo(_cells.AsSpan());
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Fill @use | Write Registry.Set"]),
        ["copy-into-span-at-1-cell"] = (Registry("""
            public void Fill(bool choose) => /*@use*/_source.AsSpan().CopyTo(_cells.AsSpan(1, 2));
            public void Set() => _cells[1] = 2;
            """), ["DCA1001 unprotected _cells.[1]: Write Registry.Fill @use | Write Registry.Set"]),
        ["copy-into-memory-ctor-cell"] = (Registry("""
            public void Fill(bool choose) => /*@use*/_source.AsSpan().CopyTo(new Memory<int>(_cells).Span);
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Fill @use | Write Registry.Set"]),
        ["copy-into-memory-ctor-at-1-cell"] = (Registry("""
            public void Fill(bool choose) => /*@use*/_source.AsSpan().CopyTo(new Memory<int>(_cells, 1, 2).Span);
            public void Set() => _cells[1] = 2;
            """), ["DCA1001 unprotected _cells.[1]: Write Registry.Fill @use | Write Registry.Set"]),

        ["copy-from-span-cell"] = (Registry("""
            public void Fill(bool choose) => /*@use*/_cells.AsSpan().CopyTo(_sink);
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Read Registry.Fill @use | Write Registry.Set"]),
        ["copy-from-span-at-1-cell"] = (Registry("""
            public void Fill(bool choose) => /*@use*/_cells.AsSpan(1, 2).CopyTo(_sink);
            public void Set() => _cells[1] = 2;
            """), ["DCA1001 unprotected _cells.[1]: Read Registry.Fill @use | Write Registry.Set"]),
        ["copy-from-memory-cell"] = (Registry("""
            public void Fill(bool choose) => /*@use*/_cells.AsMemory().CopyTo(_sink);
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Read Registry.Fill @use | Write Registry.Set"]),
        ["copy-from-memory-at-1-cell"] = (Registry("""
            public void Fill(bool choose) => /*@use*/_cells.AsMemory(1, 2).CopyTo(_sink);
            public void Set() => _cells[1] = 2;
            """), ["DCA1001 unprotected _cells.[1]: Read Registry.Fill @use | Write Registry.Set"]),
        ["copy-from-memory-ctor-cell"] = (Registry("""
            public void Fill(bool choose) => /*@use*/new Memory<int>(_cells).CopyTo(_sink);
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Read Registry.Fill @use | Write Registry.Set"]),
        ["copy-from-memory-ctor-at-1-cell"] = (Registry("""
            public void Fill(bool choose) => /*@use*/new Memory<int>(_cells, 1, 2).CopyTo(_sink);
            public void Set() => _cells[1] = 2;
            """), ["DCA1001 unprotected _cells.[1]: Read Registry.Fill @use | Write Registry.Set"]),
        ["copy-from-span-read"] = (Registry("""
            public void Fill(bool choose) => /*@use*/_cells.AsSpan().CopyTo(_sink);
            public void Set() => _ = _cells[0];
            """), []),
        ["copy-from-memory-read"] = (Registry("""
            public void Fill(bool choose) => /*@use*/_cells.AsMemory().CopyTo(_sink);
            public void Set() => _ = _cells[0];
            """), []),

        ["task-run-memory-cell"] = (Registry("""
            public void Fill(bool choose)
            {
                Memory<int> w = _cells.AsMemory();
                Task.Run(() => /*@w*/w.Span[0] = 1).Wait();
            }
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set"]),
        ["task-run-memory-at-1-cell"] = (Registry("""
            public void Fill(bool choose)
            {
                Memory<int> w = _cells.AsMemory(1, 2);
                Task.Run(() => /*@w*/w.Span[0] = 1).Wait();
            }
            public void Set() => _cells[1] = 2;
            """), ["DCA1001 unprotected _cells.[1]: Write Registry.Fill @w | Write Registry.Set"]),
        ["task-run-memory-ctor-cell"] = (Registry("""
            public void Fill(bool choose)
            {
                Memory<int> w = new Memory<int>(_cells);
                Task.Run(() => /*@w*/w.Span[0] = 1).Wait();
            }
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set"]),
        ["task-run-memory-ctor-at-1-cell"] = (Registry("""
            public void Fill(bool choose)
            {
                Memory<int> w = new Memory<int>(_cells, 1, 2);
                Task.Run(() => /*@w*/w.Span[0] = 1).Wait();
            }
            public void Set() => _cells[1] = 2;
            """), ["DCA1001 unprotected _cells.[1]: Write Registry.Fill @w | Write Registry.Set"]),
        ["task-run-memory-at-1-before"] = (Registry("""
            public void Fill(bool choose)
            {
                Memory<int> w = _cells.AsMemory(1, 2);
                Task.Run(() => /*@w*/w.Span[0] = 1).Wait();
            }
            public void Set() => _cells[0] = 2;
            """), []),
        ["task-run-memory-ctor-at-1-before"] = (Registry("""
            public void Fill(bool choose)
            {
                Memory<int> w = new Memory<int>(_cells, 1, 2);
                Task.Run(() => /*@w*/w.Span[0] = 1).Wait();
            }
            public void Set() => _cells[0] = 2;
            """), []),

        ["stored-memory-cell"] = (Registry("""
            private readonly Memory<int> _window;
            public Registry() => _window = _cells.AsMemory();
            public void Fill(bool choose) => /*@w*/_window.Span[0] = 1;
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set"]),
        ["stored-memory-ctor-cell"] = (Registry("""
            private readonly Memory<int> _window;
            public Registry() => _window = new Memory<int>(_cells);
            public void Fill(bool choose) => /*@w*/_window.Span[0] = 1;
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Write Registry.Fill @w | Write Registry.Set"]),
        ["stored-memory-ctor-at-1-cell"] = (Registry("""
            private readonly Memory<int> _window;
            public Registry() => _window = new Memory<int>(_cells, 1, 2);
            public void Fill(bool choose) => /*@w*/_window.Span[0] = 1;
            public void Set() => _cells[1] = 2;
            """), ["DCA1001 unprotected _cells.[1]: Write Registry.Fill @w | Write Registry.Set"]),

        ["opaque-read-span-cell"] = (Registry("""
            public void Fill(bool choose) => _ = /*@use*/BitConverter.ToInt32(_bytes.AsSpan());
            public void Set() => _bytes[0] = 2;
            """), ["DCA1001 unprotected _bytes.[0]: Read Registry.Fill @use | Write Registry.Set"]),
        ["opaque-read-span-read"] = (Registry("""
            public void Fill(bool choose) => _ = /*@use*/BitConverter.ToInt32(_bytes.AsSpan());
            public void Set() => _ = _bytes[0];
            """), []),
        ["opaque-read-memory-cell"] = (Registry("""
            public void Fill(bool choose) => _ = /*@use*/BitConverter.ToInt32(_bytes.AsMemory().Span);
            public void Set() => _bytes[0] = 2;
            """), ["DCA1001 unprotected _bytes.[0]: Read Registry.Fill @use | Write Registry.Set"]),
        ["opaque-read-memory-read"] = (Registry("""
            public void Fill(bool choose) => _ = /*@use*/BitConverter.ToInt32(_bytes.AsMemory().Span);
            public void Set() => _ = _bytes[0];
            """), []),

        ["returned-read-only-span-cell"] = (Registry("""
            private ReadOnlySpan<int> Cut() => _cells.AsSpan();
            public void Fill(bool choose) => _ = /*@w*/Cut()[0];
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Read Registry.Fill @w | Write Registry.Set"]),
        ["task-run-read-only-memory-cell"] = (Registry("""
            public void Fill(bool choose)
            {
                ReadOnlyMemory<int> w = _cells.AsMemory();
                Task.Run(() => _ = /*@w*/w.Span[0]).Wait();
            }
            public void Set() => _cells[0] = 2;
            """), ["DCA1001 unprotected _cells.[0]: Read Registry.Fill @w | Write Registry.Set"]),
        ["ref-span-cell"] = (Registry("""
            private int _one;
            public void Fill(bool choose) => /*@w*/new Span<int>(ref _one)[0] = 1;
            public void Set() => _one = 2;
            """), ["DCA1001 unprotected _one: Write Registry.Fill @w | Write Registry.Set"]),
        ["ref-slot-cell"] = (Registry("""
            private int[] _slot = new int[4];
            public void Fill(bool choose) => /*@w*/new Span<int[]>(ref _slot)[0] = _other;
            public void Set() => _slot[0] = 2;
            """), ["DCA1001 unprotected _slot: Read Registry.Set | Write Registry.Fill @w"]),
        ["cast-as-span-cell"] = (Registry("""
            private readonly object _boxed = new int[4];
            public void Fill(bool choose) => /*@w*/((int[])_boxed).AsSpan()[0] = 1;
            public void Set() => ((int[])_boxed)[0] = 2;
            """), ["DCA1001 unprotected _boxed.[0]: Write Registry.Fill @w | Write Registry.Set"]),
        ["cast-memory-ctor-cell"] = (Registry("""
            private readonly object _boxed = new int[4];
            public void Fill(bool choose) => /*@w*/new Memory<int>((int[])_boxed).Span[0] = 1;
            public void Set() => ((int[])_boxed)[0] = 2;
            """), ["DCA1001 unprotected _boxed.[0]: Write Registry.Fill @w | Write Registry.Set"]),
        ["string-window-read"] = (Registry("""
            private string _text = "abcd";
            public void Fill(bool choose) => _ = /*@w*/_text.AsSpan()[0];
            public void Set() => _text = "efgh";
            """), ["DCA1001 unprotected _text: Read Registry.Fill @w | Write Registry.Set"]),
    };

    /// <summary>A probe of a <c>Registry</c> shared by two hosted services, each running one statement.</summary>
    /// <param name="members">The members of <c>Registry</c> in addition to the shared array fields.</param>
    /// <param name="first">The statement the first hosted service runs.</param>
    /// <param name="second">The statement the second hosted service runs.</param>
    private static HostedServiceProbe Registry(string members, string first = FILL, string second = SET) => new("Registry", $$"""
        public sealed class Registry
        {
            {{ARRAY_FIELDS}}
            {{members}}
        }
        """, first, second);
}
