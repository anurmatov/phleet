# Session-continuity scenarios

The authoritative scoping table for the real-adapter spike: which scenario runs at which layer,
through which per-provider seam, and which scenarios are runtime-only.

**Anchor commit: `ca90b205`.** Every source reference below is read at that commit, which is also
the commit this work branches from.

## Scenario → layer → seam

### Runtime-only — recorded ONCE, not per provider

These exercise `TaskManager` / `ConversationEventBus` behaviour that is identical regardless of
which executor produced the progress. Running them three times produces three identical rows and a
false impression of per-provider coverage, so they live here and are asserted exactly once each in
`RuntimeScenarioTests`. They deliberately have **no row in the capability matrix**: a per-provider
table is the wrong home for a result that has no provider in it.

| ID | Scenario | Layer | Driver | Observed |
|---|---|---|---|---|
| S7 | Cancel with a running task | L2 | `ScriptedExecutor` blocking until cancelled | exactly `turn.started`, `submission.accepted(ran)`, `control.ack(cancel)`, `turn.canceled(user)` — three publishers on three threads, so only `turn.started` before `turn.canceled` is ordered |
| S8 | Cancel with no running task | L2 | none (intake only) | `control.ack(cancel)` with `hadRunningTask: false`, and **nothing follows** |
| S11 | Turn leaves its loop without a terminal | L2 | `ScriptedExecutor` yielding nothing | `turn.final(completed)` — see the finding below |
| S12 | Terminal exceeds the 128 KiB serialized cap | L2 | `ScriptedExecutor` with non-ASCII final text | `turn.outcome_unknown(terminal_event_oversize)` |
| S15 | Telegram / relay / bridge conversation | L2 | `ScriptedExecutor`, runtime-owned channel id | **zero** adapter events; counted `not_routed` |
| S17 | Executor throws mid-turn, and executor reports an error | L2 | `ScriptedExecutor.ThrowAfterScript`, and an `error`-typed progress event | `turn.error(internal)` and `turn.error(executor_error)` respectively, each with the fixed message |

**S17 is an addition made during implementation**, not a scenario from the original set. S9 was
specified as "executor throws mid-turn" through a faulted event channel; that seam proved unusable
in a public test (see the S9 finding below), so S9 became "executor failure surfaced mid-turn" and
replays each provider's real failure frame. S17 restores coverage of the actual throw. It is
runtime-only because a thrown enumerator is caught by `TaskManager` and never reaches
provider-specific code.

### Per-provider

`L1+L2` means the L1 output is captured and fed to L2 in the same test, so the assertion chain is
frame → `AgentProgress` → `ConversationEvent`. Results are in
`real-adapter-capability-matrix.md`.

