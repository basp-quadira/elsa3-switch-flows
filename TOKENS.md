# Token-based flowchart execution and merge modes

This document describes Elsa's **token-based** flowchart engine and the behaviour of the different
`MergeMode` values in detail. It is based on Elsa `3.10.2` and was verified with the workflows in
`src/Demo/Example03.cs`.

> **Read this first:** the enum XML documentation, the ADRs, and the implementation do not always
> agree. Where they differ, this document describes what the `3.10.2` runtime actually does. The
> most important corrections are collected in [§9](#9-common-misconceptions).

**In one sentence:** token mode moves control along connections as tokens; each target activity's
`MergeMode` decides which tokens it waits for before it runs. `Stream` is opportunistic, `Merge`
waits for every forward inbound, `Converge` waits for every inbound including loops, and
`Race`/`Cascade` take the first arrival for each target execution.

---

## 1. Execution modes

A `Flowchart` can run in one of two modes:

| Mode | State used for joins | Default |
|---|---|---|
| **Counter-based** (legacy) | Visit counts in `FlowScope` | Yes |
| **Token-based** | A persisted list of `Token` objects | No |

### 1.1 Selecting the mode

The effective mode is resolved with this precedence:

1. `RunWorkflowOptions` / `WorkflowExecutionContext.Properties["Flowchart:ExecutionMode"]`
2. `FlowchartOptions.DefaultExecutionMode` registered in DI
3. The static `Flowchart.UseTokenFlow` field
4. Counter-based

Per-run selection is the clearest and is what `Example03` uses:

```csharp
using Elsa.Workflows.Activities.Flowchart.Extensions;
using Elsa.Workflows.Options;

var result = await workflowRunner.RunAsync(
    flowchart,
    new RunWorkflowOptions().WithTokenBasedFlowchart());
```

Application-wide selection:

```csharp
using Elsa.Workflows.Activities.Flowchart.Models;
using Elsa.Workflows.Activities.Flowchart.Options;
using Microsoft.Extensions.DependencyInjection;

services.Configure<FlowchartOptions>(options =>
    options.DefaultExecutionMode = FlowchartExecutionMode.TokenBased);
```

There is also a legacy static switch:

```csharp
Flowchart.UseTokenFlow = true;
```

**Gotcha:** in a normal `AddElsa()` setup, `FlowchartOptions.DefaultExecutionMode` defaults to
`CounterBased`. Because that option has a non-`Default` value, it wins over `UseTokenFlow`. Setting
`Flowchart.UseTokenFlow = true` alone therefore usually does **not** enable token mode. Use
`WithTokenBasedFlowchart()` or configure `FlowchartOptions` explicitly.

`WithCounterBasedFlowchart()` forces the legacy engine for a single run.

---

## 2. The token model

### 2.1 What a token contains

A token is a small control-flow record:

```text
Token
  FromActivityId
  FromActivityName
  Outcome          // the source port that produced the token
  ToActivityId
  ToActivityName
  Consumed         // the target has received this token
  Blocked          // the token is parked by Race/Cascade
```

Tokens carry **no application data**. They only describe that control has arrived at, or is on its
way to, an activity.

### 2.2 Where tokens live

Tokens are stored in the flowchart's execution context:

```text
ActivityExecutionContext.Properties["Flowchart.Tokens"] : List<Token>
```

Because `ActivityExecutionContext.Properties` is part of the workflow state, the token list survives
persistence and resumption after bookmarks or delays.

### 2.3 Token lifecycle

When a child activity of the flowchart completes, the token engine does roughly the following:

```text
on child completed:
    if completed activity is a terminal node:
        clear all tokens
        complete the flowchart
        return

    // 1. Emit a token for every active outbound connection.
    outcomes = result outcomes, or ["Done", null]
    for each outbound connection whose source port is in outcomes:
        add Token(from = source, to = target, outcome = source port)

    // 2. Consume the tokens that brought control here.
    for each inbound token to the completed activity:
        if not consumed and not blocked:
            mark consumed

    // 3. Clear stale blocked tokens for this activity. This lets a later
    //    activation wave (for example a loop iteration) enter again.
    remove blocked inbound tokens to the completed activity

    // 4. Let each target's merge mode decide whether to schedule.
    for each active outbound connection:
        mode = target.GetMergeModeAsync()
        apply the mode rules (see §4)

    // 5. Complete the flowchart if nothing is left to do.
    if no running children
       and no scheduled work
       and no unconsumed tokens
       and no faulted children:
        clear all tokens
        complete the flowchart

    // 6. Garbage-collect tokens consumed by this activity.
    remove consumed inbound tokens to the completed activity
```

Cancellation has a separate path: all tokens **from or to** the cancelled activity are removed, and
the flowchart completes if no other pending work remains.

The `HasPendingWork` check explicitly includes **unconsumed tokens**:

```text
HasPendingWork =
    running activity instances
    || scheduled work items
    || unconsumed (not consumed, not blocked) tokens
    || faulted children
```

This detail explains why a blocked `Merge`/`Converge` does not finish with a skipped join: its
unconsumed inbound tokens keep the flowchart alive, so the workflow remains `Running / Suspended`.

### 2.4 Terminal nodes

Activities implementing `ITerminalNode` (`End`, `Finish`, `Complete`, `Break`) complete the
flowchart immediately and clear the token list. They do not wait for outstanding tokens.

---

## 3. Forward and backward connections

The token engine classifies connections with `FlowGraph`:

- **Forward connection** — part of the acyclic flow reachable from the start activity.
- **Backward connection** — a loop edge; it is not part of the forward acyclic graph.

Two graph queries matter for merge modes:

| Query | Includes |
|---|---|
| `GetForwardInboundConnections(activity)` | Only forward inbound connections |
| `GetInboundConnections(activity)` | All inbound connections, forward and backward |

This is the difference between `Merge` and `Converge`:

- `Merge` synchronizes **forward** inbounds only, so loops can re-enter.
- `Converge` synchronizes **all** inbounds, including loop-back edges.

A **dead path** is an outbound connection whose source port was not in the completed activity's
outcomes. No token is emitted for a dead path. A dead path is still a connection in the graph, so it
still counts when a mode asks for "all inbound connections".

---

## 4. Merge mode reference

`MergeMode` is set per target activity:

```csharp
using Elsa.Workflows.Activities.Flowchart.Extensions;
using Elsa.Workflows.Activities.Flowchart.Models;

var join = new WriteLine("Join");
join.SetMergeMode(MergeMode.Merge);
```

`SetMergeMode` stores the value in `activity.CustomProperties["mergeMode"]`. `GetMergeMode` accepts
either an enum value or a string and treats `MergeMode.None` as "not set". An activity without a
merge mode behaves as `Stream`.

In a serialized workflow the value therefore appears in the activity's custom properties, for
example:

```json
{
  "customProperties": {
    "mergeMode": "Merge"
  }
}
```

### 4.1 Summary

| Mode | Schedules the target when… | Dead paths | Backward edges | Executions |
|---|---|---|---|---|
| `Stream` (default) | no unconsumed token points to any upstream source of the target's forward inbounds | ignored | ignored | can be multiple |
| `Merge` | there is a token from **every forward inbound connection** | **block** | ignored | one per activation wave |
| `Converge` | there is a token from **every inbound connection**, forward **and** backward | **block** | **required** | one per activation wave |
| `Cascade` | the first token arrives; other forward inbounds are blocked while the target runs | ignored | not blocked | first arrival per target execution |
| `Race` | the first token arrives; other forward inbounds are blocked and ancestors are cancelled | ignored | not blocked | first arrival per target execution |

For `Merge` and `Converge`, if the relevant inbound count is `<= 1`, the target is scheduled
immediately. The "wait for all" logic only applies when there is more than one inbound connection.

### 4.2 `Stream` — opportunistic flow

```text
inbound = forward inbound connections of target
hasUnconsumed = any inbound whose source activity still has an
                unconsumed, unblocked token directed at it
if not hasUnconsumed:
    schedule target
```

`Stream` is an approximation of "all upstream work that can reach me is done". It does not require a
token from the target's own inbound connections, and it does not consume or block anything. As a
result:

- Dead/untaken branches do not block it.
- It can schedule the target **before** slower branches finish.
- It can schedule the target **again** when a later branch arrives, even if an earlier execution
  already completed. `Example03` shows this: the `Stream` run prints the join and the downstream
  `End` twice.
- In a loop, it schedules on every pass.

`Stream` is the best fit for conditional switches and optional branches where "proceed when
possible" is acceptable. Make downstream activities idempotent if duplicate executions are possible.

### 4.3 `Merge` — all forward paths

```text
inbound = forward inbound connections of target
if inbound.Count <= 1:
    schedule target
else if every inbound connection has an unconsumed, unblocked token:
    schedule target
```

`Merge` is a strict AND-join over the **forward** graph. It does not filter to branches that were
actually activated. A forward connection that never receives a token — because its `FlowSwitch`
case was false, its `FlowDecision` took the other branch, or its port was simply not in the
outcomes — prevents the target from ever being scheduled.

Consequences:

- With a fork where every branch runs, `Merge` waits for all branches and runs the join once.
- With a conditional switch where only some branches run, `Merge` blocks forever. The workflow ends
  as `Running / Suspended`, not `Finished`, because the emitted tokens remain unconsumed.
- Backward/loop connections are ignored, so `Merge` is loop-friendly.
- If the target has only one forward inbound connection, it schedules immediately on every arrival
  (including loop iterations).

Use `Merge` only when every forward inbound path is guaranteed to produce a token. It is a good
choice for structured fork/join sections, not for optional branches.

### 4.4 `Converge` — every path, including loops

```text
inbound = all inbound connections of target (forward + backward)
if inbound.Count <= 1:
    schedule target
else if every inbound connection has an unconsumed, unblocked token:
    schedule target
```

`Converge` is the strictest mode. It requires every connection in the graph to deliver a token,
including backward loop edges.

Consequences:

- In an acyclic graph, `Converge` behaves like `Merge`.
- On a loop entry that has one forward inbound and one backward inbound, `Converge` waits for the
  backward edge on the **first** pass. That edge cannot fire before the loop has run, so the loop
  never starts. `Example03` demonstrates this: the `Merge` loop runs to completion, while the
  `Converge` loop stops after `Start` and ends `Running / Suspended`.
- A dead branch blocks `Converge` just as it blocks `Merge`.

Use `Converge` for strict barriers where every defined path is guaranteed to execute. Do not use it
for ordinary loop entries.

### 4.5 `Cascade` — first arrival per target execution

`Cascade` and `Race` share the same scheduling branch in the implementation:

```text
if an existing blocked token exists for this specific connection:
    consume the blocked token
    (Race also attempts to cancel inbound ancestors)
else:
    schedule target
    (Race also attempts to cancel inbound ancestors)
    add a blocked token for every other forward inbound connection
```

`Cascade` therefore:

- Schedules on the first arriving token.
- Blocks the other **forward** inbound connections while the target is running.
- Does **not** cancel the losing branches.
- Does **not** block backward connections.

It is not a fully concurrent "one execution per token" mode. In `3.10.2` it behaves as "first
arrival wins for this target execution". If the target completes before another branch arrives, that
later branch can start a new execution. With long-running branches this can produce more than one
execution.

### 4.6 `Race` — first arrival, best-effort cancellation

`Race` uses the same blocking logic as `Cascade` and additionally calls
`CancelInboundAncestorsAsync(target)` after scheduling.

Important caveats:

- Cancellation is **best-effort**. Activities that have already completed, or whose work was
  already scheduled, may still run. In `Example03`, branches B and C still run under `Race`; the
  blocking of inbound tokens is what prevents a second join execution in that scenario.
- Like `Cascade`, `Race` blocks only forward inbounds. A backward loop edge can re-enter.
- If the target completes before a later branch arrives, the blocked tokens are cleared and the
  later branch can schedule another execution.

Use `Race` for "first result wins" scenarios, but do not rely on cancellation for correctness or
cleanup. Keep the losing branches free of required side effects, or make the downstream processing
idempotent.

### 4.7 `None` and the default

`MergeMode.None` means "no merge mode set". `GetMergeMode` converts it to `null`, and the runtime
falls back to `Stream`. Calling `SetMergeMode(null)` or `SetMergeMode(MergeMode.None)` removes the
`mergeMode` custom property.

Any activity with multiple inbound connections is an **implicit join**. In token mode an implicit
join without a `mergeMode` property is a `Stream` join. In counter mode the same activity is treated
as `WaitAllActive`.

---

## 5. `FlowSwitch`, `FlowFork`, and `FlowJoin`

### 5.1 `FlowSwitch`

`FlowSwitch` evaluates every case and produces an outcome per matching case:

- `SwitchMode.MatchFirst` — only the first matching case is active.
- `SwitchMode.MatchAny` — every matching case is active.
- No match — the single `Default` outcome is active.

Only active outcomes emit tokens. Connections on inactive ports are dead paths: they remain in the
graph but never receive a token.

This is why a conditional switch combined with `Merge`/`Converge` can suspend: the dead branches are
still counted as inbound connections.

### 5.2 `FlowFork`

`FlowFork` emits an outcome for every configured branch, so all branches receive tokens. It is the
natural partner of a `Merge` join.

### 5.3 `FlowJoin` in token mode

`FlowJoin` is deprecated for token-based flow. It still works, but its three modes are translated to
two merge modes:

| `FlowJoinMode` | Token `MergeMode` |
|---|---|
| `WaitAny` | `Race` |
| `WaitAll` | `Merge` |
| `WaitAllActive` | `Merge` |

`FlowJoin.Mode` defaults to `WaitAny`, so a default `FlowJoin` in token mode behaves as `Race`.

Two details are easy to miss:

- `FlowJoin`'s `mergeMode` custom property is ignored. `GetMergeModeAsync` special-cases
  `FlowJoin` and evaluates its `Mode` input instead.
- `FlowJoin.WaitAll` and `WaitAllActive` both become `Merge`. Token mode therefore has no way to
  express "wait for all activated branches" through `FlowJoin`; `Merge` waits for all forward
  inbounds, including dead ones. If you need different behaviour, use a plain activity with an
  explicit `MergeMode` instead of `FlowJoin`.

`Example03` shows the practical effect with a switch where only branch A is taken:

- `FlowJoin.WaitAny` → `Race` → the join runs and the workflow finishes.
- `FlowJoin.WaitAllActive` → `Merge` → the join never runs and the workflow is suspended.

---

## 6. Dead branches and workflow completion

The token engine has no "skip propagation" step. Counter-based `WaitAll` can skip a join and mark
its outbound connections as not followed; token-based `Merge`/`Converge` simply never schedule the
join.

Because unconsumed tokens count as pending work, the flowchart does not complete either. The result
is a workflow in `Running / Suspended` with no bookmarks and no incidents. This is a **deadlock**,
not a skipped join.

If you need a join that tolerates untaken branches, use one of:

- `Stream` — proceeds opportunistically, but may run more than once.
- `Race` — first arrival wins, but cancellation is best-effort.
- A graph shape where every inbound connection is guaranteed to receive a token.

---

## 7. Data at the merge point

Tokens carry control only. Branch data must be stored in workflow state:

1. **Flowchart-scoped variables** — `Variable<T>` declared on the `Flowchart`; every branch and the
   join share the same memory blocks.
2. **Activity outputs** — each producer's `Output` is recorded in the workflow's activity output
   register and can be read by activity reference/id.

The merge mode determines how complete that data is when the target runs:

| Mode | Data available at the target |
|---|---|
| `Merge` / `Converge` | All required inbound branches have completed (assuming they all produce data). |
| `Stream` | Only the branches that happened to complete before the target; later branches may update data after the target already ran. |
| `Race` | The first branch (plus whatever else completed before cancellation took effect); losing branches may be missing or partial. |
| `Cascade` | The first branch; later branches may run and update data for a subsequent execution. |

For aggregation, prefer `Merge`/`Converge` when all required branches are guaranteed to run and
their results are needed, or put a dedicated gather activity after the join. See `Example02.cs` for
the variable/output reading patterns.

---

## 8. Counter-based vs token-based

| Aspect | Counter-based | Token-based |
|---|---|---|
| Join state | `FlowScope` visit counts | `List<Token>` in context properties |
| Explicit join activity | `FlowJoin` with `FlowJoinMode` | Any activity with `MergeMode` |
| Implicit join default | `WaitAllActive` | `Stream` |
| `WaitAllActive` with an untaken branch | Join fires | `Merge` blocks (via `FlowJoin` mapping) |
| `WaitAll` with an untaken branch | Join and downstream are skipped | `Merge` blocks; `Converge` also blocks |
| `WaitAny` | Join fires, remaining inbound ancestors cancelled | `Race` |
| Loops | Visit-count heuristics plus backward handling | `Merge` ignores backward edges; `Converge` requires them |
| Completion with dead paths | Skip propagates | Unconsumed tokens keep the flowchart alive |

A useful rule of thumb:

- Counter `WaitAny` ≈ token `Race`.
- Counter `WaitAllActive` ≈ token `Stream` if you can tolerate duplicate executions; token `Merge`
  is stricter than counter `WaitAllActive`.
- Counter `WaitAll` ≈ token `Converge` for acyclic graphs (both are strict, though counter mode
  skips and token mode blocks).

---

## 9. Common misconceptions

1. **"Token `Merge` ignores dead paths and waits only for activated branches."**
   No. `Merge` requires a token from every forward inbound connection. Dead forward connections
   block it. The enum documentation says this explicitly; some summaries do not.

2. **"`FlowJoin.WaitAllActive` behaves like counter `WaitAllActive` in token mode."**
   No. It maps to `Merge`, so untaken branches block it.

3. **"`Flowchart.UseTokenFlow = true` enables token mode."**
   Usually not. `FlowchartOptions.DefaultExecutionMode` defaults to `CounterBased` and takes
   precedence. Use `WithTokenBasedFlowchart()` or configure the options.

4. **"`Stream` runs the join once."**
   No. It can schedule the target again when a later branch arrives. `Example03` prints the join
   and `End` twice under `Stream`.

5. **"`Race` always cancels the losing branches."**
   Cancellation is best-effort. Already scheduled or completed work may still run. The blocked
   tokens are what suppress duplicate scheduling while the target is running.

6. **"`Cascade` runs the target once per arriving token, concurrently."**
   In `3.10.2` it schedules on the first arrival and blocks other forward inbounds while the target
   runs. It is not fully concurrent.

7. **"`Converge` is safe for loop entries."**
   It requires the backward edge on the first pass, so a loop entry with a backward inbound can
   deadlock before the loop starts.

---

## 10. Practical guidance

1. **Use `Stream` for conditional switches and optional branches.** It is the most permissive
   mode: it tolerates dead paths and does not block other inbound branches, but it can run the
   target more than once. Make downstream work idempotent.
2. **Use `Merge` only for guaranteed fork/join sections.** Every forward inbound connection must
   receive a token. If a branch may be untaken, either use `Stream` or restructure the graph.
3. **Use `Converge` only for strict barriers.** Do not use it on ordinary loop entries.
4. **Use `Race` for first-result-wins.** Treat cancellation as an optimization, not a guarantee.
5. **Use `Cascade` for per-arrival processing.** Remember that other forward inbounds are blocked
   while the target runs.
6. **Avoid `FlowJoin` in token mode.** Set `MergeMode` on the target activity directly; `FlowJoin`
   loses the distinction between `WaitAll` and `WaitAllActive`.
7. **Keep a terminal path.** `End`, `Finish`, `Complete`, and `Break` clear tokens and complete the
   flowchart immediately.
8. **Use `Merge`/`Converge` when the target needs all branch data.** All those branches must be
   guaranteed to run. `Stream` may run before slower branches have produced their results.
9. **Expect suspended workflows with `Merge`/`Converge` and dead paths.** This is a deadlock, not a
   skipped join. Check for unconsumed tokens if a workflow stops unexpectedly.

---

## 11. Example03

`src/Demo/Example03.cs` runs the following scenarios with token-based flow:

| Scenario | What it shows |
|---|---|
| Three active branches, one run per mode | `Stream` can run the join twice; `Merge`/`Converge`/`Race`/`Cascade` run it once in this graph |
| Only branch A taken, `Stream` | Dead branches do not block |
| Only branch A taken, `Merge` | Dead branches block; workflow ends `Running / Suspended` |
| Only branch A taken, `Converge` | Same blocking as `Merge` for an acyclic graph |
| Loop with `Merge` | Backward edge ignored; loop runs to completion |
| Loop with `Converge` | Backward edge required; loop never starts |
| `FlowJoin.WaitAny` | Mapped to `Race`; join runs |
| `FlowJoin.WaitAllActive` | Mapped to `Merge`; join blocks on untaken branches |

Run it with:

```powershell
dotnet run --project src/Demo/Demo.csproj
```

The relevant part of the observed output is:

```text
--- MergeMode.Stream: three active branches ---
Start
  A1
  B1
  C1
  B2
  C2
  JOIN 1
  JOIN 2
  JOIN 1
End
  JOIN 2
End
  status: Finished

--- MergeMode.Merge: three active branches ---
Start
  A1
  B1
  C1
  B2
  C2
  JOIN 1
  JOIN 2
End
  status: Finished

--- MergeMode.Merge: only branch A is taken ---
Start
  A1
  status: Running / Suspended

--- Loop with MergeMode.Merge ---
Start
  Loop join
  Body: counter=1
  Loop join
  Body: counter=2
End
  status: Finished / Finished

--- Loop with MergeMode.Converge ---
Start
  status: Running / Suspended
```

---

## 12. Source references

The main implementation files in the Elsa repository are:

- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Activities/Flowchart.Tokens.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Activities/Flowchart.Counters.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Activities/Flowchart.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Activities/FlowSwitch.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Activities/FlowJoin.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Models/MergeMode.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Models/Token.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Models/FlowGraph.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Extensions/ActivityExtensions.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Extensions/ActivityExecutionContextExtensions.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Options/FlowchartOptions.cs`
- `docs/adr/0005-token-centric-flowchart-execution-model.md`
- `docs/adr/0007-adoption-of-explicit-merge-modes-for-flowchart-joins.md`
