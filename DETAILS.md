# DETAILS — Elsa 3 Flowchart: FlowSwitch, Merge/Join, and Data (deep dive)

> **Deep technical reference.** This document expands on `RESEARCH.md`, `TOKENS.md`, and `MASTER.md`
> with implementation-level detail drawn directly from the Elsa `3.9.0` source tree (`D:\basp\elsa-core`)
> and the ADRs. It is intended for engineers debugging or extending flowchart behavior, not as a
> first read. Existing documents are untouched.

---

## 0. Scope, versions, and how to read this

- **Elsa core:** `3.9.0` (source tree `D:\basp\elsa-core`, commit `3.9.0-4174-gbe796b65e`, branch `main`).
- **Companion demo:** `src/Demo`, targets Elsa `3.10.2` on .NET 11; behavior described here is the
  `3.9.x` behavior unless noted.
- **Execution modes:** counter-based (legacy, default) and token-based (newer). Both are covered,
  with their implementations in `Flowchart.Counters.cs` and `Flowchart.Tokens.cs`.
- Code excerpts are copied from source with light formatting; symbols are referenced by their
  repository-relative path.

Cross-references:
- `RESEARCH.md` — original investigation (counter-first).
- `TOKENS.md` — token engine and merge modes.
- `MASTER.md` — one-page overview.

---

## 1. Architecture overview

### 1.1 Container model

`Flowchart` derives from `Container` (which derives from `Activity`). It holds:

```csharp
public ICollection<Connection> Connections { get; set; } = new List<Connection>();
[Port] public IActivity? Start { get; set; }
```

- `Activities` (inherited from `Container`) — the activity collection.
- `Connections` — directed edges between `Endpoint`s (activity + optional port name).
- `Start` — optional explicit start activity.

On `ScheduleChildrenAsync`, the flowchart resolves the start activity (`GetStartActivity`) and
schedules it with `OnChildCompletedAsync` as completion callback. Every child completion routes
back through `OnChildCompletedAsync`, which dispatches by effective execution mode:

```csharp
private ValueTask OnChildCompletedAsync(ActivityCompletedContext context)
{
    return ExecuteBasedOnMode(
        context.TargetContext,
        () => OnChildCompletedTokenBasedLogicAsync(context),
        () => OnChildCompletedCounterBasedLogicAsync(context));
}
```

### 1.2 Activity completion contract

A child signals completion by calling `context.CompleteActivityAsync(...)` with an `Outcomes` object
(or nothing → `Outcomes.Default`, whose name is `"Done"`). The flowchart reads:

```csharp
var outcomes = result is Outcomes o ? o : Outcomes.Default;
```

`Outcomes.Names` is the set of port names followed. This is the *only* control signal a branch
produces; everything else (variables, outputs) is side state.

### 1.3 Signals

The flowchart registers three signals:

```csharp
OnSignalReceived<ScheduleActivityOutcomes>(OnScheduleOutcomesAsync);
OnSignalReceived<ScheduleChildActivity>(OnScheduleChildActivityAsync);
OnSignalReceived<CancelSignal>(OnActivityCanceledAsync);
```

`CancelSignal` is dispatched to `OnCounterFlowActivityCanceledAsync` or `OnTokenFlowActivityCanceledAsync`
depending on mode.

### 1.4 Effective mode resolution

`GetEffectiveExecutionMode` (in `Flowchart.cs`) resolves with this precedence:

1. `WorkflowExecutionContext.Properties["Flowchart:ExecutionMode"]` (set by
   `RunWorkflowOptions.WithTokenBasedFlowchart()` / `WithCounterBasedFlowchart()`).
2. `FlowchartOptions.DefaultExecutionMode` from DI (`IOptions<FlowchartOptions>`).
3. Static `Flowchart.UseTokenFlow`.
4. Counter-based.

Parsing accepts `FlowchartExecutionMode`, string, or int. If the resolved value is `Default`, it
falls through to options/static. **Important:** because `FlowchartOptions.DefaultExecutionMode`
defaults to `CounterBased` (a non-`Default` value), it wins over `UseTokenFlow`. This is the most
common "why isn't token mode on?" trap.

### 1.5 Completion gating

Both engines share `CompleteIfNoPendingWorkAsync`:

```csharp
private async Task CompleteIfNoPendingWorkAsync(ActivityExecutionContext context)
{
    var hasPendingWork = HasPendingWork(context);
    if (!hasPendingWork)
    {
        var hasFaultedActivities = context.Children.Any(x => x.Status == ActivityStatus.Faulted);
        if (!hasFaultedActivities)
            await context.CompleteActivityAsync();
    }
}
```

The `HasPendingWork` predicate differs by mode (see §3.6 and §4.2).

---

## 2. Graph model (`FlowGraph`)

`FlowGraph` is built from `Connections` + root activity and cached in `TransientProperties`
(not persisted). It classifies edges.

### 2.1 Forward connections

`GetForwardConnections` does a BFS from the root, skipping any edge that would create a cycle
(`HasPathToActivity`). The result is the acyclic subgraph reachable from root. Edges not in this
set are **backward** (loop) edges.

```csharp
private static List<Connection> GetForwardConnections(ICollection<Connection> connections, IActivity root)
{
    // BFS; an edge (source->target) is added only if there is no existing path target->source
    // (i.e., it would not close a cycle). visitedEdges prevents duplicate processing.
}
```

### 2.2 Backward connection validity

A backward connection is **valid** only if every path from its source back to root passes through
its target (i.e., the target dominates the source on all paths to root). This is checked by
`IsValidBackwardConnection` via `GetPathsToRoot`. An invalid backward connection throws when
traversed:

