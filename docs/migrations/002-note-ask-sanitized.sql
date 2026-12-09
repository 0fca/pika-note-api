-- REQUIRED manual migration for sanitized indexing. Never run from request/startup.
-- No canonical note content is removed. Old derived plaintext and WAL/backups
-- are not securely erased by this transaction: protect historical artifacts.
BEGIN;
SELECT pg_advisory_xact_lock(610017001);
DO $migration$
BEGIN
    IF to_regclass('note_ask.schema_version') IS NULL OR
       (SELECT count(*) FROM note_ask.schema_version) <> 1 OR
       NOT EXISTS (SELECT 1 FROM note_ask.schema_version WHERE version IN (1, 2)) THEN
        RAISE EXCEPTION 'Unsupported NoteAsk migration source';
    END IF;
END
$migration$;
DELETE FROM note_ask.document;
DELETE FROM note_ask.progress;
ALTER TABLE note_ask.document DROP CONSTRAINT IF EXISTS document_index_version_check;
ALTER TABLE note_ask.document ADD CONSTRAINT document_index_version_check
    CHECK (index_version = 2);
DROP INDEX IF EXISTS note_ask.document_ready_bucket;
CREATE INDEX document_ready_bucket ON note_ask.document (bucket_id, content_version)
    WHERE state = 'ready' AND extraction_complete AND index_version = 2;
UPDATE note_ask.schema_version SET version = 2 WHERE version IN (1, 2);
COMMIT;
