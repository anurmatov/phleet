# Telegram Integration Internals

## Tool display

- `Agent:ShowStats` controls the stats and expandable tool list on the final reply.
- `Agent:SuppressToolMessages` controls only separate tool messages sent during a turn.
- `TurnRun` builds the footer from tool-use events; Gemini returns usage stats rather than a separate tool list.
- Neither setting disables structured tool progress; Gemini uses the supplied nonblank name or `tool`, never the ACP title.

## Sending files and photos (`send_message`)

The shared `fleet-telegram` `send_message` tool accepts optional `file_url` and `file_type` (`auto`, `photo`, or `document`) to send photos (up to 10 MiB) or documents (up to 50 MiB) fetched from internal MinIO (`Minio:Endpoint`, default `http://fleet-minio:9000`).

- Accepts share store keys (`telegram-media/agent/file.png` or `fleet/telegram-media/agent/file.png`), internal store URLs (`http://fleet-minio:9000/...`), or an optional `Minio:PublicUrl`.
- Arbitrary external URLs, redirects, and path traversal are rejected.
- `fleet/telegram-media` is internal-only (never exposed by nginx) with a 7-day auto-expiry rule.
- Captions up to 1024 characters attach to the photo/document; longer text is sent as a follow-up message.
- Authorization uses the standard `fleet-telegram` `AgentToolAuthorization` grants.
- The legacy agent-local `send_media` tool (`127.0.0.1:8092`) is retired. `local-media` stays a reserved MCP server name: `prepare config` (Codex, Gemini) and `ClaudeExecutor` drop it in any case, and stale `mcp__local-media__send_media` grants do nothing.

For example, an agent with the `mcp__fleet-telegram__send_message` grant can upload a chart using `mc cp /path/to/chart.png fleet/telegram-media/agent1/chart.png`. Pass the resulting key to `send_message` with the destination chat ID.

```json
{"chat_id":"<chat-id>","file_url":"telegram-media/agent1/chart.png","text":"Latest metrics"}
```

In `auto` mode, `.png`, `.jpg`, `.jpeg` and `.webp` files up to 10 MiB go as photos. Other files go as documents.

## Reply metadata

- Task prompts carry `[telegram_message_id: M]` for the current message and `[reply_to_message_id: R]` only for a local Telegram reply (including `/new`, voice, media groups, queue parts, and continuations).
- Replied-to text, caption, and sender are never copied into prompts (including legacy buffer entries and reaction events); external replies and partial quotes produce no reply metadata. `/tts` still reads the replied message for speech synthesis.
- The orchestrator emits `Agent.ReplyLookup` only for bot agents, with precedence `journal_capture_off`, `provider_headers_unsupported`, `tool_not_granted`, then `available`. `PromptBuilder` renders the same pinned block on every provider; headless agents receive no block.
- The explicitly granted `mcp__fleet-journal-files__fetch_attachment` tool runs on `127.0.0.1:8091` only for journal-enabled bot agents (headerless MCP server using `ModelContextProtocol.AspNetCore` `0.8.0-preview.1`). It uses the read-purpose token to fetch only observed files in the current bound human conversation, verifies them into `{AttachmentDir}/journal/`, and returns a private path. See [comms-journal.md](comms-journal.md) and [comms-deployment.md](comms-deployment.md).

## Who wrote a message

