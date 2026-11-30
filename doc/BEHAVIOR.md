# BEHAVIOR — Elsa 3 FlowSwitch and Merge/Join Semantics

> **What this is.** A behavior-first reference for Elsa 3 flowcharts. It uses proper Elsa terms
> (`FlowSwitch`, `FlowJoin`, `MergeMode`, `WaitAllActive`, and so on) but explains them through
> behavior, diagrams, and scenarios rather than source code. It sits between `MASTER.md`
> (the concise overview) and `DETAILS.md` (the implementation deep dive).

---

## 1. The model in brief

An Elsa `Flowchart` is a directed graph of activities connected by connections. A run moves
control through the graph. The points of interest for this document are:

- **`FlowSwitch`** — evaluates conditions and opens one or more outgoing ports.
- **`FlowFork`** — opens every outgoing port.
- **`FlowJoin`** — an explicit synchronization point.
- **Implicit join** — any activity that happens to have more than one inbound connection.

Elsa can execute a flowchart with one of two engines:

| Engine | How joins are decided | Default |
|---|---|---|
| **Counter-based** | Visit counts recorded in `FlowScope` | Yes |
| **Token-based** | Explicit `MergeMode` rules and a list of tokens | No |

The engine choice is per run (via `RunWorkflowOptions`) or application-wide (via
`FlowchartOptions`). It is not merely an implementation detail: the two engines can produce
different outcomes for the same graph, especially when some branches do not run.

---

## 2. FlowSwitch behavior

`FlowSwitch` evaluates **every** case condition, in declaration order. It then produces an outcome
for each matching case, or a single `Default` outcome when nothing matches.

| `SwitchMode` | Ports opened |
|---|---|
| `MatchFirst` | Only the first matching case |
| `MatchAny` | Every matching case |
| No match | The `Default` port |

Consequences:

- Only the opened ports are followed. Activities on unopened ports **never run**.
- The connections to unopened branches still exist in the graph. They remain *structurally* present
  even though no control ever flows through them. This is the root of most join surprises.
- In token-based mode, only active ports emit tokens. Unopened ports become **dead paths**: present
  in the graph, but silent.

`FlowFork` is the opposite extreme: it opens every port every time. It is the natural partner of a
join that expects all branches to arrive.

---

## 3. Join behavior at a glance

A join is where multiple branches reconverge. The behavior is governed by the join's **mode**:

- Counter-based: `FlowJoinMode` — `WaitAny`, `WaitAllActive`, `WaitAll`.
- Token-based: `MergeMode` — `Stream`, `Merge`, `Converge`, `Race`, `Cascade`.

The names are similar but the semantics are **not** one-to-one.

```
                 ┌── Branch A ──┐
   FlowSwitch ───┼── Branch B ──┼──▶ Join ──▶ downstream
                 └── Branch C ──┘
```

### 3.1 Counter-based `FlowJoinMode`

| Mode | When the join fires | Effect on other branches |
|---|---|---|
| `WaitAny` | As soon as the first inbound branch arrives | Remaining inbound ancestors are cancelled |
| `WaitAllActive` | After every inbound connection is resolved (taken or not), if at least one was taken | None cancelled; untaken branches are treated as dead |
| `WaitAll` | After every inbound connection is resolved, and only if every one was taken | If any branch was not taken, the join is skipped and the skip propagates downstream |

`WaitAllActive` is the usual choice for a conditional `FlowSwitch`: it waits for all branches that
actually ran, and tolerates branches that were never opened.

`WaitAll` is strict: it expects every defined branch to run. With a conditional switch, that is
rarely true, so the join — and everything after it — is skipped.

### 3.2 Token-based `MergeMode`

