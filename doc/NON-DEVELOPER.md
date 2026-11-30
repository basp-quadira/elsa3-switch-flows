# NON-DEVELOPER — How Elsa 3 Runs a Flowchart

> **Who this is for.** This document explains how Elsa 3 executes a flowchart — how it branches,
> how it waits for branches to finish, and how branch results are gathered — in plain language.
> It uses analogies instead of code. If you design, review, or approve automated processes and
> want to understand their behavior, this is for you.
>
> It complements the technical documents (`RESEARCH.md`, `TOKENS.md`, `MASTER.md`, `DETAILS.md`),
> which show code and source references. You do not need those to read this.

---

## 1. The big picture

Think of a flowchart as a **process map on the floor**:

- **Steps** are rooms. Each room does one thing (send an email, check a value, wait for approval).
- **Arrows** are corridors connecting the rooms.
- A **start room** is where a run begins.
- A **run** is one person (or one "job") walking through the map, room by room, following arrows.

Elsa watches the walk and decides which room to enter next. It does this in one of two ways,
which we will call the **tally keeper** and the **courier service**. Almost everything else follows
from which of these two is running the show.

```
        ┌─────────┐      ┌─────────┐      ┌─────────┐
        │  Start  │─────▶│  Check  │─────▶│  Finish │
        └─────────┘      └─────────┘      └─────────┘
```

Real maps branch, merge, and loop. That is where the interesting rules live.

---

## 2. The two ways to run a flowchart

| | **Tally keeper** (counter-based) | **Courier service** (token-based) |
|---|---|---|
| How progress is tracked | A tally sheet records how many times each room and corridor was used. | Little messengers ("tokens") travel along corridors. |
| Which is the default | **Yes** — this is what you get unless someone chooses otherwise. | No — it must be switched on deliberately. |
| Maturity | Older, well-established | Newer, more explicit |

### 2.1 The tally keeper

The tally keeper stands at a desk with a clipboard. Every time someone enters a room or walks a
corridor, a mark is made. To decide whether a meeting point can proceed, the tally keeper compares
marks: "Has every corridor leading here been walked at least once since this meeting last
happened?"

This works well for straightforward processes. It can become subtle when loops and optional
branches are involved, because the tally keeper reasons with counts rather than with what is
actually happening right now.

### 2.2 The courier service

In the courier model, each room, when it finishes, **dispatches messengers** down the corridors
that are "open" from that room. A messenger carries only one piece of information: *"I came from
this room, through this exit, and I have arrived at your room."* It carries no data.

A meeting point has a **rule** that says which messengers it waits for before it lets the process
continue. Different meeting points can have different rules.

> **Important:** the two models are not just different implementations of the same idea. They can
> produce genuinely different outcomes for the same map — especially when some branches do not run.

---

## 3. The switch: one path becoming several

A **switch** is a room that looks at several conditions and then opens one or more corridors.

Imagine a room with three doors labelled A, B, and C, plus a back door labelled "Default".

- The switch checks **every** condition, in the order they are listed.
- Each condition that is true opens its door.
- If none is true, the **Default** door opens instead (if one is connected).

The switch can work in two styles:

| Style | What it does |
|---|---|
| **First match** | Opens only the **first** door whose condition is true. |
| **All matches** | Opens **every** door whose condition is true. |

Only the opened doors are walked. The other doors stay shut; the rooms behind them never run.
Crucially, **the corridors to those shut rooms still exist on the map**. This matters at the
meeting point, as we will see.

There is a cousin of the switch called a **fork**. A fork opens **all** of its doors every time.
It is the natural partner of a meeting point that expects everyone to arrive.

---

## 4. The meeting point (the join)

A **meeting point** is a room where several corridors come together. The process should continue
from there only when the right combination of arrivals has happened.

A meeting point can be:

- **Explicit** — a dedicated "Join" room placed on the map.
- **Implicit** — any ordinary room that happens to have more than one corridor leading into it.
  Elsa treats such a room as a meeting point automatically.

