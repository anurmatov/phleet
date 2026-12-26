-- Emoji reactions on messages (#878).
--
-- One row per message, per person or agent, per emoji: the reactions as they are now. What changed
-- and when is a `reaction.updated` event in `conversation_events`, written in the same transaction,
-- so a client that follows the log never needs to read this table and one that opens a page of old
-- messages reads it once.
--
-- The rows go with the message they are on: the garbage collector deletes both in one transaction.
--
-- emoji is compared by code point (utf8mb4_0900_bin): the default collation gives many emojis, and
-- every skin tone of one, the same weight.

CREATE TABLE conversation_reactions (
  conversation_id CHAR(26) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  target_event_id CHAR(26) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  actor_kind      ENUM('user','agent') NOT NULL,
  actor_id        VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  actor_name      VARCHAR(128) NOT NULL,
  emoji           VARCHAR(32) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin NOT NULL,
  created_at      DATETIME(6) NOT NULL DEFAULT (UTC_TIMESTAMP(6)),
  PRIMARY KEY (conversation_id, target_event_id, actor_kind, actor_id, emoji),
  KEY ix_react_conv_target (conversation_id, target_event_id),
  CONSTRAINT fk_reaction_conv FOREIGN KEY (conversation_id) REFERENCES conversations (id)
) ENGINE=InnoDB;
