# A cell reached through a slice is named by the field that holds its array

## Context

A cell of a collection is one resource by whichever path the collection came: two accesses to it pair by the
collection and the selector (TD-070, TD-075). What an access is named by is another matter. An access through a field
that holds the collection is named by that field. An access to a collection reached without its field — a merge, a
cell of another collection, a capture, a helper's result — is named by the field that holds the collection (TD-070).

An access through a field that keeps a slice is named by the slice's field: `_window.Span[0]` over `Store.Cells` is
reported as `Registry._window[0]`, and the same cell written as `Cells[0]` is reported as `Store.Cells[0]` (issue
545). A pair with the first is named the same way, so a race on a cell is shown under a field that holds no storage,
in a group apart from the other pairs on that cell. The name also carries more than a name today: the region it names
decides ownership. A slice kept in a field of an object made per call, over an array a singleton holds, is taken for
storage of that per-call object, and the pair of a write through it is suppressed.

A slice is an object that stands for its array
([ADR 0043](0043-a-slice-is-an-object-that-stands-for-the-storage-it-is-cut-from.md)), so the field that keeps it holds
the slice and not the array: the access is one to a collection reached without its field.

An attempt in run 5g E1 named such an access after the array's holder by replacing the access's region, member, storage
and path with the holder's. The region of an access also decides which wildcard it meets and whose ownership it has, so
the renaming lost real pairs — the first holder was a field of a per-call object, and the write became confined to
it; a write that reached the cell past the depth bound, a wildcard on the region the slice was kept in, no longer met
it — and made a false one with a write to an unrelated deep field of the holder.

## Decision

An access to a cell reached through a slice is named by the field that holds the array the slice stands for: by that
field's region, its path and the field itself, with the selector counted in the array's cells.

- It is the access TD-070 gives a collection reached without its field, on each array the slice stands for. A field
  that keeps a slice is never the field that holds the array.
- Where several fields hold the array, the name is chosen once for the array, as the engine chooses it for every
  collection reached without its field: an instance field of an object of the program's own first — regions in the
  order of their ids, the fields of a region in the order of its type's fields — then a static field or a field of an
  object from metadata, and a capture cell last. A field that may hold other arrays as well counts. The choice does
  not depend on the slice, on the side of a pair or on the order accesses were collected in.
- An array no field holds is named by the field that keeps the slice the access went through. Two such fields are two
  names of one cell, and their pair is named as a pair of two fields that hold one collection is
  ([ADR 0042](0042-an-access-keeps-its-executions-as-a-set-and-what-executions-share-is-walked-once.md)).
- The name decides the name and nothing else. Whether two accesses pair is decided by the collection and the selector.
  Which regions the collection lies under is decided by the route the access took: the region whose field kept the
  slice ([ADR 0044](0044-a-collection-lies-under-every-region-an-access-reached-it-through.md)), and the fields a
  wildcard leaves out are judged against that route. The ownership of the access is the array's: it is confined only
  where the array is, whoever keeps the slice.
- A finding is identified by its rule, its resource and its pair of sites, and the resource is the named one: a
  finding on a cell reached through a slice and a finding on the same cell reached through the array's field are one
  finding where their sites are the same, and one group otherwise.

Rejected:

- **The slice's field as the name**, as it is. One cell has as many names as there are slices of it, and a field that
  holds no storage is shown as the resource.
- **Replacing the access's region with the holder's**, the attempt of run 5g E1. A name that is also the region
  decides pairing and ownership, and the choice of the first holder then removes and adds pairs.
- **The field that holds exactly this array before a field that may hold others.** It would name `_cells` rather than
  an earlier `_either`, but it needs a notion of exactness the choice of a holder has nowhere else, and two rules for
  one question.
- **One name for every access to a collection, whichever field it came through.** Two fields that hold one array name
  its cell each by itself, and their pair by the side the index puts first (ADR 0042); changing that is a decision
  about every collection, not about slices.

## Consequences

- Findings on cells reached through a slice change their resource, their group and their fingerprint; the pairs do
  not change.
- A write through a slice kept by a per-call object, over an array an object shared between executions holds, pairs:
  its ownership is the array's.
- The name may be a field the reader did not expect: an earlier field that may hold this array among others, or a
  field of a per-call object that holds the array as well. The access still shows the site and the path it took.
- The name of a struct's field below a cell, and of a path past the depth bound, is not decided here (issue 588).
