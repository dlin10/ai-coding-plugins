# A slice is an object that stands for the storage it is cut from

## Context

A slice — a `Span<T>`, `ReadOnlySpan<T>`, `Memory<T>` or `ReadOnlyMemory<T>` over an array, which the tests and the
records of run 5g E1 call a window — is a view of part of an array and owns no storage. The analysis keeps where a
slice was cut in two ways. Inside one body and along a call path the summary keeps the array, the start, the length,
and a start that is an expression (TD-043). Through the heap — a field, a capture, a result, a cell, a merge — a slice
over a whole array is given the array's own points-to, so that it is its array and nothing else, and a slice cut with a
start (`a.AsMemory(1, 2)`, `new Memory<int>(a, 1, 2)`, `m.Slice(1)`) has no value at all: it reaches no array, and a
write through it pairs with no access to the array's cells (issue 580). Giving it the array's points-to as well would
name the wrong cell: `_window.Span[0]` over `a.AsMemory(1, 2)` writes `a[1]`.

Taking a slice for its array costs something even where the cells are right. The field that keeps the slice counts as
a field that holds the array, so a cell reached through it is named after the slice's field (issue 545). The object a
slice's constructor allocates is taken for fresh storage, whatever array it covers (issue 578). And an array found
where a slice is expected has to be read as "from its first cell", a convention nothing checks.

So for each array a slice may be cut from, the analysis has to know where the slice starts and how long it is, and to
keep the two together: a field that holds `a.AsMemory(1, 2)` or `b.AsMemory(2, 2)` writes `a[1]` or `b[2]` at index 0,
never `a[2]` or `b[1]`.

The design first planned kept that beside the points-to sets: a table, filled during the solve, from a place and an
array to the starts and lengths seen there. Every way a value travels would then carry the table as well — stores to
fields and statics, element storage, capture cells, parameters, results, yields, completion values, kept objects,
struct copies — each written on its own. A way nobody wrote leaves a place whose array is known and whose start looks
proven, because another store proved one; a pair is then removed on a fact that is not there, and nothing shows it.
The table is also a second fixpoint inside the first: a start learned late must wake the readers of a set that did not
grow. A trial of such a table on a copy of a struct with a slice in a field found three separate omissions — not
reading the table's content, not counting its growth as progress, not copying when the number of regions is unchanged
— each of which loses a real pair.

The engine already has an object that is another collection wherever it goes. A live `Keys` or `Values` view of a
`Dictionary` is an object made at its call, with a slot that holds the dictionary, and the accesses stage asks what a
region stands for before it names a collection
([ADR 0010](0010-a-collections-structure-is-a-resource-of-its-own.md)).

## Decision

A slice is an object of its own, made where it is cut, that **stands for** the storage it is cut from.

- The summary gives the result of every recognized framework member that makes a slice — `AsSpan` and `AsMemory`, a
  constructor of the four types over an array, the conversion of an array, `Slice` — an object at that site, as it
  gives a live view one, and stores in a slot of that object what the slice is cut from: the array, or the slice
  `Slice` was called on. `Span` of a `Memory<T>` or `ReadOnlyMemory<T>` is the slice it is called on. A constructor
  over an array has no effect on the array's cells, with a start or without one. The solver treats the object as any
  other: none of its transfers knows about slices.
- The start and the length are constants of the site, kept in the summary of its body; a slice made without a start
  begins at the first cell and runs the whole length of what it is cut from. They do not travel. A start or a length
  that is not a constant is unknown there; inside a body and along a call path the summary binds it (TD-043, TD-092).
- The accesses stage asks the solved heap ([ADR 0016](0016-the-heap-is-frozen-after-the-solve.md)) what a region
  stands for and unrolls the chain down to its arrays, adding up the starts and taking the length of the last cut. The
  answer is a list of pairs: an array, and either its start and length or the fact that they are unknown. No caller
  gets the array without them. A chain that comes back to a region it has passed, or is longer than a limit the server
  sets, gives the arrays it reaches with start and length unknown.
- The cell `slice[i]` is cell `start + i` of the array for `0 ≤ i < length`, and an index proven outside that range
  makes no access. With start and length unknown it is any cell of that array.
- A value or a place that holds several slices — a field stored from two sites, a merge inside a body — gives an
  access to each array with that slice's start: at the same site, in the same execution, under the same guards, with
  its selector and its selector term counted in that array's cells. There is no merged slice: slices that differ keep
  their own starts. Two such accesses that meet one access of another execution are two candidates, and the solver is
  asked about each. Past the limit of slices one value holds, the arrays stay and their starts are unknown.
- What the object's cells hold is what the array's cells hold: an object written through the slice is in the array's
  element storage, and a read through the slice yields what that storage holds.
- A span made over a variable by reference, `new Span<T>(ref v)` or `new ReadOnlySpan<T>(in v)`, is the same kind of
  object: it stands for the variable's place, with length 1 (issue 582).
- Cutting a slice allocates no storage. An access through a slice is an access to a **Fresh object** only where every
  storage the slice stands for is one
  ([ADR 0034](0034-a-fresh-object-reaches-the-calls-its-invocation-waits-for.md), issue 578).
- A slice type of the program's own keeps its rule: its offset counts only where its own code proves it (TD-043).

The rule is one-sided, as TD-092's is: start and length narrow the cells of a slice only where the site that cut it
states them as constants, or the summary binds them inside a body and along a call path; everything else is any cell
of the arrays the heap names. A slice whose storage the heap does not name stands for nothing, and the call that made
it is the gap.

Rejected:

- **A table of starts and lengths beside the fields**, for the reasons above.
- **A start and length on every member of a points-to set.** It changes the type every transfer and every reader of
  the heap handles, for the values of four types.
- **A kind of region of its own, named by its array, start and length.** It needs no site, but every decision the
  engine takes by kind — which executions create a region, which library it belongs to, how it is named without its
  context — would need a rule for it. The number of regions would be bounded only by a limit on the slices of one
  array, and which slices fall under the limit would depend on the order of the solve.
- **The array's points-to for every slice, start unknown, as the whole answer.** It reaches the array and pairs the
  slice with every cell of it: two executions that write the two halves of one buffer through slices kept in fields
  would pair.
- **A slice over a whole array as the array itself, and an object only where there is a start.** One thing would have
  two forms in the heap, each with rules of its own, and the costs of taking a slice for its array would stay for the
  commonest slice: its field holding the array, its constructor taken for fresh storage, and an array in a slice's
  place read as "from the first cell" by convention.

## Consequences

- A slice that is returned, captured, stored, merged, copied inside a struct or handed to a task reaches its array's
  cells with its own start, and no transfer of the solver changes. A slice stored late is a new member of a set and
  wakes its readers as any member does.
- That a start is right rests on two things: that the object arrives, which is the heap's own business for every
  object, and the unrolling, which is one function.
- The field that keeps a slice holds the slice and not the array, so nothing takes it for a field of the array. How a
  cell reached through a slice is named is decided by
  [ADR 0045](0045-a-cell-reached-through-a-slice-is-named-by-the-field-that-holds-its-array.md).
- A start or a length that is not a constant is lost through the heap, and the slice is any cell of its array there:
  two executions that write disjoint parts of a buffer through slices cut at computed offsets and kept in fields pair.
  This is a published limit.
- The solve makes one more region for each site that makes a slice, in each of its contexts.
- `CONTEXT.md` says a struct is never a region of its own. A slice is the exception: it is an immutable value, so
  every copy of what one site made is the same value, and one region stands for them all. The field that keeps a slice
  is still a location of its holder, not of the slice.