```csharp
if (!backwardConnectionIsValid)
    throw new($"Invalid backward connection: Every path from the source (...) must go through the target (...) when tracing back to the start.");
```

### 2.3 Queries used by joins

| Query | Meaning |
|---|---|
| `GetForwardInboundConnections(activity)` | Forward inbounds only |
| `GetInboundConnections(activity)` | All inbounds (forward + backward) |
| `GetOutboundConnections(activity)` | All outbounds |
| `GetAncestorActivities(activity)` | All ancestors via forward edges (reverse BFS) |
| `GetLoopBackConnections()` | Valid backward connections |
| `GetLoopActivities(backwardConnection)` | Activities in the loop body (start, end, body) |
| `IsDanglingActivity(activity)` | Not reachable via any forward connection (and not root) |

### 2.4 Why this matters for joins

- Counter join predicates (`AllInboundConnectionsVisited`, etc.) operate on **forward** inbounds.
- Token `Merge` checks **forward** inbounds; `Converge` checks **all** inbounds.
- `CancelInboundAncestorsAsync` uses `GetAncestorActivities` (forward ancestors) to find in-flight
  branch contexts to cancel.

---

## 3. Counter-based engine (deep)

### 3.1 `FlowScope` — persisted visit state

`FlowScope` is stored as a property of the flowchart's `ActivityExecutionContext` (`"FlowScope"`),
which is part of workflow state. It is JSON-serializable (`[JsonInclude]`, `[JsonConstructor]`).

Fields:

```csharp
Dictionary<string, long> ActivitiesVisitCount;
Dictionary<string, long> ConnectionVisitCount;
Dictionary<string, bool> ConnectionLastVisitFollowed;
HashSet<string> DeferredConnections;
```

Operations:
- `RegisterActivityVisit(activity)` — increments `ActivitiesVisitCount[id]`.
- `RegisterConnectionVisit(connection, followed)` — increments `ConnectionVisitCount[id]`, sets
  `ConnectionLastVisitFollowed[id] = followed`, removes from deferred.
- `SetConnectionDeferred(connection, deferred)` / `IsConnectionDeferred(connection)`.

Because it is persisted, joins survive bookmarks/delays/resumption.

### 3.2 Child completion entry point

```csharp
private async ValueTask OnChildCompletedCounterBasedLogicAsync(ActivityCompletedContext context)
{
    var flowchartContext = context.TargetContext;
    var completedActivityContext = context.ChildContext;
    var completedActivity = completedActivityContext.Activity;
    var result = context.Result;
    var outcomes = result is Outcomes o ? o : Outcomes.Default;
    await ProcessChildCompletedAsync(flowchartContext, completedActivity, completedActivityContext, outcomes);
}
```

`ProcessChildCompletedAsync`:
1. If completed activity status != `Completed`, return (no outbound scheduling).
2. If `ITerminalNode`, complete flowchart immediately, return.
3. Otherwise call `MaybeScheduleOutboundActivitiesAsync(...)`.

### 3.3 Outbound scheduling (`MaybeScheduleOutboundActivitiesAsync`)

This is the core. For the completing activity:

1. If dangling → throw.
2. Unless executed via backward connection, `flowScope.RegisterActivityVisit(activity)`.
3. Compute `deferredLoopExits` (loop exits not taken while loop may still go around).
4. For each outbound connection:
   - If deferred, skip (registered later).
   - `connectionFollowed = outcomes.Names.Contains(outboundConnection.Source.Port)`.
   - `flowScope.RegisterConnectionVisit(outboundConnection, connectionFollowed)`.
   - If backward connection:
     - If not followed and valid: register deferred loop exits as not-followed.
     - Schedule backward target (if followed & valid) with `BackwardConnectionActivityInput = true`.
   - Else (forward): `MaybeScheduleOutboundActivityAsync` (join logic).

Returns `hasScheduledActivity`.

### 3.4 Deferred loop exits

`GetDeferredLoopExits`: for each loop whose body contains the activity, if the followed connections
do not all leave the loop (i.e., the loop may go around again), then the *not-followed* outbound
connections that are loop exits are deferred — they are only registered as not-followed when the
loop is actually left. `RegisterDeferredLoopExitsAsync` handles registration when a backward
connection is *not* followed (loop exited).

This is what makes joins inside loops not fire prematurely on intermediate iterations.

### 3.5 Join dispatch (`MaybeScheduleOutboundActivityAsync`)

```csharp
FlowJoinMode mode = await GetMergeModeAsync(flowchartContext, outboundActivity);
// FlowJoin -> evaluate its Mode input; else -> WaitAllActive (implicit join)
return mode switch
{
    FlowJoinMode.WaitAll        => MaybeScheduleWaitAllActivityAsync(...),
    FlowJoinMode.WaitAllActive  => MaybeScheduleWaitAllActiveActivityAsync(...),
    FlowJoinMode.WaitAny        => MaybeScheduleWaitAnyActivityAsync(...),
    _ => throw
};
```

`GetMergeModeAsync` special-cases `FlowJoin` (evaluates its `Mode` input via a created context);
otherwise returns `WaitAllActive`. **Note:** this differs from token mode, where implicit joins
default to `Stream`.

### 3.6 Join mode implementations

**WaitAll:**
```csharp
if (!flowScope.AllInboundConnectionsVisited(flowGraph, outboundActivity)) return false;
if (flowScope.AllInboundConnectionsFollowed(flowGraph, outboundActivity))
    return await ScheduleOutboundActivityAsync(...);
else
    return await SkipOutboundActivityAsync(...);  // propagates skip downstream
```

**WaitAllActive:**
```csharp
if (!flowScope.AllInboundConnectionsVisited(flowGraph, outboundActivity)) return false;
if (flowScope.AnyInboundConnectionsFollowed(flowGraph, outboundActivity))
    return await ScheduleOutboundActivityAsync(...);
else
    return await SkipOutboundActivityAsync(...);
```

