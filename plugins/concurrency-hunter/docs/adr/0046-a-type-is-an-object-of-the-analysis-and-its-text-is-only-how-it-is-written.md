# A type is an object of the analysis, and its text is only how it is written

## Context

The analysis knows a type only as text, and as six texts: the name a report shows (`SymbolNames.Type`), the key a
resource's identity carries — the assembly, then the name with each type argument keyed in turn (`SymbolNames.TypeKey`) —,
the same without the outer assembly (`TypeIdentity`), the key with every assembly cut out (`DisplayType`), the metadata
name of a framework definition, and a declaration id. Each question about a type is answered by reading one of these texts:
whether it is a slice, a dictionary, a task, a `Nullable`, an array and of what, which assembly declares it, whether it
still names a type parameter. About a hundred places in the heap, the accesses, the call graph and the frontend do so, each
with a parser of its own.

A text answers a question about a type only as well as its reader reads it, and the readers disagree with the types:

- A check of a name before its first `<` takes an array of slices, `Memory<int>[]`, for a slice — the real pair a slice
  test lost on it is the case that opened this decision — and an array of dictionaries for a dictionary, a node kept as a
  value for a linked-list node, an array of tasks for a task.
- A check that cuts the assembly off takes a type with a framework name for the framework's, wherever it is declared: a
  package that brings its own `ConcurrentBag<T>` to an older target has it read as thread-safe. The recognizers of the
  engine were let match a type from metadata by its name alone, on the ground that the members they model behave alike on
  every supported target framework; that ground says nothing about a type the framework does not declare.
- A type parameter is keyed by its assembly and its name, so the parameters of two generics named alike are one key, and a
  substitution of one replaces the other.
- One field of a heap region, its type, holds a key for most regions, a display name for a delegate and for an object a
  collection call makes, and a literal for a grouping, so the readers that look the type up find nothing for those.

Two facts bound the answer. The analysis holds no compiler object: it is built and tested without Roslyn
([ADR 0002](0002-points-to-smt-and-a-normalized-ir-are-in-the-first-version.md), SPEC 2.2, TD-010), and the frontend is the
one place a symbol exists. And one type is seen from several compilations — a project referenced by another, a library and
the driver that calls it — whose symbols of that type are different objects; the key's text is what makes them one type
today. The text of a type also reaches the output: resource identities, region names in the expectations and
fingerprints carry the key.

## Decision

The analysis holds a type as an object of its own. Its text is made from it, and no decision of the analysis reads the
text.

- A **type** is a named type — its definition, which is the assembly that declares it, its namespace, its name, its
  arity and the type it is nested in, with its type arguments —, an array of an element type with its rank, a pointer to a
  type, or a type parameter, which is the parameter of one generic type or method at one position, whatever its name. A
  type the compiler only describes or cannot resolve — `dynamic`, a function pointer, an anonymous type or delegate, an
  extension block, an unbound generic, a type in error — is a type of a kind of its own: it keeps the texts the frontend
  writes for it and is no recognized type.
- Two types are equal when they are the same type: the same definition with equal arguments, the same kind of array of
  equal elements, the same parameter. A type is equal to itself whichever compilation it is seen from. The analysis may share
  one object for equal types; a number it gives a type is an identity and nothing more
  ([ADR 0040](0040-access-collection-walks-executions-on-several-threads-and-folds-them-in-their-order.md)).
- A type carries what the analysis asks of it: whether it is a value type, a reference type, an interface, a delegate or an
  enum, whether it is abstract or sealed, whether the program declares it in source, whether code of another assembly can
  name it, whether it is a special type of the language, and which **Recognized type** it is. The frontend reads each of
  these from the symbol, once, where the type is made.
- A recognized type is recognized by its definition, which the **framework** declares: its metadata name is one a
  recognizer names, and the assembly that declares it is an assembly of the shared framework `Microsoft.NETCore.App` or
  `Microsoft.AspNetCore.App` by both its name and its public key, whatever its version.
  - The framework is therefore the reference and implementation assemblies of those two frameworks with their facades
    (`netstandard`, `mscorlib`), a Microsoft package that carries one of those assemblies, with the same name and key,
    to a target the framework does not yet hold it on (`System.Memory`, `System.Threading.Tasks.Extensions`,
    `System.Collections.Immutable`, `Microsoft.Extensions.DependencyInjection.Abstractions`), and a framework assembly the
    analysis compiles from decompiled code, which keeps its own identity
    ([ADR 0028](0028-a-library-compiles-with-its-own-identity-references-and-sources.md)).
  - A type of the program's own, of a third-party package, of a Microsoft package whose assembly is no framework's, or of
    an assembly without the framework's key is not a recognized type, whatever it is named: its calls are resolved as any
    other type's.
  - The rule is one for slices, collections, tasks and every other recognized type. A recognizer is still bound to no
    version range: the members it models behave alike on every supported target framework.
  - The assemblies of the two frameworks are a table the analysis ships, the name and the key of each, written from the
    installed frameworks and compared with them by a test. The analysis never reads the frameworks of the machine it runs
    on, so its answer does not depend on what is installed there.
  - A question about a constructed type is asked of its definition and its arguments: an array of a recognized type, a type
    nested in one and a type that takes one as an argument are not that type.
