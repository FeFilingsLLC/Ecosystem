# Routine groups

A routine list with a hundred entries is one flat collection, and "some of these belong together" is
information the list cannot carry. A **group** is a name the list can be read by.

## Who owns it

The **routine manager** (`esroutine`) owns the group names. It is the only writer of `routines.dat`
and the one service every caller talks to, so it is the only place a grouping can be kept where
both consoles see the same one.

- Store: `<LocalAppData>/routine_groups.dat`, beside `routines.dat`, written by the manager alone.
- Each stored routine also carries its own `groups` list, because a console that already reads a
  routine should not need a second call per routine to learn what it is filed under. The manager
  keeps the two in step on every read (`RoutineGroups.Sync`).

## The rules

| Rule | Why |
|---|---|
| A group is a **name**, not an entity. It comes into being with its first member and goes when the last one leaves. | There is then no empty group to explain and nothing to clean up by hand. |
| A routine may be in **several** groups. | A routine that backs up the estate *and* watches a board is both; forcing one group would put it in neither. |
| A **save never changes the grouping** unless the caller names groups. | An edit of the definition must not unfile a routine. A spec or a console that says nothing keeps what the routine already has. |
| A name is **trimmed and refused if blank or over 64 characters** — never silently rewritten. | A group the manager renamed is a group the console then cannot find. |
| A routine written **before grouping existed** reads as ungrouped. | `groups` is an empty repeated field; there is no migration and no failure. |
| A **deleted routine is dropped from every group**. | A group naming a routine that cannot be opened is a list nobody can trust. |
| A routine in several groups appears in **each** group's grid. | Each grid is titled with its group's name and must show every member of that group; flattening to the first group would make the grid lie about who is in it. |
| Naming groups on an update files it **there and nowhere else** — the previous memberships are dropped. | Adding without dropping leaves the routine in the old group too, and the next read restores both. |
| A create or update whose **group file would not save is refused**, and the manager is left as it was. | A filing on disk and not in the store reappears on the next read; a routine in memory and not on disk can never be created again. |
| A bodiless `DELETE /routines/{id}/groups` means **"take it out of every group"**. | A caller emptying a routine must not have to invent a JSON body to say so. |

## Where you can do it

| Surface | What it does |
|---|---|
| gRPC | `ListGroups`, `AddToGroup`, `RemoveFromGroup` on `esroutine` (`src/ES.Proto/routine.proto`). |
| Spec | `"groups": ["nightly"]` or `"groups": ["nightly", "estate"]` on a routine spec; the compiler files it and refuses a name it cannot use. |
| HTTP | `GET /groups` to read them; `POST /routines/{id}/groups` and `DELETE /routines/{id}/groups` with `{"groups":["name"]}` to file or unfile. `GET /routines` now carries each routine's `groups` and the whole list of groups. |
| Console | `/routines` draws one compact grid per group, with an **Ungrouped** grid first when any routines are ungrouped. Each group's head is a **collapse toggle** (state on the page, like the KB tree), so a long list can be read group by group; the head — name, count and drop target — stays visible when the grid is closed. Drag a routine card onto a group grid to add it to that group, or onto Ungrouped to remove it from all groups; each card's **remove** button takes it out of that grid's group. **New group** opens a name + routine picker and requires at least one routine, so a group is never created empty. The editor's *Groups* box remains the one-name-per-line way to set all memberships; a routine's own page shows every group it is in. |

## Tests

`src/ES.Routine.UnitTests/RoutineGroupTests.cs` pins the rules above — what a routine carries, the
**write path** (file → read → re-file → remove, and a filing that was not saved leaves nothing behind —
the three bugs that shipped once because nothing drove a filing through the store and read it back), how
the store and the routine are kept in step, and that a spec's groups are compiled rather than dropped. Run with the rest of the suite:

The **console** half lives in `src/ES.Central.Ui.UnitTests`: `RoutineGroupCollapseTests.cs` covers the keys the
page keeps closed groups under (the Ungrouped grid and a real group each have their own key space, so a group
named like the sentinel cannot close both), and `RoutineGroupToggleRenderTests.cs` renders the page through
`HtmlRenderer` and asserts what the toggle actually emits — an open group's `aria-expanded="true"` with its cards,
and one grid drawn per open key.

```bash
dotnet test src/ES.Routine.UnitTests
dotnet test src/ES.Central.Ui.UnitTests
```