What "the right combination" means depends on the rule attached to the meeting point.

### 4.1 The three rules in the tally-keeper world

| Rule | Plain meaning | What happens to other branches |
|---|---|---|
| **Wait for any** | Start as soon as the **first** branch arrives. | The others are told to stop. |
| **Wait for all active** | Wait until **every corridor has been resolved** — either someone walked it, or it is confirmed not taken — then start if **at least one** branch actually arrived. | Nothing is stopped; branches that never ran are simply treated as "not coming". |
| **Wait for all** | Wait until every corridor is resolved, and start **only if every corridor was actually walked**. | If any branch did not run, the meeting point is **skipped**, and the skip carries on to everything after it. |

"Wait for all active" is usually the one people mean when they say "wait for all the branches that
should run". "Wait for all" is stricter: it insists that every possible branch ran, which is rarely
true when a switch is involved.

### 4.2 The five rules in the courier world

In the courier world, each meeting point has its own rule. The names are different, and the
behavior is not a one-to-one match with the tally-keeper rules.

| Rule | Plain meaning | Effect on branches that never run | How often it can run |
|---|---|---|---|
| **Stream** | Proceed when there is no pending messenger still heading toward an upstream room. Effectively "go when it looks quiet". | Ignored — they do not block. | Can run **more than once** when later messengers arrive. |
| **Merge** | Wait for a messenger from **every forward corridor** leading into the meeting point. | **They block it.** A corridor that never sends a messenger keeps the meeting point waiting forever. | Once per wave of arrivals. |
| **Converge** | Wait for a messenger from **every corridor**, including loop-back corridors. | They block it. | Once per wave. |
| **Race** | Start on the **first** messenger; try to stop the others. | Ignored. | First arrival per attempt. |
| **Cascade** | Start on the first messenger and hold the other forward corridors while the meeting point runs. | Ignored. | First arrival per attempt. |

Two details matter enormously:

1. **"Merge" is stricter than it sounds.** It does **not** mean "wait for the branches that
   actually ran". It means "wait for every corridor that *could* lead here". If a switch left a
   branch unopened, that branch never sends a messenger, and a Merge meeting point waits forever.
2. **"Stream" is looser than it sounds.** It tolerates silent branches, but it may let the meeting
   point run more than once — once for an early arrival and again when a late arrival shows up.

There is **no exact courier equivalent of the tally keeper's "wait for all active"**. This is the
single biggest behavioral gap between the two models.

### 4.3 The old "Join" room in the courier world

The dedicated Join room still works, but it is translated into the courier rules:

| Old Join setting | Becomes |
|---|---|
| Wait for any | Race |
| Wait for all | Merge |
| Wait for all active | Merge |

Notice that "wait for all" and "wait for all active" both become Merge. So the old Join room
**loses the distinction** between them. If that distinction matters, use a normal room with an
explicit rule instead of the Join room.

---

## 5. How Elsa knows all the branches that should run have finished

This is really two questions:

1. *Which branches should run?*
2. *Have they finished?*

### 5.1 In the tally-keeper world

Elsa does not keep a list of "branches". It keeps marks:

- how many times each room was entered;
- how many times each corridor was walked, and whether the most recent walk actually went through.

A branch "should run" if its corridor was **actually walked**. A branch "has finished" when the
last room before the meeting point finishes and the corridor into the meeting point is marked.

For "wait for all active", the tally keeper waits until **every corridor into the meeting point has
been resolved** (walked or confirmed not taken) and then checks that **at least one** was walked.
At that moment, every branch that did run has finished — because its corridor could only be marked
when its last room finished.

For "wait for all", it additionally demands that **every** corridor was walked. If even one was not,
it skips the meeting point and everything downstream.

For "wait for any", the first walked corridor triggers the meeting point immediately, and the other
branches are cancelled.

These marks are saved with the process, so if a branch pauses (for example, waiting for a human
approval) and resumes later, the tally keeper remembers where things stood.

### 5.2 In the courier world

