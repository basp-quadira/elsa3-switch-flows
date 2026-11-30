# RESEARCH - Elsa multiple input branches

This research investigates how the `FlowSwitch` triggers branches and how they are joined back together by a `FlowJoin` node. The research is based on Elsa version `3.9.x` (source tree `D:\basp\elsa-core` at tag `3.9.0`). The companion demo lives in `src/Demo` and runs against `Elsa 3.10.2` on .NET 11; the behavior described below is the 3.9.x behavior.

The three main aspects that we will look at:
1. How does Elsa behave when a `FlowSwitch` has multiple branches and some of them are not triggered? How and when will the `FlowJoin` be triggered?
2. How does Elsa determine if all branches `FlowSwitch` that should trigger have completed?
3. How does Elsa provide the data that is created by the various branch flows to the joining (gathering module). Are there any recommended patterns for this?

## 0. Scope and execution modes

Elsa's `Flowchart` supports two execution engines, selected per run:

- **Counter-based (legacy, default)** — `Flowchart.UseTokenFlow == false`. Join decisions are made with visit-count heuristics in `FlowScope` (`core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Models/FlowScope.cs`).
- **Token-based (newer)** — `Flowchart.UseTokenFlow == true` or `RunWorkflowOptions.WithTokenBasedFlowchart()`. Join decisions are made with explicit `MergeMode`s and a token list (`Flowchart.Tokens.cs`).

The demo in `src/Demo/Program.cs` runs with the default, i.e. **counter-based**. Unless stated otherwise, the sections below describe counter-based behavior; token-based differences are called out explicitly. Most of the join semantics exposed by `FlowJoinMode` (`WaitAny`, `WaitAllActive`, `WaitAll`) apply to the counter-based engine. In the token-based engine `FlowJoin` is deprecated in favour of the per-activity `MergeMode` property.

Key source files:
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

## 1. FlowSwitch behaviour and FlowJoin triggering

### 1.1 What FlowSwitch does

`FlowSwitch.ExecuteAsync` (`FlowSwitch.cs`) evaluates **every** case condition (in declaration order) and collects the ones that evaluate to `true`:

```csharp
var matchingCases = (await FindMatchingCasesAsync(...)).ToList();
var mode = context.Get(Mode);
var results = mode == SwitchMode.MatchFirst
    ? hasAnyMatches ? [matchingCases.First()] : Array.Empty<FlowSwitchCase>()
    : matchingCases.ToArray();
var outcomes = hasAnyMatches ? results.Select(r => r.Label).ToArray() : ["Default"];
await context.CompleteActivityAsync(new Outcomes(outcomes));
```

- `SwitchMode.MatchFirst` — yields the **first** matching case only (in declaration order).
- `SwitchMode.MatchAny` — yields **all** matching cases.
- If no case matches, a single `Default` outcome is produced, so the `Default` port (if connected) is followed.

The outcomes become the names of the connections that the `Flowchart` follows out of the `FlowSwitch`. Connections whose port is **not** in `outcomes` are visited but **not** followed, so the activities on those branches never run.

### 1.2 How a downstream join sees those branches