- The frontend makes the type of everything the IR names from the symbol. A type that a library model names by text is
  read once, where the model is read; a declaration id is one text of a member and its types, and the reader that parses
  it makes the types it names.
- The texts of a type are written from it: the key, the type identity, the display name and the key without assemblies a
  region's name is made of. Where today's text is the type, it is written as it is today, character for character, so that
  a resource identity, a region's name and a fingerprint do not change. Where today's text is not the type — a display name
  or a literal standing for a region's type, two type parameters written as one — the type's own key is written, and the
  fingerprints that carried the old text change. Where the order of output follows the text of a type, it follows the
  written text.
- A heap region carries its type; where a region has no type — a task, a scope, a closure, a grouping — it has none, and
  no text stands in for it.

Rejected:

- **The compiler's symbol in the analysis.** The analysis would depend on Roslyn, against ADR 0002 and TD-010, and the
  same type seen from two compilations would be two symbols, whose equality the analysis would have to rebuild from text.
- **Parsing the existing text once, where it enters the analysis.** The key does not say what it names: a type parameter
  and a type of the same name in the same assembly are one key, a namespace and a containing type are both a dot, and a
  display name has no assembly at all. Nor does any text say whether a type is a value type, a delegate or a type of the
  program's own; those would still come from somewhere else.
- **A fact for each question, set where the type is known and carried on the operation**, as the frontend already marks a
  collection's key equality or a call it recognizes. It answers for the site the frontend lowered, not for the type a
  generic body is instantiated with: `new T()` is a slice only in the instances where `T` is one, which only the heap's
  substitution knows. A fact belongs to the type, and the type travels.
- **Mending each parser.** The parsers were mended one at a time before; the same reading of a name before its first `<`
  came back in another stage. A rule that no decision reads type text closes the family; mending does not.
- **A recognized type from any assembly, by its metadata name.** A program's or a package's type with a framework name
  would take the framework's semantics: a polyfill's own `ConcurrentBag<T>` would be read as thread-safe.
- **The assembly that declares `System.Object`.** A reference pack spreads the framework over many assemblies
  (`System.Collections`, `System.Memory`, `Microsoft.Extensions.*`), so the rule would refuse a collection, the DI locator and
  a span a package brings to an older target.
- **The framework's keys alone.** Microsoft signs packages outside the frameworks with the same keys — Entity Framework
  Core with ASP.NET Core's, `Microsoft.Bcl.AsyncInterfaces` with .NET's —, so a key says who signed an assembly, not
  whether the framework holds it.
- **The assembly's name alone.** An assembly without the framework's key, or with another one, may take any name.

## Consequences

- A decision that read a type's text right keeps its answer. One that read it wrong — an array or a nested type taken for
  what it holds, two type parameters taken for one — changes its answer, and each change is a correction the run that
  makes it names.
- On a program that uses a polyfill of a recognized type — a project's or a package's type with a framework name that the
  framework does not declare — the calls of that type stop being recognized and are resolved as any other type's, and its
  answers change where the decisions start asking the type; those changes are corrections as well.
- The demo's and eShop's answers are recorded anew where they move: the snapshots are rewritten and every moved finding is
  named with its cause; the demo's expectations change by hand, and only where they held the error. A corrected error that
  moved an answer of the demo or eShop gets a demo case, and so does the rule that a polyfill is not recognized, which no
  demo case settles yet (SPEC 12.3); any other correction gets a test of the change.
- Resource identities, region names and fingerprints keep their text where it is the type. A region whose type was
  written as a display name or a literal gets its type; where that text reached a resource identity, the identity and the
  fingerprint of its findings change, as do those that carried a key of the wrong type parameter.
- Code that reads the written key keeps working while it is written; the model generator, whose code is frozen, reads it
  until the generator is opened.
- The type reaches the IR before the analysis compares types by structure. Until step 4 of run E-types moves the program
  index and the substitution to the type, two types are equal when their key and their display name are, the two texts the
  IR knew a type by, so two type parameters written alike are one type, as they are one key. Where an IR record carried no
  key of its type, this interim equality is already finer than the record's text: a value carries no key of a value type
  the analysis does not follow, so two values whose value types share a display name and come from two assemblies are two
  values. No stage compares or hashes an IR record by value, so no answer sees it.
- The vocabulary gains **Type** and **Framework**, and **Recognized type** says by what a type is recognized.
- Library model files do not change: they name members and types by declaration ids, which stay their text.
- The cost of the text a region's identity holds — the keys of its type, of its creators and of its substitution — is not
  decided here; making identities of parts, as a resource's identity is made, is a question of its own.
