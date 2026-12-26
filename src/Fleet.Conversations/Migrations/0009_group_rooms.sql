-- Rooms: one conversation with several people and several agents (#877).
--
-- A room is a row of `conversations`, so its log, catch-up, search, attachments, cursors and
-- retention are the ones that exist. Its principal_id is the literal 'room', its agent_name is
-- empty and its external_ref is its own id, so it can meet no direct conversation in
-- ux_conv_identity. Who is in it is the two tables below.
--
-- Every row that exists before this migration is a direct conversation, which is what the defaults
-- say, and nothing about those rows changes.

ALTER TABLE conversations
  ADD COLUMN kind ENUM('direct','room') NOT NULL DEFAULT 'direct',
  ADD COLUMN title VARCHAR(120) NULL;

-- principal_id is ascii_bin here: a principal id is compared byte for byte everywhere else, and
-- this comparison alone decides who reads a room.
CREATE TABLE conversation_members (
  conversation_id CHAR(26) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  principal_id    VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  muted           TINYINT(1) NOT NULL DEFAULT 0,
  joined_at       DATETIME(6) NOT NULL DEFAULT (UTC_TIMESTAMP(6)),
  PRIMARY KEY (conversation_id, principal_id),
  KEY ix_member_principal (principal_id, conversation_id),
  CONSTRAINT fk_member_conv FOREIGN KEY (conversation_id) REFERENCES conversations (id)
) ENGINE=InnoDB;

-- The append fence is per agent. Each agent process counts its own ordinals under its own epoch,
-- so two agents sharing the pair on `conversations` would refuse each other's events.
CREATE TABLE conversation_agents (
  conversation_id CHAR(26) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  agent_name      VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  appender_epoch  CHAR(26) CHARACTER SET ascii COLLATE ascii_bin NULL,
  last_ordinal    BIGINT UNSIGNED NOT NULL DEFAULT 0,
  added_at        DATETIME(6) NOT NULL DEFAULT (UTC_TIMESTAMP(6)),
  PRIMARY KEY (conversation_id, agent_name),
  CONSTRAINT fk_room_agent_conv FOREIGN KEY (conversation_id) REFERENCES conversations (id)
) ENGINE=InnoDB;

-- What a person sent, by the ids THEIR client chose. A room message can reach no agent, or several,
-- so it is not a `submissions` row; and two people may choose the same ids, so the keys start with
-- who sent it. The rows it is sent to agents as carry ids the service makes up.
CREATE TABLE room_messages (
  conversation_id        CHAR(26) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  principal_id           VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  external_submission_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  idempotency_key        VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NULL,
  payload_fingerprint    CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  accepted_seq           BIGINT UNSIGNED NOT NULL,
  created_at             DATETIME(6) NOT NULL DEFAULT (UTC_TIMESTAMP(6)),
  PRIMARY KEY (conversation_id, principal_id, external_submission_id),
  UNIQUE KEY ux_room_message_idem (conversation_id, principal_id, idempotency_key),
  CONSTRAINT fk_room_message_conv FOREIGN KEY (conversation_id) REFERENCES conversations (id)
) ENGINE=InnoDB;

-- Who said it. NULL in a direct conversation, whose two sides are known.
ALTER TABLE conversation_events
  ADD COLUMN actor_kind ENUM('user','agent') NULL,
  ADD COLUMN actor_id   VARCHAR(128) NULL,
  ADD COLUMN actor_name VARCHAR(128) NULL;

-- Which of the room's agents a submission is for, and who wrote it. ux_sub_idem and ux_sub_extref
-- stay as they are.
ALTER TABLE submissions
  ADD COLUMN target_agent        VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT '',
  ADD COLUMN author_principal_id VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL;

-- NULL: the conversation's own agent, as before.
ALTER TABLE command_outbox
  ADD COLUMN target_agent VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NULL;
