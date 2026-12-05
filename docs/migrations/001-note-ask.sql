-- Apply explicitly with a migration identity, never from request/startup code.
-- Reapplication of version 1 is a no-op; unknown existing versions fail closed.
-- Grant the runtime identity USAGE on note_ask and SELECT/INSERT/UPDATE/DELETE
-- on document, chunk and progress, plus SELECT on schema_version. No CREATE.
-- Derived plaintext requires the same backup/deletion controls as note content.
-- Requires PostgreSQL 13+ with UTF-8 (NFC lexical normalization). simple search
-- has no stemming; punctuation-sensitive terms use bucket-scoped positional
-- matching, since tsvector does not preserve identifiers such as C++ or .NET.
BEGIN;
SELECT pg_advisory_xact_lock(610017001);
CREATE SCHEMA IF NOT EXISTS note_ask;
DO $migration$
BEGIN
    IF to_regclass('note_ask.schema_version') IS NOT NULL THEN
        IF (SELECT count(*) FROM note_ask.schema_version) <> 1
           OR NOT EXISTS (SELECT 1 FROM note_ask.schema_version WHERE version = 1) THEN
            RAISE EXCEPTION 'Unsupported note_ask schema version';
        END IF;
        RETURN;
    END IF;

    CREATE TABLE note_ask.schema_version (
        version integer PRIMARY KEY CHECK (version > 0),
        applied_at timestamptz NOT NULL DEFAULT now()
    );
    CREATE TABLE note_ask.document (
        bucket_id uuid NOT NULL,
        note_id uuid NOT NULL,
        content_revision text NOT NULL CHECK (char_length(content_revision) BETWEEN 1 AND 256),
        metadata_etag text NOT NULL CHECK (char_length(metadata_etag) BETWEEN 1 AND 512),
        content_hash text NOT NULL CHECK (char_length(content_hash) BETWEEN 1 AND 128),
        content_version uuid NOT NULL,
        title text NOT NULL CHECK (char_length(title) <= 160),
        state text NOT NULL CHECK (state IN ('staged', 'ready', 'pending', 'quarantined', 'tombstoned')),
        indexed_at timestamptz NOT NULL DEFAULT now(),
        index_version integer NOT NULL CHECK (index_version = 1),
        extraction_complete boolean NOT NULL,
        chunk_count integer NOT NULL CHECK (chunk_count BETWEEN 1 AND 2048),
        PRIMARY KEY (bucket_id, note_id),
        UNIQUE (bucket_id, note_id, content_version),
        CHECK (state <> 'ready' OR extraction_complete)
    );
    CREATE TABLE note_ask.chunk (
        bucket_id uuid NOT NULL,
        note_id uuid NOT NULL,
        content_version uuid NOT NULL,
        chunk_index integer NOT NULL CHECK (chunk_index BETWEEN 0 AND 2047),
        plain_text text NOT NULL CHECK (char_length(plain_text) BETWEEN 1 AND 1200),
        search_vector tsvector NOT NULL,
        PRIMARY KEY (bucket_id, note_id, content_version, chunk_index),
        FOREIGN KEY (bucket_id, note_id, content_version)
            REFERENCES note_ask.document (bucket_id, note_id, content_version) ON DELETE CASCADE
    );
    CREATE INDEX chunk_search_vector_gin ON note_ask.chunk USING gin (search_vector);
    CREATE INDEX document_ready_bucket ON note_ask.document (bucket_id, content_version)
        WHERE state = 'ready' AND extraction_complete AND index_version = 1;
    CREATE TABLE note_ask.progress (
        bucket_id uuid PRIMARY KEY,
        cursor text CHECK (char_length(cursor) <= 16384),
        inspected integer NOT NULL CHECK (inspected >= 0),
        excluded integer NOT NULL CHECK (excluded >= 0),
        failed integer NOT NULL CHECK (failed >= 0),
        CHECK (excluded::bigint + failed::bigint <= inspected)
    );
    INSERT INTO note_ask.schema_version (version) VALUES (1);
END
$migration$;
COMMIT;