**WaitAny:**
```csharp
if (flowScope.ShouldIgnoreConnection(outboundConnection, outboundActivity)) return false;
if (scheduler already has outboundActivity scheduled) return false;
if (flowScope.AnyInboundConnectionsFollowed(flowGraph, outboundActivity))
{
    await ScheduleOutboundActivityAsync(...);
    await CancelRemainingInboundActivitiesAsync(flowchartContext, outboundActivity);
    return true;
}
if (flowScope.AllInboundConnectionsVisited(flowGraph, outboundActivity))
    return await SkipOutboundActivityAsync(...);
return false;
```

**Skip propagation:** `SkipOutboundActivityAsync` calls `MaybeScheduleOutboundActivitiesAsync` with
`Outcomes.Empty`, so all outbound connections are visited and treated as not-followed, cascading
the skip.

### 3.7 Predicates (re-explained)

```csharp
public bool AllInboundConnectionsVisited(FlowGraph flowGraph, IActivity activity)
{
    var forwardInboundConnections = flowGraph.GetForwardInboundConnections(activity);
    var outboundActivityVisitCount = GetActivityVisitCount(activity);
    var minConnectionVisitCount = forwardInboundConnections.Min(GetConnectionVisitCount);
    return minConnectionVisitCount > outboundActivityVisitCount;
}
```

Interpretation: the join has not yet run for this pass (`outboundActivityVisitCount` is the count
from previous passes). Every inbound connection must have been visited *more* times than the join
has run — i.e., on the current pass every branch has either completed or been resolved.

```csharp
public bool AnyInboundConnectionsFollowed(FlowGraph flowGraph, IActivity activity)
{
    var forwardInboundConnections = flowGraph.GetForwardInboundConnections(activity);
    var outboundActivityVisitCount = GetActivityVisitCount(activity);
    var maxConnectionVisitCount = forwardInboundConnections.Max(GetConnectionVisitCount);
    return maxConnectionVisitCount > outboundActivityVisitCount
        && forwardInboundConnections.Any(c => GetConnectionVisitCount(c) == maxConnectionVisitCount
                                            && GetConnectionLastVisitFollowed(c));
}
```