The couriers *are* the evidence. There is no separate tally.

- Each finished room sends messengers only down its open corridors.
- A meeting point's rule checks the messengers that have arrived.
- A branch that never ran never sent a messenger — so it is simply absent.

That absence is what makes **Merge** and **Converge** wait forever: they require a messenger from
corridors that will never send one. The process does not "skip" the meeting point in that case.
Instead, it stays **alive but stuck** — the messengers that did arrive are never fully consumed, so
Elsa believes there is still work pending. In status terms, the run ends **Running / Suspended**,
not **Finished**.

This is a deadlock, not a skip. It is important to recognize the difference:

- **Tally keeper + "wait for all" + an unopened branch** → meeting point and everything after it are
  **skipped**; the run can still **Finish**.
- **Courier + Merge/Converge + an unopened branch** → the process waits forever; the run is
  **Suspended**.

An emergency exit exists: a terminal room such as **End**, **Finish**, **Complete**, or **Break**
ends the run immediately and clears all messengers. It does not wait for stragglers.

---

## 6. How branch results reach the meeting point

Here is a surprise for many people: **the arrows and messengers carry no data**. A corridor says
only "control went this way". It does not carry a number, a name, or a document.

So where do branch results live? In one of two shared places:

### 6.1 The shared notebook

The flowchart can own a **shared notebook** (a set of named values). Every room in the flowchart
can read and write it. A branch writes its result into the notebook; the meeting point reads it.

This is the simplest approach. The usual caution applies: in a loop, the notebook page may still
hold the previous round's value until the current round writes it.

### 6.2 Each room's own result card

Every room can also keep its **own result** — like a completed form filed under that room's name.
The meeting point can ask for "the result from room X" and get it.

This is useful when branches produce different kinds of results, or when a loop might overwrite a
shared notebook page.

### 6.3 Completeness depends on the meeting rule

Whether the data is all there when the meeting point runs depends on the rule:

| Rule | Data you can expect at the meeting point |
|---|---|
| Wait for all active / Merge / Converge | All the branches that were expected have finished, so their results should be present. |
| Stream | Only the branches that happened to finish before the meeting point. Later branches may write after it has already run. |
| Wait for any / Race | Only the first branch (plus whatever else finished before cancellation took effect). Losing branches may be missing or partial. |
| Cascade | The first branch; later branches may trigger a follow-up run. |

### 6.4 What Elsa does not do for you

- It does **not** automatically collect all branch results into one list.
- It does **not** automatically match switch labels to result names.
- It does **not** carry data along the arrows.

You (or your process designer) must decide where results are stored and how the meeting point
reads them.

---

## 7. Loops

A loop is a corridor that goes back to an earlier room. Loops are where the two models diverge most
visibly.

- **Tally keeper:** uses its marks plus special handling for loop corridors, so a meeting point
  inside a loop does not fire prematurely on an intermediate round.
- **Courier + Merge:** ignores loop-back corridors when deciding whether to proceed, so the loop
  runs normally, round after round.
- **Courier + Converge:** counts loop-back corridors too. On the very first round, the loop-back
  messenger does not exist yet — so it waits for something that can only happen after the loop has
  run. The loop never starts. Avoid Converge on loop entrances.
- **Courier + Stream:** proceeds opportunistically and may run on every round.
- **Courier + Race/Cascade:** the first arrival wins for each attempt; loop-backs can re-enter.

---

## 8. What happens when a branch is skipped

This is the most consequential behavioral difference, so it deserves its own summary.

Imagine a switch where only branch A is true. Branches B and C have corridors into the same
meeting point, but B and C never run.

