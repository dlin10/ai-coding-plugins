# Concurrency Hunter — domain language

The vocabulary the server, the skill, the tool schemas and the report must use.

## Language

### The run

**Run**:
One invocation of the command, from the moment the skill starts it to its terminal status.
_Avoid_: scan, session, invocation, job

**Skill**:
The procedure the host's agent follows; it is the run's only orchestrator.
_Avoid_: adapter, plugin adapter, command adapter, workflow

**Server**:
The analyzer the skill reaches over MCP; it holds the run's state and its deadline, and never
starts AI work itself.
_Avoid_: engine (the analysis inside the server is not a separate thing the skill talks to), analyzer process, daemon

**Deadline**:
The fixed limit, measured from the run's start, after which the server accepts no AI result and
hands out no AI work.
_Avoid_: timeout, AI budget, time budget

**Late response**:
An AI result that reaches the server after the deadline or after cancellation; it is recorded as
late and never applied.
_Avoid_: stale response, orphan response

**Terminal status**:
The one word a run ends in: `CompleteWithFindings`, `CompleteClean`, `Incomplete`, `Failed` or
`Cancelled`.
_Avoid_: result, outcome, exit code

**Repository root**:
The folder whose `.concurrency-hunter/` holds what the team keeps for the analysis — suppressions and
**Library models**: the nearest folder at or above the solution's that already has a
`.concurrency-hunter/`, otherwise the root of the git work tree that holds the solution, otherwise
the solution's own folder. A solution nested inside a larger repository gets its own by creating
the folder beside it.
_Avoid_: workspace root, solution folder, git root (each is only one of the three answers)

### Execution