| Mode | When the target is scheduled | Dead paths | Backward (loop) edges | Repeat behavior |
|---|---|---|---|---|
| `Stream` (default) | When no pending token is still heading toward an upstream source | Ignored | Ignored | May run again when a later arrival appears |
| `Merge` | When a token has arrived from **every forward inbound connection** | **Block** | Ignored | Once per arrival wave |
| `Converge` | When a token has arrived from **every inbound connection**, forward and backward | **Block** | **Required** | Once per arrival wave |
| `Race` | On the first arrival; other forward inbounds are blocked and ancestors are cancelled (best effort) | Ignored | Not blocked | First arrival per execution |
| `Cascade` | On the first arrival; other forward inbounds are held while the target runs | Ignored | Not blocked | First arrival per execution |

Two points deserve emphasis:

1. **`Merge` is stricter than its name suggests.** It does not wait for "the branches that ran"; it
   waits for every forward connection that *could* deliver a token. A branch that never ran never
   sends a token, so `Merge` waits forever.
2. **`Stream` is looser than its name suggests.** It tolerates silent branches, but it can schedule
   the target more than once — once for an early arrival, again when a late arrival appears.

`MergeMode.None` means "no mode set" and behaves as `Stream`.

### 3.3 `FlowJoin` in token-based mode

`FlowJoin` still works in token mode, but its three modes collapse onto two `MergeMode` values:

| `FlowJoinMode` | Effective token behavior |
|---|---|
| `WaitAny` | `Race` |
| `WaitAll` | `Merge` |
| `WaitAllActive` | `Merge` |

Because `WaitAll` and `WaitAllActive` both become `Merge`, a `FlowJoin` in token mode cannot express
"wait for all *active* branches". If that distinction matters, use an ordinary activity with an
explicit `MergeMode` instead of `FlowJoin`.

### 3.4 Implicit joins

Any activity with more than one inbound connection is an implicit join:

- Counter-based: treated as `WaitAllActive`.
- Token-based: uses the activity's `MergeMode`, defaulting to `Stream`.

So a plain step placed after a fork or switch is itself a join with its own semantics — even if
nobody added a `FlowJoin`.

---

## 4. Counter vs token: the comparison that matters

| Aspect | Counter-based | Token-based |
|---|---|---|
| Join state | `FlowScope` visit counts | Persisted list of tokens |
| Explicit join | `FlowJoin` with a `FlowJoinMode` | Any activity with a `MergeMode` |
| Implicit join default | `WaitAllActive` | `Stream` |
| Optional branch with the "active" rule | Join fires | `Merge` blocks (via `FlowJoin` mapping) |
| Optional branch with the strict rule | Join and downstream are skipped; run finishes | `Merge`/`Converge` block; run stays suspended |
| First arrival wins | `WaitAny` (cancels the rest) | `Race` (best-effort cancellation) |
| Loops | Visit-count heuristics | `Merge` ignores backward edges; `Converge` requires them |
| Duplicate join runs | Generally no | Possible with `Stream` |

A practical translation:

- `WaitAny` ≈ `Race`.
- `WaitAllActive` ≈ `Stream` only if repeated execution is acceptable; otherwise there is no exact
  token equivalent.
- `WaitAll` ≈ `Converge` for acyclic graphs — but counter mode **skips**, while token mode **blocks**.

---

## 5. How Elsa determines that the expected branches have finished

Elsa does not maintain a list of "branches". It infers completion from its progress state.

### 5.1 Counter-based: visit counts

`FlowScope` records, per flowchart run:

- how many times each activity was visited;
- how many times each connection was visited;
- whether the most recent visit to each connection was followed;
- which loop exits are still deferred.

A branch "should run" when its inbound connection is actually followed. A branch "has finished" when
its final activity completes and its connection into the join is visited.

For `WaitAllActive`, the join waits until **every inbound connection has been visited** (i.e., each
branch is resolved — taken or not), then requires **at least one** to have been followed. At that
point every branch that ran has completed, because a connection is only visited when its source
activity finishes.

For `WaitAll`, the join additionally requires that **every** inbound connection was followed.

