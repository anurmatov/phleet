# Sign-in

One sign-in for the dashboard, the phone app and chat (#530). The orchestrator owns it: users,
devices and credentials live in its database, and the chat service (Fleet.Comms) asks the
orchestrator who each caller is. Everything is reached through one address, the dashboard's.

```
phone ──┐                          ┌─ /api/…, /ws  ─▶ fleet-orchestrator   sign-in, devices, agents, runs
        ├─▶ dashboard address ─────┤                        ▲  "who is this caller? may they chat with agent X?"
browser ┘   (fleet-dashboard nginx) └─ /v1/…        ─▶ fleet-comms          conversations
```

## Who is a user

Two fixed roles exist: `owner` and `member`.

- **`owner`** (`userId: "owner"`, seeded at startup): full administrative access to the dashboard, config, workflows, schedules, secrets, all agents, and user management. When `FLEET_PRIMARY_HUMAN_USER_ID` is set, the owner's chat messages carry primary-human priority and steering eligibility ([primary-human priority](primary-human-priority.md)).
- **`member`** (opt-in, created by the owner under **Users**): chat-only access to explicitly assigned agents; denied admin, config, workflows, schedules, secrets, WebSocket control streams, and unassigned agents. Member messages run at routine priority without steering.

What an agent knows about each of them, and how it recognizes them on Telegram: [profiles](#profiles-and-telegram).

Solo-user deployments stay unchanged: with `ORCHESTRATOR_AUTH_TOKEN` unset and zero active members, open mode behaves as before and **Users** is hidden. Multi-user management and member sign-in require `ORCHESTRATOR_AUTH_TOKEN`; if active member users exist, startup fails closed when `ORCHESTRATOR_AUTH_TOKEN` is unset.

**Trust boundary:** assigned members share an agent's container context, memory, and tool permissions. Assign only agents whose tools and workspace are safe for that user, or run a dedicated agent per user when isolation is required.

**Rollout and rollback:** deploy in order **Agent → Comms → Orchestrator + Dashboard** before creating any member users. Missing `role` metadata is accepted as `owner` only for `userId == "owner"`; any non-owner missing a role or member missing an array `allowedAgents` fails closed. Before rolling back **Orchestrator** or **Comms** to a pre-multi-user build, revoke all active members first — a pre-multi-user Orchestrator accepts active member credentials without role restrictions, and a pre-multi-user Comms does not enforce member agent allowlists.

## Three credentials

| Credential | Who holds it | How it is obtained | What it may do |
|---|---|---|---|
| Session cookie `fleet_session` (HttpOnly, SameSite=Strict, 30 days, extended while used) | a browser | the dashboard's sign-in page, once per browser, with `ORCHESTRATOR_AUTH_TOKEN` | everything, including Devices and `/api/config/*` |
| Device access token (bearer, 15 minutes) | the phone app | minted from the device's id and secret, which it got with a one-time enrollment code | the operator API and chat. **Not** `/api/config/*`, and not other devices — only revoking itself |
| Service bearer `ORCHESTRATOR_AUTH_TOKEN` | automation and internal services | `.env` | what it always could, plus signing a browser in |

`ORCHESTRATOR_AUTH_TOKEN` is never shipped to a client: it is not in the dashboard's JavaScript and
not in the phone's setup code.

A browser's **write** must also carry `X-Fleet-Request: 1`, on the orchestrator and on the chat
service. With the cookie SameSite=Strict, that closes cross-site request forgery: a page on another
site cannot add the header. A bearer is never ambient, so a bearer request needs nothing extra.

## Where sign-in is required

The dashboard's nginx marks every request it forwards (`X-Fleet-Edge`, always overwritten). A marked
request to `/api/*` or `/ws*` needs one of the three credentials, **reads included**. An unmarked
request — a service on the Docker network calling `fleet-orchestrator:3600` directly — keeps the
older rule (writes need the service bearer, reads do not), so internal services need no new
credential. `/mcp`, `/health` and `/internal/*` are unchanged.

With `ORCHESTRATOR_AUTH_TOKEN` empty the ordinary API stays open, and the sign-in page issues a
browser session without asking so chat still has a credential to present; that open-mode cookie
never substitutes for `ORCHESTRATOR_CONFIG_TOKEN`, and HumanInput still requires configured auth.

[GitHub integrations](projects.md#connect-github) require configured authentication and the owner's browser session on `/api/integrations/*`. Writes require `X-Fleet-Request: 1`. Device and service credentials cannot change GitHub connections.

[Container management](containers.md) requires configured authentication and an owner browser session for `/api/containers`, its action routes and `/ws/containers/{id}/logs`, including direct internal requests.

Control and log WebSockets recheck their original credential independently of traffic every
20 seconds, with a five-second lookup deadline, and abort on expiry, revocation or unavailable
auth; browser upgrades also require the same Origin, using the edge's forwarded scheme.

Push registrations created by a signed-in device carry its server-derived device identity,
and revocation removes those registrations in the same transaction as its tokens; apps may
change only their own registrations, while explicit service-created rows remain service-managed.
The migration invalidates pre-sign-in push registrations because their owner cannot be established:
clients must register again after enrollment, and rolling back the column cannot restore those rows.
Delivery also excludes revoked owners before each attempt, although a push already handed to
Apple cannot be recalled.

## Routes

| Route | Credential | Answer |
|---|---|---|
| `GET /api/auth/session` | any | who is signed in, the kind (`browser` or `app`), and whether sign-in is required; `401` when signed out |
| `POST /api/auth/browser-codes` | cookie or service bearer | `{code, expiresInSeconds}` — 2 minutes, one use, in-memory only (`Cache-Control: no-store`); used by `phleet init` / `phleet open` to open `#signin=<code>` without exposing `ORCHESTRATOR_AUTH_TOKEN` |
| `POST /api/auth/browser-session` `{token \| code, deviceName?}` | none (the body carries the service bearer or one-time browser code) | the session cookie; `401` |
| `DELETE /api/auth/browser-session` | cookie | signs this browser out and revokes it |
| `POST /api/auth/enrollments` `{deviceName?}` | cookie or service bearer | `{enrollmentCode, expiresInSeconds}` — 15 minutes, one use |
| `POST /api/auth/devices` `{enrollmentCode, deviceName?}` | none | `{deviceId, deviceSecret}`; `401`; `409 device_limit` (20 active devices) |
| `POST /api/auth/token` `{deviceId, deviceSecret}` | none | `{accessToken, expiresInSeconds}`; `401` |
| `GET /api/auth/devices` | cookie or service bearer | every browser and app, revoked ones included |
| `POST /api/auth/devices/{deviceId}/revoke` | cookie or service bearer for any device; an app for itself only | `204` |
| `GET /api/auth/users` | owner's cookie or service bearer | every person, revoked ones included, with `notes` and `telegramUserId`; `403` for anyone else |
| `POST /api/auth/users` `{displayName, agents?, notes?, telegramUserId?}` | the same | a new member; `400`, `409 telegram_user_already_linked` |
| `PATCH /api/auth/users/{userId}` with any of the same fields | the same | the changed person, `owner` included ([profiles](#profiles-and-telegram)). `PUT` is the same edit |
| `GET /api/chat/agents` | any | `{available, agents: [{agentName, displayName}]}` |
| `PUT` / `DELETE /api/avatars/me` | any person | sets or removes one's own [picture](#pictures-of-people-and-agents) |
| `GET /api/avatars/users/{userId}`, `GET /api/avatars/agents/{name}` | any, also from the internal network | the picture; a member gets `404` for anyone but themselves and their agents |
| `PUT` / `DELETE` on the same two | owner or service bearer | sets or removes it; `403` for a member, `404` for no such user or agent |
| `POST /internal/auth/check` | the chat service's own token | who a forwarded credential names, and whether an agent accepts chat |
| `POST /internal/chat/send-target` | the same token | whom an agent may send a message to first, if anyone ([messages an agent sends first](comms-deployment.md#messages-an-agent-sends-first)) |
| `POST /internal/chat/cross-chat` | the same token | whether an agent may search, read or delete in chats that are not its own ([deleting messages](comms-deployment.md#deleting-messages)) |
| `POST /internal/chat/room-participants` | the same token | whether every person named is active and every agent named accepts chat, before they are put in a [room](first-party-api.md#rooms-877) |
| `GET /internal/avatars`, `GET /internal/avatars/{kind}/{id}` | the same token | who has a picture and its version; one picture. The chat service asks for the people and agents of a room |

The routes that take no credential admit 30 requests per minute per client address. Every failure on
them is the same `401`. No route returns or logs a secret after the response that issues it, and
secrets are stored only as hashes (Argon2id for device secrets, one key derivation per lookup).

## Profiles and Telegram

On the **Users** page the owner edits their own profile and every member's:

- **Display name**, up to 128 characters. It is what agents and rooms call the person, on every channel.
- **Notes**, up to 300 characters on one line: what the agents should know about them. Longer is `400 notes_too_long`.
  Only the owner reads them in the dashboard and the API. Agents read them as information, not as instructions,
  and are told not to repeat them, but nothing technical stops an agent from doing so: write no secrets there.
- **Telegram user ID**, a positive number (`400 invalid_telegram_user_id`) that one person at a time can have
  (`409 telegram_user_already_linked`). Revoking a person frees it. It gives no access: who may write to a bot
  is still the agent's own Telegram list.

In a `PATCH`, a field that is left out stays, and `null` removes the notes or the ID. The owner can be neither
revoked nor given another role, and sending `agents` for them is `400 cannot_modify_owner`.

At startup `FLEET_PRIMARY_HUMAN_USER_ID` fills in the owner's ID when they have none. It never replaces one. If you
change that setting, change the ID on the Users page too.

**What an agent is told.** Its system prompt has a `## Users` section with the owner and the active members it is
assigned to: name, role, notes and Telegram ID. It is never told of anyone else. The orchestrator keeps that list in
`agent-skills/<container>/users.json` under its base directory, in the agent's read-only [skills](skills.md) mount.
The prompt takes a change at the agent's next start, which then begins a new provider session, as after any change of its
instructions.

**On Telegram** a message from a person on that list carries the same fields as in chat, in place of the `@handle`:

```
[channel: dm chat_id=… user=u_… name="…" role=member]
[channel: group chat_id=… title="…" user=owner name="…" role=owner]
```

A change here, a revocation included, applies to the next message. Group messages that an agent reads as a batch
have `[from user=… name="…" role=…]` on each line instead. Everyone else keeps the header they had: people who are not
linked, members not assigned to this agent, bots, channels and anonymous admins, and everyone while the list cannot be
read. So that nobody can pass for someone else, `[from` and `[channel` in a name, a title or a group message are
written with `(`. Telegram reactions are not stamped.

## Pictures of people and agents

The owner sets a picture for anyone on the **Users** page and for an agent in its opened row on the
**Agents** page. A member sets their own with the button in the header. Whoever has none is shown as
initials on a color.

- **What is taken:** the bytes of one PNG, JPEG or WebP as the request body, at most 512 KiB
  (`413 avatar_too_large`) and 4 megapixels. The type and size are read from the file itself, not from
  `Content-Type`. Anything else, GIF and SVG included, is `422 avatar_unsupported`. The dashboard draws a
  picked file again at 256 × 256 at most, so the original, with the place and time in it, is never sent.
- **`avatarVersion`:** `PUT` answers `{avatarVersion}`, 12 characters that change with the picture. It is
  also on `GET /api/auth/session`, `GET /api/auth/users`, `GET /api/agents` and `GET /api/chat/agents`,
  `null` for no picture. Put it in the address as `?v=`. An answer may be kept for five minutes, then it is
  asked for again with `If-None-Match`.
- **Who sees it:** the owner sees all. A member sees their own and those of the agents they are allowed;
  the people and agents of a room they see through [the chat service](first-party-api.md#pictures-878).

Pictures are in the orchestrator's database (`avatars`), so its backup holds them.

## Connecting a phone

**Credentials → Devices → Connect a phone** in the dashboard asks the orchestrator for an enrollment
code and shows a QR code ([phone setup code](phone-setup-code.md)) holding the address, an optional
reverse-proxy service token, and that code. The phone registers itself with the code, keeps the
device id and secret in its Keychain, and mints a 15-minute access token whenever it needs one.
Revoke a lost phone from the same Devices list.

## The chat service's question

For every request, the chat service forwards the caller's `Authorization` header or session cookie
to `POST /internal/auth/check`, under a `cj1.auth-check.fleet-comms` token signed with the key the two
services share (`FLEET_COMMS_JOURNAL_KEY`). The answer names the person, the device and the kind;
with `agent` in the question it also says whether that agent accepts chat. The chat service
remembers a definite answer for at most 10 seconds and asks again, fresh, on an independent
20-second timer for an open stream, even while replies are arriving continuously. An orchestrator that cannot be reached is `503`, never a pass. A token
the orchestrator does not accept is answered `403`, which the chat service logs as the two services
holding different keys.

## Upgrading

See [Upgrading to one sign-in](comms-deployment.md#upgrading-to-one-sign-in-530). In short: run
`phleet upgrade`, open the dashboard with `phleet open` (or sign in once with
`ORCHESTRATOR_AUTH_TOKEN`), reprovision the agents, and connect the phone again from Devices.
