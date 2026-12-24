# Routine groups

A routine group is a named set of related routines. With a few routines the list reads fine as one flat
list; with many, the point is to be able to see "the estate ones" and "the billing ones" apart, and to file
a new routine with the ones it belongs to.

## The model

- **One group per routine.** `Routine.group` is a single string (`src/ES.Proto/routine.proto`), not a list.
  Empty means the routine is filed nowhere, which is what every routine written before the field existed is:
  grouping is opt-in and the flat list keeps working.
- **The manager owns the names.** They live in `<LocalAppData>/RoutineGroups.cfg`, beside `RoutineValues.cfg`,
  and are read by `src/ES.Routine.Manager/RoutineGroups.cs`. Every surface asks the manager
  (`GetRoutineGroups`) rather than keeping its own copy, because two lists of the same names is the drift
  this design exists to avoid.
- **A group is a label, not a capability.** Filing a routine changes nothing about whether it runs. It is
  never an authorisation input, the same as `author` and `notifyonfail` are not.
- **Removing a name does not re-file the routines under it.** A routine keeps the group string it was given;
  the file is what the consoles OFFER. Moving them is an explicit act.

## Filing a routine in or out

- **From a spec:** put `"group": "estate"` at the top level. A name the manager has not seen is filed and
  offered from now on — the first routine into a group is how the group is born — and the save says so in its
  warnings. A group name longer than 64 characters is refused.
- **Over HTTP:** `GET /groups` lists the names the manager knows; `POST /routines/{id}/group` with a body of
  `{"group":"estate"}` files one routine under it, and an empty string takes it out. An authoring key is
  enough: filing changes what a routine is related to, never whether it runs.
- **Over gRPC:** `GetRoutineGroups` and `SetRoutineGroup` on `esroutine`.
- **On the consoles:** the web console's routine editor offers the manager's names in a dropdown and its
  routines list can be filtered to one group. The device console reads the same names (`GetRoutineGroups`,
  once with the routine list) to offer them beside the routine's group field, and orders its list by group —
  with free text kept underneath, because filing into a name the manager has not seen is allowed.

## A group retires when nothing is left in it

The names list only ever grows by itself, and a name that grows a group keeps offering it forever. So two acts
retire a name — both through the one rule `RoutineGroups.RetireIfEmpty`, which removes a name ONLY when no
routine's filing names it any more:

- **Deleting the last routine in a group** (`DELETE /routines/{id}`, `RoutineWriter.Delete`) — the reply carries
  `"groupRetired": "estate"` when that happened.
- **Filing the last routine out of a group** (`SetRoutineGroup` with an empty name).

⚠️ A name another routine still uses is left alone even when the caller is talking about one routine: the
member list is every OTHER routine's filing after the change, compared case-insensitively the way the file is.
And a failure to retire is a warning, never a reason to claim a delete failed — the routine is gone either way.
`src/ES.Routine.UnitTests/RoutineGroupTests.cs` pins the comparison and the "never retire a live name" half.

## Why a save does not un-file a routine

Every writer in this stack rebuilds a routine from the caller's payload — that is how `notifyOnFail`,
`maxConcurrent` and `draft` were nearly lost, and the same rule keeps costing. So one rule,
`RoutineWriter.CarryGroupForward`, carries the group forward whenever the incoming routine has none, the way
`CarryForward` carries `enabled`, `draft` and `author`. An edit of a routine's DEFINITION must not also change
where it is filed.

⚠️ The rule is applied by **both** write paths, not only the spec path. The manager's own gRPC `UpdateRoutine`
verb stores a caller's payload and calls the same helper (`ESRoutineImpl.cs`), because a client built before
the field existed reaches that verb without ever meeting `RoutineWriter` — and a rule one door enforces is a
rule a client can go around.

The consequence is deliberate: an absent `"group"` in a spec means "keep what it had", so removing a routine
from a group is `SetRoutineGroup`, not a spec. `src/ES.Routine.UnitTests/RoutineGroupTests.cs` pins both
halves of that.