**Execution root**:
A point the framework or the runtime can start an independent execution from: an HTTP action, a
hosted service's `ExecuteAsync`, a timer callback, a gRPC method.
_Avoid_: entry point (cache-detective's word; a root is also where a spawn begins, which an entry point never is), handler, thread

**Spawn site**:
A call in user code that starts a new execution from the current one: `Task.Run`, `Thread.Start`,
a `Parallel` loop body, a fire-and-forget task, an `async void` call, a queued work item, a
continuation.
_Avoid_: fork, thread creation, background call

**Execution instance**:
One logical execution of a root or of a spawn; it is not an OS thread, and an `await` inside it
does not end it.
_Avoid_: thread, request, task (a `Task` is a handle the code holds, not the execution)

**Fire-and-forget**:
A task-returning call whose handle reaches no `await`, `Wait`, `WhenAll` or `WhenAny` on any path;
a handle stored and awaited elsewhere is a spawn with a join, not fire-and-forget.
_Avoid_: unawaited call, dropped task, background task

**Unknown execution**:
An execution the analysis knows will run some code without knowing which root or spawn runs it —
the enumeration of an iterator or a **Library sequence** that escaped to where the analysis cannot
follow it, or the
invocation of a delegate handed to an **Opaque call**. It may overlap every execution of its
process scope, itself included, and nothing orders it but the end of startup, and that only when
every execution that hands the delegate over, or creates the iterator, starts after startup. The
one exception to the overlap is a delegate handed at one site by an execution that runs once and
runs that site once: the call may run it many times, but one at a time, as a spawn from such a site
does not overlap itself.
_Avoid_: background execution, anonymous thread, somewhere

**Join**:
A point in an execution that runs only after another execution has ended: an `await`, `Wait`,
`Join`, `WhenAll`, `.Result` or `GetAwaiter().GetResult()` on a handle proven to be that execution's,
reached on every path including the exceptional ones. One region of a spawn's handle may stand for several
executions of one **Instance tree**: a body that reaches the spawn site both before it first suspends and in its
continuation, as a retry loop does, starts it from two executions. A handle of that region is proven to be the
execution the waiting execution itself started there — directly, or for an async call's task through a **Task
forwarder** it calls — and only when no task another execution started can reach the wait through that handle: the
start and the wait lie in one stretch of one run of the body, with no suspension between them; otherwise it is proven
to be none of them. A `WhenAny`, a wait that can return on a timeout, an event wait or a `Dispose()` is
not a join. Under the **Environment assumptions** an exception out of a blocking wait for a `Task` without a timeout or a token —
`Wait`, `.Result`, `GetAwaiter().GetResult()`, `Task.WaitAll` — arrives only after the tasks it waits for have completed, so the path
through its handler passes the join as the normal return does; in a process scope where code the analysis reaches installs a context or
interrupts a thread, and for a task created on a scheduler of the program, that exception orders nothing.
A task that can end with an exception while the work its own joins wait for is still running — the exception comes
before that join, from a throw or a call, or from an earlier `await` of the same task that skips it — has an exceptional
exit that is not the completion of that work: the exception out of an `await` or of a blocking wait for such a task orders
nothing about it, and the join the exception skips counts as passed only on the normal path.
_Avoid_: wait, sync point, completion (a completion is the end of an execution, a join is where someone relies on it)

**Task forwarder**:
A method, local function or lambda without `async` whose every `return` gives the task of one and the
same call it makes, once per run: an async call, or a call to another task forwarder, the task held in
a local or turned into itself (`AsTask()`, a `ValueTask` over it) on the way. A call made in a loop
whose last task is returned is not made once: the earlier passes' work is left behind. The task it returns is that call's
task, so a wait for it is a **Join** of that call's work wherever the forwarder is called — directly,
through a delegate, or through a dispatch with one target — and for a **Site pass** the work completes
where the forwarder's caller waits for that task, as it does up the async entries of a body that
suspends. A member whose returns give different calls' tasks on different paths, or a task it did not
start (a parameter, a field, `Task.CompletedTask`), forwards nothing.
_Avoid_: wrapper, pass-through, proxy task (a proxy task completes before the task it stands for and carries no join)

**Happens-before**:
The proven order of two execution events: a path through spawns, joins, continuations and startup
leads from one to the other, inside one instance tree whose root runs once. Two accesses with
happens-before in either direction never overlap; without it they may. A **Join** of a spawn site its
parent passes more than once orders the work of its own **Site pass** before the next pass of the same
site, however often the site repeats. The runs of a `sequential-awaited` call admitted per pass are
the work of its own pass, and the wait for its task right after the call is that join.
_Avoid_: sequential, ordered, before (a line above is not happens-before when a loop repeats it)

**Environment assumption**:
A fact about the thread or the process that the analysis assumes instead of proving (ADR 0030): a thread has
no synchronization context or task scheduler of its own unless code the analysis sees installs one, thread-pool
work starts with no context, and observers the program did not subscribe change nothing. Every
**Happens-before** edge holds under these assumptions.
_Avoid_: soundness hole, heuristic

**Instance tree**:
A root that runs at most once without overlapping itself, together with the executions started from
it and from its once-running descendants; its spawn and join edges hold for every instance they
connect, which makes it the only place a **Happens-before** path is trusted. A periodic timer or a
`Parallel` body inside it still overlaps itself. For the accesses to a `TreeConfined` region, one run
of the execution that created it is such a tree, however often that execution runs. A spawn site its
parent passes more than once stays inside the tree pass by pass: work that its own **Site pass**
joins is ordered before the next pass, and work no pass joins overlaps the work of every other pass.
_Avoid_: task tree, call tree, thread tree

**Site pass**:
One time the parent of a **Spawn site** reaches it: an iteration of a loop, one call of a helper called
twice, one run of the delegate of a built-in or project model's `sequential` or `sequential-awaited`
call. Several method instances that reach the site in one parent start one **Execution instance**
with a start for each; each start's pass is judged by its own start and wait, and the work is
ordered only when it is for every start. A **Join** on a handle proven to be the work this pass started, reached on every path from the
spawn to the next pass, orders that work before the next pass and before the parent's accesses after
the wait, and work that does not overlap itself loses its self-pair; the site still repeats, and the
iterations of one `Parallel` call or the callbacks of one periodic timer still overlap one another.
The parent must not overlap itself: the passes of an HTTP action keep their pairs. The runs of a
delegate with a `concurrent` relation or none are not passes: each may start before the previous
one's join.
A `sequential-awaited` call that the once-running execution makes again within its one run — in a
loop, or through a helper called twice — is admitted per pass: its runs are the work of the pass, and
the join is the wait for its task right after the call (an `await`, a blocking wait, or the return of
a member that has no task). When every path from the call to the next pass reaches that wait, the
exceptional paths too, the work of the pass completes ahead of the synchronous part of every run of
this and later passes, ahead of the other runs' continuations, and ahead of the parent's accesses
after the wait, in the body that makes the call and in what a body runs after it suspends. A body
that suspends hands its task to its caller, so the work is complete only where the caller waits for
that task, and so on up the async entries of the body. The delegate of another admitted call is such
an entry too: its suspension ends the work for the delegate's next run, because the library waits each
run's task, and for what follows the call's return only where the call's own task is waited at once. A method that a run and the pass both call is
a place of the pass wherever the pass calls it. A call that can come back to itself without reaching
the wait is admitted per pass all the same and keeps its pairs. The task join over all the runs of a call (**Join**) is built only
for a call admitted once per run of its execution.
_Avoid_: iteration (the iterations of a `Parallel` body overlap one another), attempt, round

**Construction**:
A constructor or type initializer running to produce an object or prepare a type. What it does to
the object it produces, or a type initializer to its own type's statics, nobody else can see unless
it publishes the object; everything else it touches belongs to the execution that triggered it: the
request that builds a controller, the first resolution of a singleton, the host starting its hosted
services, the first use of a type. Library generation makes an explicit exception for an
**Inert type initializer**; program analysis keeps the construction in its triggering execution.
_Avoid_: initialization (field initializers are part of a construction, not a separate thing), setup

**Inert type initializer**:
A library type initializer whose body is reachable and lowered and whose allocations, stores and
calls are solved in the heap, while its `TypeInitializer` execution collects no accesses or probe
firings, has no discovery target, code-flow step or construction edge, and attributes no semantic
gap to a root. The shared execution walk still assigns membership, parents the work it starts and
records its handoff of delegates to unseen code; that work has ordinary executions. The instance
still runs once for the proof of one object per process. Generation reads inert membership only
for allocation origin and a library static handed to unseen code by reference, as for a running
initializer; all its other membership readers exclude it. A type whose closed arguments contain
a driver type or an open type parameter at any depth runs its initializer even under `inert` or
`off`; a merged instance runs if any of its closed types runs.
_Avoid_: disabled initializer (an initializer left outside the set has no body in the analysis),
no execution (the inert execution still carries membership and work parenthood)

**Reachable set**:
The method bodies a run analyzes: everything the call graph reaches from an execution root or a
spawn site; a body outside it cannot execute in the process and is neither lowered nor counted
against coverage. When the **Model generator** analyses a library, the set is narrower: a virtual
or interface call reaches only the overrides of types the run constructs or boxes. When that library
is `System.Private.CoreLib`, the bodies of its resource-string type `System.SR` are never entered
either, nor those of a **Recognized type**, whose calls there are what they are in a program. A body
outside that set may still run, so a call into one is an **Opaque call**. An **Inert type initializer**
remains in the set; an initializer left outside it under `off` is neither lowered nor activated in
the heap. Program analysis and CoreLib generation use running initializers.
_Avoid_: scope, analyzed code, hot code

**Process scope**:
One application as it runs in one OS process: an executable project together with the projects it
loads; a test project is not one. A static field or a singleton reached from two process scopes is
two objects.
_Avoid_: solution, app, deployment, app domain

### The heap

**Type**:
A .NET type as the analysis knows it: a named type — the assembly that declares it, its namespace,
name and arity, the type it is nested in — with its type arguments, an array of an element type
with its rank, a pointer, a type parameter of one generic type or method, or a type the compiler
only describes — `dynamic`, a function pointer, an anonymous type, an extension block, an unbound
generic, a type in error —, which keeps the texts written for it. One type is the same type
whichever compilation it is seen from; two type parameters are two types however they are named.
What the analysis asks of a type — whether it is a value type, a delegate, a type the program
declares, one of the **Recognized types** — it asks of the type and never of how the type is
written: an array of slices is an array, and a type nested in a collection is not that collection.
The texts of a type — the name a report shows and the key a **Resource**'s identity and a
**Fingerprint** carry — are written from it.
_Avoid_: type key, type name, display name (ways of writing a type, not the type); symbol (the
compiler's object for a type, which only the frontend holds)

**Heap region**:
The identity of one object or one set of objects: an allocation site with its creation context, a
static storage, a modeled DI instance, a symbolic parameter or receiver, the closure an invocation of
a member, a lambda or a local function creates for the variables it declares that the lambdas and
local functions inside it capture, or a bounded summary
region. A struct is never a region of its own: kept in heap storage it is part of its holder's, and a
boxed struct is the box's region. A slice is the one exception: what one site cuts
is a region, which stands for the storage it is cut from, and the field that keeps the slice is
still a location of its holder.
_Avoid_: object, instance, allocation (a region may stand for many runtime objects)

**Unnamed object**:
An object a value may be at run time for which the heap has no **Heap region**: what a call the
analysis does not follow hands back — an **Opaque call**, a virtual, interface or delegate call with
no receiver object — and what code it could not lower produces. Whatever takes the value takes the
possibility with it: a field, a cell, a captured variable, a parameter, a result, a task's
completion. A value that names regions and may also be an unnamed object is named only in part — the
regions are not all it may be —, so it proves neither the identity of a lock nor the whole set of
bodies a call on it runs: such a call runs the bodies of the objects it names and is besides the
unresolved dispatch a call with no receiver object is. An object the analysis knows to be absent — a
null, a field read before its first write — is no unnamed object, and neither is what the heap
decides itself: what a field or a cell holds, what a parameter is passed, what a call into a body
the run has returns, what the DI container resolves.
_Avoid_: unknown object, partial value, regionless object, unfollowed value (a value whose origin
points-to does not follow may still be only named objects)

**Access path**:
The field-by-field route from a heap region to a location, with a selector where the location is an
element of an array, span or collection. A struct kept in a field, a static field or a cell is part of
that storage, not an object of its own, so the route runs on through the struct's fields:
`_state.Count` of a `Store` is the `Store`'s region with the path `_state`, `Count`. Writing the whole
struct writes each of its fields. A struct held by value — in a local, a by-value parameter or a
result — is a copy and no location at all; taking the copy reads the storage it was taken from.
_Avoid_: expression, member chain, variable (a local's name is never part of a path, save a captured
variable's: its **Capture cell** is a field of its closure)

**Resource**:
A heap region plus an access path: the unit two accesses are compared on. Two accesses meet on one
resource, and also where one path runs on from the other on the same region: the whole of a struct
meets each of its fields, and the pair is named by the longer path.
_Avoid_: shared state, variable, field (a field of two different regions is two resources)

**Selector**:
What the step of an access path that follows an array, span or collection picks out of it — the
path's last step, unless the cell holds a struct whose fields the path goes on through: a proven constant, a
symbolic expression or conservative range with the guards that bound it, or unknown. Two selectors
tell two locations apart only when their values are proven never to meet. A slice's selector is
counted in the storage the slice is cut from: the framework's spans are taken at their word, and any
other type's offset counts only where its own code proves it over values that cannot change once the
slice is constructed.
_Avoid_: index, key, subscript (an index is one shape a selector takes)

**Collection structure**:
A collection's own shape — its count, its slots and their order — as a resource separate from the
storage of any element. Two mutations of one collection conflict on its structure however far apart
their keys are proven to be.
_Avoid_: the collection, the container, bucket (the candidate index's cell)

**Element storage**:
The cells of an array or a collection, as a resource separate from its **Collection structure**, each
cell named by a selector; and the objects they hold — whatever an insertion, a copy from another
collection or an element write put there. Reading a cell yields what the storage holds, so an element
reaches as far as the collection holding it. A dictionary holds its keys apart from its values: a key
is held, and escapes with its dictionary, but it is never a cell.
_Avoid_: contents, items, elements (bare)

**Capture cell**:
The storage of a variable that a lambda or a local function captures: a field of the closure each
invocation of the body declaring the variable creates — the declaring member, or the lambda or local
function the variable is declared in — shared by that invocation and every nested body that captures
the variable, whether a delegate, a local function called directly or a lambda calling one. Every read
and write of the variable by such a body is an access on the cell, and what the variable holds is
reached through it. The closure is a heap region named after the declaring member, owned like an
object that invocation created, and the cell's path is the variable's name, numbered `#n` for the
n-th variable of that name the member declares after the first. Two nested bodies of one invocation
running in two executions share the cell; two invocations never do.
_Avoid_: display class (the compiler's type for it), captured local (the variable, not its storage)

**Completion value**:
The value a task completes with, and what an `await`, `.Result` or `GetResult()` on it yields: what
an async body returns, what the work of `Task.Run`, `StartNew` or a continuation returns, what
`FromResult` or a `ValueTask` is built from, what a `TaskCompletionSource` is set to, the completion
values of the tasks `WhenAll` waits for, and the task `WhenAny` picks. A value reached through a task
is the same value its producer handed over, as if it had been returned directly; a task whose
producer the analysis does not see completes with an unknown value.
_Avoid_: task result (the result of a task-returning call is the task), awaited value

**Ownership**:
What the analysis proved about who can reach a region: `Owned`, `ThreadConfined`, `TreeConfined`,
`Escaped`, `Shared` or `Unknown`, each with its evidence chain. A `TreeConfined` region is one that a
single execution creates and that, besides its creator, only the executions one run of the creator starts
reach — what it spawns, at any depth — and no shared root, so the objects two runs of the creator make
never meet; one its creator alone reaches is `ThreadConfined`.
_Avoid_: scope, lifetime (a DI lifetime is evidence for ownership, never the same thing)

**Fresh object**:
An object an access reaches directly through a value that holds only objects one invocation of a body
created — in the body the access is in, or in an invocation that handed the value down to it. A value is
handed down by a call the invocation waits for: the value is an argument of the call or the object the
call is made on, and the call's work is done before the invocation goes on — a direct call, or a delegate
the invocation runs in place, into a body that runs during the call and neither suspends nor returns a
task it forwards; an async
call, or a call to a **Task forwarder**, awaited right at the call; or the call whose task a Task
forwarder returns, when the forwarder made the value or was itself called one of these ways — and so on,
call within call, at any depth. Two invocations never reach each
other's fresh objects that way, and the accesses of one invocation follow one another, so two accesses
to fresh objects never make a candidate, however far the object has escaped. The **Unknown effect** of a
call handed a fresh object touches that object's own fields as a fresh object's. An access that reaches
the same object any other way — through a holder, a capture, a field of it, a spawn, a call awaited
later or not at all, a body that may also be handed a value of another origin, or a value a recursive call
hands its own body back — is not one, and pairs
unless the object's **Ownership** keeps the two accesses apart.
_Avoid_: new object, local object, unpublished object (it may already be published; what counts is how the access reaches it)

### Conflicts

**Access**:
One read, write, read-modify-write, atomic or compound operation, or **Unknown effect**, on a
resource, recorded once with the **Execution instances** that run it so, the protection held, and the
guard it runs under. Each of those instances gives it a root and the path that reaches it; two instances
that hold different protections at one site, or reach it in different instances of its body, make two
accesses.
_Avoid_: use, reference, touch

**Variant**:
One way an **Access** is reached: the **Execution root** it runs under, the root its call path
starts from, which is another one where several roots trigger one **Construction**, the call path,
the **Spawn sites** on it, the code flow and, for a read-modify-write, the loads it depends on. An
**Execution instance** that runs the access gives it a variant, or several where it reaches it by
several paths; instances that reach it alike share one.
_Avoid_: path, route (a variant also names the roots and the code flow), copy (the implementation's
record of one instance running one access)

**Candidate**:
A pair of accesses that passed the cheap resource, overlap and operation filters and still needs
refinement.
_Avoid_: potential race, pair, hit

**Witness**:
A pair of **Execution instances**, one running each **Access** of a **Candidate**, that may overlap:
what shows that the two accesses, each reached in one **Variant**, can conflict. A candidate has one
for each pair of its accesses' variants, the first such pair of instances in the order the analysis
collected them. A **Finding** reads every witness of its candidates for its confidence, uncertainty
and gap evidence, and an **Occurrence** shows one of them.
_Avoid_: proof (a witness shows that two instances may overlap, not that a race happens), sample,
hit, pair (bare)

**Bucket**:
One cell of the candidate index: the accesses of one process scope on one resource, and, apart from
them, a region's wildcard accesses. Two accesses are compared only when they share a bucket, when one
of them is in the wildcard bucket of a region the other's resource lies under, or when they lie on
the same path of an
open region and of one of its closed regions; so the number of comparisons is bounded by the
buckets, never by the square of all accesses. A field's resource lies under its own region; a
collection's cells and structure lie under every region through which an access reached the
collection.
_Avoid_: partition, group (a group is a report term), region (a region holds many buckets)

**Finding**:
A candidate the single conflict procedure classified under exactly one rule, `DCA1001` to `DCA1004`,
with its evidence, confidence and provenance. Its identity is the rule, the resource and the
unordered pair of access sites; the executions that reach those sites are its occurrences, not part
of it, so one pair of access sites never yields two findings, however many roots reach it.
_Avoid_: race, bug, warning, diagnostic (a diagnostic is what a provider reports about coverage)

**Occurrence**:
One way a finding's pair of access sites is reached: a pair of execution roots with the call path by
which the analysis reached each site from its root in the pair of **Execution instances** it shows.
A finding has one or more, at most one per pair of roots. Where one pair of roots reaches the sites
by several pairs of instances, in other instances of the objects, under other held protection or by
other call paths, the occurrence shows the least protected, then the one with the smallest instances,
then the best scored, then the first the analysis collected; the finding's confidence, uncertainty
and gap evidence read every such pair, not only the one shown. The report shows a few occurrences as
representative locations and counts the rest.
_Avoid_: instance, duplicate, hit

**Fingerprint**:
The stable name of a finding across runs and edits: a hash of the rule, the containing symbols of
both access sites, the resource's shape, the operation kinds and roles, and the protection result
kind. Moving lines, renaming a local or adding a caller does not change it; a different rule,
resource, access site or protection result does. A finding group's fingerprint is the same over its
rule and resource.
_Avoid_: id (the run-local `F1` the narrative cites), hash, key

**Protection**:
The synchronizer identity and mode an access must hold, as proved on every path reaching it; a
protection that may hold is evidence, never proof.
_Avoid_: lock (one of its kinds), guard (a guard is a path condition), synchronization

**Atomic operation**:
One read, write or read-modify-write the platform performs indivisibly on a single location:
`Interlocked`, `Volatile` and a `volatile` field. It is a property of the operation, never a
protection, and a read and a write that are each atomic do not make the pair between them atomic.
_Avoid_: lock-free, thread-safe, synchronized

**Protection result**:
What the analysis proved about a pair's common protection: `sufficient`, `partial`,
`different-identity`, `incompatible-mode` or `unprotected`. Only `sufficient` removes the pair; the
other four describe a finding.
_Avoid_: protection level, protection status, safe/unsafe

**Guard**:
The path condition an access runs under: the branch, type test, comparison or switch case that must
hold for control to reach it, in its own body or at any call on the path that reached it. A condition
a caller states on a value it passes constrains the parameter that value was passed as. Two accesses
whose guards cannot both hold never meet.
_Avoid_: protection, lock, condition (bare)

**Confidence label**:
The `High`, `Medium` or `Low` band a finding's confidence score falls in; the report's three
finding sections are confidence labels, and a group's label decides whether its **Narrative** is
mandatory.
_Avoid_: severity (the impact of a finding, assessed separately and never deciding either of those), level, priority

### What the analysis could not settle

**Known call**:
A call into a method whose body the run does not have and which a **Library model** describes for
that exact member and that version of its assembly; its effects are the ones the model gives, a
delegate it receives runs as the model's **Delegate fate** says, and it is never a **Semantic gap**.
The same member in a version no model covers is opaque.
_Avoid_: library call, recognized call, BCL call (a method is known by its model, not by who ships it)

**Framework**:
The assemblies of the shared frameworks `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App`,
each known by its name and public key and taken at any version: their reference and implementation
assemblies with their facades, a Microsoft package that carries one of them to a target the framework
does not yet hold it on, and one of them compiled from its decompiled code, which keeps its identity.
A type the framework declares is the framework's; a type of the program, of a third-party package, of
a Microsoft package whose assembly no framework holds, or of an assembly without the framework's key
is not, whatever it is named.
_Avoid_: BCL, platform, built-in (none of them says which assemblies), `System.*` (a name any assembly
can take)

**Recognized type**:
A **Type** the **Framework** declares whose calls the engine understands, outside the **Library
models**: the collections of the table, tasks, threads, timers and the thread pool, the locks,
`Interlocked` and `Volatile`, slices, a task's awaiters and the DI locator. It is recognized by its
definition: the metadata name the engine looks for, declared by the framework. A type of the program
or of a package with the same name is not recognized, and neither is an array of a recognized type, a
type nested in one or a type that only takes one as a type argument. A member the engine
understands is a lock,
a spawn, a join, an atomic operation or an access to a **Collection structure** and its **Element
storage**. Any other member of a collection has an **Unknown effect** on what the collection holds and
on its arguments; any other member of a slice or of an awaiter is an **Opaque call**, so the callback
an awaiter's `OnCompleted` is handed runs in an **Unknown execution**; any other member of a task, a
thread, a timer, a lock or the DI locator has an **Unknown effect** only on the arguments that can
carry the program's own objects — not on a delegate, the object a `Monitor` member locks or another
task, thread, timer or wait handle — since what those hold of the program's, a task's **Completion
value** among it, is reached only through the members the engine understands; one of `Interlocked` or
`Volatile` has none. None of them but a slice's or an awaiter's is ever a **Semantic gap**.
_Avoid_: built-in type, BCL type, known type (a **Known call** is one a model describes)

**Deep read**:
What a **Known call** does to an argument it consumes whole, as a serializer or a formatter does: a
read of every field of every region reachable from that argument, up to the depth the summaries are
bounded by, and a wildcard read beyond it. It reads private fields as well, because it stands for
whatever the argument's getters could read without running them. Reading every element is
enumerating, so an iterator or a **Library sequence** among what it reads is enumerated there, in the
caller's execution.
_Avoid_: serialization read, full read, recursive read

**Opaque call**:
A call into a method whose body the run does not have and which no **Library model** describes; its
effects are unknown, which is not the same as none. A call through an interface on an
array or a modelled collection is decided by the object its receiver points to: it is a call of the
member that object's type implements it with — for an explicit implementation, the public member it
stands for — and it is opaque only when that member is. Only a receiver the heap knows no object for
leaves it undecided. Work the analysis starts itself — a spawn's work, a timer's callback, a delegate
handed to an opaque call — that resolves to such a method is an opaque call too, made in the execution
that runs the work rather than where the work is started.
_Avoid_: external call, library call (a library method a model describes is not opaque), unknown call

**Unknown effect**:
What an unresolved **Opaque call** may do to what its receiver and arguments reach: read and write
every field, collection structure and cell reachable from them, up to the depth the summaries are
bounded by and a wildcard beyond it, as one access kind that conflicts like a write. Through a
receiver it reaches only the state of the type that declares the member, so a library member called
on a source object — a base constructor, an inherited `HttpContext` — sees none of the fields the
source declares; and it reaches a library object only through what the heap knows the object holds,
never the library object's own state. On a thread-safe collection's structure it is as atomic as
the collection's own members. On a region that belongs to one execution — `Owned` or `ThreadConfined`
— it only reads: the call neither changes such an object nor keeps it. A `readonly` field of an
object it only reads too, since nothing outside the object's construction can assign one but
reflection, whose calls get the whole effect there as well; what the field points to gets the whole
effect. Struct storage it may write may hold a value afterwards, as after a copy, so a `Nullable`
read from there boxes. Which slots it may write is one rule the heap and the accesses share — the
receiver restriction, the `readonly` rule and the depth bound above, and the same for a library
model's writes and outputs; the heap applies it before ownership exists, so storage of a region one
execution owns is marked as possibly holding a value although the access the effect makes there is
a read.
_Avoid_: havoc, unknown write, opaque write

**Semantic gap**:
A call the deterministic analysis could not reduce and that touches a mutable non-owned region, a
delegate, or feeds a shared region; a reflection, `dynamic`, unresolved-dispatch or unknown-library
call that touches none of those is not a gap. A virtual, interface or delegate call with no receiver
object is unresolved dispatch, and the same conditions decide whether it is a gap. A call never runs
on an object whose exact type the heap knows and which cannot be of the type that declares the called
member — an array can be a `Span<T>` or `ReadOnlySpan<T>`, since a span made from it is the array; a call whose every receiver object is excluded that way, and whose receiver comes from
nowhere the heap cannot follow, never runs at all: it is neither unresolved dispatch nor a gap. Only shared
regions count — `Escaped`, `Shared` or `Unknown` — so an object of one execution handed to the call
makes no gap; an array created at the call to carry its arguments — a `params` array, or an array
creation in the argument's place — is judged by its elements.
_Avoid_: unresolved (cache-detective's word for a different mechanism), unknown call, hole

**Deciding gap**:
A **Semantic gap** that decides one of a **Finding**'s checks, as the relationships below say. A
**Library model** applies before the analysis, so a call one answers is never a gap and never a
deciding gap; a gap that decides no check is still a semantic gap.
_Avoid_: blocking gap, critical gap, material gap (materiality ranks gaps; it does not decide checks)

**Gap packet**:
The bounded question the server hands the skill for one semantic gap: the call sites, the symbols,
the candidate targets, the constraints and the reason.
_Avoid_: prompt, request, task

**Inferred fact**:
An AI hypothesis about a target, effect, capture, escape, spawn or returned alias that passed the
server's validation and is marked as AI-derived wherever it is used.
_Avoid_: annotation (cache-detective's word, which carries no validation), assumption, guess

**Materiality**:
The rank of a semantic gap by how many roots and shared regions it can touch; it orders the queue
and the coverage section, and it never decides a terminal status. Roots count first, shared regions
break a tie, and call sites break the next; there is no combined score.
_Avoid_: severity, priority, blocking

**Coverage**:
The report's account of what the run analyzed and what it could not: loaded and skipped projects,
unsupported bodies, the operations inside reached bodies it could not lower, semantic gaps by
materiality, each **Deciding gap** with the findings it decides, the check it decides in each and its
call sites, each call a **Call-site analysis** was asked to answer with how it ended, which **Library
models** applied from which **Model layer**, and how many pairs each non-manual layer and the
**Call-site analysis** removed. Coverage is the same on every machine: it holds no time.
_Avoid_: scope, completeness score

### Libraries

**Library model**:
What the analysis knows about one member of one assembly version it has no body for: for each
argument and for the object it is called on, whether the member reads it deep, writes it, writes
the cells of an array and what it puts there, or leaves it alone; what it returns — the argument
itself, one of its elements, a new collection holding them, a **Library sequence** that yields them
when enumerated, a new object of its return type, or a **Kept object**; what it assigns to its `out`
and `ref` arguments; what it leaves with the object it is called on; and for each delegate it
receives, that delegate's **Delegate fate**. What a model does not say the member returns or
assigns is nothing the program can reach. A model belongs to exactly one **Model layer**. It holds
for every object its member is called on, unless it names a receiver type: then it applies only at
a call whose receiver expression has that type or a type derived from it, and elsewhere the member is
what it would be without that model.
_Avoid_: library semantics table, built-in semantics, stub, annotation

**Model layer**:
Where a **Library model** comes from, recorded as its provenance: built-in (shipped with the
plugin, whoever produced it — the owner by hand, the owner's regeneration of a **Census**, or AI working
for the owner; a built-in file does not record which), project (written by the team in the repository's
`.concurrency-hunter/models/`), generated
(by the **Model generator** in the run that records the repository's generated models, stored in the
same folder, which that run creates when the repository has none, and committed; every other run only
reads them) and AI. A generated model belongs to the assembly it describes:
a package's assembly by its name, version and MVID, an assembly of a shared framework by its name and
version within the framework's major version, whatever patch of the framework is installed. A project
model wins
over every other layer, including by declaring a member opaque, and two project models that
disagree about one member leave it opaque rather than handing it to another layer; the others apply
in the order built-in, generated, AI.
_Avoid_: source, tier, pack (a pack is how built-in models ship, not a layer), hand-written model (a
built-in model is one kind of entry, whoever wrote it)

**Census**:
The members a set of built-in **Library models** describes, chosen by what programs reach rather than
by the library's public surface. For `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` 10.0 it is
the members, other than `System.Private.CoreLib`'s, that runs of the demo and eShop reach, with the
members their generation reads; the owner regenerates it, and each regeneration finds it again from
those runs. For `System.Private.CoreLib` it is the members the demo and the corpora call. A member of a
census that has no model is a **Failed member**.
_Avoid_: snapshot (a snapshot records a measurement), surface, catalog

**Failed member**:
A member of a **Census** that ships by its declaration id alone: the owner's regeneration gave it no
model, and no other built-in entry describes it. A run treats its call as an **Opaque call**, counted
under `opaque-by-built-in`, and never generates it. The file keeps no reason; the regeneration's report
does.
_Avoid_: refusal (a **Generation refusal** is the generator's answer kept beside generated models), failed id

**Model lock**:
The committed record, next to the project models, of which exact members each overload pattern of
a project model stood for in each assembly version a run has met. A run adds the rows for a version
it meets for the first time, drops the rows of a pattern no project model names any more, and never
changes a row of a pattern that is still there, so a pattern that starts to match a new overload
shows up as a new row in review rather than as a silent change of meaning. Built-in models name
exact members and need no lock.
_Avoid_: lockfile of packages, cache (the lock records a resolution, not a result)

**Delegate fate**:
Where a delegate handed to a **Known call** runs, named by an execution the engine already has:
`invoke-now` (during the call, in the caller's execution — the later runs of a `sequential-awaited`
call in the call's continuation — and not kept afterwards), `iterator` (when
the returned sequence is enumerated, by whoever enumerates it), `holder` (wherever a member of the
object that keeps it runs), `di-factory` (where the service it builds is resolved, as often as its
lifetime says), `startup` (in startup), or `unknown-execution` (in an **Unknown execution**, as the
model's known answer rather than a gap); or `not-run`, when the call neither runs the delegate nor
keeps it, as removing an event handler or comparing two delegates does. A fate also says what each of the delegate's parameters is
handed — an argument of the call, the elements of one, what another delegate returned, a new object
the library made for it — and whether
what the delegate returns is part of what the call returns; what it does not name, the delegate is
handed nothing known. An `invoke-now` fate also says how the delegate's runs relate: `concurrent`,
where the call promises no order between them, which is what a fate that names no relation means;
`sequential`, one run at a time, each finishing with everything it waited for before the next one
starts; or `sequential-awaited`, for a delegate that returns a task, sequential, and the call awaits
the task each run returns before the next run starts and before the call itself completes. Only the
first run of a `sequential-awaited` call starts in the caller's execution: a later run starts once the
task of the run before it completes, in the call's continuation, where the earlier runs went on after
they first suspended, and it overlaps what the caller does after a call whose task it does not wait for.
_Avoid_: callback kind, invocation mode, effect (an effect is what happens to an argument)

**Library sequence**:
The sequence a **Known call** returns without enumerating anything yet, as a LINQ operator such as
`Where`, `Select` or `Take` does: it keeps the delegates whose fate is `iterator` and the sequences it
was built from, and yields what its model says. It is enumerated as an iterator is: whoever
enumerates it — a `foreach`, a **Deep read**, a copy into a collection — runs its delegates and
enumerates its sources in their own execution, and what its model says the call does to its
arguments happens there, not at the call. One that escapes to where the analysis cannot follow it is
enumerated, in addition, by an **Unknown execution**.
_Avoid_: lazy result, deferred query, LINQ iterator (the iterator is the user's `yield` method)

**Holder**:
A library object that keeps a delegate it was given and runs it in its own members: the object the
call returns — for a constructor, the object it creates — or the object the call is made on. An
object that only stores a delegate for other code to read and run, as an options bag does, is not a
holder: the delegate runs wherever that other code runs it. A holder's delegate runs wherever
any member of the holder runs, because only code that reaches the holder can reach the delegate; a
holder the heap cannot follow any more — handed to a call without a body other than as the object it
is called on, stored where a timer or the framework reads it — makes the delegate's fate
`unknown-execution` as well.
_Avoid_: container, owner (an owner is an execution, see **Ownership**)

**Kept object**:
An object a library object keeps after a **Known call** handed it over — the value a cache stores,
the object a factory made for it — and hands back to whoever calls a member its model says returns
what it keeps. Whoever reaches the keeper reaches the kept object, so an object kept by a shared
library object is shared however local the code that created it. Keepers the analysis has no object
for, and so cannot tell apart, keep into one store for each library type, shared by the whole
process scope. Nothing ever leaves the store: a removal is not modelled.
_Avoid_: cached value, held object (a **Holder** keeps a delegate), element (a collection's cells are
**Element storage**)

**Model generator**:
The part of the server that produces generated **Library models**: it compiles the library from its
**Original sources**, or from its decompiled code when it has none, with the library's own public key
and the references the library was built against, writes a **Driver** for each member it is asked to answer, analyses the driver with the same engine that analyses
the user's code, and records where each delegate ran and what each argument received. A call into
another assembly, other than `System.Private.CoreLib`, takes that member's built-in model or its
generated answer, never a project model; the members of other libraries it meets without an answer it
names to the run, which answers them in the same **Generation round**. Non-CoreLib
generation starts with **Inert type initializer** executions and repeats the whole member with
initializers left outside the set and **Recipe value** construction when the final fate pass or confirmation
exceeds 1,500 bodies. CoreLib keeps running initializers. One server constant limits a member to
120 seconds of its thread's CPU time across both attempts in a run, model evals and `generate`; the census run and the
CoreLib tool keep five minutes. The generation record names the answer treatment, every attempt and its stage times.
_Avoid_: model inference, AI generator (the generator runs no AI)

**Generation refusal**:
The **Model generator**'s answer that a member gets no generated **Library model**, with its cause:
the library does not compile, no **Driver** could be built, something the analysis cannot see
touched a probe, the member exhausted its 120-second CPU limit across its attempts (`timeout`), an
unseeded recipe static was read or written, or an excluded initializer could start work (`initializer-work-not-run`).
The `generate` command and model evals keep the generation record up to a timeout, including its
interrupted stage; a run keeps the refusal without a partial record. It is kept beside
the generated models, so a later run of the same **Generator version** reads it instead of
generating the member again. A member left
ungenerated for a reason of the run or the machine — the run's budget ran out, the run stopped, the
library's implementation is not on disk — has no refusal and is generated by a later run that generates. Neither is
an answer kept that rests on such a dependency, directly or along a chain of dependencies: an answer is
kept only once every dependency its generation saw has a kept answer that looks to it as it did then.
Until then it applies in that run only. Nor is any answer kept when its code, prepared before the member's
clocks start, is decompiled only for that run:
a model, refusal, timeout or budget cut still applies to dependent generations, the scope's layer and coverage,
but is not final. An answer that carries the view of such a dependency is not final either. A synthetic timeout
carries no dependency views, whatever the generation read before the cut; on the library's best code it can be kept.
Decompiled code is the best code when no portable CodeView entry exists, every queried symbol server persistently
has no usable PDB, a required document is neither embedded nor cached and has no source address or persistently
fails retrieval, or the sources do not compile. If that source compilation was refused while a document no method
names was unavailable offline or because of a transient failure, the decompiled code is for that run only.
Offline unavailability and transient retrieval failures instead make it code for that run only; a persistent
required-document failure takes precedence over either.
_Avoid_: generation error, failure (a refusal is an answer about the member, not a fault)

**Generator version**:
The identity of the code a generated **Library model** or **Generation refusal** came from: the
engine and the **Model generator** together, as the plugin was built from its sources, because the
generator's answers move with every part of the engine it reads. A file of generated models names
one generator version; for a run of another version the file holds no answers: a run that only reads
leaves those members **Opaque calls**, and a run that generates generates what it reaches, and its
first write replaces the file whole. While the generator's code is frozen the version is pinned: the
build takes a committed fingerprint instead of computing one, and the pin moves only when a fresh
generation of the demo's members answers differently. The built-in models need no generator
version: their owner decides when to generate them again. A **Census** names instead the engine
fingerprint it was generated with, the generator version without the built-in models, and a release
refuses a census whose engine fingerprint is not the tree's.
_Avoid_: plugin version, release (a release changes it, but so does every change between two)

**Generation budget**:
The time a run that generates may spend in the **Model generator**. Only two runs generate: the run
that records a repository's committed generated models and the owner's run that regenerates a
**Census**; every other run reads the generated files and generates nothing. The budget is one limit
for the whole run and one for each member, counted in the CPU time of the thread that generates it,
with a wall-clock backstop of four member limits for a member that waits. The recording run's limit,
the recording limit, is large enough that one run answers every target; that run generates four
members at once. The census run has a run limit of its own, twelve hours, four workers too, and a
member limit of five minutes. A member that reaches its own limit gets a **Generation refusal**; the members the run's
limit did not reach stay **Opaque calls** in that run. The budget never changes the **Terminal
status**, and the scope's analyses between **Generation rounds** are no part of it. Retrieval of
**Original sources** finishes before the member's clocks start and counts against none of the member's CPU or
wall-clock limits or the run, recording and census limits; it is absent from the answer's seconds and stages.
The MCP run's thirty-minute wall-clock deadline includes retrieval; its cancellation writes no member answer.
_Avoid_: deadline (the **Deadline** counts the run's wall time), timeout (a member's limit is one part of it)

**Generation round**:
One step of a run's generated layer in a scope: every target of the scope's last analysis that has no
answer yet, and every member of another library a generation of the round names without an answer, gets
one — from its file of generated models, or from the **Model generator** within the **Generation
budget**. The round takes its members from one queue: the targets first, then every other member by the
rank of its assembly, so that a member a generation names is generated before the members waiting to read
it; a member whose dependency's answer changed is generated again in the same round. The round ends when
the queue is empty. In the run that records a repository's committed generated models, four threads take from the
queue, and the round ends when it is empty and none of them has a member in flight. The scope is analysed again with every answer so far when the answers its targets get applied differ
from those its last analysis read; a refusal where the call was opaque changes nothing. The rounds of a
scope end when no target is left that a file or the budget can still answer, no member waits to be
generated again, and the last analysis read what the answers apply; the scope's result is its last
analysis. A run that only reads the files makes the same rounds over the stored answers.
_Avoid_: iteration, pass (a fixpoint pass is the engine's), wave

**Original sources**:
The documents a library assembly was compiled from, as its own portable PDB lists them with their checksums:
embedded in the PDB, read from the **Source cache**, or fetched through Source Link. A document is accepted only
when its bytes as received or after LF-to-CRLF conversion match its PDB checksum; the matching form is compiled.
The PDB id comes from the portable CodeView entry, not a ReadyToRun assembly's Windows ni.pdb entry. The PDB is
sought embedded, beside the dll, in the cache, then on Microsoft's and NuGet's symbol servers by its portable SSQP
key; NuGet is queried only with the dll's PdbChecksum as SymbolChecksum. The PDB's id and any dll checksum must match.
A library compiles from its sources with the PDB's preprocessor symbols and language version when all documents
with methods are available; a document no method names may be absent. Missing assembly-level attributes come
without duplicates from the dll's same attribute output used by decompilation, preserving its identity and friends.
Otherwise, or when the source compilation is refused, it compiles from decompiled code. Sharing that compilation
does not share a caller's code kind, reason or right to keep its answer. A member's original text is its document
and lines from the PDB. Retrieval uses HTTPS and HTTPS redirects without credentials or cookies; a host that
answers 401, 403 or 407, or stalls for thirty seconds including on its response body, is skipped for the run with
that persistent or transient cause.
_Avoid_: published sources, repository sources (a repository's head is another build)

**Source cache**:
The machine's store of the PDBs and **Original sources** the plugin downloaded,
`%LOCALAPPDATA%\concurrency-hunter\sources\`, keyed by PDB id, shared by every repository and never
part of one.
_Avoid_: symbol cache (it holds documents too), models folder

**Offline mode**:
A run, `metrics` or `generate` that sends no request to the network: the **Model generator** reads only
the disk and the **Source cache**. Online is the normal mode.
_Avoid_: air-gapped mode, no-network flag

**Driver**:
A small program the **Model generator** synthesizes from one member's signature: an action that calls
the member with probe lambdas and probe objects and, in further actions, enumerates the result or
calls each member of the object that may keep the delegate. Where a probe lambda's write lands is the
answer for a delegate; what the member did to a probe object is the answer for an argument.
_Avoid_: harness, test, stub

**Recipe value**:
A library value the **Driver** builds before seeds for a loaded closed static storage whose type
initializer is left outside the set. Its sources, at every object-holding depth, are constructors,
factories, internal constructors of the library copy, concrete implementations of interfaces or
abstract types, or a shared static value of another assembly. A struct containing references needs
such a source too, never `default`. Probes, driver subclasses, delegates, expression trees,
containers and the library's own statics are not sources. Its whole graph has library-before-call
origin, as if made by a running type initializer, including the same mixed origin when a creator
instance also runs in setup or an action. It is optional and is not a **Seed**: failure leaves the
closed storage unseeded, and a read or write through it outside setup refuses the model. Discovery
of new closed storage repeats synthesis, seeding and holder confirmation to a fixed point.
_Avoid_: static seed, user object, default value, probe

**Seed**:
A user object the **Driver** adds, before it calls the member, to every field that could hold one —
in the library objects it hands over and in the library's static fields — because a program may
have put its own object there: a converter in serializer options, a writer given to
`Console.SetOut`. Every member of a seed stands in for user code: a value the library hands it is a
value user code received, which a **Library model** writes as a **Deep read** of it, and a delegate
handed to it runs in an **Unknown execution**. A seed only adds to what the field already holds, and
never makes a
value that came from a call without a body look followed. A **Recipe value** supplies library state
before seeds are added and is not a seed; ordinary seed opening keeps its readonly rules. Only the
`off` library copy opens recipe statics for writes, while its analysis retains the ordinary copy's
readonly facts.
_Avoid_: stub, mock, placeholder

**Open-world rule**:
Library code is not a closed world: a delegate the **Model generator** saw run and still kept after
the call, or that anything the analysis cannot see may have reached — a call without a body, a
dispatch with no receiver object, code it could not lower — may be run later by code no root
reaches, so its fate is `unknown-execution`. Only a delegate that nothing keeps and nothing unseen
reached — and that the analysis followed into the call at all — is known not to run (`not-run`). An observed trigger list is never taken as complete. A probe or a **Seed** stands for a user object of any type a program could declare, so a type test narrows it only to a type no program can derive from. The
same holds for what a member does to its arguments: the accesses the
driver saw to the objects it handed over are a lower bound, so when anything the analysis cannot
see — a call without a body, an **Unknown execution** — reached those objects, the member gets no
generated model at all rather than a partial one. In a **Call-site analysis** the program is the real
one, so nothing stands in for it: what the library keeps is open only where code the analysis cannot
see reaches it.
_Avoid_: conservative default, fallback

**Call-site analysis**:
The answer to a **Deciding gap** at a call that decides a check, read from the library's own code: the
called member's body, compiled as the **Model generator** compiles the library, analysed in the scope
together with the bodies of the library calls whose results reach that call's receiver and arguments,
so the receiver is the object the library made, with the fields it set. The unit admitted is the call
in the program's code, not the member: another call of the same member that decides nothing keeps
what it had. Library bodies none of those calls reach stay outside the analysis, and every other call
into the library keeps its **Library model** or stays an **Opaque call**. Only a member of a package is analysed this way: a **Deciding gap** on a member of a shared
framework stays a gap. The library bodies a call and the calls that made its receiver and arguments
can reach are bounded by their number, counted before the heap is solved and never by time, so one
program gets one answer on every machine; a call past the bound keeps its gap. An
analysis that answers one gap can show another that decides the same **Finding** — an outer library
call whose delegate makes the inner one — so the scope is analysed again with the call sites of the
gaps the last analysis found deciding admitted as well, for a fixed number of rounds at most.
No **Seed** is added, and the library's type initializers are **Inert type initializers**.
A library body reached from one of these calls in the program's code carries that call's place, so
the objects library bodies create are apart per call site in the program's code however much library
code the calls share; the library's static storage stays one, as it is in the process. The objects one
call site's library bodies create on its successive calls share one region, and two calls touch them
apart where the accesses reach them as **Fresh objects**.
_Avoid_: inlining (the body is analysed in the scope, not copied into the caller), on-demand
generation (it produces no model)

**Library-internal object**:
An object a library body allocated during a **Call-site analysis** that no place in the program's code
refers to: no value of a program body — a local, a parameter, the result of a call — and no field, cell
or captured variable of an object the program created or of the program's own storage. A reference
held by a library object or by the library's static storage does not count, so the inside of a library
object the program holds is library-internal while that object itself is not. Two accesses made by
library bodies to a library-internal object never pair: only the library reaches that state, and the
library answers for it. An access made by the program's code, an object the program created, the
library's static storage itself, and an object whose holders the analysis cannot tell keep their pairs.
_Avoid_: private object (says nothing about who created it), owned object (ownership is about who
accesses a region, not who refers to it), thread-safe (the rule proves no synchronization)

**Unsafe narrowing**:
A generated answer that claims less than the truth: a **Delegate fate** other than the true one,
unless it is `unknown-execution`, or `holder` on the returned object where the truth is `iterator`,
since enumerating a result calls its members, or the truth is `not-run`, which every answer covers
(an answered `not-run` claims less than any other truth); or a **Library model** that leaves out a read, a
write, a kept value or a result the member has, or describes a member that should stay opaque. The
model evals count it, and it must be zero; an answer wider than the truth is safe, only less useful.
_Avoid_: false negative (a finding the report misses), wrong label

### The report

**Finding group**:
The findings of one rule on one resource, shown in the report with their representative locations
and the sum of their occurrences.
_Avoid_: cluster, issue, bucket (a bucket is the candidate index's word)

**Skeleton**:
The part of the report the server renders on its own: every finding's paths, evidence, protection
result, event sequence and fingerprint, plus status, coverage and diagnostics.
_Avoid_: template, draft, structured report (that is `findings.json`)

**Narrative**:
The text the AI adds to one finding group or to the run: the interleaving in words, why the
protection is insufficient, and the fix suggestions; it cites evidence and never restates it.
_Avoid_: explanation, summary (the executive summary is the run's narrative), commentary

**Report bundle**:
The three files one run leaves behind: `report.md`, `findings.json` and `run-metadata.json`.
_Avoid_: output, artifacts, results folder

**Suppression**:
A user's decision to hide one finding from the report, with a mandatory reason: an attribute on the
method or type holding one of the accesses, or a fingerprint entry in the repository's suppression
file; it changes presentation only and is never evidence of safety.
_Avoid_: baseline, exclusion, ignore, whitelist

## Relationships

- A **Run** is orchestrated by the **Skill** and held by the **Server**; nothing else takes part in it.
- A **Run** has exactly one **Deadline** and ends in exactly one **Terminal status**.
- A **Late response** belongs to a **Run** but changes nothing in it.
- A **Resource** belongs to exactly one **Heap region**; a **Heap region** has exactly one **Ownership** at a time.
- A **Semantic gap** yields exactly one **Gap packet** and zero or more **Inferred facts**; every gap, resolved or not, appears in **Coverage**.
- A **Semantic gap** never changes a **Terminal status**; only a phase that did not finish does.
- A **Semantic gap** makes a **Finding** uncertain only when it decides one of the finding's checks:
  one of its accesses is the gap's unknown effect, or its resource, its ordering or its protection
  came through the gap's call. A gap that merely lies on a call path before an access leaves the
  finding as it is. A pair of accesses that reaches a finding and that an unresolved gap decides loses
  score on the check the gap decides and is never above Medium; a finding takes the best of all the
  pairs that reach it, so one pair no gap decides can keep it High, and the gap is still named.
- A delegate handed to an **Opaque call** runs in an **Unknown execution**; nothing orders it with
  the execution that made the call. What it captures of that execution's own objects it touches as
  that execution does, so they stay confined; on a shared object it overlaps everything.
- An **Opaque call** changes no object's **Ownership**: an object of one execution it receives is
  only read, and a shared object it reaches gets the whole **Unknown effect**. A **Construction**
  that hands a shared object it produces to one has published it.
- Two **Accesses** on one **Resource** form a **Candidate** when two **Execution instances**, one running each, may overlap. They form one per pair of the instances' roots and, where each access is reported on its own resource object, one per which of the two runs first; two instances of one execution have no first, so there the access the content of the two puts first counts as first. Each pair of the two accesses' **Variants** gives it a **Witness**, the first pair of instances reaching them so that may overlap, and a **Candidate** becomes at most one **Finding**.
- Two **Accesses** are compared only inside one **Bucket** or across the wildcard and open-region joins the bucket's definition names; an access in no bucket is compared with nothing.
- A **Finding** has one or more **Occurrences**; a new **Execution root** reaching its access sites adds an occurrence and changes neither the finding nor its **Fingerprint**.
- A file **Suppression** names a **Fingerprint** and nothing else.
- An **Execution root** starts one or more **Execution instances**; a **Spawn site** starts one from inside another.
- Two **Accesses** form a **Candidate** only when no **Happens-before** orders them; happens-before removes pairs and never adds one. Startup precedes every instance of every root. See `docs/adr/0008`.
- A **Fire-and-forget** spawn and an `async void` call have no **Join**.
- An iterator's body runs in the **Execution instance** that enumerates it, at the enumeration, never at the call that creates it; an iterator that reaches a consumer the analysis cannot follow is enumerated by an **Unknown execution** as well. See `docs/adr/0011`.
- A **Construction** belongs to the **Execution instance** that triggers it; its accesses to the object it produces form no **Candidate** unless it publishes the object.
- An **Opaque call** becomes a **Semantic gap** only under the gap's conditions; every other opaque call is counted in **Coverage**.
- A **Known call** into a member of an immutable framework type touches nothing only when every argument it receives is immutable too; an argument that is not gets that argument's own effect, such as a **Deep read**.
- A **Known call** runs a delegate it receives only as its model's **Delegate fate** says; a member that takes a delegate its model gives no fate for is an **Opaque call**, and a lambda that becomes an expression tree is data, not code.
- A **Kept object** has the **Ownership** of what reaches it through its keeper: kept by a shared
  library object, or by keepers the analysis cannot tell apart, it is shared, even when the
  execution that created it is the only one that touches it directly.
- A **Library model** from the generated or the AI **Model layer** may remove pairs the **Unknown effect** of the same call would have made; **Coverage** counts, per layer, the pairs it removed. No model proves protection, and the only happens-before a model proves is the `sequential` or `sequential-awaited` relation of a built-in or project model: the runs of a `sequential` delegate go one at a time in the caller's execution, each finishing with everything it waited for before the next one starts; waiting for a `sequential-awaited` call's task waits for the task of every run of its delegate, and those tasks never overlap one another. A generated model proves no order.
- The **Model generator** follows the **Open-world rule**: a delegate is `invoke-now` only when it ran during the call and nothing keeps it afterwards, and an object is a **Holder** only when it keeps the delegate and one of its own members was seen running it; from then on the delegate runs wherever any member of the holder runs, not only at the calls the **Driver** happened to observe.
- A write or read through a reference — a ref-returning indexer, a ref local or return, an `out` or `ref` argument — is an **Access** to the location the reference names; one whose location the analysis cannot trace is counted in **Coverage** and never dropped.
- An **Execution root** belongs to one or more **Process scopes**; two **Accesses** form a **Candidate** only inside one **Process scope**.
- A **Finding group** has exactly one **Skeleton** and at most one **Narrative**; a group whose **Confidence label** is High or Medium makes the run `Incomplete` without a **Narrative**, a Low group does not.

## Example dialogue

> **Dev:** "When the **Deadline** hits, who kills the subagents the **Skill** started?"
> **Domain expert:** "Nobody can, reliably. The **Server** stops handing out work and marks whatever
> arrives afterwards a **Late response**. The **Skill** is told not to start more. That is the whole
> guarantee, and the **Terminal status** says `Incomplete` with the reason."

## Flagged ambiguities

- "Plugin adapter" could name a program that waits for the run's terminal state and cancels AI
  sessions. Resolved: no such program exists on any host; the **Skill** is the orchestrator and the
  **Server** is a state machine. See `docs/adr/0001`.
- "Sharing is decided by DI lifetime" was proposed and rejected: a lifetime is one source of
  evidence for a region's **Ownership**, and objects that never pass through DI need the same
  identity. See `docs/adr/0002`.
- "High and Medium groups" in the SPEC could be read as severity or as confidence. Resolved: they
  are **Confidence labels**; severity is impact, is assessed separately, and neither orders the
  report's sections nor makes a narrative mandatory.
- "Material gap" could be read as a status condition (a material gap forcing `Incomplete`).
  Resolved: **Materiality** is a rank, `Incomplete` means a phase did not finish, and the queue of
  **Gap packets** has no budget other than the **Deadline**.
- A sharing key for each access (process, invocation, root scope, hosted instance) could stand in
  for **Ownership**. Resolved: there is no sharing key; a region carries its ownership and evidence
  chain, and ownership is the one account of who can reach a region.
- A finding could be read as one pair of roots reaching a pair of access sites, with the roots in
  its fingerprint. Resolved: a **Finding** is the pair of access sites, the roots are its
  **Occurrences**, and the **Fingerprint** carries no root, so a new caller of a shared helper
  neither adds a finding nor invalidates a suppression. See `docs/adr/0007`.
- A solution could be read as one program. Resolved: a solution may hold several applications, and
  the unit two accesses must share is a **Process scope**. See `docs/adr/0005`.
- An **Opaque call** whose **Semantic gap** stays unresolved could be read as touching nothing or as
  a write. Resolved: it may read and may write whatever its receiver and arguments reach, so on
  either side of a pair it conflicts like a write, and it never proves safety.
- Whether an entity an EF Core query returns belongs to the `DbContext` that produced it. Resolved:
  only when entity tracking is proven for that query, and tracking that is not proven does not prove
  the entity isolated either. EF Core never yields a database verdict.
- A library object's own state — a `DbContext`'s change tracker, an `HttpClient`'s default headers —
  could be read as a **Resource** a **Known call** reads or writes. Resolved: it is not a resource.
  A **Known call** is described only by what it does to its arguments, so a member that changes that
  state is not known and stays an **Opaque call**, while one that only reads it is known and touches
  nothing. A member whose only change to that state is keeping what it was handed — protobuf's
  `RepeatedField<T>.Add` keeps its item — is known, and its model says so as a **Kept object**. The
  `DbContext` and `DbSet` members are the exception the SPEC fixes as opaque persistence.
- An object handed over through a `Channel<T>` could be linked from the writer to the reader.
  Resolved for the first version: the object the reader gets back is not linked to the written one,
  and when the written object is shared the write is a **Semantic gap**, so the producer–consumer
  pair shows as uncertainty, never as safety. Linking the two waits for the second-wave `Channel`
  semantics (PRD 8).
- An object of one execution handed to an **Opaque call** could be read as escaping, since unknown
  code might keep it. Resolved by measurement: that reading made every per-request object passed to
  a view, a mapper or a LINQ operator pair with itself across requests — 913 new findings on eShop
  against 2. The call only reads such an object and leaves its **Ownership** as it was; what unknown
  code does with it is a question for an **Inferred fact**.
- Library semantics could be read as a hand-written table of C# families, where a library member
  that takes a delegate cannot be known. Resolved: they are **Library models** in **Model layers**,
  most of them generated from decompiled code, and a delegate's **Delegate fate** is one of the
  engine's own executions. See `docs/adr/0012`.
- Library code the analysis reads as source could be taken as a closed world, where a stored
  delegate no root calls never runs. Resolved by measurement: a protobuf parser's factory, which the
  framework calls for every message, lost its finding that way with no gap and no counter. The
  **Open-world rule** makes such a delegate `unknown-execution`.
- The calls a **Driver** observed to run a kept delegate could be taken as the full list. Resolved:
  a circuit breaker's driver saw `Isolate` run the break callback and missed `Execute`, which runs
  it on a failure. A **Holder** runs its delegate wherever any of its members runs.
- "AI does not suppress deterministic findings" (PRD G6) could be read as forbidding any model from
  a non-manual layer to remove a pair the **Unknown effect** made. Resolved: generated and AI models
  may remove such pairs, and **Coverage** counts them per layer; no model proves protection, only a
  built-in or project model's `sequential` or `sequential-awaited` relation proves happens-before,
  and a project model can override any other.
- A member of a **Recognized type** that no recognizer understands — `List<T>.Reverse()`,
  `HashSet<T>.UnionWith` — could be read as touching nothing, because the engine owns its type.
  Resolved by a probe: a `foreach` over a shared list met no `Reverse`, `Sort()`, `InsertRange`,
  `RemoveRange`, `TrimExcess`, `Capacity` or `CopyTo` in another execution. Owning a type says its
  calls are no **Semantic gap**, not that they have no effect.
- "Recognized by name" could be read as matching the text a type is written in, or any type that
  bears a framework name. Resolved: a **Type** is recognized by its definition, which the **Framework**
  declares; a program's or a package's type with the same name is not recognized, and the text a type
  is written in decides nothing — an array, a nested type or a type argument is a type of its own. See
  `docs/adr/0046`.