| Setup | What you observe |
|---|---|
| Tally keeper, **wait for any** | Branch A runs, meeting point runs, B and C are cancelled. Process finishes. |
| Tally keeper, **wait for all active** | Branch A runs, meeting point runs (B and C are resolved as "not coming"). Process finishes. |
| Tally keeper, **wait for all** | Branch A runs, meeting point is skipped, and so is everything after it. Process finishes — but without the gathering step. |
| Courier, **Stream** | Branch A runs, meeting point runs (and may run again later). Process finishes. |
| Courier, **Merge** | Branch A runs, meeting point waits forever. Process is suspended. |
| Courier, **Converge** | Same as Merge for this map: waits forever. Process is suspended. |
| Courier, **Race** | Branch A runs, meeting point runs, B and C are (best-effort) cancelled. Process finishes. |

The practical lesson: **if branches are optional, be very careful with Merge and Converge.**

---

## 9. Side-by-side summary

| Question | Tally keeper (counter) | Courier (token) |
|---|---|---|
| What tracks progress? | Marks on a clipboard | Messengers travelling the corridors |
| Default? | Yes | No (must be chosen) |
| Usual meeting-point behavior | "Wait for all active" for ordinary rooms; explicit Join room can be any of three rules | Rule set per room; ordinary rooms default to "Stream" |
| Optional branches (switch) | "Wait for all active" copes; "wait for all" skips | Stream/Race cope; Merge/Converge block forever |
| First arrival wins | "Wait for any" | Race |
| Strict "everyone must arrive" | "Wait for all" | Converge (acyclic) / Merge (forward only) |
| Loops | Special tally handling | Merge ignores loop-backs; Converge requires them |
| Stuck with an unopened branch | Skips and can finish | Suspends (deadlock) |
| Duplicate meeting-point runs | Generally no | Possible with Stream |
| Where results are kept | Shared notebook or each room's card | Shared notebook or each room's card |

A rough translation guide:

- "Wait for any" ≈ **Race**
- "Wait for all active" ≈ **Stream** *if you can tolerate the meeting point running twice*;
  otherwise there is no clean equivalent.
- "Wait for all" ≈ **Converge** for maps without loops (but tally skips, courier blocks).

---

## 10. Stories from the demo

These are real observed behaviors from the companion demo, retold without code.

### Story 1 — The conditional switch

A switch checks three conditions. Only A is true. Branches B and C never run.

- With **wait for any**: only A runs, the meeting point runs, and B/C are cancelled.
- With **wait for all active**: only A runs, the meeting point still runs.
- With **wait for all**: only A runs, the meeting point is skipped, and the process ends without it.
- In the courier world with **Merge**: only A runs, and the process hangs, suspended.

### Story 2 — Collecting results

All three branches run. Each writes its result into the shared notebook and onto its own result
card. The meeting point, using "wait for all active", reads both places and sees all three results.
Everything is present because the rule waited for the active branches to finish.

### Story 3 — The input-hungry meeting point

In the courier world, three branches run and a meeting point uses **Stream**. The meeting point runs
early, before the slower branches finish, and then runs **again** when a later branch arrives. The
final "End" is printed twice.

### Story 4 — The loop

A small counting loop runs until a condition is met.

- With **Merge** on the loop entrance: the loop runs and completes.
- With **Converge** on the loop entrance: the loop never starts; the process is suspended.

---

## 11. Practical advice for process designers

1. **Know which engine you are on.** By default you are on the tally keeper. If someone says "we
   turned on tokens", ask *how*, because a common setting quietly wins over the switch.
2. **For optional branches, prefer "wait for all active" (tally) or Stream/Race (courier).**
   Avoid "wait for all", Merge, and Converge unless every branch is guaranteed to run.
3. **Use "wait for all active" when you need all branch results.** It is the safest choice for
   gathering data after a conditional switch — in the tally world. In the courier world, there is
   no exact match; consider restructuring the map so every corridor always receives a messenger.
4. **Use "wait for any"/Race only when the first answer wins.** Do not rely on the losing branches
   finishing or producing data.
5. **Make downstream work repeatable if you use Stream.** It may run more than once.
6. **Put results in the shared notebook or on each room's result card**, and decide explicitly which
   one the meeting point reads.
7. **Watch for "suspended" runs.** In the courier world, a suspended run with no pending approvals
   usually means a meeting point is waiting for a branch that never ran.
