# MASTER — Elsa 3 FlowSwitch, FlowJoin & Merge Semantics

> **One-page overview.** This document summarizes the research in `RESEARCH.md` and `TOKENS.md`
> into a single, coherent reference. It focuses on how a `FlowSwitch` fans out, how branches are
> joined back together, and how the two execution engines (counter-based and token-based) differ.
> Source basis: Elsa `3.9.x` / `3.10.2`, companion demo in `src/Demo`.

---

## TL;DR

- A `FlowSwitch` evaluates **every** case and emits an **outcome per matching case** (or a single
  `Default` outcome). Only those outcomes are followed; the other branches never run.
- A `FlowJoin` (or any activity with multiple inbound connections) is a **synchronization point**.
  Whether and when it fires depends on the **join mode** (counter) or **merge mode** (token).
- **Counter-based** (default, legacy): joins are decided with visit-count heuristics in `FlowScope`.
  `WaitAll`/`WaitAllActive` wait until *all inbound connections have been visited*; `WaitAny`
  fires on the first arrival and cancels the rest.
- **Token-based** (newer): control moves as `Token`s; each target's `MergeMode` decides which
  tokens it waits for. `Stream` is opportunistic, `Merge` waits for every *forward* inbound,
  `Converge` waits for *all* inbounds (incl. loops), `Race`/`Cascade` take the first arrival.
- **Critical difference:** counter `WaitAllActive` tolerates untaken branches (fires once all
  are resolved); token `Merge` does **not** — untaken branches block it forever (deadlock).
- Connections carry **no payload**. Branch results live in Flowchart variables or activity outputs,
  read at the join by name / activity reference.

---

## Table of contents