| ID | Scenario | Layer | Claude seam | Codex seam | Gemini seam |
|---|---|---|---|---|---|
| S1 | Ordinary turn: start → tool → final | L1+L2 | `ExecuteAsync` via stand-in process + event channel | `StreamTurnForTests` + notification channel | `MapEvent` + accumulator; start/terminal **inferred** |
| S2 | Tool-only turn, no assistant text | L1+L2 | same | same | same; terminal **inferred** |
| S3 | Same-chat steer while turn running | L1+L2 | `TryInjectMessageAsync` over the stdin seam | `WaitAndCompleteNextPendingSteerForTests` | `TryInjectMessageAsync` against a scripted ACP stand-in (#673) |
| S4 | Steer after final-answer commitment | L1+L2 | `TurnCommittedToFinalAnswerForTests` | `TurnHasFinalAnswerPhaseForTests` | the turn's `session/prompt` result (#673) |
| S5 | Queued coalescing, 2..10 parts | **L2 only** | `ScriptedExecutor` — **inferred** | ” | ” |
| S6 | 11th part (`MaxParts` = 10) | **L2 only** | `ScriptedExecutor` — **inferred** | ” | ” |
| S9 | Executor failure surfaced mid-turn | L1+L2 | `result` with `is_error` | `turn/completed` with `status: failed` | non-zero `ExitCode` branch — **inferred** |
| S10 | Process exit mid-turn, injections pending | **L2 only** | `ScriptedExecutor` emitting `IsProcessExit` — **inferred** | ” | ” |
| S13 | Nested subagent events | L1+L2 | `ParentToolUseId` fixtures | **unsupported** | **unsupported** |
| S14 | Stale answer preserved across drain | L1+L2 | `DrainStaleTurnEventsForTests` | **unsupported** | **unsupported** |
| S16 | Explicit restart between turns | L1+L2 | `RequestRestart` | `RequestRestart` | `RequestRestart`; terminal **inferred** |

An `unsupported` cell is **asserted, not skipped**: the test asserts the absence of the capability,
so a provider silently gaining it turns the test red and forces a matrix update.

## Findings this table produced

### S9 does not mean what the design assumed, and the spec's seam was unusable

The design named the Claude S9 seam as "event channel faulted". Faulting the channel is **not
reachable from a public test**: `ClaudeExecutor`'s read loop treats a closed channel as "the process
died mid-response", kills the process and retries — and the retry calls `EnsureProcessReady`, which
would start a real `claude` binary. MUST NOT #1 forbids that, and a test that quietly depends on a
local provider CLI passes on the author's machine and fails, or worse is skipped, everywhere else.

S9 therefore replays each provider's real **failure frame** instead: Claude's `result` with
`is_error`, Codex's `turn/completed` with `status: failed`, and Gemini's non-zero exit branch. That
is the failure a client actually meets, and it produced the more valuable finding:

> **An executor-reported failure surfaces as `turn.final` with `completion: incomplete` — never as
> `turn.error`.** A client that watches for `turn.error` to render failure will never see the most
> common provider failure there is. `turn.error` is reserved for a thrown executor and for the
> `internal` catch-all.

### S11 does not reach the reaper, and that is correct

An executor that yields nothing still reaches `TaskManager`'s "no text output" branch, which
publishes `turn.final(completed)` and therefore **disarms** the reaper. `turn_reaped` fires only on
a path that publishes nothing at all — which is exactly the design intent, because the reaper
covering an ordinary no-output turn would manufacture a failure signal on the single most common
no-op path in the runtime.

The scenario is still worth having: it pins the fact that "the executor produced nothing" is
reported to a client as a **completed** turn with empty text, not as an indeterminate one.

### `control.ack` and `turn.canceled` race, and neither order is a contract

S7 was written pinning `control.ack` ahead of `turn.canceled` and turned out to be flaky. The cause
is real, not a harness artifact: the ack is published by `ConversationIntake` on the caller's thread
after `HandleCancel` returns, while the terminal is published by the turn's own catch block on the
turn's thread. Either can win.

> A client must read `control.ack` as "the cancel REQUEST was accepted" — never as "the terminal has
> not arrived yet". `ControlAckPayload.HadRunningTask` is the field that says whether to expect a
> `turn.canceled` at all.

### Terminal events can overtake queued progress

The pump drains every terminal outbox before the shared progress channel on every pass, by design.
Across a multi-turn scenario a second turn's `turn.final` was observed arriving **ahead of** that
same turn's `turn.started`.

### Concurrent publishers interleave, so arrival order is not emission order even within one kind

Sharper than the point above, and it invalidated an assertion in the first revision of this work.
`seq` is assigned inside `Publish`, the channel write happens afterwards, and the two are not one
atomic step. Three independent publishers are in play — the caller thread reporting a dispatch
disposition, the turn thread emitting progress, and the four-second typing loop — so they can take
`seq` 5 and 6 and then write 6 before 5.

The first revision asserted that delivered non-terminals were in `seq` order among themselves. It
passed four consecutive local runs and **failed on the CI runner**, which is exactly what a test
that pins a race rather than a contract looks like.

> What the bus actually guarantees, and all this suite asserts: `seq` is unique per conversation,
> each event is delivered at most once, and a turn's terminal is sequenced after that turn's own
> `turn.started`. A client must not assume anything further about arrival order.

### A dispatch disposition is not ordered against the turn it dispatched

The sharpest form of the same problem, and CI caught it a second time after the first fix. `codex/S9`
failed with `turn.final` holding a **lower** `seq` than the `submission.accepted` for the very
submission it answered.

`TaskManager.StartTaskCore` publishes `turn.started`, hands the turn to `Task.Run`, and only **then**
calls `ReportDisposition`. A short turn runs to completion before the caller thread gets back to
reporting its own dispatch, so the disposition is genuinely unordered against everything that turn
emits — including its terminal.

> **`submission.accepted` is not a checkpoint.** Correlate on `submissionId`; treat the disposition
> as metadata about dispatch, never as a position in the stream.

### The typing heartbeat is not bounded by the terminal either

Third instance of the same class, found while fixing the second. `TaskManager` cancels the typing
loop in `TurnRun.RunAsync`'s `finally`, which runs **after** every terminal publish — so a heartbeat
landing in that window legitimately takes a later `seq` than the terminal it appears to follow.

An assertion requiring every heartbeat to precede the final terminal has been removed. Unlike the
first two, this one was never observed failing — it was found by reading `TaskManager` while
chasing a different red run, and removed because it is unsound whether or not it has fired yet.
What remains is the causal fact: the typing loop starts inside `TurnRun.RunAsync`, which only runs after
registration published `turn.started`, so no heartbeat can precede that.

The pattern across all three is worth naming: **every ordering claim in this suite that spanned two
independent publishers turned out to be false.** The runtime's only cross-publisher guarantees are
`seq` uniqueness, at-most-once delivery, and a turn's terminal following its own `turn.started`.

The capability matrix's `client events` cell reflects this directly: dispositions and turn events are
two groups separated by ` ‖ `, and ordering across that separator is explicitly not claimed.

## What is deliberately not here

- No `turn.delta` / incremental assistant text. The spike **recommends** it (see
  `voice-feasibility-protocol.md`); adding it is a separate protocol change, tracked as **#286**.
- No seam on `GeminiExecutor`. Opening one is a `src/` change, tracked as **#288**.
- No fix for tool completion (**#285**), which is pinned by a test so a later fix is a visible,
  deliberate change. The Codex `ToolName` leak (**#287**) was pinned the same way and has since
  been fixed.