A sender whose Telegram user ID the owner linked on the **Users** page is named in the `[channel: …]` header as in chat: `user=… name="…" role=owner|member`. See [Profiles and Telegram](sign-in.md#profiles-and-telegram).

## Image handling

- **Image-only messages** (no caption): `TelegramMessageIntake` passes the photo to `MessageRouter`, which substitutes `TelegramOptions.DefaultImagePrompt` (default `"(image attached — please analyze)"`).
- **Media groups**: `TelegramMessageIntake` buffers photos sharing a `MediaGroupId` via `MediaGroupBuffer` (1500 ms debounce, 10 s hard cap via `MaxGroupBufferMs`).
- **Size limits**: photos over `MaxImageBytes` (default 10 MB) are skipped with a reply warning; groups over `MaxImagesPerGroup` (default 10) drop extra photos with a warning.
- **ClaudeExecutor**: forwards all images as separate content blocks in the multi-modal Claude CLI JSON payload.
- **CodexExecutor**: forwards images with a persisted `FilePath` as `{type:"localImage",path}` entries in `turn/start`. Images without a `FilePath` are skipped with a per-batch warning. PDFs remain hint-only (`[document attachment: path]`).

### Outgoing images

- `[IMAGE:/absolute/path.png]` sends an existing local image on the normal text reply path. Its caption (the adjacent text, up to 1024 characters) is formatted like the reply text: Markdown to Telegram HTML in LegacyHtml and Rich mode, sent as plain text if Telegram refuses the HTML, and unchanged in PlainText mode.
- `[VIDEO:/absolute/path.mp4]` sends a local video (`sendVideo`, streamable) and `[FILE:/absolute/path]` sends any other local file, such as a PDF, as a document (`sendDocument`), through the agent's own bot. Captions work as for `[IMAGE:]`, and image, video and file markers in one reply are sent in order. The file's real path, with every symbolic link resolved, must be inside the agent's working directory or the temp directory, and the file must be 1 byte to 50 MiB (the Bot API upload limit). Anything else, a missing file, or an upload that fails sends only `Video delivery could not be confirmed.` or `File delivery could not be confirmed.`; the path is never shown in the chat or journaled. The file is streamed from disk, and the journal copies it from there. Only a turn's reply reads these two markers; a notice or a command's answer that echoes one sends it as plain text. A reply with a tool footer sends its text first and each file after it, uncaptioned. Web and phone chat replies have these markers removed with their paths.
- `[IMAGE:mcp]` sends the latest MCP image captured in the current turn; `[IMAGE:mcp:N]` selects a 1-based capture index. These markers work with or without the stats/tool footer. Invalid or unavailable references are removed without a send.
- Up to four PNG, JPEG, or WebP images per turn, at most 10 MiB decoded each. Codex uses native MCP results. Claude and Gemini ACP can forward results when the provider exposes inline image blocks (Claude's MCP tool result or ACP's native MCP-shaped `rawOutput`).
- Images require an explicit marker in the answer to a Telegram user. The agent sends bytes from memory to the same Telegram chat, never to the journal or storage. Only ordinary reply text is eligible for journaling. Headless and other non-Telegram replies get neither images nor MCP markers. This does not change what the provider or tool server retains independently.

## Media attachments

Every downloadable Bot API file type is persisted to `TelegramOptions.AttachmentDir`: photo, document, video, video note, audio, voice, animation, and stickers. Non-file events (locations, contacts, polls, venue shares) are not attachments.

- **One pipeline**: `TelegramMediaMapper.TryMap` normalises every non-photo type to a `TelegramMediaFile`, processed by `DocumentDownloadHelper.DownloadMediaAsync` (`MaxDocumentBytes` gate, safe filename, retention). Photos keep `DownloadPhotoAsync` for vision blocks.
- **Forwarded == direct**: mapper ignores forward state.
- **Extensions**: types without filenames (voice `.oga`, video note `.mp4`, sticker `.webp`/`.tgs`/`.webm`) use `DefaultExtension`. `Animation` matches before `Document` because Bot API sets `document` alongside `animation`.
- **Hints**: `[image attachment: ...]` for `.jpg`/`.jpeg`/`.png`; `[document attachment: ...]` for `.pdf`; `[file attachment: ...]` for everything else.
- **Voice and video notes**: both are transcribed through `fleet-whisper` (reusing persisted bytes, downloaded once). Successful transcripts replace text, echo as `🎤 ...`, and set `MessageInputSource.VoiceTranscription`. Failures still deliver the persisted file with `(voice message)` / `(video note)` without the marker. Regular `Video` and `Audio` are not transcribed.
- **Seeing a video**: the agent image ships `ffmpeg` and `ffprobe`; agents can sample frames directly:
  ```bash
  ffmpeg -i in.mp4 -vf fps=1/2 -frames:v 6 /tmp/f_%02d.jpg
  ```
- **Reading a PDF**: the agent image ships Poppler's `pdftotext`, `pdfinfo` and `pdftoppm`, so any provider can read one offline:
  ```bash
  pdfinfo in.pdf; pdftotext -layout in.pdf - | head -200; pdftoppm -r 100 -png -f 1 -l 2 in.pdf /tmp/p
  ```
- **Failures are non-fatal**: persistence disabled, oversize, or download error drops the attachment only; caption/placeholder still reaches the agent and `HasMediaAttachment` stays set so group media is not lost behind the mention gate.
