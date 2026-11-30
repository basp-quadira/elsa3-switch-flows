# COUNTER — Counter-Based Flowchart Behavior in Elsa 3

> **Scope.** This document describes the **counter-based** execution engine — the legacy engine
> that Elsa uses by default. It explains how the engine tracks progress, how `FlowSwitch` fans out,
> how joins decide when to fire, and what happens to data and skipped branches. It uses Elsa
> terminology but avoids source code. For the token-based engine, see `TOKENS.md` and
> `BEHAVIOR.md`.

---

## 1. What "counter-based" means

Elsa does not maintain an explicit list of branches. Instead it keeps a **tally** of how often each
activity and each connection has been visited. Join decisions are made by comparing those tallies.

Two pieces of state work together:

1. The **flow graph** — the static shape of the flowchart (activities and connections).
2. The **`FlowScope`** — the runtime tally for one flowchart execution.

The tally is stored with the workflow state, so a run can pause and resume without losing its place.

Counter-based is the default because a fresh Elsa setup configures `FlowchartOptions` with
`CounterBased`. A static `Flowchart.UseTokenFlow` switch exists, but the option value normally takes
precedence over it, so selecting the engine explicitly is safer than flipping the static switch.

---

## 2. The state that drives everything

`FlowScope` records four things:

| Record | What it answers |
|---|---|
| Activity visit count | How many times has this activity run? |
| Connection visit count | How many times has this connection been processed? |
| Connection last-visit-followed | On the most recent pass, did control actually go through this connection? |
| Deferred loop exits | Which loop exits are temporarily undecided because the loop may still go around? |

The subtle part is the pairing of connection visit counts with "was it followed on the last visit".
A connection can be *visited* without being *followed*: the source activity finished, its outbound
connections were examined, but the port was not among the outcomes, so control did not travel
through it.

This distinction is what lets a join tell the difference between:

- a branch that finished and reached the join, and
- a branch that was resolved but never taken.

---

## 3. How a run proceeds

Every time a child activity completes, the flowchart performs the same sequence:

1. **Check the completion.** If the activity did not complete successfully, do not process its
   outbound connections.
2. **Handle terminal activities.** If the activity is a terminal node (`End`, `Finish`, `Complete`,
   `Break`), complete the flowchart immediately.
3. **Record the visit.** Unless the activity was reached via a loop-back connection, increment its
   activity visit count.
4. **Examine outbound connections.** For each outbound connection, decide whether it was followed
   based on whether its source port appears in the activity's outcomes.
5. **Record each connection visit.** Increment the connection's visit count and store whether it was
   followed on this pass.
6. **Schedule, skip, or wait.** For a forward connection, ask the join logic what to do with the
   target. For a backward connection, use the loop-specific path.

If nothing was scheduled, the flowchart checks whether any work remains; if not, it completes.

A useful mental model: the tally is updated *before* the join decision, and the join decision reads
the tally *as it now stands*. The join sees every connection that has been resolved so far,
including the one that just completed.

---

## 4. FlowSwitch in counter mode

`FlowSwitch` evaluates all of its case conditions, in order, and produces one outcome per matching
case — or a single `Default` outcome when none match.

| `SwitchMode` | Behavior |
|---|---|
| `MatchFirst` | Only the first matching port is opened |
| `MatchAny` | Every matching port is opened |
| No match | The `Default` port is opened |

Only opened ports are followed. Activities behind unopened ports never run. However, the
connections to those unopened ports are still part of the graph, and they still count as inbound
connections at any join they feed into.

This is the central fact behind the join modes:

- A branch that was never opened is a connection that will be **visited but not followed**.
- `WaitAllActive` treats that as "resolved, not taken" and can still fire.
- `WaitAll` treats that as a failed requirement and skips the join.

`FlowFork` is the opposite: it opens every configured port, so every branch runs. It pairs naturally
with strict join modes.

---

## 5. Join modes

A join is either an explicit `FlowJoin` or any activity with more than one inbound connection (an
**implicit join**).

- An explicit `FlowJoin` reads its `FlowJoinMode` input.
- Every other multi-inbound activity is treated as `WaitAllActive`.

There are three counter-based join modes:

### 5.1 `WaitAny`

Fires as soon as the first inbound branch arrives.

- It checks whether the connection was already handled, and whether the target is already scheduled,
  to avoid firing twice.
- If at least one inbound connection was followed on the current pass, it schedules the join and
  then cancels the remaining inbound ancestors.
- If all inbound connections were visited but none was followed, the join is skipped.

`WaitAny` is a "first result wins" mode. Branches that have not yet finished may be cancelled, so
their side effects and data should not be relied upon.

### 5.2 `WaitAllActive`

Fires after every inbound connection has been resolved, provided at least one was followed.

- First it requires that **all forward inbound connections have been visited** on the current pass.
- Then it requires that **at least one** was followed.
- If none was followed, it skips the join.

This is the usual choice for a conditional `FlowSwitch`: it waits for every branch that actually
ran, and tolerates branches that were never opened. Once the condition is satisfied, every branch
that ran has completed, because a connection is only visited when its source activity finishes.

### 5.3 `WaitAll`

Fires only if every inbound connection was resolved *and* every one was followed.

- It first requires that all forward inbound connections have been visited.
- Then it requires that **every one** was followed.
- If any inbound connection was not followed, it skips the join.

Skipping is not the end of the story: the skip **propagates**. The join is treated as if it ran but
produced no outcomes, so all of its outbound connections are visited and marked not followed, and
the skip continues downstream. The run can still finish — it simply bypasses the join and everything
that depended on it.

