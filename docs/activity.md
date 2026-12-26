# Activity

Open **Fleet → Activity** in the web dashboard to see what every agent and workflow is doing now, and what they did in the last 14 days. Only the owner can read it.

**Working now**, at the top, lists every agent at work: its picture, the tool it uses now, and for how long its turn has run. An agent that reports no turns yet is listed while its heartbeat says it is busy, with its task and no time. Press an agent to see only what it does, and press it again to see everyone. Below it, choose **Cards** or **Live stream**; the browser remembers which.

## Read a card

Each agent turn and each workflow run is one card, updated in place. What is running or waiting for you is on top, what has ended is below it, newest first.

- A closed card shows the agent (`sender → agent` when another agent asked), a title, the status, when it started, the number of steps and how long it took.
- Open it to read its steps: the request, each tool call (with a short redacted argument preview on non-chat turns), what the agent said on the way, and its answer. A workflow run lists its phases and the agent turns that belong to it.
- **Run** opens the workflow run's history. **Logs** follows the agent's container log.
- Filter by **Active**, **Workflows**, **Relays** or **Errors**, or choose one agent. A check-in that had nothing to say is listed only when its agent is chosen.

| Status | Meaning |
|---|---|
| `running` | In progress. |
| `waiting` | A workflow run waits for a person's decision. |
| `done`, `failed`, `canceled` | How it ended. An answer that opens with `[TASK_FAILED: reason]` is `failed`. |
| `unknown` | The ending never arrived: the agent stopped, has been idle for a minute, or was silent for five. It is replaced if the turn turns out to be running or its ending arrives late. A workflow run that Temporal lists neither as open nor as closed becomes `unknown` after ten minutes. |
| `idle` | A check-in that had nothing to say. |

## Follow the live stream

**Live stream** shows the steps of all cards in order of time, newest at the bottom, like a chat:

- A tool call is a small block under its agent. A long one shows three lines; press it for the rest.
- An answer is a bubble with the agent's picture, name and time. **Run** opens its workflow run's history and **Logs** the agent's container log.
- A completed private chat turn (web/phone chat or Telegram) is one quiet `<agent> → <recipient>` line with its time and **Logs** link, and no message bubble or text.
- A workflow's phase is one quiet line.

Requests and what an agent says on the way are only in the cards. The same filters and the same choice of agent apply. The stream follows its end; scroll up to stop that, and press **Jump to latest** to go back. **Load older** reads further back, as far as cards are kept.

## In a chat

