-- Who put an attachment's bytes here (#847).
--
-- Until now every row was a client upload, bound by a submission. An agent's reply files are rows
-- too, bound by the turn's terminal commit. The two binds must never take each other's rows: a
-- submission naming a sealed agent row, or a commit naming a client upload, binds nothing.
--
-- Rows that exist before this migration are client uploads, which is what the default says.

ALTER TABLE conversation_attachments
  ADD COLUMN origin ENUM('client','agent') NOT NULL DEFAULT 'client' AFTER conversation_id;