`WaitAll` is appropriate only when every branch is guaranteed to run, such as after a `FlowFork`.

---

## 6. How the engine knows "all branches that should run" have finished

There is no branch registry. The engine infers it from the tally.

A branch **should run** when its inbound connection is actually followed (its source port was in the
outcomes). A branch **has finished** when its terminal activity completes and its connection into
the join is visited.

The join predicates work like this:

| Predicate | Meaning |
|---|---|
| All inbound connections visited | Every forward inbound connection has a visit count greater than the join's own activity visit count — i.e., every branch has been resolved since the join last ran |
| Any inbound connection followed | Among the connections visited on the current pass, at least one was followed |
| All inbound connections followed | Among the connections visited on the current pass, every one was followed |

For `WaitAllActive`, "all visited + any followed" is exactly the statement "every branch that should
run has finished, and at least one did". For `WaitAll`, "all visited + all followed" additionally
requires that no branch was skipped.

Because the tally is persisted with workflow state, this reasoning survives bookmarks, delays, and
resumption.

---

## 7. Loops and deferred exits

Loops need special handling because a naive tally would fire joins on intermediate iterations.

The engine distinguishes **forward** connections (part of the acyclic graph reachable from the start)
from **backward** connections (loop-backs). Forward connections drive the join predicates; backward
connections are scheduled through a separate path and are marked so they do not inflate the activity
visit count.

When an activity inside a loop does not take one of its loop exits, that exit is **deferred** rather
than immediately recorded as not followed — because the loop may still go around again. Deferred
exits are only resolved as not-followed when the loop is actually left (when the backward connection
is not followed). This prevents joins inside the loop from concluding too early.

---

## 8. Cancellation and skip propagation

Two outcomes are worth distinguishing:

- **Cancellation** — a branch is stopped. The cancel handler completes any pending check, then
  processes the cancelled activity's outbound connections as not-followed, just like a skip.
- **Skip** — a join decides it will not run. The engine processes the join's outbound connections
  with no outcomes, so the skip cascades downstream.

In both cases the run can still reach a clean finish. This is a key difference from the token
engine, where a join that cannot satisfy its rule tends to leave the run suspended rather than
skipped.

---

## 9. Data at the join

Connections carry control only; they do not carry data. Branch results are stored in one of two
places:

1. **Flowchart-scoped variables** — named values on the `Flowchart`, shared by every branch and the
   join.
2. **Activity outputs** — each activity's own output, recorded in the workflow's output register and
   readable by activity reference or id.

The join mode determines how complete that data is when the join runs:

| Mode | Data expected at the join |
|---|---|
| `WaitAll` / `WaitAllActive` | All expected branches have completed, so their results should be present |
| `WaitAny` | The first branch (plus whatever completed before cancellation); losers may be partial or absent |

Elsa does not automatically collect branch results or map switch labels to result keys. Gathering is
a deliberate choice: a shared variable, per-branch outputs, a custom join, or a gathering step after
the join.

---

## 10. Worked examples

### Example A — Conditional switch, one branch taken

`FlowSwitch` with A true, B false, C false; all three connect to a join.

| Join mode | Result |
|---|---|
| `WaitAny` | A runs; join fires; B and C are cancelled; run finishes |
| `WaitAllActive` | A runs; join fires once B and C are resolved as not taken; run finishes |
| `WaitAll` | A runs; join and downstream are skipped; run finishes |

### Example B — All branches taken, gathering results

All three branches run and write their results. With `WaitAllActive`, the join fires after all three
finish, and reads all results from the shared variables and activity outputs.

### Example C — First result wins

With `WaitAny`, the join fires as soon as the first branch completes and the others are cancelled.
Only partial data should be expected.

### Example D — Loop with a join

The tally plus deferred loop exits prevent the join from firing on intermediate iterations. The loop
runs to completion, and the join fires once the loop is actually left.

---

## 11. Practical guidance

1. **Default to `WaitAllActive` for conditional switches.** It waits for the branches that ran and
   tolerates the ones that did not.
2. **Use `WaitAll` only when every branch is guaranteed to run.** Otherwise the join and downstream
   are skipped.
3. **Use `WaitAny` only for "first wins".** Do not rely on cancelled branches.
4. **Remember implicit joins are `WaitAllActive`.** Any multi-inbound activity is a join, even
   without a `FlowJoin`.
5. **Store results deliberately.** Use Flowchart variables for simple aggregation or activity outputs
   for typed, per-branch results.
6. **Expect skips with `WaitAll` and conditional switches.** That is intended behavior, not a bug.
7. **Rely on persistence.** Visit counts survive pauses, delays, and resumption.

---

## 12. Summary

- Counter-based execution is the default Elsa engine. It tracks progress with visit counts in
  `FlowScope`.
- A connection is "visited" when its source finishes, and "followed" when control actually travels
  through it. The difference between visited and followed is central to join behavior.
- `FlowSwitch` opens only matching ports; unopened branches remain in the graph as resolved-but-not-
  followed connections.
- `WaitAny` fires on the first arrival and cancels the rest.
- `WaitAllActive` waits until every branch is resolved and at least one ran — the standard choice for
  conditional switches.
- `WaitAll` requires every branch to run; otherwise it skips the join and propagates the skip.
- Implicit joins behave as `WaitAllActive`.
- Loops use forward/backward classification and deferred exits to avoid premature join firing.
- Connections carry no data; results live in Flowchart variables or activity outputs.

---

*Counter-based companion to `BEHAVIOR.md`, `TOKENS.md`, and `DETAILS.md`.*