1. [Core concepts](#1-core-concepts)
2. [Execution modes](#2-execution-modes)
3. [FlowSwitch behavior](#3-flowswitch-behavior)
4. [Merge / Join behavior](#4-merge--join-behavior)
5. [Q1 — How Elsa handles flows and the merge/join](#5-q1--how-elsa-handles-flows-and-the-mergejoin)
6. [Q2 — How Elsa decides all triggering branches have finished](#6-q2--how-elsa-decides-all-triggering-branches-have-finished)
7. [Q3 — Data arriving at the merge/join point](#7-q3--data-arriving-at-the-mergejoin-point)
8. [Recommended patterns](#8-recommended-patterns)
9. [Common pitfalls & misconceptions](#9-common-pitfalls--misconceptions)
10. [Demo scenarios](#10-demo-scenarios)
11. [Quick decision guide](#11-quick-decision-guide)
12. [Appendix — key source files](#12-appendix--key-source-files)

---

## 1. Core concepts

| Concept | Meaning |
|---|---|
| `Flowchart` | A graph of activities connected by `Connection`s. Supports two execution engines. |
| `FlowSwitch` | Evaluates all cases; emits outcomes for matching ones (or `Default`). Fans out. |
| `FlowFork` | Emits an outcome for **every** configured branch (all branches run). |
| `FlowJoin` | An `Activity` implementing `IJoinNode`; a synchronization point. Deprecated in token mode. |
| Implicit join | Any activity with multiple inbound connections is itself a join. |
| Forward connection | Acyclic edge reachable from the start activity. |
| Backward connection | Loop edge; not part of the forward acyclic graph. |
| Dead path | An outbound connection whose source port was **not** in the outcomes. Never runs, never emits a token. |
| Token | A small control-flow record (`FromActivityId`, `Outcome`, `ToActivityId`, `Consumed`, `Blocked`). Carries **no data**. |

---

## 2. Execution modes

| Aspect | Counter-based (legacy) | Token-based (newer) |
|---|---|---|
| Default? | **Yes** | No |
| Join state | Visit counts in `FlowScope` | `List<Token>` in context properties |
| Explicit join | `FlowJoin` + `FlowJoinMode` | Any activity + `MergeMode` |
| Implicit join default | `WaitAllActive` | `Stream` |
| Handles untaken branches | Skip propagates downstream | Unconsumed tokens keep flowchart alive (deadlock) |

### Selecting the mode

Precedence (highest first):

1. `RunWorkflowOptions` / `WorkflowExecutionContext.Properties["Flowchart:ExecutionMode"]`
2. `FlowchartOptions.DefaultExecutionMode` (DI)
3. Static `Flowchart.UseTokenFlow`
4. Counter-based

```csharp
// Per-run (clearest)
using Elsa.Workflows.Activities.Flowchart.Extensions;
var result = await workflowRunner.RunAsync(flowchart,
    new RunWorkflowOptions().WithTokenBasedFlowchart());
```

> **Gotcha:** `FlowchartOptions.DefaultExecutionMode` defaults to `CounterBased` and takes
> precedence over the static `UseTokenFlow`. Setting `UseTokenFlow = true` alone usually
> does **not** enable token mode. Use `WithTokenBasedFlowchart()` or configure the options.

---

## 3. FlowSwitch behavior

`FlowSwitch.ExecuteAsync` evaluates **every** case (in declaration order) and collects matches:

```csharp
var matchingCases = (await FindMatchingCasesAsync(...)).ToList();
var mode = context.Get(Mode);
var results = mode == SwitchMode.MatchFirst
    ? hasAnyMatches ? [matchingCases.First()] : Array.Empty<FlowSwitchCase>()
    : matchingCases.ToArray();
var outcomes = hasAnyMatches ? results.Select(r => r.Label).ToArray() : ["Default"];
await context.CompleteActivityAsync(new Outcomes(outcomes));
```

| `SwitchMode` | Outcomes produced |
|---|---|
| `MatchFirst` | First matching case only |
| `MatchAny` | All matching cases |
| (no match) | Single `Default` |

- Outcomes become the names of the connections followed out of the switch.
- Connections whose port is **not** in `outcomes` are visited but **not** followed → those branches never run.
- In token mode, only active outcomes emit tokens; inactive ports are dead paths.

---

## 4. Merge / Join behavior

### 4.1 Counter-based (`FlowJoinMode`)

| Mode | When the join fires | Other branches |
|---|---|---|
| `WaitAny` | As soon as **any** inbound connection is followed | Remaining inbound ancestors are **cancelled** |
| `WaitAllActive` | After **all forward inbounds visited**; fires if **≥ 1** followed | None cancelled; unfollowed treated as dead |
| `WaitAll` | After **all forward inbounds visited**; fires only if **every** followed | If any not followed, join is **skipped** and skip propagates |

"Visited" is tracked in `FlowScope`: a connection is visited when its source completes and the
flowchart processes that activity's outbound connections. For a multi-step branch, the connection
into the join is visited only when the **last step before the join** completes.

Predicates (`FlowScope.cs`):

```csharp
public bool AllInboundConnectionsVisited(FlowGraph flowGraph, IActivity activity)
{
    var forwardInboundConnections = flowGraph.GetForwardInboundConnections(activity);
    var outboundActivityVisitCount = GetActivityVisitCount(activity);
    var minConnectionVisitCount = forwardInboundConnections.Min(GetConnectionVisitCount);
    return minConnectionVisitCount > outboundActivityVisitCount;
}
```

### 4.2 Token-based (`MergeMode`)

Set per target activity: `activity.SetMergeMode(MergeMode.Merge);` (stored in
`CustomProperties["mergeMode"]`). An activity without a mode behaves as `Stream`.

| Mode | Schedules target when… | Dead paths | Backward edges | Executions |
|---|---|---|---|---|
| `Stream` (default) | No unconsumed token points to any upstream source of the target's forward inbounds | ignored | ignored | can be multiple |
| `Merge` | Token from **every forward inbound** | **block** | ignored | one per wave |
| `Converge` | Token from **every inbound** (forward + backward) | **block** | **required** | one per wave |
| `Cascade` | First token arrives; other forward inbounds blocked while target runs | ignored | not blocked | first arrival per execution |
| `Race` | First token arrives; other forward inbounds blocked + ancestors cancelled | ignored | not blocked | first arrival per execution |

For `Merge`/`Converge`, if inbound count ≤ 1, the target schedules immediately.

### 4.3 `FlowJoin` mapping in token mode

`FlowJoin` is deprecated in token mode; its modes are translated:

| `FlowJoinMode` | Token `MergeMode` |
|---|---|
| `WaitAny` | `Race` |
| `WaitAll` | `Merge` |
| `WaitAllActive` | `Merge` |

> Both `WaitAll` and `WaitAllActive` become `Merge`, so token mode **cannot** express "wait for all
> activated branches" through `FlowJoin`. Use a plain activity with an explicit `MergeMode` instead.

### 4.4 Counter vs token comparison

| Aspect | Counter-based | Token-based |
|---|---|---|
| Join state | `FlowScope` visit counts | `List<Token>` |
| Explicit join | `FlowJoin` + `FlowJoinMode` | Any activity + `MergeMode` |
| Implicit join default | `WaitAllActive` | `Stream` |
| `WaitAllActive` + untaken branch | Join fires | `Merge` blocks |
| `WaitAll` + untaken branch | Join + downstream skipped | `Merge`/`Converge` block (deadlock) |
| `WaitAny` | Join fires, rest cancelled | `Race` |
| Loops | Visit-count heuristics | `Merge` ignores backward; `Converge` requires them |
| Completion with dead paths | Skip propagates | Unconsumed tokens keep flowchart alive |

Rule of thumb:
- Counter `WaitAny` ≈ token `Race`
- Counter `WaitAllActive` ≈ token `Stream` (if you can tolerate duplicate executions); token `Merge` is **stricter**
- Counter `WaitAll` ≈ token `Converge` for acyclic graphs (counter skips, token blocks)

---

## 5. Q1 — How Elsa handles flows and the merge/join

1. **Fan-out.** `FlowSwitch` evaluates all cases and produces outcomes for the matching ports.
   The `Flowchart` follows only those connections; non-matching branches are never scheduled.
   `FlowFork` is the variant that runs *every* branch.
2. **Branch execution.** Each branch is a chain of activities. The connection into the join is only
   "visited"/token-emitted when the **last step before the join** completes.
3. **Merge point.** A `FlowJoin` (or any multi-inbound activity) is the join. The engine checks
   its mode on each inbound completion and decides whether to schedule it.
4. **Classification.** `FlowGraph` splits inbound connections into **forward** (acyclic, reachable
   from root) and **backward** (loop). Join reasoning considers forward inbounds; backward edges
   are handled separately (ignored by `Merge`, required by `Converge`).
5. **Completion.** Counter mode propagates a skip downstream when a strict join cannot fire;
   token mode leaves the join unscheduled and the flowchart suspended (deadlock) because of
   unconsumed tokens.

---

## 6. Q2 — How Elsa decides all triggering branches have finished

### Counter-based: visit counts

Elsa does **not** track branches explicitly. It tracks, per `FlowScope`:

- `ActivitiesVisitCount` — how many times each activity ran.
- `ConnectionVisitCount` / `ConnectionLastVisitFollowed` — how many times each connection was processed and whether it was followed.

The join is re-evaluated every time an inbound predecessor completes. The mode decides:

- `WaitAll`/`WaitAllActive`: `AllInboundConnectionsVisited` must be true first (every inbound
  connection processed ≥ once more than the join has run). Only then are followed-predicates consulted.
- `WaitAny`: fires on the first followed inbound; later arrivals ignored via `ShouldIgnoreConnection`.

"Should trigger" = inbound connection **followed** (port in the switch's outcomes).
"Did trigger" = branch completed and its connection into the join visited.

- `WaitAllActive` captures "all branches that should trigger have completed" by waiting for **all**
  inbounds to be visited (every branch resolved) and then requiring **≥ 1** followed. At that
  point every followed branch has completed, because its connection was only visited on completion.
- `WaitAll` additionally requires **every** inbound followed → does not tolerate untriggered branches.

Visit counts are persisted in workflow state (via `FlowScope`), so joins survive resumption.

### Token-based: tokens

Completion is determined by token presence:

- Each completing activity emits tokens for its active outbound connections.
- Target schedules when its `MergeMode` condition holds:
  - `Race`/`Stream`: first token schedules (`Stream` without cancellation).
  - `Merge`: all forward inbounds that *could* receive a token must have one.
  - `Converge`: all inbounds (forward + backward) must have one.
- Untaken branches never emit tokens → `Merge` waits only for branches that actually ran? **No** —
  `Merge` still requires a token from every *forward* inbound connection in the graph, including
  dead ones. Dead paths block it. Use `Stream`/`Race` to tolerate dead paths.
- Tokens purged when consumed; list cleared when flowchart completes.

### Implicit joins

Any activity with multiple inbound connections is a join:
- Counter: treated as `WaitAllActive`.
- Token: uses the activity's `MergeMode`, defaulting to `Stream`.

---

## 7. Q3 — Data arriving at the merge/join point

### Control flow carries no payload

Connections carry only outcomes/tokens. Branch results must be stored elsewhere. Two canonical stores:

1. **Flowchart-scoped variables** — `Variable<T>` declared on the `Flowchart`. The Flowchart is an
   ancestor scope of every branch and the join, so all read/write the same blocks.
2. **Activity outputs** — each activity's `Output` (e.g. `CodeActivity<string>.Result`) is recorded
   in the workflow's **activity output register**. The join reads by activity reference/id.

### Reading data in a custom join

```csharp
protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
{
    foreach (var variable in TrackedVariables)
        Console.WriteLine($"    variable.{variable.Name} = '{variable.Get(context)}'");

    foreach (var producer in Producers)
        Console.WriteLine($"    {producer.Id}.Result = '{producer.GetOutput<string>(context, "Result")}'");

    await base.ExecuteAsync(context);
}
```

APIs:
- Variable: `variable.Set(context, value)` / `variable.Get(context)`.
- Activity output: `context.Set(Result, value)` when producing; `activity.GetOutput<T>(context, "Result")` / `activity.GetResult<T>(context)` when reading. `GetOutput` first checks the reader's scope, then falls back to the output register by activity id.

### Join mode determines data completeness

| Mode | Data available at target |
|---|---|
| `WaitAll`/`WaitAllActive` (counter), `Merge`/`Converge` (token) | All required inbound branches completed (assuming they produce data) |
| `Stream` (token) | Only branches that happened to complete before the target; later branches may update data after |
| `WaitAny`/`Race` | First branch (+ whatever else completed before cancellation); losers may be missing/partial |
| `Cascade` | First branch; later branches may run and update data for a subsequent execution |

Observed (`Example02`, all three cases true, `WaitAllActive`):

```
=== Example 02: branch results at the join ===
Start
  Branch A: producing 'result-from-A'
  Branch B: producing 'result-from-B'
  Branch C: producing 'result-from-C'
  Join: reading branch results
    variable.resultA = 'result-from-A'
    variable.resultB = 'result-from-B'
    variable.resultC = 'result-from-C'
    ProduceResult1.Result = 'result-from-A'
    ProduceResult2.Result = 'result-from-B'
    ProduceResult3.Result = 'result-from-C'
End
```

### What Elsa does NOT provide

- No built-in "gather all branch outputs into a collection" activity. Aggregation must be coded.
- No automatic mapping from `FlowSwitch` case labels to result keys. The join must know which
  activities/variables to read.
- Connections do not propagate data; do not expect a payload on `Connection`.

---

## 8. Recommended patterns

1. **Shared aggregation variable (simplest).** Declare a `Variable<T>` (or `List<T>`/dictionary) on
   the `Flowchart`. Branches append; join/downstream reads. Initialize with a sentinel so missing
   branches are detectable.
2. **Per-branch activity outputs (strongly typed).** Each branch is a `CodeActivity<T>` setting
   `Result`. The join reads `producer.GetOutput<T>(context, "Result")` by activity reference.
   Prefer when results have different types or loops may overwrite shared variables.
3. **Custom join activity.** Derive from `FlowJoin` (or `Activity` with merge semantics) and override
   `ExecuteAsync` to perform gathering, as in `Example02.ResultJoin`. Keep gathering out of
   synchronization concerns where possible.
4. **Gathering downstream of the join.** Let `FlowJoin` be a pure sync point; put gathering logic in
   the activity immediately after it.
5. **Pick the mode to match data needs.** Use `WaitAllActive` (counter) / `Merge` (token) when all
   activated branch results are required. Use `WaitAny`/`Race` only for "first wins" and handle
   missing data. Avoid `WaitAll`/`Converge` with conditional switches unless every defined path
   is guaranteed to run.
6. **Cancellation awareness.** `WaitAny`/`Race` cancel remaining branches; do not rely on their side
   effects or data. If you need their partial work, use `WaitAllActive`/`Merge`.
7. **Loops and resumption.** Visit counts and tokens are persisted, so joins survive resumption.
   Shared variables persist with workflow state; activity outputs in the output register. Be careful
   that a variable reused across loop iterations is not read before the current iteration writes it.
8. **Implicit joins.** Remember any multi-inbound activity is itself a join (`WaitAllActive`/`Stream`
   by default). Set `MergeMode` (token) or wrap in an explicit `FlowJoin` for different semantics.

---

## 9. Common pitfalls & misconceptions

1. **"Token `Merge` ignores dead paths."** No — it requires a token from every *forward* inbound,
   including dead ones. Dead branches block it.
2. **"`FlowJoin.WaitAllActive` behaves like counter `WaitAllActive` in token mode."** No — it maps
   to `Merge`, so untaken branches block.
3. **"`Flowchart.UseTokenFlow = true` enables token mode."** Usually not — `FlowchartOptions`
   defaults to `CounterBased` and takes precedence.
4. **"`Stream` runs the join once."** No — it can schedule the target again when a later branch
   arrives (Example03 prints join + `End` twice).
5. **"`Race` always cancels the losing branches."** Cancellation is best-effort; already scheduled
   or completed work may still run. Blocked tokens suppress duplicate scheduling.
6. **"`Cascade` runs the target once per arriving token, concurrently."** In 3.10.2 it schedules on
   the first arrival and blocks other forward inbounds while the target runs.
7. **"`Converge` is safe for loop entries."** It requires the backward edge on the first pass, so a
   loop entry with a backward inbound can deadlock before the loop starts.
8. **`WaitAll` with a conditional switch** (counter) causes the join + downstream to be **skipped**
   — no gathering at all. Prefer `WaitAllActive` for conditional switches.
9. **Token `Merge`/`Converge` with dead paths** causes a **deadlock** (`Running / Suspended`), not a
   skipped join. Check for unconsumed tokens.

---

## 10. Demo scenarios

`src/Demo/Program.cs` runs counter-based scenarios (Example01/02) plus token-based (Example03).

### Example01 (counter-based, cases A=true, B=false, C=false)

| Scenario | Output |
|---|---|
| `MatchAny + WaitAny` | Branch A runs (2 steps), join fires, End, Finished |
| `MatchAny + WaitAllActive` | Same as above |
| `MatchFirst + WaitAllActive` | Same as above |
| `MatchAny + WaitAll` | Branch A runs, **join skipped**, no "Join complete"/"End", Finished |

Only branch A ran; B/C never triggered. With `WaitAll`, because B/C were not followed, the join
was skipped.

### Example02 (counter-based, all three true, `WaitAllActive`)

All three branches produce results; the custom `ResultJoin` reads variables + activity outputs;
`End` printed; Finished.

### Example03 (token-based)

| Scenario | Shows |
|---|---|
| Three active branches, one run per mode | `Stream` can run join twice; `Merge`/`Converge`/`Race`/`Cascade` run once |
| Only branch A taken, `Stream` | Dead branches do not block |
| Only branch A taken, `Merge`/`Converge` | Join never runs; `Running / Suspended` |
| Loop with `Merge` | Backward edge ignored; loop runs to completion |
| Loop with `Converge` | Backward edge required; loop never starts |
| `FlowJoin.WaitAny` | Mapped to `Race`; join runs |
| `FlowJoin.WaitAllActive` | Mapped to `Merge`; join blocks on untaken branches |

Run with:

```powershell
dotnet run --project src/Demo/Demo.csproj
```

---

## 11. Quick decision guide

| Situation | Counter mode | Token mode |
|---|---|---|
| Fork where all branches always run; need all results | `WaitAll` / `WaitAllActive` | `Merge` |
| Conditional switch (some branches may not run); need all *activated* results | `WaitAllActive` | `Stream` (tolerates dead) or restructure graph |
| "First result wins" | `WaitAny` | `Race` |
| Per-arrival processing, no cancellation | — | `Cascade` |
| Strict barrier (every defined path must run) | `WaitAll` | `Converge` (acyclic only; avoid on loop entries) |
| Loops | visit-count heuristics | `Merge` (ignores backward) |
| Default / opportunistic | (implicit join = `WaitAllActive`) | `Stream` |

---

## 12. Appendix — key source files

Elsa repository (`D:\basp\elsa-core`, tag `3.9.0`):

- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Activities/FlowSwitch.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Activities/FlowJoin.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Activities/Flowchart.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Activities/Flowchart.Counters.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Activities/Flowchart.Tokens.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Models/FlowScope.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Models/FlowGraph.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Extensions/ActivityExtensions.cs`
- `core/docs/adr/0005-token-centric-flowchart-execution-model.md`
- `core/docs/adr/0007-adoption-of-explicit-merge-modes-for-flowchart-joins.md`

Tests pinning semantics:
- `core/test/integration/Elsa.Workflows.IntegrationTests/Scenarios/FlowchartNextActivity/Tests.cs` — `JoinBehavesCorrectly`, loop-join tests.
- `core/test/integration/Elsa.Activities.IntegrationTests/Branching/FlowJoinTests.cs` — fork/join across both modes.

Companion demo: `src/Demo/` (`Example01.cs`, `Example02.cs`, `Example03.cs`, `Program.cs`).

---

*Generated as a coherent overview of `RESEARCH.md` and `TOKENS.md`.*