For `WaitAny`, the first followed inbound schedules the join; subsequent arrivals are ignored by
comparing connection visit counts with activity visit counts.

Because `FlowScope` is persisted with the workflow state, joins survive bookmarks, delays, and
resumption.

### 5.2 Token-based: tokens

Tokens are the evidence of progress:

- A completing activity emits a token for each active outbound connection.
- A token records the source activity, the source port, the target activity, and whether it has been
  consumed or blocked.
- A join target is scheduled when its `MergeMode` condition holds.
- Untaken branches emit no token, so `Merge` and `Converge` are left waiting.

Tokens are persisted in the flowchart's activity execution context, so resumption preserves join
state. Consumed tokens are purged; the full list is cleared when the flowchart completes; tokens
touching a cancelled activity are removed.

---

## 6. Data at the merge point

Connections and tokens carry **control only**. They do not carry a payload. Branch results must be
stored in workflow state, in one of two places:

1. **Flowchart-scoped variables** — named values declared on the `Flowchart`. Every branch and the
   join share the same scope, so they read and write the same values.
2. **Activity outputs** — each activity's own output (for example, a `Result`), recorded in the
   workflow's activity output register and readable by activity reference or id.

The join mode determines how complete that data is when the join runs:

| Mode | Data expected at the join |
|---|---|
| `WaitAllActive` / `Merge` / `Converge` | All the branches that were expected have finished, so their results should be present |
| `Stream` | Only branches that finished before the join; later branches may write afterwards |
| `WaitAny` / `Race` | The first branch (plus whatever finished before cancellation); losers may be missing or partial |
| `Cascade` | The first branch; later branches may trigger a follow-up run |

Elsa does not provide:

- an automatic "collect all branch outputs" step;
- an automatic mapping from switch labels to result names;
- data transport along connections.

Gathering is a deliberate design choice: a shared variable, per-branch outputs, a custom join, or a
gathering step immediately after the join.

---

## 7. Loops

Loops are where the engines differ most visibly.

- **Counter-based:** backward edges are handled separately; visit-count heuristics plus deferred
  loop exits prevent joins from firing prematurely on an intermediate iteration.
- **Token `Merge`:** considers only forward inbound connections, so loop-back edges are ignored and
  the loop runs normally.
- **Token `Converge`:** considers all inbound connections, including loop-backs. On the first pass
  the loop-back token cannot exist yet, so `Converge` waits for something that can only happen after
  the loop has run. The loop never starts.
- **Token `Stream`:** proceeds opportunistically and may run on every pass.
- **Token `Race` / `Cascade`:** first arrival per execution; loop-backs can re-enter.

---

## 8. What happens when a branch is skipped

This is the most consequential behavioral difference. Consider a `FlowSwitch` where only branch A
is taken; branches B and C have connections into the same join but never run.

| Setup | Observed behavior |
|---|---|
| Counter `WaitAny` | A runs; join fires; B and C are cancelled; run finishes |
| Counter `WaitAllActive` | A runs; join fires once all branches are resolved; run finishes |
| Counter `WaitAll` | A runs; join is **skipped**; downstream is skipped; run finishes |
| Token `Stream` | A runs; join fires (and may fire again later); run finishes |
| Token `Merge` | A runs; join waits forever; run is **suspended** |
| Token `Converge` | Same as `Merge` for this graph; run is suspended |
| Token `Race` | A runs; join fires; B and C are best-effort cancelled; run finishes |

The distinction between **skip** and **deadlock** is important:

- Counter `WaitAll` **skips** the join and continues to a clean finish.
- Token `Merge`/`Converge` **block**, and the run remains `Running / Suspended` because unconsumed
  tokens count as pending work.

A terminal activity (`End`, `Finish`, `Complete`, `Break`) ends the run immediately and clears the
tokens. It is the escape hatch for an otherwise expected deadlock.

---

## 9. Choosing a mode

