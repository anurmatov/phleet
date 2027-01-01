# First-party API — the authenticated north boundary

The HTTPS and WebSocket contract a first-party text client speaks: how it authenticates, opens a
conversation, submits text, receives live events, loses its connection, and resumes without ever
losing a terminal outcome or being told something succeeded when the runtime cannot say so.

**Anchored to `main` at `69ed86f`.** Every claim about merged behaviour below is read at that commit.

This document decides how existing decisions are carried over a network to a client that is not in
the process. It does **not** restate or re-decide the event contract (#274), durability, ordering,
cursors, catch-up or idempotency (#276), or reply ownership and the deployable (#277/#279). Where
writing it surfaced a tension with those, the tension is recorded in
[Proposed amendments](#proposed-amendments-to-274276277) rather than resolved here in this
document's favour. Two documents disagreeing about `seq` is worse than either being wrong alone.

> **Changed by #530 — one sign-in.** This boundary no longer signs anyone in. The orchestrator owns
> users, devices and credentials ([sign-in](sign-in.md)); a caller presents a browser session cookie
> (writes add `X-Fleet-Request: 1`) or an app's access token, and Comms asks the orchestrator who it
> is. `/v1/auth/*` is gone, `GET /v1/session` has no `agentLabel`, a conversation names its agent
> (`POST /v1/conversations` takes `agent`, `GET /v1/conversations` lists the caller's own), and a new
> code `agent_unavailable` (`409`) means that agent does not accept chat. §1, §3 and §5 below are
> updated; the enrollment and device rules in §18 Slice 1 are history.

## Link previews

`GET /v1/link-preview?url=<percent-encoded-url>` requires the same browser session cookie or app
bearer as other north reads. It returns `200` with `{ url, canonicalUrl?, title?, description?,
siteName?, imageUrl? }`, or `204` for rejected URLs, missing metadata or unavailable previews.
Authentication is checked even on cache hits. Do not send credentials in the URL.

Comms fetches public HTTP(S) pages on ports 80 and 443 without forwarding credentials. It checks
all DNS answers before connecting and checks each of at most three redirects. Fetching has a
five-second deadline and a 512 KiB body cap. X/Twitter status URLs can use FxTwitter when the page
does not supply useful metadata. Comms caches up to 500 results for one hour on success or five
minutes on failure. The dashboard requests previews for visible messages and loads optional HTTPS
thumbnails without a referrer; it does not scrape linked pages in the browser.

---

## 1. The two boundaries

`Fleet.Comms` serves two surfaces. They are **two surfaces on one process, not one surface with two
kinds of caller**, and conflating them is the single most expensive mistake available here.

| | **South boundary** | **North boundary** |
|---|---|---|
| Between | `Fleet.Agent` → `Fleet.Comms` | first-party client → `Fleet.Comms` |
| Designed by | #276 §4.9, amended by #277 D-4 | **this document** |
| Reachability | private, service-to-service | public, TLS, hostile network |
| Caller | trusted process | untrusted device |
| Credential | each agent's own `cj1.south.<agent>` token; on `POST /mcp` only, its `cj1.send.<agent>` token | a browser session cookie or an app access token, checked by the orchestrator (§3) |

### The south endpoint list is NOT served on the north listener

`POST /conversations` · `POST /submissions` · `POST /events:append` · `POST /turns:start` ·
`POST /leases:heartbeat` · `POST /turns:commit` · `POST /cursors` ·
`GET /conversations/{id}/events` · `GET /conversations/{id}/tail` ·
`PUT /conversations/{id}/attachments` (an agent's reply file, #847) · `POST /mcp` (messages an agent
sends first, #868)

**None of these is reachable from the north listener.** `/events:append` is why this is stated as a
list rather than a principle: on a device-reachable listener it lets a client write arbitrary events
into the durable log, including forged terminal events. A client that could append its own
`turn.final` could tell itself any answer it liked.

Separation is by **listener**, not by path prefix (D1). The north boundary is a distinct listener
with its own authentication middleware, so a routing mistake cannot silently promote a device to a
trusted service caller, and a path collision between the two surfaces resolves to the north route or
to nothing.

`Fleet.Comms` accepts a caller-supplied `principalId` on **neither** surface (#276 §4.9). On the
north boundary the principal is the orchestrator's answer for the presented credential, and the
agent comes from the conversation.

### Everything a client can reach

This is the complete list. Anything not here is not reachable with a client credential.

| Method | Route |
|---|---|
| `GET` | `/v1/session` |
| `GET` | `/v1/conversations` |
| `POST` | `/v1/conversations` |
| `GET` | `/v1/conversations/{id}/events` |
| `GET` | `/v1/conversations/{id}/search` |
| `PUT` | `/v1/conversations/{id}/events/{eventId}/reactions` |
| `DELETE` | `/v1/conversations/{id}/events/{eventId}/reactions` |
| `DELETE` | `/v1/conversations/{id}/events/{eventId}` |
| `GET` | `/v1/conversations/{id}/avatars/{kind}/{actorId}` |
| `POST` | `/v1/conversations/{id}/submissions` |
| `POST` | `/v1/conversations/{id}/forwards` |
| `POST` | `/v1/conversations/{id}:cancel` |
| `POST` | `/v1/conversations/{id}/cursor` |
| `GET` | `/v1/conversations/{id}/stream` (WebSocket upgrade) |

Plus the three attachment routes of §5 when an attachment root is configured.

---

## 2. Inherited versus new guarantees

Every guarantee a client depends on, attributed. Nothing here is unattributed, and nothing marked
inherited is re-decided by this document.

| Guarantee | Owner |
|---|---|
| Event envelope, kinds, payload shapes, privacy allowlist | #274 |
| `protocol` is `fleet.conversation.v1`; additive-minor evolution; enum values append-only | #274, #276 §9 |
| Adapter failure never faults a turn | #274 D11 |
| `control.ack` acknowledges the request, not the stop | #274 D8 |
| Attachments rejected outright, never silently dropped | #274 D14 |
| Inbound image attachments: reserve → PUT → seal → submit; one transcript entry per submission | #308 |
| `seq` allocated at durable append, not at publish | #276 D-3 |
| `submission.accepted` does not necessarily precede `turn.started` | #276 §4.1 |
| `turn.progress` and `turn.notice` are prunable | #276 D-11 |
| `conversation.replay_gap` carries `seq: null` and is never stored | #276 D-16 |
| Catch-up semantics, `afterSeq`, `limit` default 200 / max 1000, retained floor | #276 §4.8 |
| Idempotency-key semantics and the GC horizon | #276 §7 |
| Cursor kind `conversation.ack`, `clientInstanceId` bookkeeping | #276 D-18 |
| Lease expiry → `turn.outcome_unknown { attempt_abandoned }` | #276 §4.7 |
| One deployable; `Fleet.Conversations` is the only holder of the database credential | #277 D-4 |
| Admission and the queue are global, not per-conversation | #277 D-5 |
| Cancel dispatched with `userId: 0`, so the Telegram cross-chat fallback cannot fire | #277 D-5 |
| Telegram and relay are runtime-owned; their events are `not_routed` | #274 D15, merged `ChannelIds` |
| **Listener separation between north and south** | **this document, D1** |
| **Device enrollment, credential lifecycle, revocation bound** | **this document, D2** |
| **WebSocket credential placement** | **this document, D3** |
| **Identifier ownership and the single validation rule** | **this document, D4** |
| **HTTPS route set, status mapping, rate-limit carrier** | **this document, D5–D5d** |
| **WebSocket framing, `hello`, receive-mostly rule** | **this document, D6** |
| **Resume case table over the network** | **this document, D7** |
| **Client-observable submission lifecycle and the non-`2xx` rule** | **this document, D8** |
| **Backpressure, liveness, backoff, close codes** | **this document, D9** |
| **Migration and channel-id allocation** | **this document, D12** |

### Five inherited facts a client author will otherwise get wrong

1. **`submission.accepted` does not necessarily precede `turn.started`.** On the `Ran` path
   `turn.started` is emitted first and takes the lower `seq`. A client that waits for `accepted`
   before rendering a running turn **will hang**.
2. **`seq` is allocated at durable append**, not at publish.
3. **`turn.progress` and `turn.notice` are prunable.** A missing `seq` for one of those is **not** a
   gap and is not proof of loss.
4. **`conversation.replay_gap` carries `seq: null` and is never stored.** Catch-up is
   request/response, so its ordering is array order, not `seq` order.
5. **Admission and the queue are global, not per-conversation.** A Telegram burst can exhaust
   `MaxQueueDepth` and a first-party submission then receives `queue_full`.

---

## 3. Authentication (D2, changed by #530)

The orchestrator signs people in; this boundary only asks it. Enrollment codes, device secrets,
access tokens and browser sessions are specified in [sign-in](sign-in.md). What a client of this
boundary needs:

- **Credential.** An app sends `Authorization: Bearer <access token>` (15 minutes; mint a new one from
  the device's id and secret before it expires, or after a `401`). A browser sends its
  `fleet_session` cookie and adds `X-Fleet-Request: 1` to every write.
- **The check.** Comms forwards the credential to the orchestrator and remembers a definite answer
  for at most 10 seconds. An answer it could not get is `503`, never a pass; a throttled answer is
  `429`.

### 3.5 Revocation is bounded, not best-effort

| Surface | When revocation takes effect |
|---|---|
| HTTPS | within 10 seconds |
| Open WebSocket | **within 20 seconds**: every ping tick asks the orchestrator again, fresh, and closes with `4401` when the answer is not the same signed-in person |

### 3.6 Failures are indistinguishable

An absent, unknown, expired or revoked credential — and a browser write without `X-Fleet-Request` —
all return **`401`** with `ProtocolErrorCode.Unauthorized` and the fixed message from
`ProtocolErrors`. Nothing is logged with the presented value.

### 3.7 Credential placement (D3)

In the `Authorization` header or the session cookie, and nowhere else. **A credential MUST NOT appear
in a query string, path segment or fragment.** A browser's WebSocket upgrade carries the cookie
automatically, which is why no ticket scheme is needed.

---

## 4. Identifier ownership (D4)

| Identifier | Chosen by | Why |
|---|---|---|
| `conversationId` | **server** | Canonical, opaque, unguessable. A client-chosen id is an enumeration and collision surface |
| `externalRef` | client | Makes `conversation.open` idempotent across reinstall and retry |
| `submissionId` | **client** | It is the retry unit; server assignment makes a timed-out create unresolvable |
| `idempotencyKey` | client, optional | #276 §7 semantics verbatim |
| `clientInstanceId` | client | Opaque bookkeeping label for cursors. **Not a credential, and not device identity** |
| `principalId` | **server** | Derived from the device record. Never accepted from input |
| `eventId` | server | Dedupe key |
| `seq` | server | Per-conversation order, allocated at durable append |

Every client-chosen identifier — `externalRef`, `submissionId`, `idempotencyKey`,
`clientInstanceId` — is validated against **one** rule, not four:

| Property | Value |
|---|---|
| Charset | `[A-Za-z0-9_-]`, exactly. No dots, slashes, colons or whitespace |
| Length | **1–128 characters** inclusive |
| Comparison | ordinal, case-sensitive |

128 matches the `idempotencyKey` bound #276 §7 already fixes, so the four identifiers share one
validator rather than drifting apart.

A value outside the rule is `protocol.rejected { code: "unsupported_kind" }` at the route boundary,
**before any store call**. Identifiers are never parsed for meaning and never used to derive
authorisation.

---

## 5. HTTPS surface (D5)

All routes are under `/v1/`. Every request and response body carries
`protocol: "fleet.conversation.v1"`. Media type `application/json`.

| Method | Route | Purpose |
|---|---|---|
| `GET` | `/v1/session` | Signed-in principal, server limits, protocol version |
| `GET` | `/v1/conversations` | The caller's conversations, most recently active first |
| `POST` | `/v1/conversations` | Open or resume with an `agent`, by `externalRef` |
| `GET` | `/v1/conversations/{id}/events` | Catch-up |
| `GET` | `/v1/conversations/{id}/search` | Search the conversation's messages, newest first (#833) |
| `PUT` | `/v1/conversations/{id}/events/{eventId}/reactions` | Put an emoji on a message ([Reactions](#reactions-878)) |
| `DELETE` | `/v1/conversations/{id}/events/{eventId}/reactions` | Take one's own off: `?emoji=` |
| `DELETE` | `/v1/conversations/{id}/events/{eventId}` | Delete a message for good ([Deleting a message](#deleting-a-message-986)) |
| `GET` | `/v1/conversations/{id}/avatars/{kind}/{actorId}` | The picture of someone in a room ([Pictures](#pictures-878)) |
| `POST` | `/v1/conversations/{id}/submissions` | Create **or** steer |
| `POST` | `/v1/conversations/{id}/forwards` | Forward a message of another conversation into this one ([Forwarding a message](#forwarding-a-message-996)) |
| `POST` | `/v1/conversations/{id}:cancel` | `scope: "current" \| "all"` |
| `POST` | `/v1/conversations/{id}/cursor` | `conversation.ack { deliveredSeq, readSeq? }` |
| `GET` | `/v1/conversations/{id}/stream` | WebSocket upgrade |
| `POST` | `/v1/rooms` | Create a room — owner only ([Rooms](#rooms-877)) |
| `PATCH` | `/v1/rooms/{id}` | Change its title, people or agents — owner only |
| `DELETE` | `/v1/rooms/{id}` | Close it for good — owner only |
| `PUT` | `/v1/rooms/{id}/mute` | The caller's own notifications for it |
| `POST` | `/v1/conversations/{id}/attachments` | Reserve an attachment slot (#308) |
| `PUT` | `/v1/attachments/{attachmentId}/content` | Upload bytes — **upload capability, single-use** |
| `GET` | `/v1/attachments/{attachmentId}/content` | Download bytes — **the client's credential** |
| `POST` | `/v1/speech/transcribe` | Dictation: multipart `audio` (≤ 8 MiB) → `{ "text" }` (#827) |
| `POST` | `/v1/speech/synthesize` | Read aloud: `{ "text" }` (≤ 2000 chars) → `audio/mpeg` (#827) |

The attachment routes are mapped only when an attachment root is configured. Without one they are absent
from the router entirely, and a non-empty `attachments` array on a submission is refused with
`unsupported_attachments` exactly as it was before #308.

**Speech is optional, one route per service.** `transcribe` is mapped only when
`Comms:WhisperServiceUrl` is set and `synthesize` only when `Comms:KokoroServiceUrl` is; otherwise
each is a router `404`, and `session.speech.stt` / `session.speech.tts` say which exist. Both take the
session credential and the conversation limiter. A missing or empty recording, or empty or over-long
text, is `400 unsupported_kind`; a recording over 8 MiB is `413 payload_too_large`; a speech service
that fails or times out (60 s) is `502 executor_error`, which never names the service. Markdown is
stripped before synthesis, and the audio is sent `Cache-Control: no-store`. Whole utterances only:
there is no streaming.

**Two different credentials on the attachment pair, deliberately.** `PUT` takes the short-lived,
single-use upload capability issued by the reservation and **never** calls the session
authenticator; `GET` takes the ordinary session bearer and **never** reads the upload digest.
Neither handler consults the other's credential, so a session bearer on the `PUT` is
`404 attachment_not_found` and an upload token on the `GET` is `401 unauthorized`. There is no
download capability URL: a second credential type is a second leak surface, and its only advantage —
an `<img src>` without a header — is worthless to a native client that fetches authenticated anyway.

**One submissions route, two types.** Create and steer both produce a submission and both run the
ordinary inject-or-queue dispatch (#274 D5). Two routes would imply two code paths and invite a
client to believe steer modifies an existing submission. It does not.

**Reply ownership (#533).** Both types retain ordinary injection, Inbox continuation and coalescing,
so one combined answer may close several legitimate same-conversation submissions rather than
acknowledging each separately.
The runtime suppresses unowned generic provider recovery before accumulation or delivery, not owned
finals or scoped injected answers; see [the recovery ownership contract](conversation-protocol.md#first-party-recovery-ownership-533).
South retry, fencing, commit/ack and unknown/failure meanings are unchanged, and a workflow callback
remains independent of the client's reply path.

### 5.1 Worked requests and responses

**Session.**

```http
GET /v1/session
Authorization: Bearer <token>
```

```json
{
  "protocol": "fleet.conversation.v1",
  "principalId": "owner",
  "limits": {
    "inboundTextBytes": 32768,
    "catchUpLimitDefault": 200,
    "catchUpLimitMax": 1000,
    "identifierMaxLength": 128,
    "outboundBufferEvents": 256
  },
  "speech": { "stt": true, "tts": false }
}
```

**List the caller's conversations.**

```http
GET /v1/conversations
Authorization: Bearer <token>
```

```json
{
  "protocol": "fleet.conversation.v1",
  "conversations": [
    { "conversationId": "c_4Jd8Ls2w", "agent": "builder", "externalRef": "main",
      "nextSeq": 41, "retainedFloorSeq": 12, "lastActivityAt": "2026-11-12T10:00:00+00:00",
      "lastMessage": { "from": "agent", "text": "Three issues are open." } }
  ]
}
```

`lastMessage` is the start of the conversation's newest message (at most 160 characters; `truncated:
true` when there was more) and who wrote it, `user` or `agent`. A message is what someone said —
`submission.text`, `turn.final`, `turn.message`, `turn.recovered_answer` — so a thread whose agent
is still working shows the person's last message. The key is omitted for a conversation in which
nothing has been said or everything said has aged out, which is the shape the list always had.

**Open or resume a conversation.** `agent` is the agent's unique name, as
`GET /api/chat/agents` lists it, and must accept chat now (`409 agent_unavailable` otherwise). The
conversation is identified by (person, agent, `externalRef`): the same three always open the same
conversation. Both first-party clients use `externalRef: "main"`, one thread per agent, so the phone
and the browser share it.

```http
POST /v1/conversations
Authorization: Bearer <token>

{ "protocol": "fleet.conversation.v1", "externalRef": "main", "agent": "builder" }
```

```json
{
  "protocol": "fleet.conversation.v1",
  "conversationId": "c_4Jd8Ls2w",
  "agent": "builder",
  "nextSeq": 41,
  "retainedFloorSeq": 12
}
```

**Catch up.** `afterSeq`, `limit` — **default 200, maximum 1000** (#276 §4.8). A `limit` above the
maximum is `unsupported_kind`, **not silently clamped**: a client that asked for 5000 and received
1000 without being told would conclude it had the whole suffix.

```http
GET /v1/conversations/c_4Jd8Ls2w/events?afterSeq=11&limit=200
Authorization: Bearer <token>
```

```json
{
  "protocol": "fleet.conversation.v1",
  "gap": { "fromSeq": 12, "toSeq": 19, "retainedFloorSeq": 20 },
  "events": [ { "protocol": "fleet.conversation.v1", "eventId": "…", "seq": 20, "kind": "turn.started", "…": "…" } ],
  "nextAfterSeq": 40,
  "hasMore": false,
  "reactions": {},
  "reactionsAsOfSeq": 40
}
```

`reactions` and `reactionsAsOfSeq` are on every page, whichever way it is read: see
[Reactions](#reactions-878).

`gap` is present only when history has expired beneath the cursor, and it comes **first**. It is the
`conversation.replay_gap` payload, which carries `seq: null` and is never stored (#276 D-16) — so in
this response it is a field, not an element of `events`.

**Read backwards (#832).** `beforeSeq` instead of `afterSeq` returns the newest `limit` retained
events **below** `beforeSeq`, still in ascending `seq` order, so a long conversation can be opened at
its end and paged up into. `beforeSeq = nextSeq` (from the open response) reads the tail; the page
above it is `beforeSeq = ` the first `seq` returned. `hasMore` is `true` exactly when retained events
remain below the page's first one, so it turns `false` at the retained floor. A backward page has no
`gap`, and its `nextAfterSeq` is `beforeSeq - 1`: the cursor to attach the stream and catch up
forward from, so nothing appended after the read is missed. `afterSeq` and `beforeSeq` together, or
a `beforeSeq` of `0`, above `nextSeq` or not an unsigned integer, is `400 invalid_cursor`; `limit`
is bounded exactly as for a forward read. The read is a backward range scan of the primary key
`(conversation_id, seq)`, so it needs no extra index.

The dashboard opens a thread it holds nothing of with `beforeSeq=<nextSeq>&limit=100`, reads forward
from there as before, and loads the next page up when the reader scrolls near the top (or presses
**Load older messages**), keeping the message on screen where it was.

**A window around one message (#833).** `aroundSeq` returns up to half of `limit` retained events
below it, then it and the events after it, in ascending order, with `hasOlder` and `hasNewer` saying
whether more lies on either side; `nextAfterSeq` is the window's last `seq`, the forward cursor to page
down from. It lets a client jump to an old message without reading everything between it and the
end. `aroundSeq` with `afterSeq` or `beforeSeq`, or one that names no event (`0`, at or above
`nextSeq`, not an unsigned integer), is `400 invalid_cursor`. `hasOlder` and `hasNewer` appear only on
a window. `aroundEventId=<eventId>` (#978) reads the same window around the event with that id, for a
link to a message: see [conversation-protocol.md](conversation-protocol.md).

**Search (#833).**

```http
GET /v1/conversations/c_4Jd8Ls2w/search?q=release%20notes&limit=20
Authorization: Bearer <token>
```

```json
{
  "protocol": "fleet.conversation.v1",
  "matches": [
    { "seq": 812, "eventId": "…", "kind": "turn.final", "emittedAt": "2026-12-20T09:14:00+00:00",
      "snippet": "…the release notes are in the PR description, and the changelog entry…" }
  ],
  "hasMore": true
}
```

Matches are the conversation's messages (`submission.text`, `turn.final`, `turn.message`,
`turn.recovered_answer`) whose text contains `q` as a case-insensitive, literal substring — `%` and
`_` match only themselves — newest first, within retained history. The next page is
`beforeSeq = ` the last match's `seq`. `q` is trimmed and must then be 1 to 200 characters, and
`limit` 1 to 100 (default 20); anything else is `400 unsupported_kind`, never shortened or clamped.
The snippet is the text around the first match on one line. Another principal's conversation is
`404 conversation_not_found`. It is the same match the agents' chat history tools use, over the same
table, so it needs no index or copy of its own. The words searched for travel in the query string, so
the dashboard's proxy does not write search requests to its access log (`tests/dashboard-proxy`
checks this with a sentinel query); a reverse proxy of your own in front should do the same.

The dashboard's chat has a search bar (the header's search button, or Ctrl/⌘+F in a thread) with the
match count and older/newer arrows. A match the page holds is scrolled to; any other is read as an
`aroundSeq` window shown in place of the live end, which keeps following the stream underneath. The
window pages up and down and becomes one thread with the live end when it reaches it; **Jump to
latest** goes straight back.

**Submit.**

```http
POST /v1/conversations/c_4Jd8Ls2w/submissions
Authorization: Bearer <token>

{
  "protocol": "fleet.conversation.v1",
  "type": "create",
  "submissionId": "s_9Qw1Ez",
  "idempotencyKey": "s_9Qw1Ez-1",
  "text": "…"
}
```

```json
{ "protocol": "fleet.conversation.v1", "submissionId": "s_9Qw1Ez", "acceptedSeq": 41 }
```

**Reply to a message.** `replyToEventId` on a `create` or `steer` names the `eventId` of an earlier
message of the same conversation: the person's own `submission.text`, or the agent's `turn.final`,
`turn.message` or `turn.recovered_answer`. Anything else — a malformed id, an unknown one, another
conversation's, one that has aged out, an event that is not something anyone said — is
`400 reply_target_not_found`, and the submission is refused whole rather than accepted without its
reference. On success the transcript entry (`submission.text`) carries `replyToEventId`, so every
client reading the thread can show what was answered; a message that answers nothing omits the key,
as before. The agent is told who wrote the replied-to message and how it starts (at most 600
characters), ahead of the person's words; it holds no map from event ids to text. A client that
cannot find the target among the events it holds (retention moved past it) shows the reply without
the quotation.

**Dictated text.** `transcribed: true` on a `create` or `steer` says the words came from
`POST /v1/speech/transcribe` (#831), so a name, a path, a number or a command may be mis-heard. The
transcript entry (`submission.text`) carries `transcribed: true`, and the agent's prompt gets the
voice transcription marker Telegram voice messages get. `false` or absent changes nothing: the
entry and the agent's command are a typed message's, with no `transcribed` key. The dashboard sends
it when the draft holds dictated words, and stops when the draft is sent or emptied.

Reply is offered only for a live runtime advertising `chat.reply-quote.v1` in its existing
heartbeat capabilities: `/api/chat/agents` reports `replySupported` for each agent.
The issuer inspects the configured container and requires a running instance whose ID matches
the report and whose current start precedes that report; a stop, replacement, or missing
inspection cannot reuse an earlier capability.
Comms freshly checks `agentReplySupported` with the issuer before accepting a reply, refusing
missing or false capability with `409 reply_unavailable` without accepting the submission.
The client keeps the unsent text and offers **Remove reply**, then **Retry** to explicitly send
without a quotation; a refusal does not imply that ordinary chat needs enabling.
Ordinary submissions retain their existing behavior for these targets, with Reply unavailable.

**`acceptedSeq` is a catch-up floor.** It is the conversation's `next_seq` as read inside the accept
transaction: **the first `seq` that any event about this submission can occupy**. Since #305 that is
also the `seq` of a real event — the accept appends `submission.text`, the transcript entry carrying
what the client just sent — so the floor names a position that exists rather than predicting one.

The same value is returned by every response about that submission — the first `201`, an idempotent
replay, and the `201` for a submission abandoned before its disposition — so a replay is
byte-identical to the response it replays.

⚠️ **A client catching up on the whole lifecycle requests `afterSeq = acceptedSeq - 1`**, because
`afterSeq` means "I have processed up to and including this seq" while `acceptedSeq` is the seq the
first event will take. That off-by-one is stated here so two implementers do not resolve it
differently.

It is **not** the store's internal `accepted_seq` column, and the names are close enough to be a
trap: that column is the seq of the `submission.accepted` event and is `NULL` until the disposition.
Returning it here produces a `null` on every first accept.

**Send an image (#308).** Three steps, each independently retryable, and the submission itself is
unchanged apart from one array.

```http
POST /v1/conversations/c_4Jd8Ls2w/attachments
Authorization: Bearer <token>

{
  "protocol": "fleet.conversation.v1",
  "kind": "image",
  "contentType": "image/jpeg",
  "byteSize": 2481216,
  "sha256": "<64 lowercase hex>",
  "fileName": "photo.jpg"
}
```

```json
{
  "protocol": "fleet.conversation.v1",
  "attachmentId": "01JATTACHMENT…",
  "uploadUrl": "/v1/attachments/01JATTACHMENT…/content",
  "uploadToken": "<opaque>",
  "expiresAt": "2026-09-19T12:15:00Z",
  "maxBytes": 8388608
}
```

```http
PUT /v1/attachments/01JATTACHMENT…/content
Authorization: Bearer <uploadToken>
Content-Type: image/jpeg

<raw bytes>
```

```json
{
  "protocol": "fleet.conversation.v1",
  "attachmentId": "01JATTACHMENT…",
  "state": "sealed",
  "contentType": "image/jpeg",
  "byteSize": 2481216
}
```

```http
POST /v1/conversations/c_4Jd8Ls2w/submissions
Authorization: Bearer <token>

{
  "protocol": "fleet.conversation.v1",
  "type": "create",
  "submissionId": "s_9Qw1Ez",
  "text": "what is this?",
  "attachments": [ { "attachmentId": "01JATTACHMENT…", "kind": "image" } ]
}
```

⚠️ **`uploadToken` is the only time that value exists anywhere.** The server keeps its SHA-256 and
nothing else, so it cannot be recovered, re-issued or found in a log. Losing it means reserving
again.

**Reserve-then-PUT rather than multipart on the submission**, for three reasons that point the same
way: a failed 8 MiB upload must not cost the text, a retry must not re-send it, and the submission
body stays small JSON so the idempotency fingerprint keeps covering the whole payload cheaply rather
than hashing megabytes. It also lets a phone show upload progress separately from send.

**The 50 MP pixel bound is a header read, never a decode.** PNG, GIF and WebP declare their
dimensions in the first few dozen bytes; JPEG's `SOF` marker is found by seeking its segment chain,
stopping at the scan and after 64 segments. ⚠️ A JPEG whose frame header is unreachable — truncated,
or past that bound — is **held by the 8 MiB byte cap alone**, as is any file whose header lies about
its size. That residual is the deliberate price of keeping an image decoder out of the process that
holds the transcript and the auth store.

**The declared content type is never trusted.** What is recorded, enforced and served is the type
sniffed from the container's magic bytes at seal; a declared/sniffed disagreement fails the seal with
`422` and the bytes are discarded. **HEIC and HEIF are refused at reserve** — the four accepted types
are exactly the four the provider vision APIs accept, so no server-side transcode is ever needed and
no image decoder enters the service. **The client converts to JPEG before upload**, which iOS does
natively and cheaply.

**Send any other file.** Reserve with `"kind": "file"` and the rest is the same three steps.
What differs is what the service does with it:

- **Its declared `contentType` is never stored or served**, and may be omitted. A file's type is
  read from its first bytes at seal (#847): `video/mp4` (an `ftyp` box), `video/webm` (EBML with
  DocType `webm`), `audio/mpeg`, `audio/ogg`, `audio/wav`, `audio/mp4`, `application/pdf`, one of
  the four image types, or otherwise `application/octet-stream`. HTML, SVG and Matroska are always
  `application/octet-stream`. Bytes that are an image are held to the same 50 MP bound an image
  upload is. The 8 MiB cap and the digest check apply as before.
- **It is always saved, never shown in place.** `GET …/content` answers
  `Content-Disposition: attachment` with the file's name in a reduced form (last path segment, no
  control or quoting characters, percent-encoded), `X-Content-Type-Options: nosniff` and
  `Content-Security-Policy: default-src 'none'; sandbox`. An uploaded HTML file is a download.
- **The transcript descriptor says `kind: "other"`** with the recorded type, the byte size and the
  name. A client shows it as a named file, not as a picture.
- **The agent gets a path, not a picture.** Its copy is named by the attachment's id and an
  extension from a fixed list (`.pdf`, `.md`, `.csv`, `.zip`, … else `.bin`), chosen by the service
  from the file's name and checked again by the agent; the prompt gains a
  `[file attachment: <path>]` or `[document attachment: <path>]` line, the words Telegram's files
  already use. Claude also receives a PDF as a document. A file the agent cannot write to disk is
  reported in the same notice an unavailable image gets.

`"kind"` may be `"image"` (or absent, as clients older than files send) or `"file"`. Any other
value is `415 unsupported_media_type`. A chat service older than files answers the same `415` to
`"file"`, which is how a client learns it takes pictures only.

**Downloads answer byte ranges (#847).** `GET …/content` sends `Accept-Ranges: bytes`, answers
`Range: bytes=0-99` with `206` and `Content-Range: bytes 0-99/<size>`, and an unsatisfiable range
with `416`, so a player can seek. Every answer keeps the headers above. The served type is always
one of the types listed above.

**Files the agent sends (#847).** An agent's answer in first-party chat can carry files: its
`turn.final` gains an `attachments` array of the same descriptors, fetched through the same
`GET …/content`. The agent uploads each one over the south listener with
`PUT /conversations/{id}/attachments?fileName=<name>`, the raw bytes as the body and their
lowercase hex SHA-256 in `X-Content-SHA256`. The route answers `404 conversation_not_found` unless
the conversation is the calling agent's, `413` over 8 MiB, `422` for a digest mismatch or an image
over 50 MP, and `409 attachment_limit` over either live-byte cap. Otherwise it types the bytes as
above, stores and seals them, and answers `201 { attachmentId, contentType, byteSize }`. The row is
an agent row (`origin = 'agent'`): only that conversation's `/turns:commit`, naming it in
`attachmentIds`, can bind it, and no submission can. A commit never binds a client upload.

**One attachment binds to at most one submission.** A second submission naming the same id is
`attachment_not_found`, and the first submission is untouched. That is not a detail: it is what makes
"an attachment cannot be pruned while still referenced" true, because exactly one event can hold the
reference and therefore exactly one retention clock governs the bytes.

**The idempotency fingerprint covers the ordered attachment ids.** The same key with a different
photo is `idempotency_conflict`, never a replay of the first — otherwise the client would believe
the second image was delivered.

**The transcript entry carries the descriptors.** `submission.text` gains an optional `attachments`
array; a text-only submission **omits the key entirely**, so its payload is byte-identical to the
pre-#308 shape. A client that reconnects renders its own sent image by downloading it, not from a
local copy.

**Cancel.**

```http
POST /v1/conversations/c_4Jd8Ls2w:cancel
Authorization: Bearer <token>

{ "protocol": "fleet.conversation.v1", "scope": "current" }
```

**Advance the cursor.**

```http
POST /v1/conversations/c_4Jd8Ls2w/cursor
Authorization: Bearer <token>

{
  "protocol": "fleet.conversation.v1",
  "clientInstanceId": "inst_a1",
  "deliveredSeq": 41,
  "readSeq": 41
}
```

#### Rooms (#877)

A room is one conversation with several people and several agents. Its `conversationId` works on every
conversation route: history, search, submissions, cancel, cursor, stream and attachments. Being in the
room is what grants access, for reading and writing; a member needs no permission for its agents. To
anyone else, and once it is closed, a room is `404 conversation_not_found`.

```json
POST /v1/rooms
{ "protocol": "fleet.conversation.v1", "title": "Release", "memberIds": ["u_1"], "agentNames": ["agent1", "agent2"] }

201
{ "protocol": "fleet.conversation.v1",
  "room": { "conversationId": "01J…", "agent": "", "kind": "room", "title": "Release",
            "agents": ["agent1", "agent2"], "members": ["owner", "u_1"], "muted": false, … } }
```

- **Owner only.** Creating, changing and closing answer `401` without a credential and `403` to a
  member. The owner is always in the room. A list in a `PATCH` replaces the whole list; a field left
  out stays as it is. At most 20 people, 10 agents and 120 characters of title.
- **Everyone named is checked** with the orchestrator first: `409 member_unavailable` or
  `409 agent_unavailable`, and `503` when it does not answer. Nothing is written in any of the three.
- **In the list** a room has the fields above. A direct conversation has none of them.
- **Who a message is for.** The agents it names with `@name` outside code (or every agent in the
  room in room order when `@all` is used); else the agent whose message it answers; else the only
  agent in the room; else nobody, and it is just said. An agent's own words start no other agent.
- **Agent chat history.** `search_chat_messages` and `get_chat_message` include messages from open
  rooms the calling agent currently belongs to (with `room_title`, `sender_kind`, and `sender_name`),
  alongside its direct chats, and hide rooms it is not in, was removed from, or that are closed.
- **`submissionId` and `idempotencyKey` belong to the person who sent them.** A resend is recognised
  before anything is routed, so it starts nothing even if the room's agents have changed since. Two
  people may use the same ids.
- **Every event has an `actor`**, and so does a search match.
- **Cancel** also takes `agent` and `targetSubmissionId`. A member stops only their own turns, and no
  turn that also answers someone else; the owner stops any. A cancel the caller may not make is the
  same `200` and is not sent to the agent.
- **Whose turn it is** (#887). In a room the payload of `submission.accepted` and of the agent's `turn.*`
  events has `authorPrincipalIds`: the principal ids, as in `actor.id`, of everyone whose message this
  answers so far. On `submission.accepted` that is the message's own author; with `disposition:
  "injected"` they join the turn that is running. So a client offers a member Stop when the lists for
  the running turn name them and nobody else. Without a list it is not known: offer it to the owner only.
  A direct conversation never has the field.
- **Leaving.** Whoever is removed loses an open stream at once with `4403`, or within 30 seconds when
  it is open on another instance of the service. What was queued for an agent that is removed, or in a
  room that is closed, is ended and never delivered.
- **Notifications** go to everyone in the room except the author, whoever muted it, and whoever has it
  open now.

#### Reactions (#878)

Whoever may read a conversation may put emoji on its messages: a person's `submission.text`, an agent's
`turn.final`, `turn.message` or `turn.recovered_answer`. Direct conversations and rooms work the same.

```http
PUT /v1/conversations/c_4Jd8Ls2w/events/01J…/reactions
{ "protocol": "fleet.conversation.v1", "emoji": "👍" }

DELETE /v1/conversations/c_4Jd8Ls2w/events/01J…/reactions?emoji=%F0%9F%91%8D
```

```json
200
{ "protocol": "fleet.conversation.v1", "eventId": "01J…",
  "reactions": [ { "emoji": "👍", "actors": [ { "kind": "user", "id": "u_1", "name": "Member One" } ] } ],
  "reactionsAsOfSeq": 57 }
```

- **Both may be repeated.** They say how the message should be and answer with how it is. Only a real
  change writes a `reaction.updated` event, which reaches every client on the stream it already has.
- **One emoji**, at most 32 bytes of UTF-8. One person or agent puts at most 12 different ones on a
  message, and a message holds at most 32 different ones: `422 reaction_limit`.
- **A reaction is not a message.** It takes a `seq` but does not send an APNs notification or move the
  conversation up the list. A new human add is also delivered to the agent in a direct conversation,
  or only to the message's author if that agent is still in the room. Repeating an add, taking one
  off, reacting to a human in a room, or using the agent's `set_reaction` tool never starts a turn.
  If the receiving agent returns `IDLE`, the terminal is marked `reactionOnly: true`: clients close
  the turn without an empty reply, and no push is sent. A real reply follows the normal path.
- **A write from a browser** needs the header every browser write needs (`X-Fleet-Request`): without it
  the answer is `403`.

**Reading them.** Every page of `GET …/events` has `reactions`, by `eventId`, and `reactionsAsOfSeq`, both
from the read that found the events. `reactions` names only messages that have any, but the page speaks for
every message on it: one it does not name has none at that `seq`. So a client keeps, for each message, the
`seq` it was last told about, and for each reaction the `seq` of its last change, and then:

1. a page replaces what is held for its messages, unless what is held is from a later page;
2. a change newer than the page outlives it, a removal too;
3. a `reaction.updated` at or below the `seq` a message was last told about changes nothing.

Then a slow page cannot undo what the stream already said, and the last reaction taken off while a client
was offline does not come back.

#### Deleting a message (#986)

```http
DELETE /v1/conversations/c_4Jd8Ls2w/events/01J…
```

`204` once it is done. The owner may delete anyone's message in a direct conversation or room they are in.
Everyone else may delete only their own: another's is `403 unauthorized`. A message is what can carry a
reaction: anything else, an unknown id, and a message already deleted are `404 event_not_found`. A
conversation the caller cannot read is `404 conversation_not_found`. A browser needs `X-Fleet-Request`, and the
request counts towards the same rate limit as every other one here.

- **It is for good.** The message's row, its reactions, its attachments and their files are gone when the
  answer comes. Catch-up, search and `aroundEventId` no longer find it, and its attachments are `404`.
- **Everyone learns of it from the stream** as [`event.deleted`](conversation-protocol.md), with its id and
  `seq` and none of its words. A client that was away gets it from catch-up. It sends no notification.
- **Its `seq` stays empty.** Paging goes over it. Where an agent's answer ended a turn, an empty end stays.
- **It does not reach what an agent already has:** the message in its session, and any attachment it
  downloaded to its workspace. Resetting that agent's session clears its context. A message still waiting
  for a busy agent is not delivered to it any more.

#### Forwarding a message (#996)

`POST /v1/conversations/{id}/forwards` sends one message the caller can read as a new message of theirs in
`{id}`, the **target**: a direct chat or a room. It uses the sign-in and rate limit of `/submissions`.

```json
{ "protocol": "fleet.conversation.v1", "submissionId": "s_9Qw1Ez",
  "sourceConversationId": "01JEXAMPLE0000000000000001", "sourceEventId": "01JEXAMPLE0000000000000002",
  "note": "Can you check this?" }
```

`note` is optional, trimmed, at most 1,000 characters; blank means none. `submissionId` is also the
idempotency key: the same request again, also at the same moment, is one message. It is answered as
`/submissions` answers, and a retry works after the source was deleted.

The target gets one `submission.text` event with `forwarded` (see `docs/conversation-protocol.md`):

```json
{ "text": "Can you check this?\n\nThe build is green.",
  "forwarded": { "fromKind": "agent", "fromName": "agent1", "note": "Can you check this?" } }
```

- **Files** are copied, in their order, with new ids. Everyone in the target can open them, and deleting
  either message leaves the other whole. They count against the same caps as an upload.
- **Forwarding a forwarded message** passes on the first author's name and words, without the earlier note.
- **In a room** only the note is addressed to it: an `@name` in the forwarded words starts no agent.
- **Where it came from** is not stored, sent or logged.

| Answer | When |
|---|---|
| 404 `conversation_not_found`, 409 `agent_unavailable` | the caller may not send to the target, as on `/submissions` |
| 404 `event_not_found` | the source cannot be forwarded: unknown, not the caller's to read, deleted, or not a message with words or files. One answer for all, so it does not say which |
| 410 `attachment_gone` | a file of the source is no longer there, or file storage is off |
| 409 `attachment_limit`, 507 `internal` | no room for the files, as on upload |
| 413 `payload_too_large` | the note is too long, or what the agent would read is above the inbound text bound. Nothing is shortened |
| 409 `idempotency_conflict` | the same `submissionId` with another source or note |

A refusal sends nothing and leaves no file behind.

#### Pictures (#878)

In the list, and in the answer to creating or changing a room, a room also has `participants`: its people,
then its agents. `avatarVersion` is there only for whoever has a picture.

```json
"participants": [ { "kind": "user", "id": "owner", "avatarVersion": "3f7a1c09be42" },
                  { "kind": "user", "id": "u_1" },
                  { "kind": "agent", "id": "agent1" } ]
```

`GET /v1/conversations/{id}/avatars/{kind}/{actorId}?v={avatarVersion}` answers with the picture, for `kind`
`user` or `agent`. **Both must be in that room now**, whoever asks and whoever is asked about. Anything else
is the same `404` as a picture nobody set: another room's people, a direct conversation, a closed room. It has
an `ETag` and may be kept for five minutes. `503` means the orchestrator did not answer.

An orchestrator without pictures, or one that does not answer, leaves every `avatarVersion` out; the list
is answered all the same. In a direct conversation the picture is the orchestrator's to serve:
see [Pictures of people and agents](sign-in.md#pictures-of-people-and-agents).

### 5.2 Error codes and HTTP status (D5a)

Two classes, and conflating them is a real mistake: some codes are HTTP responses, others only ever
appear inside a terminal event payload and have no status at all.

| Code | HTTP status | Where it appears |
|---|---|---|
| `unauthorized` | **401** | every authenticated route; also WebSocket close `4401` |
| `unsupported_role` | **403** | `conversation.open` |
| `unsupported_protocol` | **400** | any route |
| `unsupported_kind` | **400** | malformed body, bad identifier, `limit` above max |
| `unsupported_attachments` | **400** | non-empty attachment array where the feature is unconfigured |
| `reply_target_not_found` | **400** on submit | `replyToEventId` is not a message of this conversation; nothing is made durable |
| `attachment_not_found` § | **400** on submit, **404** on `PUT`/`GET` | unknown, foreign, unsealed, expired or already-bound attachment; also a failed seal (**422**) |
| `attachment_limit` § | **400** on submit, **409** on reserve and forward | over 4 per submission, a duplicate id, or a live-byte cap |
| `unsupported_media_type` § | **415** | a reservation declaring anything but the four accepted image types |
| `attachment_gone` § | **410** | the row survives and its bytes do not; also forwarding a message with a file while file storage is off |
| `invalid_cursor` † | **400** | catch-up, cursor write |
| `event_not_found` (#978) | **404** | catch-up with an `aroundEventId` that names no event of this conversation; deleting anything that is not a message of it (#986); forwarding anything the caller cannot forward (#996) |
| `conversation_not_found` | **404** | every conversation-scoped route |
| `reply_unavailable` (#581) | **409** | reply submission when the current runtime cannot prove quotation support; remove the quotation before retrying |
| `agent_unavailable` (#530) | **409** | open, submit, cancel and attachment reservation, when the conversation's agent does not accept chat; creating or changing a room with such an agent |
| `member_unavailable` (#877) | **409** | creating or changing a room with a person who does not exist or is revoked |
| `conversation_closed` (#878) | **409** | reacting in a room that was closed, to someone who was in it |
| `reaction_target_not_found` (#878) | **404** | reacting to anything that is not a message of this conversation |
| `invalid_emoji` (#878) | **400** | a reaction that is not exactly one emoji |
| `reaction_limit` (#878) | **422** | a message with as many different reactions as it may have |
| `idempotency_conflict` † | **409** | submissions, forwards |
| `device_limit` ‡ | **409** | no longer produced here: device registration moved to the orchestrator (#530), which answers `409 device_limit` itself |
| `payload_too_large` | **413** | submissions and forwards above the inbound text bound (32 KiB); a forward's note above 1,000 characters |
| `rate_limited` | **429**, with `Retry-After` | any route; see §5.4 |
| `internal` | **500** *or* **503** — see below | any route |
| `runtime_busy` | **503** | any route, while the runtime cannot admit work |
| `executor_error` | *(none)* | **event-only** — `turn.error` payload |
| `canceled` | *(none)* | **event-only** — terminal payloads |

† Added to `ProtocolErrorCode` by the #276 implementation (§9). ‡ Proposed by this document; see
[Proposed amendments](#proposed-amendments-to-274276277). § Appended by #308.

That table covers every member of `ProtocolErrorCode`, plus the three inbound members, and marks the
two event-only codes as having no status.

**`attachment_not_found` is one code for every negative attachment case, deliberately.** An id that
never existed, one belonging to another conversation, one still `reserved`, one that failed its
seal, one past its window, and one already bound to an earlier submission are all reported
identically — so the route is not an existence oracle. `attachment_gone` is the one attachment
outcome that is *not* folded in, because a client renders it differently: the message really did
carry that image and its bytes are permanently unavailable, which is a placeholder rather than a
retry.

**`internal` carries two statuses, and the split is not cosmetic.**

| Condition | Status | Client action |
|---|---|---|
| A fault inside the boundary — unhandled path, contract violation, bug | **500** | Do not hammer. Retry once with backoff; escalate if persistent |
| A required dependency is unavailable — store, token store, enrollment store | **503** | Retry with backoff; the same `idempotencyKey` is safe and expected |

Both carry the **identical fixed body**, so the distinction is the status line and nothing else — a
client must not parse the body to tell them apart. `500` means the request was understood and the
server is broken; `503` means the server is fine and something it needs is not. That is the
difference between "report this" and "try again shortly".

A `401` body is the fixed constant from `ProtocolErrors`. No status's body ever carries runtime or
exception text.

### 5.3 `queue_full` and `dropped` are dispositions, not errors (D5d)

| | `queue_full` | `runtime_busy` |
|---|---|---|
| Type | `SubmissionDisposition` | `ProtocolErrorCode` |
| Where it appears | `submission.accepted { disposition: "queue_full" }` | an HTTP error body |
| HTTP status | **none** — the submission already returned `201` | `503` |
| Durability | **durably accepted**; `queue_full` is its terminal outcome, carrying `terminal_seq = accepted_seq` | nothing was written |

**`queue_full` must not be aliased to `runtime_busy`.** Doing so would report a `503` for a
submission that is durably committed to the log — a false failure, and the exact thing §7's rule
forbids. A client that retried on that `503` would create a **second submission** for work the server
had already terminally resolved.

`dropped` is the other disposition that is terminal on arrival, and the same applies. Both are
delivered as **events on a request that succeeded**.

### 5.4 The rate-limit delay has one carrier, on both transports (D5c)

| Transport | Carrier |
|---|---|
| HTTP `429` | **`Retry-After`**, in **seconds**, as a **non-negative integer** |
| WebSocket `4429` | **the same integer, in decimal, as the close reason string**, and nothing else in that string |

The HTTP-date form of `Retry-After` is **not** used: two accepted formats means two parsers and a
clock-skew argument, for a value that is always a short relative delay here.

A client parses one integer in one format from either transport. **A missing or unparseable value is
treated as 30 seconds** — the backoff cap from §9 — rather than as zero. Defaulting to zero turns a
rate-limit signal into a retry storm.

### 5.5 Revocation (D5b, changed by #530)

Devices are managed on the orchestrator, not here: **Credentials → Devices** in the dashboard lists
every signed-in browser and app and revokes any of them, and an app can revoke itself with
`POST /api/auth/devices/{deviceId}/revoke` ([sign-in](sign-in.md)). A revoked device reaches no
route here within the bounds of §3.5. Nothing on this boundary revokes anything.

---

## 6. WebSocket framing (D6)

**The socket is receive-mostly. Client→server frames are exactly `pong`. Nothing else.**

Submissions, steers, cancels **and cursor advances** are HTTPS only.

| Direction | Frames |
|---|---|
| server → client | one `hello`, then `event` frames, plus `ping` |
| client → server | `pong` |

`hello` carries `nextSeq`, `retainedFloorSeq`, the negotiated protocol string and the server's
limits, so a client can decide immediately whether it needs catch-up before trusting the live stream.

```json
{
  "type": "hello",
  "protocol": "fleet.conversation.v1",
  "conversationId": "c_4Jd8Ls2w",
  "nextSeq": 41,
  "retainedFloorSeq": 12,
  "limits": { "outboundBufferEvents": 256, "pingIntervalSeconds": 20, "pongTimeoutSeconds": 10 }
}
```

An `event` frame carries the `ConversationEvent` envelope **verbatim**. No frame type re-encodes an
event differently from its HTTPS catch-up form: **an event delivered by stream and the same event
delivered by catch-up are byte-identical**, so a client has one parser and dedupe works across
transports.

### 6.1 Cursor advance is HTTPS, and the socket `ack` frame is deliberately removed

An earlier revision of this design had both a cursor route and a socket `ack` frame, which
contradicted this section's own rule in the same document. It is resolved by **deleting the frame**
rather than blessing a dual path, for three reasons:

1. The rule survives with **no exception to remember**.
2. A client that has just caught up over HTTPS with the socket down still needs the route — so the
   route is the one that cannot be removed.
3. Cursor advance is monotonic (`GREATEST`), idempotent and not latency-sensitive, so a client
   coalesces and sends it periodically or on background rather than per event.

The protocol kind is still `conversation.ack` (#276 D-18). That kind is transport-agnostic, and
carrying it over HTTPS changes nothing about its semantics.

**This is also the answer to "ordering and deduplication across HTTPS and WebSocket": there is
nothing to reconcile, because a mutation has exactly one path.** Allowing a submission over the
socket would require idempotency, retry and durability semantics to be specified twice and kept in
agreement forever — and a socket that drops mid-send leaves a submission in a state the client
cannot query without the HTTPS route it was trying to avoid.

---

## 7. Resume — the complete case table (D7)

The cursor is `afterSeq`, an **unsigned 64-bit integer**, meaning "I have durably processed every
event up to and including this `seq`". It is **not opaque**; `seq` is already part of the protocol.

| # | Case | Behaviour |
|---|---|---|
| 1 | First connect, no cursor | `hello`, then live events. Client fetches history via catch-up if it wants it, or the newest page with `beforeSeq = nextSeq` (#832) |
| 2 | Clean resume, `afterSeq` within retention | Catch-up returns the suffix; stream resumes after it |
| 3 | Duplicate resume (same `afterSeq` twice) | Identical response. Catch-up is a pure read and must be safely repeatable |
| 4 | Expired history, `afterSeq + 1 < retainedFloorSeq` | `gap { fromSeq, toSeq, retainedFloorSeq }` **first**, then the suffix from the floor |
| 5 | `afterSeq >= nextSeq` | `invalid_cursor`. **Never clamped** |
| 6 | Negative, non-integral, or `> 2^63 − 1` | `invalid_cursor`, validated **before** any comparison against the unsigned column |
| 7 | Conversation belongs to another principal | `conversation_not_found`, deliberately indistinguishable from "does not exist" |
| 8 | Gap detected live (`seq` jump on the stream) | Client issues catch-up from its last durable `seq`. A jump is **not** proof of loss |

**Case 5 is never clamped, and that is the point.** A cursor ahead of the server means client
corruption or a restored backup. Clamping it would convert a detectable fault into silent partial
history — the client would carry on believing it had everything.

**Case 7 is an existence-oracle rule.** "Exists but belongs to another principal" and "does not
exist" must be indistinguishable, or the boundary answers questions about conversations the caller
cannot see.

**Case 8 is why prunability matters.** `turn.progress` and `turn.notice` are prunable by contract
(#276 D-11), so a `seq` jump is expected traffic, not evidence of loss.

Cursors are monotonic and never move backwards. `readSeq > deliveredSeq`, or either `>= nextSeq`, is
`invalid_cursor` and **writes nothing**.

---

## 8. Submission lifecycle as the client observes it (D8)

| State | How the client knows | Retryable? |
|---|---|---|
| **Accepted (durable)** | `201` from the submissions route. TX1a has committed | No — retry with the same `idempotencyKey` replays |
| **In the transcript** | `submission.text { text }` at `acceptedSeq` — the client's own message, readable by catch-up with no local persistence | — |
| **Accept pending** | `202` with the submission ref; TX1b has not landed | Yes, same key; never starts a second turn (`ReplayPending`) |
| **Dispatched** | `submission.accepted { disposition }` event | — |
| **Started** | `turn.started` — **may arrive before `submission.accepted`** | — |
| **Terminal** | `turn.final` / `turn.error` / `turn.canceled` / `turn.outcome_unknown` | — |
| **Unknown** | `turn.outcome_unknown { reason }`, including `attempt_abandoned` | Client decides; the server never auto-reruns |
| **Unavailable** | Request failed before a durable accept | Yes, same key |

### The rule that makes the whole contract honest

**A non-`2xx` response never means "did not happen". It means "not known to have happened".**

Resolution is always the same: repeat with the same `idempotencyKey`, or catch up and look. **No
response code on this boundary may be documented as proving non-occurrence.**

The honest upper bound on idempotency is the GC horizon (#276 §7): once a key's row is collected the
key is treated as unseen. Client-facing copy must say so rather than implying an unbounded guarantee.

---

## 9. Backpressure, slow clients, and restart (D9)

| Parameter | Value |
|---|---|
| Per-connection outbound buffer | **256 undelivered events** |
| Server `ping` interval | **20 seconds** |
| `pong` timeout | **10 seconds** |
| Reconnect backoff, initial | **1 second** |
| Reconnect backoff, cap | **30 seconds** |
| Backoff reset threshold | connection up for **60 seconds** |

- **Bounded buffer, then close — never drop.** The buffer bound matches the existing in-process
  progress channel capacity (`ConversationEventBus.ProgressChannelCapacity`, 256) so the two do not
  drift. On overflow the server **closes with `4413`**; the client reconnects and catches up from its
  cursor. It does **not** drop events. The durable log makes close-and-resume strictly better than
  silent loss, and **silent loss is the failure a client cannot detect** — on a transport where
  `turn.progress` is legitimately prunable, a dropped event is indistinguishable from an absent one.
- **`4413` is distinct from `4500` on purpose.** A client that sees `4413` knows it is too slow to
  keep up, rather than that the server faulted. That is the difference between widening its read loop
  and retrying blindly.
- **Liveness.** `ping` every 20 seconds; a `pong` not received within 10 seconds closes with `4408`.
  A dead connection is therefore detected **within 30 seconds** — the same bound as revocation, so an
  operator reasoning about "how long until this device is really cut off" has one number, not two.
- **Reconnect backoff.** 1 second initial, doubling, capped at 30 seconds, with **full jitter** over
  the interval. A client never stops retrying; it retries at the cap. Backoff resets to the initial
  value **only after a connection has stayed up for 60 seconds**, so a connection that fails
  immediately after `hello` cannot reset it into a hot loop.
- **Process restart.** In-flight sockets close; clients reconnect and catch up. Nothing durable is
  lost, because `seq` is allocated at durable append.
- **Store outage.** `503` with `Internal` and **no partial success**. It must not fabricate an accept.
- **Adapter/stream failure never faults a turn** (#274 D11). A client being unreachable is not a
  runtime error.
- **Concurrent connections.** One active stream per conversation per `clientInstanceId`. A second
  upgrade closes the older one with `4409`, so two instances cannot silently interleave cursors.

### Close codes

Private range, additive, and **append-only once published**: a code's meaning may never be
redefined, because a deployed client keys its reconnect behaviour on the number.

| Code | Meaning | Client action |
|---|---|---|
| `4401` | Unauthenticated or token revoked | Re-auth, then reconnect |
| `4403` | Not the bound principal, or no longer in this room (#877) | Stop; do not retry |
| `4408` | Liveness timeout | Reconnect with backoff |
| `4409` | Superseded by a newer connection | Do not reconnect this instance |
| `4413` | Outbound buffer overflow — client too slow | Reconnect **and catch up from the cursor** |
| `4429` | Rate limited | Reconnect after the delay in the close reason (§5.4: decimal integer seconds) |
| `4500` | Server fault | Reconnect with backoff |
| `4503` | Draining / restarting | Reconnect with backoff |

---

## 10. Cancel and steer races (D10)

- **Cancel is scoped** — `current` or `all` — and dispatched with `userId: 0`, so the Telegram
  cross-chat fallback can never fire and never writes into a Telegram chat (#277 D-5).
- **`control.ack { accepted, hadRunningTask }` acknowledges the request, not the stop.** The
  authoritative outcome is the subsequent `turn.canceled`. When `hadRunningTask` is `false`, **none
  follows** and the ack is the whole story (#274 D8).
- **Steer after final-answer commitment is refused and queued**, silently by design. A queued message
  is the expected case, not a symptom.
- **Cancel racing a terminal.** The first terminal wins and is the only one. A cancel arriving after
  it yields `control.ack { hadRunningTask: false }`, and the client **must not synthesise a second
  terminal**.

### A first-party turn can end for reasons the client did not initiate

| Telegram command | Can it end a first-party turn? | What the client sees |
|---|---|---|
| `/cancel` | **No** — two independent guards | nothing |
| `/halt` | **Yes** | `turn.canceled { reason: "unknown" }` |
| `/reset` typed in an idle Telegram chat | **Yes** — it can stop the shared provider process out from under a running first-party turn | a terminal the client did not ask for |

A client must be resilient to a turn ending for no reason it initiated. **This is a property of a
shared session, not a bug to paper over.**

---

## 11. Shared session — stated where a client author will read it

**One agent is one provider process and one model context.**

- Conversation separation on this boundary is **routing, not isolation**. This document does not
  claim model-context isolation between conversations, because there is none.
- **Admission and `MaxQueueDepth` are global, not per-conversation** (#277 D-5). A Telegram burst can
  exhaust the queue and a first-party submission then receives `queue_full`.
- A cross-channel busy agent yields `submission.accepted { disposition: "queued" }`, and **the client
  renders "waiting", never "typing"**. Rendering "typing" would assert that the agent is working on
  *this* submission, when it is working on something else entirely.
- This slice is **owner-only**. It is not multi-human tenancy and must not be presented as such.

---

## 12. Threat and abuse model

| Threat | Mitigation |
|---|---|
| Stolen enrollment code | 256-bit entropy; 15-minute absolute TTL; single use; bound to the one owner principal at issue |
| Replayed enrollment code after registration | Re-presentation window closes on first successful token mint, so a proven-held secret is never re-issued |
| Stolen `deviceSecret` | Server stores only an Argon2id hash with a per-record salt; operator revocation invalidates the record and every token within 30 seconds |
| Stolen access token | 15-minute TTL with absolute expiry stored at issue; revocation effective immediately on HTTPS and within 30 seconds on an open socket |
| Token captured from logs or crash reports | Tokens never appear in a URL — header only (§3.7); logs record presence, never value or prefix |
| Credential-stuffing / brute force against auth routes | `rate_limited` (429) with `Retry-After`; all auth failures indistinguishable, so no oracle to grind against |
| Enumeration of conversations | `conversationId` is server-chosen, opaque and unguessable; another principal's conversation returns `conversation_not_found` |
| Forged events in the durable log | The south `/events:append` endpoint is not served on the north listener (§1) |
| Privilege escalation via caller-supplied identity | `principalId` is never accepted from input on either surface |
| Denial of service against the owner's only device | No unauthenticated revoke route exists (§5.5) |
| Client outrunning the server's buffer | Bounded buffer then `4413`; never a silent drop |
| Auth-store outage treated as a pass | **Fail closed**: an auth lookup that cannot complete is `503`, never success |
| Slow-loris / dead connections holding resources | `ping`/`pong` liveness, 30-second detection, `4408` |

---

## 13. Redaction, retention and observability (D11)

- **No submission text, event text, tool name, principal id, device id, token or enrollment code
  appears in any log line or metric label.**
- Metrics are counters and histograms keyed by **route, status, close code and error code only**.
- Logs record the **presence** of a credential, never its value, and **never a prefix of it**.
- `401` bodies are a fixed constant. Error text never comes from an exception.
- Retention of events is the store's, per #276. **The north boundary adds no second copy and no
  cache that outlives the response.**
- The honest upper bound on idempotency is the GC horizon (#276 §7). Client-facing copy must say so.

---

## 14. Migration and compatibility (D12)

- The client channel gets its **own `channelId`**, which is neither `telegram` nor `relay`, and is
  rejected at registration if it collides (#274 D15).
- **Telegram behaviour does not change in any observable way.** Telegram and relay conversations are
  runtime-owned; their events are counted `not_routed` and are **never deliverable over this
  boundary**.
- Phase-0's `ClientChannel:OwnerPrincipalToken` and `ClientChannel:OwnerUserId` remain **operator
  configuration for the in-process seam**. They are **not** the device credential and **must not be
  reachable from the north boundary**. `PrincipalBinder`'s own documentation says it in terms: *"This
  is a binding, not authentication. A shared operator-set token is not an auth scheme."* Handing it
  to a device would turn a deterministic owner check into a shared password.
- The migration is **additive**: the loopback adapter continues to exist for tests.
- All protocol additions are **additive-minor** (#276 §9). `protocol` stays `fleet.conversation.v1`.

---

## 15. Sequence diagrams

### 15.1 Connect, submit, stream

The client already has an access token from the orchestrator (`POST /api/auth/token`). It opens a conversation with `agent` and `externalRef`, presents the Authorization header on the stream and submits with `submissionId` and `idempotencyKey`. A `turn.started` event can arrive before `submission.accepted`. The client acknowledges delivery with `deliveredSeq`.

```mermaid
sequenceDiagram
    participant C as Client
    participant N as North boundary
    participant S as Store
    participant A as Agent runtime

    C->>N: POST /v1/conversations
    N->>S: open or resume
    S-->>N: conversationId, nextSeq, retainedFloorSeq
    N-->>C: 200 conversationId
    C->>N: GET /v1/conversations/{id}/stream
    N-->>C: hello (nextSeq, retainedFloorSeq, limits)
    C->>N: POST /v1/conversations/{id}/submissions
    N->>S: durable append (TX1a)
    S-->>N: acceptedSeq
    N-->>C: 201 acceptedSeq
    N->>A: dispatch
    A-->>N: turn.started
    N-->>C: event turn.started
    N-->>C: event submission.accepted
    A-->>N: turn.final
    N-->>C: event turn.final
    C->>N: POST /v1/conversations/{id}/cursor
```

### 15.2 Disconnect and resume

If the socket drops mid-turn, back off from one second, doubling up to 30 seconds with full jitter. Read the stored events after the last durable sequence number. Here that number is 40. A gap signals that earlier history expired.

```mermaid
sequenceDiagram
    participant C as Client
    participant N as North boundary
    participant S as Store

    C->>C: Reconnect with backoff
    C->>N: GET /v1/conversations/{id}/events?afterSeq=40
    N->>S: read suffix
    alt history expired beneath the cursor
        S-->>N: floor above cursor
        N-->>C: gap first, then suffix from the floor
    else within retention
        S-->>N: suffix
        N-->>C: events, nextAfterSeq, hasMore
    end
    C->>N: GET /v1/conversations/{id}/stream
    N-->>C: hello (nextSeq, retainedFloorSeq)
    N-->>C: live events resume after the suffix
```

### 15.3 Cancel

For `scope: current`, check `hadRunningTask` in the acknowledgement. If the turn already ended, the acknowledgement reports false and there is no further terminal event.

```mermaid
sequenceDiagram
    participant C as Client
    participant N as North boundary
    participant A as Agent runtime

    C->>N: POST /v1/conversations/{id}:cancel
    N->>A: cancel, userId 0
    N-->>C: event control.ack (accepted, hadRunningTask)
    alt hadRunningTask true
        A-->>N: turn.canceled
        N-->>C: event turn.canceled
    else hadRunningTask false
        C->>C: Stop after acknowledgement
    end
```

### 15.4 Restart recovery

A restart closes in-flight sockets with code `4503`. Reconnect with backoff and pass the last durable sequence number as `afterSeq`. The store assigns sequence numbers at durable append, so the client can recover the missing events before resuming the stream.

```mermaid
sequenceDiagram
    participant C as Client
    participant N as North boundary
    participant S as Store

    C->>C: reconnect with backoff
    C->>N: GET /v1/conversations/{id}/events?afterSeq=…
    N->>S: read suffix
    S-->>N: events stored across restart
    N-->>C: suffix
    C->>N: GET /v1/conversations/{id}/stream
    N-->>C: hello, then live events
```

---

## 16. External dependency failure paths

| Dependency | Used for | Failure path |
|---|---|---|
| TLS terminator | every north request | Unavailable ⇒ the boundary is unreachable. **No plaintext fallback and no `http://` listener.** Documented, not mitigated |
| Conversation store (via the `Fleet.Conversations` module) | open, accept, catch-up, cursor | Unavailable ⇒ **`503` + `Internal`**, no partial success and **no fabricated accept**. Client retries with the same `idempotencyKey` |
| `Fleet.Agent` runtime | dispatch, turns | Unreachable after a durable accept ⇒ the submission stays accepted; the lease expires and the reconciler emits `turn.outcome_unknown { attempt_abandoned }` (#276 §4.7). **The client is never told the turn succeeded** |
| WebSocket connection | live events | Any close ⇒ reconnect and catch up from the cursor. No event is lost, because **delivery is not the durability boundary** |
| Token store | every authenticated request | Unavailable ⇒ **`503`. Fail closed** — an auth lookup that cannot complete is never treated as success |
| Enrollment code store | registration only | Unavailable ⇒ **`503`**. A code is consumed **atomically or not at all**; a partial consume leaving a code both spent and unusable is a defect this document forbids |
| System clock | token expiry, leases, TTLs | Backward jump ⇒ mitigated by **absolute expiry stored at issue time** rather than computed at check time. Forward jump ⇒ early expiry, which **fails closed** and is acceptable |
| Client device secure store | device secret | Lost (reinstall, restore to a new device) ⇒ the device cannot authenticate. Recovery is **revoke-and-re-enroll, never a silent re-issue** |

---

<a id="proposed-amendments-to-274276277"></a>

## 17. Proposed amendments to #274/#276/#277

Recorded here rather than resolved in this document's favour.

### A1 — `ProtocolErrorCode.DeviceLimit`

**Home: `src/Fleet.Protocol/Enums.cs`**, alongside the `IdempotencyConflict` and `InvalidCursor`
members #276 §9 already adds. It lands with the **#276 implementation**, not with this document.

Recording it here rather than quietly using it keeps the enum's append-only rule owned by one issue.
This document ships no `src/` change.

### A2 — Three inherited facts belong in the protocol document

`docs/conversation-protocol.md` does not yet state three facts that a client author reading only it
would get wrong, and all three are already owned by #276 §9:

1. `seq` is allocated at **durable append**, not at publish.
2. `submission.accepted` does **not** necessarily precede `turn.started`.
3. `turn.progress` and `turn.notice` are **prunable**, so their absence is not a gap.

This PR adds them to that document as documentation, under #276's ownership.

### A3 — No tension found requiring a substantive amendment

Writing this document surfaced no case where the network boundary requires a change to durability,
cursors or idempotency semantics. If a future revision appears to, it is filed against #276.

---

## 18. Implementation slices

Each is independently testable, and each acceptance test can be written **before** the code exists.

### Slice 1 — Auth and session

Enrollment, registration, token issue/refresh/revoke, `GET /v1/session`.

- A single enrollment code registers exactly one device; a second attempt with the same code outside
  the recovery window fails as an unknown code.
- Registering a second device while one is active returns `409 device_limit`.
- Re-presenting the same code inside the window returns the same `deviceId` with a rotated secret,
  and the previous secret no longer authenticates.
- The window closes on first successful token mint: a re-presentation after that mint fails.
- Revocation closes an open WebSocket with `4401` within 30 seconds.
- Enrollment failure, unknown device, bad secret, expired token and revoked token produce
  byte-identical `401` responses.
- Every one of those rejections spends the **same** Argon2id evaluation, including the ones where no
  record was found — byte-identical bodies with different elapsed times are still an existence
  oracle for a `deviceId`, an enrollment id or a token id.
- An expired token, an expired unused code and a closed recovery window stay refused across a
  **backward wall-clock step**, and across a restart. Storing an absolute deadline is necessary and
  not sufficient: the deadline is fixed but the value it is compared against is not, so comparison
  runs against a monotonic reading and the record is burned in the store the first time it is seen
  past its deadline.
- A burst of credential attempts is refused with `429 rate_limited` and an integer `Retry-After`
  **before** the request reaches the hasher or takes a store transaction.
- A request with a non-JSON content type, an unsupported `charset` parameter, or no body, is
  `400 unsupported_kind` — a client error, not a `500`. Request bodies are UTF-8; a declared charset
  is either absent or `utf-8`, per RFC 8259 §8.1. **`charset="utf-8"` is accepted**: RFC 9110 §5.6.6
  permits a quoted-string parameter value, so both spellings reach credential validation.
- With the token store unavailable, an authenticated request returns `503` and never succeeds —
  including when the engine itself fails mid-transaction, such as a database out of space. `500` is
  reserved for a fault in the boundary, because §5.2 tells a client the two mean different things.

#### The store this slice ships

The deployable's default store is **file-backed and durable**, with real transactions; device
registrations, enrollment consumption and revocation survive a restart, and the acceptance points
above are asserted against that engine rather than against a substitute.

There is also an **in-process store, which is a test fixture and is restart-unsafe**: it loses every
device registration when the process exits, so the owner would have to re-enroll with a fresh code
after each restart. It must never be what a deployment runs.

**The store path is required and has no default.** It is validated when the application is built, so
a deployment that has not set it fails to start rather than coming up healthy and losing every device
registration at the next restart. That is deliberately a different failure from a store that is
configured and temporarily unreachable, which is the `503` a client retries.

A deployment wanting these records in a networked engine implements `IAuthStore` against it —
tracked as [phleet#294](https://github.com/anurmatov/phleet/issues/294), with the same restart,
concurrency, rollback and revocation acceptance points as the shipped implementation.

### Slice 2 — Conversation open and catch-up

`POST /v1/conversations`, `GET /v1/conversations/{id}/events`.

- All eight resume cases from §7, each as its own test.
- A cursor ahead of the server returns `invalid_cursor` and is not clamped.
- A conversation belonging to another principal returns `conversation_not_found`, byte-identical to
  a conversation that does not exist.
- The same catch-up request issued twice returns identical bodies.
- `limit` above 1000 returns `unsupported_kind` rather than a clamped page.

### Slice 3 — Submissions and commands

Create, steer, cancel, cursor.

- Replay with the same `idempotencyKey` returns the original result and starts no second turn.
- A `202` accept-pending resolves to the same submission when retried with the same key.
- `control.ack { hadRunningTask: false }` is followed by no terminal.
- Steer after final-answer commitment is queued, and the client sees a queued disposition rather
  than an error.
- A cursor write with `readSeq > deliveredSeq` returns `invalid_cursor` and writes nothing.

### Slice 4 — Stream

Upgrade, `hello`, event frames, ping/pong, close codes.

- An event delivered over the stream is **byte-identical** to the same event from catch-up.
- Exceeding the 256-event outbound buffer closes with `4413` and drops nothing.
- A second upgrade for the same conversation and `clientInstanceId` closes the older with `4409`.
- A missing `pong` within 10 seconds closes with `4408`.
- No client→server frame other than `pong` is accepted.

### Slice 4a — The agent-side south adapter

The half that makes the four slices above visible to a user: the agent consumes the per-agent
inbound queue, claims the delivery, runs the turn through the existing runtime seam, appends the
events and commits a terminal. Until it exists the queue has depth and no consumer, and every
submission resolves as `turn.outcome_unknown { attempt_abandoned }` when its lease expires.

- One full round trip: claimed, dispositioned, started, appended, committed — with strictly
  increasing store-assigned `seq` and one identity on every event.
- The same broker message delivered twice yields exactly one turn; the second claim is
  `DuplicateDone`.
- A turn longer than one lease period is not abandoned — heartbeats renew every owned attempt, the
  queued ones included.
- A consumer that stops between turn start and terminal commit leaves exactly one
  `turn.outcome_unknown { attempt_abandoned }`, and the redelivery is a no-op rather than a second
  turn.
- Exactly one `submission.accepted` per submission: the disposition endpoint is its only producer,
  and the runtime's own copy is dropped rather than forwarded.
- Exactly one `submission.text` per submission that carries text, appended by the accept transaction
  at `acceptedSeq` and by nothing else. A cancel carries none. A client that force-quits and catches
  up from its cursor therefore renders its own messages, in the server's order, with no local
  persistence involved (#305).
- With no `Conversations__SouthBaseUrl` the agent registers no consumer, declares nothing, binds
  nothing, and behaves byte-identically to one built before the feature existed. Enabled, it adds
  one more setting — the bearer — and nothing else: the queue segment is the agent's existing
  `Agent:ShortName` and the inbound queue is consumed on the broker connection it already holds.

**Two limitations a client author needs before building against this.**

**Cancel is accepted and not executed.** `POST /v1/conversations/{id}:cancel` still returns `200`,
and the submission still travels the outbox and the queue — but the agent claims it, completes it
with `dropped`, and acknowledges. The client therefore sees `submission.accepted { dropped }` and
**never a `control.ack`**, and a running turn is not stopped. §10's cancel semantics describe the
intended end state, not what this slice does. A cancel affordance must not ship until cancel
execution does; the open store-contract question behind it is that `control.ack` is not one of the
four terminal kinds, so nothing in the current contract closes a cancel submission's attempt.

**`turn.progress` and `turn.notice` are ephemeral and may be pruned.** Their absence at a seq is not
a gap. Every other kind the runtime emits to a client is durable, `protocol.rejected` included.

### Slice 5 — Observability and redaction

- Under a deliberately adversarial payload — text containing token-shaped and path-shaped values —
  no log line or metric label contains submission text, event text, tool name, principal id, device
  id, token or enrollment code.
- A failed auth attempt logs which check failed and never the presented value.

---

## 19. D-coverage

The issue lists ten required decisions; this document has twelve named decision sections. The
mapping is explicit so coverage is checkable rather than asserted, and so the two extra sections are
visibly additions rather than substitutions.

| # | Required decision | Settled in |
|---|---|---|
| 1 | Authentication, credential lifecycle, owner binding | D2 (§3), D3 (§3.7) |
| 2 | Canonical identifiers and who may choose them | D4 (§4) |
| 3 | HTTPS routes, WebSocket schemas, versioning | D5 (§5), D6 (§6), D12 (§14) |
| 4 | Accepted / durable / started / terminal / replayable / unavailable | D8 (§8) |
| 5 | Cursor format and all resume cases | D7 (§7) |
| 6 | Ordering and deduplication across HTTPS and WebSocket | D6 (§6.1) |
| 7 | Restart, network loss, slow clients, backpressure, adapter failure | D9 (§9) |
| 8 | Cancellation/steering races and the terminal-outcome rule | D10 (§10) |
| 9 | Redaction and retention for text, events, logs, metrics | D11 (§13) |
| 10 | Migration from the Phase-0 seam without changing Telegram | D12 (§14) |

The two sections with **no required-decision number** are **D1** (listener separation, §1) and **D3**
(WebSocket credential placement, §3.7). Both exist because a reviewer can otherwise satisfy decisions
1 and 3 with a design that leaks a token or exposes the store API.

---

## 20. Out of scope

Multi-human tenancy and per-principal context isolation; object storage; outbound (agent-produced)
attachments; voice and video as media a model is given (they travel as files); push notifications; browser-client ticket
exchange; approval gates; the `Fleet.Comms` deployment itself; and the #276/#277 implementations
this document depends on but does not perform.
