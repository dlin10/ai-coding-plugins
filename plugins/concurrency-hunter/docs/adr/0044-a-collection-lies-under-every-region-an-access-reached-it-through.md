# A collection lies under every region an access reached it through

## Context

A cell of a collection is one resource by whichever path the collection came (TD-070, TD-075,
[ADR 0010](0010-a-collections-structure-is-a-resource-of-its-own.md)): the accesses to it share one bucket, and so do
the accesses to the collection's structure. Two objects may hold one array, so a bucket may hold accesses that came
through fields of different regions.

A wildcard — the resource of an access whose path runs past the depth bound, or of an unknown effect — stands on one
region and meets every resource of that region (TD-042). The candidate index compares a bucket with "the wildcard
bucket of its region", and for a bucket named by its collection there is no one region. The index takes the region of
the access the fold met first
([ADR 0042](0042-an-access-keeps-its-executions-as-a-set-and-what-executions-share-is-walked-once.md),
**The position**, issue 494). The reference rule `Meets` takes each access's own region, and so does `CONTEXT.md`
under **Bucket**; the index and its reference disagree.

The input that shows it: `Registry` and `Store` hold one array. One execution reads cell 0 through `Registry._cells`
(A) and writes the same cell through a path past the depth bound, a wildcard on `Registry` (W). Another execution reads
`Store.Cells[0]` (B). W and B race; a run under .NET of the same program with the array also in a static field shows
the write changing what B reads.

| The fold meets first | The index today | Each access under its own region |
|---|---:|---:|
| A | 1 finding, W with B | 0 |
| B | 0 | 0 |

Issue 494 asked for the second column. It loses the race in the only order that finds it today, which is the order the
fold takes on this input. The same rule loses a second race on an input where a slice in a deep field is cut from one
of two arrays and the heap names only one of them, the other coming from reflection: with A first the index today
reports the pair on the array the heap does not name, and the rule, even with the cell of the named array proven,
does not.

On the demo and on eShop no bucket named by a collection holds accesses from more than one region: 0 of 102 and 0 of
82.

## Decision

A collection lies under every region through which some access reached it, and so do its cells and its structure. The
wildcard bucket of a region is compared with the bucket of every resource that lies under the region: with each access
in it, whichever region that access came through.

- A wildcard on a region stands for any location under that region. A cell some access reached through a field of the
  region is under it, and another access to the same cell touches the same memory, however it came.
- The index registers a bucket named by its collection under the region of each of its accesses, not of the first. The
  set of buckets a region's wildcard meets is then the same whichever access the fold met first.
- Each access of the bucket is still judged against the fields the wildcard leaves out, as it is today.
- A pair of a wildcard with such an access is named by the wildcard, as a wildcard's pair on one region is.
- The reference rule and the census follow the index: whether a wildcard meets a collection's resource is asked with
  the regions the collection lies under, which two resources alone do not say.
- A resource that is a field of its region has one region and is as before.

Rejected:

- **Each access under its own region**, as issue 494 asked and as `Meets` reads today. It loses the two races above.
- **Each access under its own region, and a deep element access given the cell it really touches** — its whole slot
  resolved in the heap before the path is cut. It finds the first race and drops the pairs with the cells of other
  arrays, which the wildcard makes falsely. But it removes pairs on the strength of the heap naming every array, and
  where the heap does not, it loses the second race. It also changes the summary, the heap's queries and the
  collection of accesses. It is kept as a narrowing: it may remove a pair, and only where the removal is proven
  (issue 588).
- **What the heap reaches from the region**, with no access through it needed. It is wider than the index is today in
  either order, and nothing measured it.
- **The region of the first access**, as it is. The answer depends on the order of the fold.

## Consequences

- Of the two places where ADR 0042 leaves the candidate index reading the fold's order, this decides the first: the
  region a shared collection is registered under. The second, the side of two buckets of overlapping cells that is put
  first, stays, and issue 494 stays open for it.
- The pairs are those the index gives today when the fold meets the wildcard's region first, now in either order. No
  pair today's index gives in some order is lost.
- The false pairs of TD-042 stay and show in both orders: a wildcard that in fact writes one array pairs with a cell of
  another array reached through the same region.
- An access the wildcard leaves out still puts its cell under the region for the other accesses of its bucket, as it
  does today when the fold meets it first. Asking that the wildcard cover the access that brought the cell there would
  be a narrowing, and waits for a proof.
- The demo and eShop hold no such bucket, so their findings do not move.
- `CONTEXT.md` under **Bucket** and TD-075 say "the wildcard bucket of a region the resource lies under" where they
  say "of its region".
- A trial that changed the registration alone — each access adds its bucket to its own region — gave, on the inputs
  above and on the trial's other inputs, the index's answers with A first in both orders, and left the findings of the
  demo and of eShop as they are. It also showed what the registration does not settle. Where the wildcard's region is
  open and the other access's region is a closed region of its group, the pair is given twice, once as a wildcard's
  and once as an open region's; and the pairs of an open region with its closed regions still judge a bucket by its
  first access. The rule gives a pair once and on one ground, whichever families of the index reach it.