| Situation | Counter-based | Token-based |
|---|---|---|
| Fork where every branch always runs, and all results are needed | `WaitAll` or `WaitAllActive` | `Merge` |
| Conditional switch; all *activated* results are needed | `WaitAllActive` | `Stream` (tolerate dead paths) or restructure the graph |
| First result wins | `WaitAny` | `Race` |
| Per-arrival processing without cancellation | — | `Cascade` |
| Strict barrier where every defined path must run | `WaitAll` | `Converge` (acyclic only; avoid on loop entries) |
| Loops | Visit-count heuristics | `Merge` |
| Opportunistic / default | Implicit join is `WaitAllActive` | `Stream` |

---

## 10. Pitfalls to watch for

1. **Assuming `Merge` ignores dead paths.** It does not. Dead forward paths block it.
2. **Assuming `FlowJoin.WaitAllActive` keeps its counter meaning in token mode.** It maps to `Merge`,
   so untaken branches block.
3. **Assuming `Flowchart.UseTokenFlow = true` enables token mode.** In a normal setup,
   `FlowchartOptions.DefaultExecutionMode` defaults to `CounterBased` and wins. Select the mode
   explicitly.
4. **Assuming `Stream` runs once.** It can run again when a late branch arrives.
5. **Assuming `Race` reliably cancels losers.** Cancellation is best effort; already scheduled or
   completed work may still run.
6. **Assuming `Cascade` is fully concurrent.** In the studied version it schedules on first arrival
   and holds other forward inbounds while the target runs.
7. **Assuming `Converge` is safe for loop entries.** It requires the loop-back edge on the first
   pass.
8. **Expecting data on connections.** There is none.
9. **Confusing a skipped join with a suspended run.** Counter mode can skip and finish; token mode
   tends to block and suspend.

---

## 11. Worked scenarios

### Scenario A — Conditional switch, one branch taken

`FlowSwitch` with A true, B and C false; all three connect to a join.

- Counter `WaitAllActive`: A runs, join runs, downstream runs, run finishes.
- Counter `WaitAll`: A runs, join and downstream are skipped, run still finishes.
- Token `Merge`: A runs, join never runs, run is suspended.
- Token `Stream`: A runs, join runs, run finishes (join may run again if a late arrival appears).

### Scenario B — All branches taken, gathering results

All three branches run and write results to Flowchart variables and their own outputs.

- Counter `WaitAllActive`, or token `Merge`/`Converge`: the join runs after all branches finish, so
  all results are present.
- Token `Stream`: the join may run before slower branches finish, so results may be incomplete at
  first and updated later.

### Scenario C — First result wins

Several branches compute an answer; only the first matters.

- Counter `WaitAny`: the join fires on the first completion and cancels the rest.
- Token `Race`: the join fires on the first arrival and attempts to cancel the rest; cancellation is
  best effort.

### Scenario D — Loop with a join at the entrance

- Token `Merge`: loop-back edges are ignored, so the loop runs to completion.
- Token `Converge`: the loop-back edge is required on the first pass, so the loop never starts and
  the run is suspended.

---

## 12. Summary

- `FlowSwitch` opens only the ports whose conditions match; unopened branches never run but remain in
  the graph.
- A join's behavior comes from its mode, whether it is an explicit `FlowJoin` or an implicit join.
- Counter-based joins use visit counts: `WaitAny`, `WaitAllActive`, `WaitAll`.
- Token-based joins use explicit `MergeMode` rules: `Stream`, `Merge`, `Converge`, `Race`, `Cascade`.
- The critical divergence is optional branches: counter `WaitAllActive` tolerates them, counter
  `WaitAll` skips, and token `Merge`/`Converge` deadlock.
- Connections carry no data; branch results live in Flowchart variables or activity outputs, and the
  join mode determines how complete those results are when the join runs.

---

*Behavior-first companion to `MASTER.md` and `DETAILS.md`. Uses Elsa terminology without source
code.*