8. **Keep an emergency exit.** A terminal room (End/Finish/Complete/Break) can end a run instead of
   waiting forever.
9. **Do not use Converge on loop entrances.** It waits for the loop-back corridor before the loop has
   run.
10. **Remember ordinary rooms are meeting points too.** Any room with more than one incoming corridor
    has a rule, even if nobody set one explicitly.

---

## 12. Common misunderstandings, in plain language

1. **"Merge waits for the branches that actually ran."**
   No — it waits for every corridor that *could* bring a messenger. Silent branches block it.
2. **"The old Join's 'wait for all active' works the same on the courier engine."**
   No — it is translated to Merge, which blocks on branches that never ran.
3. **"Flipping the token switch turns on the courier engine."**
   Usually not — a default setting takes priority. Choose the engine explicitly.
4. **"Stream runs the meeting point once."**
   No — it can run again when a late branch arrives.
5. **"Race always stops the losing branches."**
   Only as a best effort. Work already under way may still finish.
6. **"Cascade runs everything in parallel, once per arrival."**
   In the version studied, it starts on the first arrival and holds the other forward corridors
   while the meeting point runs.
7. **"Converge is fine for loops."**
   No — it waits for the loop-back corridor on the first round.
8. **"The arrows carry the data."**
   No — they carry only control. Data lives in the shared notebook or on result cards.
9. **"A skipped meeting point and a suspended process are the same."**
   No — the tally keeper can skip and finish; the courier engine tends to wait and suspend.

---

## 13. Glossary

| Term | Plain meaning |
|---|---|
| **Flowchart** | The process map: rooms, corridors, a start. |
| **Activity / step / room** | One unit of work. |
| **Connection / corridor / arrow** | A directed link that says control may go from one room to another. |
| **Switch** | A room that opens one or more exits based on conditions. |
| **Fork** | A room that opens all of its exits every time. |
| **Join / meeting point** | A room where several corridors meet and a rule decides when to continue. |
| **Implicit join** | Any ordinary room with more than one incoming corridor; it is treated as a meeting point. |
| **Branch** | A path leaving a switch or fork toward a meeting point. |
| **Dead / unopened branch** | A branch whose exit was not opened, so it never runs. |
| **Tally keeper / counter-based** | The default engine; tracks progress with visit marks. |
| **Courier / token-based** | The newer engine; tracks progress with messengers. |
| **Token** | A messenger that says control arrived; carries no data. |
| **Tally mark / visit count** | A record that a room or corridor was used. |
| **Forward corridor** | A corridor that moves the process ahead (not a loop-back). |
| **Loop-back / backward corridor** | A corridor that returns to an earlier room. |
| **Skip** | Deciding a room will not run and passing that decision downstream. |
| **Suspended** | The process is still considered alive but has nothing it can do — usually a deadlock. |
| **Terminal room** | End/Finish/Complete/Break; ends the run immediately. |

---

## 14. The one-paragraph version

Elsa runs a flowchart either with a **tally keeper** (the default), which decides when a meeting
point can proceed by counting how many times rooms and corridors were used, or with a **courier
service**, which sends messengers down open corridors and lets each meeting point apply a rule.
A **switch** opens only the exits whose conditions are true, so some branches may never run; the
corridors to those branches still exist on the map. At a meeting point, the tally keeper can wait
for any arrival, wait until every corridor is resolved and at least one was used, or wait until
every corridor was used; the courier service offers Stream (go when quiet, may repeat), Merge (wait
for every forward corridor), Converge (wait for all corridors including loops), Race (first wins,
best-effort cancellation), and Cascade (first wins, others held). The crucial difference is what
happens when a branch never runs: the tally keeper can skip the meeting point and still finish,
while the courier service's Merge and Converge wait forever and leave the process suspended.
Finally, the corridors carry no data — branch results live either in a shared notebook on the
flowchart or on each room's own result card, and the meeting point reads them from there.