A turn has the same card in its own web chat thread, for the owner and for members. While the turn runs, the card shows the tools it starts and what the agent says between them. When it ends, the card closes to one line above the answer, such as `14 steps · 2:10`. Open it to read the steps, also after a reload. A search match or a reply that points into a closed card opens it. A turn that went straight to its answer has no line. In a [room](comms-deployment.md#rooms) each agent's turn has its own card with the agent's name, so several can run at once. Each running card has its own Stop: the owner can stop any turn, a member only one that answers nobody else.

This card reads the events of the open conversation and nothing else: a chat page never calls the routes below. The chat service keeps tool events for 24 hours and messages for 30 days, so an older card shows its messages and time without tools. `14+ steps` means that the turn did more than the page holds.

## What is kept

- On **non-chat** turns (workflows, relays, consultations, Telegram and check-ins), a tool call carries `<tool>: <redacted-preview>` (at most 300 characters), formatted in memory at tool-start time with secret-shaped values scrubbed (`MYSQL_PWD=`, `PASSWORD=`, `TOKEN=`, `SECRET=`, `KEY=`, `Authorization: Bearer …`, `-p<pwd>`, URL credentials, and private key headers). Non-private `call_mcp_tool` invocations format cleanly as `<server>/<tool>: <redacted-args>` (or `<server>/<tool>` when arguments are empty). Tool **outputs** never leave the agent.
- Private messaging and reaction tools (`send_to_owner`, `send_to_user`, `send_to_room`, `set_reaction`, `send_message`, `send_to_ceo`, `send_attachment`) report only the **tool's name**, never message bodies or chat IDs.
- A **web or phone chat** turn has a card with its tool names only (never arguments), times, status, and a quiet `<agent> → <recipient>` completion line — no title or message text. The conversation stays in the chat service, under its own access rules.
- A **Telegram** turn likewise omits its title, prompt, narration, notices, and reply text (showing only redacted non-private tool previews and a quiet `<agent> → <recipient>` completion line).
- Requests, messages and answers of relays, workflow tasks, consultations and check-ins are kept, at most 4,000 characters each. Treat them as private, like the container logs.
- A card keeps its first 500 steps and its answer; the count goes on. Cards are deleted 14 days after they ended. A card that is still open is never deleted.

The feed is best effort. It never delays a turn or a heartbeat: when the broker or the database is away for long, steps are dropped first and counted, and the card shows how many are missing.

## Upgrade

The orchestrator applies one database migration at startup. Upgrade the orchestrator and the dashboard, then **reprovision the agents** with the new image: that sets `Activity__Enabled=true`, and an agent reports nothing before it. Upgrade the temporal bridge too, or workflow tasks have cards that are not listed under their run. There is nothing to configure. Without an orchestrator database there is no feed.

If you go back to an orchestrator from before this feature, reprovision the agents with it. Until then it logs an error for each activity message, because it takes them for heartbeats.

## How it works

```
agent ── activity.{shortName} on fleet.orchestrator ──▶ ActivityFeedService ──▶ MySQL
Temporal poller, closed-run query ────────────────────▶        │
                                                               └──▶ /ws/activity
```

- `ActivityReporter` in the agent sees the same events as the chat channel and publishes one `AgentActivityEvent` per step. The card id is the id of the turn. It stays when the provider process exits and the turn is resumed; a merged continuation is a new card. `Seq` counts from 0 in a card and is given out before the event is queued, so a gap is a dropped step.
- The bridge writes the namespace and run id of the workflow into every directive. A turn joins its run by those two.
- `ActivityFeedService` is the only writer of `activity_items` and `activity_steps`. Closed runs are read from Temporal since the newest close already recorded for the namespace, so a run that started and ended while the orchestrator was down still gets its card.

| Route | Answer |
|---|---|
| `GET /api/activity?filter=all\|active\|workflows\|relays\|errors&agent=&before={id}&limit=50` | `{ items, nextBefore }`, newest first, at most 100 |
| `GET /api/activity/{id}/steps?after={seq}&limit=200` | `{ item, steps, turns, nextAfter }`; `turns` for a workflow run |
| `GET /api/activity/stream?filter=&agent=&before={cursor}&limit=100` | `{ entries, nextBefore }`: the `tool`, `result` and `phase` steps of the same cards, newest first, at most 200 |
| `WS /ws/activity` | `{ "type": "item", "item": card }` for each change of a card, and `{ "type": "step", "step": entry }` for each new step that the stream lists |

An entry of the stream is one step with what a client needs of its card: `itemId`, `seq`, `kind`, `text`, `truncated`, `at`, `agent` (null for a run), `itemKind`, `origin`, `status`, `title`, `namespace`, `workflowId` and `runId`. `itemId` and `seq` together are unique. `nextBefore` is an opaque cursor: hand it back as `before`. Steps of one instant are neither repeated nor skipped between pages, and nothing that arrives meanwhile moves them.

A new card and a change of status are sent at once, anything else about a card at most once a second. A step is sent as soon as it is stored, after its card. An `item` frame never carries a step's text, and no frame carries a request or what the agent said on the way. A client must ignore a `type` it does not know.

The socket replays nothing: after a lost connection a client opens it, holds the frames, reads the active cards and the feed again in place of what it had, and then applies the frames with a higher `rev`. For the stream it reads the stream again and then adds the steps it does not have yet, by `itemId` and `seq`. A step is filtered by the status its card has now, so when an `item` frame says that a card no longer fits the filter, its steps go with it.

**MUST NOT**

- Put a tool's output, an unredacted secret, arguments of a first-party chat turn or private messaging/reaction tool, or the text of a first-party chat or Telegram turn in an event, a row or a frame, or a title or step text in a log line.
- Rely on the shared request gate alone for the owner check: it lets reads from the internal network through without a credential. All routes and the socket check the caller themselves (401 without a credential, 403 for a member).
- Let activity block, delay or fail a turn or a heartbeat.
- Join a turn to a run by workflow id alone. It repeats across namespaces and runs.