A `FlowJoin` is just an `Activity` that implements `IJoinNode`. The actual merge logic lives in the `Flowchart` (see `MaybeScheduleOutboundActivityAsync` in `Flowchart.Counters.cs`). When an upstream activity (e.g. a branch's last step) completes, the flowchart checks the join's `FlowJoinMode` and decides whether to schedule it.

Inbound connections to the join are classified by `FlowGraph` into **forward** (acyclic, reachable from the root) connections. The join's "all branches" reasoning only considers forward inbound connections; backward (loop) connections are handled separately.

### 1.3 Counter-based join modes

`FlowJoinMode` (`FlowJoinMode.cs`) has three values. Their counter-based behaviour (`Flowchart.Counters.cs`):

| Mode | When the join fires | What happens to other branches |
|---|---|---|
| `WaitAny` | As soon as **any** inbound connection is followed (first branch reaches the join). | Remaining inbound ancestor activities are cancelled (`CancelRemainingInboundActivitiesAsync`). |
| `WaitAllActive` | Only after **all forward inbound connections have been visited**; fires if **at least one** was followed. | None cancelled; unfollowed branches are treated as dead. |
| `WaitAll` | Only after **all forward inbound connections have been visited**; fires only if **every** one was followed. | If any inbound was not followed, the join is **skipped** and the skip propagates downstream (`SkipOutboundActivityAsync` → `MaybeScheduleOutboundActivitiesAsync` with `Outcomes.Empty`). |

"Visited" is tracked in `FlowScope`: a connection is visited when its source activity completes and the flowchart processes that activity's outbound connections. For a multi-step branch, the connection into the join is only visited when the **last step before the join** completes. Therefore `WaitAll`/`WaitAllActive` effectively wait for every branch to either finish or be resolved as not-taken.

The visit/followed predicates (`FlowScope.cs`):

```csharp
// visited: every inbound connection has been processed at least once more than the join has run
public bool AllInboundConnectionsVisited(FlowGraph flowGraph, IActivity activity)
{
    var forwardInboundConnections = flowGraph.GetForwardInboundConnections(activity);
    var outboundActivityVisitCount = GetActivityVisitCount(activity);
    var minConnectionVisitCount = forwardInboundConnections.Min(GetConnectionVisitCount);
    return minConnectionVisitCount > outboundActivityVisitCount;
}

// at least one inbound followed on the latest pass
public bool AnyInboundConnectionsFollowed(FlowGraph flowGraph, IActivity activity) { ... }

// every inbound followed on the latest pass
public bool AllInboundConnectionsFollowed(FlowGraph flowGraph, IActivity activity) { ... }
```

### 1.4 Consequences for a FlowSwitch with untriggered branches

Given a `FlowSwitch` where only some cases match:

- Only the matching branches run. The non-matching branches are never scheduled, but their connections into the join still exist in the graph and count as forward inbound connections.
- With `WaitAll` the join will **never** fire when at least one branch was not triggered (because `AllInboundConnectionsFollowed` is false), so the join and everything after it is **skipped**. This is the "join is expected to be skipped" case in the demo.
- With `WaitAllActive` the join fires once all branches have been resolved (taken or not), because at least one was followed.
- With `WaitAny` the join fires as soon as the first matching branch completes and cancels the (still pending) other branches.

The demo (`src/Demo/Example01.cs`) exercises exactly this: cases `A = true`, `B = false`, `C = false`. Observed output:

```
=== MatchAny + WaitAny ===
Start
  Branch A - step 1
  Branch A - step 2
Join complete - running after the join
End
Workflow status: Finished

=== MatchAny + WaitAllActive ===
Start
  Branch A - step 1
  Branch A - step 2
Join complete - running after the join
End
Workflow status: Finished

=== MatchFirst + WaitAllActive ===
Start
  Branch A - step 1
  Branch A - step 2
Join complete - running after the join
End
Workflow status: Finished

=== MatchAny + WaitAll (join is expected to be skipped) ===
Start
  Branch A - step 1
  Branch A - step 2
Workflow status: Finished
```

Only branch A ran; branches B and C were never triggered. With `WaitAll`, because B and C were not followed, the join was skipped and "Join complete..." / "End" were not printed.

### 1.5 Token-based differences

In token-based mode (`Flowchart.Tokens.cs`) the join is driven by tokens:

- On completion, tokens are emitted only for **active** outcomes (matching connections).
- Non-triggered branches never emit a token.
- `FlowJoin` is mapped to a `MergeMode` (`ActivityExtensions.GetMergeModeAsync`):
  - `FlowJoinMode.WaitAny` → `MergeMode.Race` (first token wins; cancels inbound ancestors; blocks the rest).
  - `FlowJoinMode.WaitAll` / `WaitAllActive` → `MergeMode.Merge` (waits for tokens from all **activated** forward inbound connections; ignores dead paths).
- `MergeMode.Converge` (the strictest mode, available on any activity via its `MergeMode` custom property) waits for **all** inbound connections including dead/untaken ones, and therefore blocks on untriggered branches — the token-based equivalent of counter-based `WaitAll`.
- `MergeMode.Stream` (the default for activities without a set mode) proceeds opportunistically and ignores dead paths.

So in token-based mode `WaitAll` no longer means "every defined path must run"; it means "every path that actually received a token". Use `Converge` if you genuinely need all defined paths.

## 2. How Elsa decides that all triggering branches have completed

### 2.1 Counter-based: visit counts

Elsa does **not** track branches explicitly. Instead it tracks, per `FlowScope`:

- `ActivitiesVisitCount` — how many times each activity has been scheduled/run.
- `ConnectionVisitCount` / `ConnectionLastVisitFollowed` — how many times each connection has been processed and whether it was followed on the last pass.

The join is evaluated every time one of its inbound predecessors completes (`MaybeScheduleOutboundActivityAsync` is called with the join as `outboundActivity`). The `FlowJoinMode` then decides:

- `WaitAll` / `WaitAllActive`: `AllInboundConnectionsVisited` must be true before anything else. This guarantees that **every** inbound connection has been processed (i.e. every branch has either completed or been resolved as not-taken) before the join is allowed to fire. Only then are `AllInboundConnectionsFollowed` / `AnyInboundConnectionsFollowed` consulted.
- `WaitAny`: fires on the first followed inbound; later arrivals are ignored via `ShouldIgnoreConnection` (connection visit count <= activity visit count) and the scheduler check.

Because visit counts are persisted in the workflow state (via `FlowScope`, which is stored as a property of the flowchart's `ActivityExecutionContext`), this survives resumption after bookmarks/delays.

### 2.2 "Should trigger" vs "did trigger"

- A branch "should trigger" is exactly a branch whose inbound connection is **followed** (its port is in the `FlowSwitch`'s outcomes).
- A branch that "did trigger" has completed and its connection into the join has been visited.
- `WaitAllActive` captures "all branches that should trigger have completed" by waiting for **all** inbound connections to be visited (so every branch is resolved) and then requiring **at least one** followed. At that point every followed branch has completed, because its connection into the join was only visited upon completion.
- `WaitAll` additionally requires that **every** inbound connection was followed, i.e. it does not tolerate untriggered branches.

### 2.3 Token-based: tokens

In token-based mode, completion is determined by the presence of tokens:

- Each completing activity emits tokens for its active outbound connections.
- A join target is scheduled when its `MergeMode`'s token condition holds:
  - `Race`/`Stream`: first token schedules (Stream without cancellation).
  - `Merge`: all forward inbound connections that received a token must have a token present.
  - `Converge`: all inbound connections (forward + backward) must have a token present.
- Untaken branches never emit tokens, so `Merge` naturally waits only for the branches that actually ran, while `Converge` blocks on the missing ones.
- Tokens are purged when consumed and the whole list is cleared when the flowchart completes, avoiding leaks.

### 2.4 Implicit joins

Any activity with multiple inbound connections acts as an implicit join:

- Counter-based: treated as `WaitAllActive` (`GetMergeModeAsync` returns `FlowJoinMode.WaitAllActive` for non-`FlowJoin` activities).
- Token-based: uses the activity's `MergeMode` custom property, defaulting to `null` → `Stream`.

So a plain activity placed after a fork/switch is itself a join point with `WaitAllActive`/`Stream` semantics.

## 3. Data produced by branches and how the join gathers it

### 3.1 Control flow carries no payload

Connections in a `Flowchart` carry only control flow (outcomes/tokens). They do **not** carry a payload. Branch results must be stored elsewhere in the execution. There are two canonical stores (as demonstrated in `src/Demo/Example02.cs`):

1. **Flowchart-scoped variables** — `Variable<T>` declared on the `Flowchart` (`Variables = { ... }`). Because the `Flowchart` is an ancestor scope of every branch activity and the join, all of them read and write the same variable blocks.
2. **Activity outputs** — each activity's `Output` (e.g. `CodeActivity<string>.Result`) is recorded in the workflow's **activity output register** (`WorkflowExecutionContext.GetActivityOutputRegister()`). The join reads them by activity reference/id.

### 3.2 Reading data in a custom join

`Example02.ResultJoin` shows the pattern: subclass `FlowJoin`, override `ExecuteAsync`, read the data, then call `base.ExecuteAsync`:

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

APIs used:
- Variable: `variable.Set(context, value)` / `variable.Get(context)`.
- Activity output: `context.Set(Result, value)` when producing; `activity.GetOutput<T>(context, "Result")` / `activity.GetResult<T>(context)` when reading. `GetOutput` first looks in the reader's scope and falls back to the activity output register by activity id.

### 3.3 Join mode determines data completeness

The join mode determines how complete the data is when the join runs:

- `WaitAll` / `WaitAllActive` (counter) and `Merge` (token): the join runs only after all (activated) branches have completed, so all their data has been produced. **Use these when the gathering module needs all branch results.**
- `WaitAny` / `Race`: the join runs as soon as the first branch completes and **cancels** the remaining branches. Only partial data exists; variables/outputs of cancelled branches may be unset or stale. Use only when first result wins.
- `WaitAll` additionally requires untriggered branches to run, which they never do, so with a `FlowSwitch` it causes the join to be **skipped** — no gathering at all. Prefer `WaitAllActive` for conditional switches.

Observed (`src/Demo/Example02.cs`, all three cases true, `WaitAllActive`):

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
Workflow status: Finished
```

### 3.4 Recommended patterns

1. **Shared aggregation variable (simplest).** Declare a `Variable<T>` (or a `List<T>`/dictionary) on the `Flowchart`. Branches append their results; the join or the downstream activity reads it. Initialize with a default/sentinel so missing branches are detectable.
2. **Per-branch activity outputs (strongly typed).** Each branch is a `CodeActivity<T>`/custom activity that sets `Result`. The join reads `producer.GetOutput<T>(context, "Result")` by activity reference. Prefer this when branch results have different types or when loops may overwrite shared variables.
3. **Custom join activity.** Derive from `FlowJoin` (or from `Activity` with merge semantics) and override `ExecuteAsync` to perform gathering, as in `Example02.ResultJoin`. Keep gathering logic out of the join's synchronization concerns where possible.
4. **Gathering downstream of the join.** Let the `FlowJoin` be a pure synchronization point and put the gathering logic in the activity immediately after it. That activity can read variables/outputs in its own execution context.
5. **Pick the mode to match data needs.** Use `WaitAllActive` (counter) / `Merge` (token) when all activated branch results are required. Use `WaitAny`/`Race` only for "first wins" and handle missing data. Avoid `WaitAll`/`Converge` with conditional `FlowSwitch`es unless every defined path is guaranteed to run.
6. **Cancellation awareness.** `WaitAny`/`Race` cancel remaining branches; do not rely on their side effects or data. If you need their partial work, do not cancel — use `WaitAllActive`/`Merge`.
7. **Loops and resumption.** Visit counts and tokens are persisted, so joins survive resumption. Shared variables persist with the workflow state; activity outputs are in the output register. Be careful that a variable reused across loop iterations is not read before the current iteration writes it.
8. **Implicit joins.** Remember that any multi-inbound activity is itself a join (`WaitAllActive`/`Stream` by default). If you need different semantics, set its `MergeMode` (token) or wrap it in an explicit `FlowJoin`.

### 3.5 What Elsa does *not* provide

- No built-in "gather all branch outputs into a collection" activity. Aggregation must be coded (variable append or custom join).
- No automatic mapping from `FlowSwitch` case labels to result keys. The join must know which activities/variables to read.
- Connections do not propagate data; do not expect a payload on `Connection`.

## Appendix A — Observed demo output

`src/Demo/Program.cs` runs four counter-based scenarios plus Example 02:

```
=== MatchAny + WaitAny ===
Start
  Branch A - step 1
  Branch A - step 2
Join complete - running after the join
End
Workflow status: Finished

=== MatchAny + WaitAllActive ===
Start
  Branch A - step 1
  Branch A - step 2
Join complete - running after the join
End
Workflow status: Finished

=== MatchFirst + WaitAllActive ===
Start
  Branch A - step 1
  Branch A - step 2
Join complete - running after the join
End
Workflow status: Finished

=== MatchAny + WaitAll (join is expected to be skipped) ===
Start
  Branch A - step 1
  Branch A - step 2
Workflow status: Finished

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
Workflow status: Finished
```

## Appendix B — Further reading

- `core/docs/adr/0005-token-centric-flowchart-execution-model.md` — token model.
- `core/docs/adr/0007-adoption-of-explicit-merge-modes-for-flowchart-joins.md` — merge modes.
- `core/test/integration/Elsa.Workflows.IntegrationTests/Scenarios/FlowchartNextActivity/Tests.cs` — `JoinBehavesCorrectly` and loop-join tests that pin counter-based join semantics.
- `core/test/integration/Elsa.Activities.IntegrationTests/Branching/FlowJoinTests.cs` — fork/join scenarios across both execution modes.