Interpretation: among inbound connections visited on the current pass (those whose visit count
equals the max, which exceeds the join's visit count), at least one was followed.

```csharp
public bool AllInboundConnectionsFollowed(FlowGraph flowGraph, IActivity activity)
{
    var forwardInboundConnections = flowGraph.GetForwardInboundConnections(activity);
    var outboundActivityVisitCount = GetActivityVisitCount(activity);
    var maxConnectionVisitCount = forwardInboundConnections.Max(GetConnectionVisitCount);
    return maxConnectionVisitCount > outboundActivityVisitCount
        && forwardInboundConnections.All(c => GetConnectionVisitCount(c) == maxConnectionVisitCount
                                            && GetConnectionLastVisitFollowed(c));
}
```

`ShouldIgnoreConnection`:
```csharp
public bool ShouldIgnoreConnection(Connection connection, IActivity activity)
{
    var connectionVisitCount = GetConnectionVisitCount(connection);
    var activityVisitCount = GetActivityVisitCount(activity);
    return connectionVisitCount <= activityVisitCount;
}
```
Used by `WaitAny` to ignore arrivals after the join already ran.

### 3.8 Cancellation (counter)

`OnCounterFlowActivityCanceledAsync`:
```csharp
var flowchartContext = context.ReceiverActivityExecutionContext;
await CompleteIfNoPendingWorkAsync(flowchartContext);
var flowGraph = flowchartContext.GetFlowGraph();
var flowScope = flowchart.GetFlowScope(flowchartContext);
await MaybeScheduleOutboundActivitiesAsync(flowGraph, flowScope, flowchartContext,
    context.SenderActivityExecutionContext.Activity,
    context.SenderActivityExecutionContext, Outcomes.Empty, OnChildCompletedAsync);
```

So a canceled branch is treated as: its outbound connections visited & not-followed (propagating
skip if it is a join's inbound). `CancelRemainingInboundActivitiesAsync` (called by `WaitAny`)
cancels ancestor contexts:

```csharp
var ancestorActivities = flowGraph.GetAncestorActivities(outboundActivity);
var inboundActivityExecutionContexts = flowchartContext.WorkflowExecutionContext
    .ActivityExecutionContexts
    .Where(x => ancestorActivities.Contains(x.Activity) && x.ParentActivityExecutionContext == flowchartContext)
    .ToList();
foreach (var ctx in inboundActivityExecutionContexts) await ctx.CancelActivityAsync();
```

### 3.9 HasPendingWork (counter)

```csharp
private bool HasPendingWork(ActivityExecutionContext context)
{
    var activityIds = new HashSet<string>(Activities.Select(x => x.Id));
    if (context.Children.Any(x => activityIds.Contains(x.Activity.Id) && x.Status == ActivityStatus.Running))
        return true;
    var scheduledItems = workflowExecutionContext.Scheduler.List().ToList();
    return scheduledItems.Any(workItem => /* owner is context or a descendant */);
}
```

No token concept; just running instances + scheduled work.

---

## 4. Token-based engine (deep)

### 4.1 Token store

```csharp
private const string TokenStoreKey = "Flowchart.Tokens";
internal List<Token> GetTokenList(ActivityExecutionContext context)
{
    if (context.Properties.TryGetValue(TokenStoreKey, out var obj) && obj is List<Token> list)
        return list;
    var newList = new List<Token>();
    context.Properties[TokenStoreKey] = newList;
    return newList;
}
```

`Token` is `internal` and immutable-ish (Consumed/Blocked via methods). Stored in
`ActivityExecutionContext.Properties`, which is part of workflow state → survives persistence.

### 4.2 Child completion entry point (6 steps)

`OnChildCompletedTokenBasedLogicAsync`:

1. **Terminal node:** if completed activity is `ITerminalNode`, clear tokens, complete flowchart, return.
2. **Emit tokens** for active outbound connections:
   ```csharp
   var outcomes = (ctx.Result as Outcomes ?? Outcomes.Default).Names;
   var activeOutboundConnections = outboundConnections
       .Where(x => outcomes.Contains(x.Source.Port)).Distinct().ToList();
   foreach (var connection in activeOutboundConnections)
       tokens.Add(Token.Create(connection.Source.Activity, connection.Target.Activity, connection.Source.Port));
   ```
3. **Consume inbound tokens** to completed activity:
   ```csharp
   var inboundTokens = tokens.Where(t => t.ToActivityId == completedActivity.Id
                                       && !t.Consumed && !t.Blocked).ToList();
   foreach (var t in inboundTokens) t.Consume();
   ```
4. **Clear stale blocked tokens** for this activity (so future waves can enter):
   ```csharp
   tokens.RemoveWhere(t => t.ToActivityId == completedActivity.Id && t.Blocked);
   ```
5. **Schedule targets** by merge mode (§4.3).
6. **Complete if no pending work**, then **purge consumed inbound tokens**:
   ```csharp
   if (!flowContext.HasPendingWork()) { tokens.Clear(); await flowContext.CompleteActivityAsync(); }
   tokens.RemoveWhere(t => t.ToActivityId == completedActivity.Id && t.Consumed);
   ```

### 4.3 Merge mode scheduling (implementation)

See `Flowchart.Tokens.cs` §switch. Key points:

- `targetActivity.GetMergeModeAsync(ctx.ChildContext)`:
  - If `activity.Type != "Elsa.FlowJoin"` → `activity.GetMergeMode()` (reads `CustomProperties["mergeMode"]`).
  - If FlowJoin → create context, evaluate `Mode`, map `WaitAny→Race`, else `Merge`.
- `GetMergeMode()` treats `MergeMode.None` as null (no mode) → runtime falls back to `Stream`.

**Cascade/Race:**
```csharp
var existingBlockedToken = tokens.FirstOrDefault(t =>
    t.ToActivityId == targetActivity.Id &&
    t.FromActivityId == connection.Source.Activity.Id &&
    t.Outcome == connection.Source.Port && t.Blocked);

if (existingBlockedToken == null)
{
    // schedule target
    await flowContext.ScheduleActivityAsync(targetActivity, options);
    if (mergeMode == MergeMode.Race)
        await flowContext.CancelInboundAncestorsAsync(targetActivity);
    // block other forward inbounds
    var otherInboundConnections = flowGraph.GetForwardInboundConnections(targetActivity)
        .Where(x => x.Source.Activity != completedActivity).ToList();
    foreach (var inbound in otherInboundConnections)
    {
        var blockedToken = Token.Create(inbound.Source.Activity, inbound.Target.Activity, inbound.Source.Port).Block();
        tokens.Add(blockedToken);
    }
}
else
{
    if (mergeMode == MergeMode.Race) await flowContext.CancelInboundAncestorsAsync(targetActivity);
    existingBlockedToken.Consume();  // consume the block without scheduling
}
```

Note: cancellation happens **after** scheduling, to avoid the cancel handler completing the flowchart
before the join runs (#8464).

**Merge:**
```csharp
var inboundConnectionsMerge = flowGraph.GetForwardInboundConnections(targetActivity);
if (inboundConnectionsMerge.Count > 1)
{
    var hasAllTokens = inboundConnectionsMerge.All(inbound =>
        tokens.Any(t => !t.Consumed && !t.Blocked
            && t.FromActivityId == inbound.Source.Activity.Id
            && t.ToActivityId == targetActivity.Id
            && t.Outcome == inbound.Source.Port));
    if (hasAllTokens) await flowContext.ScheduleActivityAsync(targetActivity, options);
}
else
{
    await flowContext.ScheduleActivityAsync(targetActivity, options);
}
```

**Converge:** same but `GetInboundConnections` (all inbounds incl. backward).

**Stream (default):**
```csharp
var inboundConnectionsStream = flowGraph.GetForwardInboundConnections(targetActivity);
var hasUnconsumed = inboundConnectionsStream.Any(inbound =>
    tokens.Any(t => !t.Consumed && !t.Blocked && t.ToActivityId == inbound.Source.Activity.Id));
if (!hasUnconsumed) await flowContext.ScheduleActivityAsync(targetActivity, options);
```

Note: the Stream check looks at tokens whose `ToActivityId` is the *source* activity of each inbound
connection — i.e., whether any upstream source still has pending (unconsumed/unblocked) tokens
directed at it. If none, all upstream that can reach the target is done.

### 4.4 Cancellation (token)

```csharp
private async ValueTask OnTokenFlowActivityCanceledAsync(CancelSignal signal, SignalContext context)
{
    var flowchartContext = context.ReceiverActivityExecutionContext;
    var cancelledActivityContext = context.SenderActivityExecutionContext;
    var tokenList = GetTokenList(flowchartContext);
    tokenList.RemoveWhere(x => x.FromActivityId == cancelledActivityContext.Activity.Id
                            || x.ToActivityId == cancelledActivityContext.Activity.Id);
    await CompleteIfNoPendingWorkAsync(flowchartContext);
}
```

Removes all tokens from/to the cancelled activity. Note: `CompleteIfNoPendingWorkAsync` (not the
token version with `HasPendingWork`?) — actually it calls `CompleteIfNoPendingWorkAsync` which
calls `HasPendingWork` (counter version? No — `HasPendingWork` is the counter private method).
Wait, `CompleteIfNoPendingWorkAsync` calls `HasPendingWork(context)` which is the counter-based
private method (running instances + scheduled work), not the token `HasPendingWork()` extension.
Hmm. Let me re-check. Actually `CompleteIfNoPendingWorkAsync` is defined in `Flowchart.cs` and
calls `HasPendingWork(context)` (the private counter method). But in token mode, pending tokens
also matter. However, after removing tokens, if no running/scheduled work remains, it completes.
This is a subtle point. The token list clearing on completion (`tokens.Clear()`) happens in the
main completion path, not here. Edge case: a cancelled branch might leave unconsumed tokens that
keep the flowchart alive. This is consistent with the "deadlock" behavior.

Actually, re-reading: in token mode `HasPendingWork()` extension exists and includes tokens. But
`CompleteIfNoPendingWorkAsync` uses the private `HasPendingWork(ActivityExecutionContext)` (counter).
There may be an inconsistency, but this is what the source does. I'll note it as observed.

### 4.5 HasPendingWork (token)

```csharp
public bool HasPendingWork()
{
    return context.HasRunningActivityInstances()
           || context.HasScheduledWork()
           || context.HasUnconsumedTokens()
           || context.HasFaultedChildren();
}
```

Where `HasUnconsumedTokens()` checks `GetTokenList(context).Any(x => !x.Consumed && !x.Blocked)`.

This is why a blocked `Merge`/`Converge` (tokens parked, unconsumed) keeps the flowchart alive
as `Running / Suspended`.

### 4.6 Terminal nodes

`ITerminalNode` (`End`, `Finish`, `Complete`, `Break`) → clear all tokens + complete flowchart
immediately. They do not wait for outstanding tokens. This is the escape hatch for deadlocks.

### 4.7 State cleanup

- Consumed tokens purged per completed activity (step 6).
- Blocked tokens cleared on re-entry (step 4) so loop iterations can re-enter.
- Full list cleared on flowchart completion.
- On cancellation, tokens from/to cancelled activity removed.

---

## 5. FlowSwitch (deep)

### 5.1 Definition

```csharp
[FlowNode("Default")]
public class FlowSwitch : Activity
{
    public ICollection<FlowSwitchCase> Cases { get; set; } = new List<FlowSwitchCase>();
    public Input<SwitchMode> Mode { get; set; } = new(SwitchMode.MatchFirst);
}
```

`FlowSwitchCase` has `Label` and `Condition` (expression). `SwitchMode`: `MatchFirst`, `MatchAny`.

### 5.2 Execution

```csharp
protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
{
    var matchingCases = (await FindMatchingCasesAsync(context.ExpressionExecutionContext)).ToList();
    var hasAnyMatches = matchingCases.Any();
    var mode = context.Get(Mode);
    var results = mode == SwitchMode.MatchFirst
        ? hasAnyMatches ? [matchingCases.First()] : Array.Empty<FlowSwitchCase>()
        : matchingCases.ToArray();
    var outcomes = hasAnyMatches ? results.Select(r => r.Label).ToArray() : ["Default"];
    await context.CompleteActivityAsync(new Outcomes(outcomes));
}
```

- Cases evaluated in declaration order; `FindMatchingCasesAsync` evaluates each condition as `bool?`.
- `MatchFirst` → first match only. `MatchAny` → all matches.
- No match → single `"Default"` outcome. The `Default` port must exist as a connection to be followed
  (and `[FlowNode("Default")]` declares it).

### 5.3 Interaction with joins

- Only matching ports are followed → non-matching branches never run.
- Their connections into the join still exist in the graph → they count as forward inbounds.
- Counter: `WaitAll` requires all followed → join skipped if any not taken.
- Token: `Merge`/`Converge` require tokens from all forward inbounds → deadlock if any not taken.

### 5.4 FlowFork contrast

`FlowFork` emits an outcome for every configured branch → all branches receive tokens/run.
Natural partner of `Merge` (all branches guaranteed to run).

---

## 6. FlowJoin and implicit joins (deep)

### 6.1 FlowJoin

```csharp
public class FlowJoin : Activity, IJoinNode
{
    public Input<FlowJoinMode> Mode { get; set; } = new(FlowJoinMode.WaitAny);
    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        if (!Flowchart.UseTokenFlow)
            if (context.ParentActivityExecutionContext != null)
                await context.ParentActivityExecutionContext.CancelInboundAncestorsAsync(this);
        await context.CompleteActivityAsync();
    }
}
```

The join behavior is handled by the flowchart, not the activity. In counter mode, `FlowJoin.ExecuteAsync`
cancels inbound ancestors (for `WaitAny`-style). In token mode, this cancellation is skipped
(token engine handles cancellation via `CancelInboundAncestorsAsync` in `Race`).

### 6.2 Implicit joins

Any activity with multiple inbound connections is an implicit join:
- Counter: treated as `WaitAllActive` (`GetMergeModeAsync` returns `WaitAllActive` for non-`FlowJoin`).
- Token: uses the activity's `MergeMode` custom property, defaulting to null → `Stream`.

So a plain `WriteLine` placed after a fork is itself a join point with `WaitAllActive`/`Stream`
semantics.

### 6.3 FlowJoinMode enum

```csharp
public enum FlowJoinMode { WaitAny, WaitAll, WaitAllActive }
```

---

## 7. Data at the merge point (deep)

### 7.1 No payload on connections

`Connection` carries only control flow (outcomes/tokens). `Token` has no data field. Branch
results must be stored in workflow state.

### 7.2 Store 1: Flowchart-scoped variables

`Variable<T>` declared on `Flowchart.Variables`. The flowchart is an ancestor scope of every branch
activity and the join, so `variable.Set(context, value)` / `variable.Get(context)` operate on the
same memory block. Variables are persisted with workflow state (memory blocks).

Example from `Example02`:
```csharp
var resultA = new Variable<string>("resultA", "(not produced)");
// ...
flowchart.Variables = { resultA, resultB, resultC };
```

### 7.3 Store 2: Activity outputs

Each activity's `Output` (e.g., `CodeActivity<string>.Result`) is recorded in the workflow's
activity output register (`WorkflowExecutionContext.GetActivityOutputRegister()`). The register
supports:
- `FindOutputByActivityId(activityId, outputName)` — most recent output for that activity id.
- `FindOutputByActivityInstanceId(instanceId, outputName)` — output for a specific execution.
- `TryFindOutputByActivityId(activityId, outputName, containerIds, out value)` — scoped lookup.

`activity.GetOutput(context, outputName)`:
1. `TryFindOutputInScope(context, outputName, out value)` — first checks if the reader is an
   execution of the activity (enclosing execution by `NodeId`), returning that execution's output;
   otherwise searches the reader's ancestors' container ids.
2. Falls back to `GetActivityOutputRegister().FindOutputByActivityId(activity.Id, outputName)`.

This scoped lookup matters for loops/concurrency: it prevents a branch from seeing another
branch's or iteration's output.

`GetResult<T>(context)` is shorthand for `GetOutput<T>(context, DefaultOutputName)`.

### 7.4 Producing data

```csharp
// In ProduceResult.Execute:
Target.Set(context, value);          // variable
context.Set(Result, value);          // activity output
```

`context.Set(Result, value)` records into the output register keyed by the current activity
instance.

### 7.5 Reading data in a custom join

```csharp
public sealed class ResultJoin : FlowJoin
{
    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        foreach (var variable in TrackedVariables)
            Console.WriteLine($"    variable.{variable.Name} = '{variable.Get(context)}'");
        foreach (var producer in Producers)
            Console.WriteLine($"    {producer.Id}.Result = '{producer.GetOutput<string>(context, "Result")}'");
        await base.ExecuteAsync(context);
    }
}
```

### 7.6 Completeness by mode (recap table)

| Mode | Data available at target |
|---|---|
| `WaitAll`/`WaitAllActive` (counter), `Merge`/`Converge` (token) | All required inbound branches completed |
| `Stream` (token) | Only branches that happened to complete before target; later branches may update data after |
| `WaitAny`/`Race` | First branch (+ whatever else completed before cancellation); losers may be missing/partial |
| `Cascade` | First branch; later branches may run and update data for a subsequent execution |

### 7.7 Recommended patterns (expanded)

1. **Shared aggregation variable.** `Variable<T>` or `List<T>`/dictionary on the flowchart. Branches
   append; join/downstream reads. Initialize with sentinel for detectable missing branches. Caveat:
   in loops, a reused variable may be read before the current iteration writes it — use per-iteration
   scoping or distinct variables.
2. **Per-branch activity outputs.** Each branch is `CodeActivity<T>` setting `Result`. Join reads
   `producer.GetOutput<T>(context, "Result")`. Prefer when results have different types or loops may
   overwrite shared variables. Strongly typed.
3. **Custom join activity.** Derive from `FlowJoin` (or `Activity` with merge semantics) and override
   `ExecuteAsync` to gather, as in `Example02.ResultJoin`. Keep gathering out of synchronization
   concerns where possible.
4. **Gathering downstream of the join.** Let `FlowJoin` be a pure sync point; put gathering in the
   activity immediately after it. That activity reads variables/outputs in its own context.
5. **Mode matching.** Use `WaitAllActive` (counter) / `Merge` (token) when all activated branch
   results are required. Use `WaitAny`/`Race` only for "first wins" and handle missing data. Avoid
   `WaitAll`/`Converge` with conditional switches unless every defined path is guaranteed to run.
6. **Cancellation awareness.** `WaitAny`/`Race` cancel remaining branches; do not rely on their side
   effects or data. If you need partial work, use `WaitAllActive`/`Merge`.
7. **Loops and resumption.** Visit counts and tokens persisted; joins survive resumption. Shared
   variables persist with workflow state; activity outputs in output register.
8. **Implicit joins.** Any multi-inbound activity is a join (`WaitAllActive`/`Stream` by default).
   Set `MergeMode` (token) or wrap in explicit `FlowJoin` for different semantics.
9. **Idempotency for Stream.** Since `Stream` can schedule multiple times, make downstream work
   idempotent or guard with a flag.
10. **Terminal escape.** Use `End`/`Finish`/`Complete`/`Break` to force completion when a deadlock
    is expected (e.g., optional branches).

### 7.8 What Elsa does not provide

- No built-in "gather all branch outputs into a collection" activity.
- No automatic mapping from `FlowSwitch` case labels to result keys.
- Connections do not propagate data.

---

## 8. Loops in detail

### 8.1 Counter-based loops

Loop-back edges are backward connections. `MaybeScheduleOutboundActivitiesAsync` handles them
separately (`MaybeScheduleBackwardConnectionActivityAsync`): schedules the target only if the
connection was followed, with `BackwardConnectionActivityInput = true`, so the visit is not
registered again (avoiding double-counting).

Deferred exits: when a loop does not exit, its exits are deferred and only registered when the loop
is left (backward connection not followed). This prevents premature join firing on intermediate
iterations.

### 8.2 Token-based loops

- `Merge` checks only **forward** inbounds → backward edge ignored → schedules on every pass (when
  forward inbounds ≤ 1, immediately). Loop runs to completion.
- `Converge` checks **all** inbounds (incl. backward) → on first pass the backward token does not
  exist → blocks → loop never starts (deadlock). Avoid `Converge` on loop entries.
- `Stream`: checks forward sources; proceeds opportunistically; can run multiple times.
- `Race`/`Cascade`: first arrival; backward edge not blocked; can re-enter.

### 8.3 Example03 loop output

```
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

## 9. Resumption and persistence

### 9.1 Counter

- `FlowScope` stored as property of flowchart's `ActivityExecutionContext` → persisted in workflow
  state. On resume, visit counts restored.
- `FlowGraph` is transient (cached) → rebuilt from `Connections` + root on resume.
- Bookmarks/delays: when a branch hits a bookmark, the flowchart waits; on resume, the branch
  completes and the join is re-evaluated with restored counts.

### 9.2 Token

- Token list in `ActivityExecutionContext.Properties["Flowchart.Tokens"]` → persisted.
- On resume, tokens restored; `HasPendingWork` includes unconsumed tokens → flowchart stays alive.
- Terminal nodes clear tokens; if a workflow is persisted mid-branch, resumption continues.

### 9.3 Caveats

- `FlowGraph` transient cache must be consistent with persisted `Connections` (it is, since
  connections are part of the flowchart definition, not runtime state).
- Activity output register persists outputs across resumption.
- Variables persist via memory blocks in workflow state.

---

## 10. Discrepancies: documentation vs runtime

Collected from `TOKENS.md §9` and verified against source:

1. **"Token `Merge` ignores dead paths."** No. `Merge` requires a token from every *forward* inbound
   connection (source code lines 107-118). Dead forward connections block it. The enum XML doc
   (`MergeMode.cs`) says "Will block on dead/untaken paths if they are forward connections" —
   consistent with runtime. Some summaries (and ADR 0007's "Merge (Activated Branches Synchronization)")
   describe it as waiting only for activated branches — **that is wrong** for the implementation.
2. **"`FlowJoin.WaitAllActive` behaves like counter `WaitAllActive` in token mode."** No. It maps to
   `Merge` (via `GetMergeModeAsync`), so untaken branches block.
3. **"`Flowchart.UseTokenFlow = true` enables token mode."** Usually not. `FlowchartOptions` defaults
   to `CounterBased` and takes precedence.
4. **"`Stream` runs the join once."** No. It can schedule again when a later branch arrives.
   Example03 prints join + `End` twice.
5. **"`Race` always cancels the losing branches."** Cancellation is best-effort. Already scheduled
   or completed work may still run. Blocked tokens suppress duplicate scheduling while target runs.
6. **"`Cascade` runs the target once per arriving token, concurrently."** In 3.10.2 it schedules on
   first arrival and blocks other forward inbounds while target runs. Not fully concurrent.
7. **"`Converge` is safe for loop entries."** It requires the backward edge on first pass → deadlock
   before loop starts.
8. **ADR 0005 describes MergeMode default as `Converge`.** The ADR says "Converge (default): wait for
   all". But the implementation's default for unset mode is `Stream` (via `GetMergeMode` → null →
   `Stream` fallback in token engine). The ADR reflects an earlier design; runtime is `Stream`.
9. **ADR 0007 describes `Merge` as "waits for all branches that received tokens, ignoring unactivated
   ones."** Again, runtime `Merge` waits for *all forward inbounds*, including dead ones. The ADR
   description is aspirational/misleading.
10. **`MergeMode.None` enum doc** says "Defaults to Stream behavior at runtime" — consistent with
    runtime (`GetMergeMode` converts None→null; token engine treats null as Stream).
11. **`FlowJoin` XML doc** says "Note that this activity is no longer necessary for either AND or OR
    merges, because all activities inherit the Join Kind property." Slightly outdated terminology
    ("Join Kind" vs "MergeMode"), but intent correct.

When in doubt, trust `Flowchart.Tokens.cs` and `Flowchart.Counters.cs` over ADRs and XML docs.

---

## 11. ADR summaries

### ADR 0005 — Token-Centric Flowchart Execution Model (2025-05-06, Accepted)

Motivation: counter heuristics fail in loops, XOR splits, resumable activities (state cleared on
resume), and users can't declaratively control join semantics.

Decision: token-centric model with `MergeMode` and blocking:
- Tokens emitted per active outbound connection; persisted in context properties.
- `MergeMode` per activity: `Race`, `Stream`, `Converge` (ADR says Converge default).
- `Race`: cancel ancestors, schedule on first, block others.
- `Stream`: same as Race without cancellation.
- `Converge`: wait for every inbound.
- State cleanup: purge consumed, clear on no pending work, remove on cancellation.
- Supports cancellation of in-flight branches.

Consequences: handles loops/forks/XORs/resumables; per-activity control; state cleanup; cancellation.

### ADR 0007 — Adoption of Explicit Merge Modes (2025-09-30, Accepted)

Motivation: implicit heuristics caused premature scheduling in forks, stalling in loops, inconsistent
merges in switches. Inspired by BPMN gateways.

Decision: explicit `MergeMode` enum on activities; switch statement in token logic; graph reliance
for forward inbounds; dead path handling varies by mode; loop support via count check (≤1 forwards
schedules immediately); cancellation/purging retained.

Modes: `Stream`, `Merge`, `Converge`, `Cascade`, `Race` (5 modes; ADR 0005 had 3).

Consequences: clearer semantics, flexibility, reliability, extensibility; cost: complexity and
minor performance overhead.

Note: ADR 0007's descriptions of `Merge` as "waits for activated branches only" contradict the
runtime, which waits for all forward inbounds. See §10.

---

## 12. Edge cases and deadlock diagnosis

### 12.1 Deadlock (token): `Running / Suspended`, no bookmarks, no incidents

Cause: unconsumed tokens remain (a `Merge`/`Converge` target never scheduled because a forward
inbound never emitted a token). `HasPendingWork` true → flowchart not completed.

Diagnosis: inspect `ActivityExecutionContext.Properties["Flowchart.Tokens"]` for unconsumed,
unblocked tokens. Check which target activity has missing inbound tokens.

Fixes:
- Switch to `Stream` or `Race`.
- Restructure so every forward inbound is guaranteed to receive a token (e.g., use `FlowFork`
  instead of `FlowSwitch`, or connect `Default`).
- Add a terminal node (`End`) on an alternate path to force completion (escape hatch).
- Use `FlowJoin`? No — it maps to `Merge`/`Race`, same issue.

### 12.2 Skipped join (counter): `WaitAll` with conditional switch

Symptom: join and downstream not executed; workflow `Finished`. This is *intended* behavior
(skip propagation), not a deadlock. If you wanted gathering, use `WaitAllActive`.

### 12.3 Duplicate join execution (Stream)

Symptom: join + downstream run multiple times. Expected for `Stream`. Make downstream idempotent
or use `Merge`/`Race`.

### 12.4 Loop never starts (Converge)

Symptom: `Running / Suspended` after `Start`. Cause: `Converge` waits for backward edge on first
pass. Use `Merge` for loop entries.

### 12.5 Race cancellation not taking effect

Symptom: losing branches still run. Cause: best-effort cancellation; already scheduled/completed
work runs. Mitigation: keep losing branches free of required side effects; make downstream
idempotent.

### 12.6 Variables stale in loops

Symptom: join reads previous iteration's value. Cause: shared variable reused; read before write.
Mitigation: per-iteration variables or distinct slots; or read activity outputs instead.

### 12.7 Mode not taking effect

Symptom: set `Flowchart.UseTokenFlow = true` but counter behavior observed. Cause: `FlowchartOptions`
defaults to `CounterBased`. Fix: use `WithTokenBasedFlowchart()` or configure options.

### 12.8 Dangling activity exception

Symptom: `Activity ... is not reachable from the flowchart graph.` Cause: activity not in forward
graph (no path from root). Fix: ensure connectivity or set as start.

---

## 13. Practical recipes

### 13.1 Conditional switch, gather all activated results (counter)

Use `SwitchMode.MatchAny` + `FlowJoinMode.WaitAllActive`. Gather in a custom join or downstream
activity. All activated branches complete before join.

### 13.2 Conditional switch, gather all activated results (token)

`FlowJoin.WaitAllActive` maps to `Merge` → blocks on dead branches. Instead, use a plain activity
with `SetMergeMode(MergeMode.Stream)`? But Stream may run before all results. Alternative:
restructure graph so every inbound is guaranteed (use `FlowFork` + conditions inside branches),
or use `Stream` + idempotent downstream + a completion flag. There is no direct token equivalent
of counter `WaitAllActive`. This is the key gap.

### 13.3 First-result-wins (counter)

`FlowJoinMode.WaitAny` → fires on first arrival, cancels rest.

### 13.4 First-result-wins (token)

`MergeMode.Race` on target. Treat cancellation as optimization.

### 13.5 Strict barrier, all defined paths must run (counter)

`FlowJoinMode.WaitAll`. Only use when every path guaranteed (e.g., `FlowFork`).

### 13.6 Strict barrier (token)

`MergeMode.Converge` for acyclic graphs. Avoid on loop entries.

### 13.7 Loop with join (token)

`MergeMode.Merge` on loop entry. Runs to completion.

### 13.8 Custom join reading data (counter or token)

Derive from `FlowJoin` (counter) or a plain activity with `MergeMode` (token), override
`ExecuteAsync`, read variables/outputs, call base.

---

## 14. Test references

- `core/test/integration/Elsa.Workflows.IntegrationTests/Scenarios/FlowchartNextActivity/Tests.cs`
  — `JoinBehavesCorrectly` and loop-join tests pinning counter-based join semantics.
- `core/test/integration/Elsa.Activities.IntegrationTests/Branching/FlowJoinTests.cs`
  — fork/join scenarios across both execution modes.
- `core/test/unit/Elsa.Workflows.Core.UnitTests/Contexts/GetOutputsTests.cs`
  — output register scoping behavior.

---

## 15. Source index (full)

Flowchart core:
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Activities/Flowchart.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Activities/Flowchart.Counters.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Activities/Flowchart.Tokens.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Activities/FlowSwitch.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Activities/FlowJoin.cs`

Models:
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Models/FlowScope.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Models/FlowGraph.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Models/MergeMode.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Models/Token.cs`
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Models/FlowJoinMode.cs`

Extensions:
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Extensions/ActivityExtensions.cs` (flowchart MergeMode)
- `core/src/modules/Elsa.Workflows.Core/Activities/Flowchart/Extensions/ActivityExecutionContextExtensions.cs`
- `core/src/modules/Elsa.Workflows.Core/Extensions/ActivityExtensions.cs` (GetOutput/GetResult)
- `core/src/modules/Elsa.Workflows.Core/Extensions/WorkflowExecutionContextExtensions.cs` (output register)

ADRs:
- `docs/adr/0005-token-centric-flowchart-execution-model.md`
- `docs/adr/0007-adoption-of-explicit-merge-modes-for-flowchart-joins.md`

Companion demo:
- `src/Demo/Example01.cs`, `Example02.cs`, `Example03.cs`, `Program.cs`

---

*Deep-dive companion to `RESEARCH.md`, `TOKENS.md`, and `MASTER.md`. Generated from source
inspection; existing documents untouched.*
