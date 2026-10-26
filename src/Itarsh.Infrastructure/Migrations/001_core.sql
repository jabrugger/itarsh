CREATE TABLE IF NOT EXISTS app_meta (
    key   TEXT NOT NULL PRIMARY KEY,
    value TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS roots (
    id                 BLOB    NOT NULL PRIMARY KEY,
    path               TEXT    NOT NULL,
    path_key           TEXT    NOT NULL,
    volume_id          TEXT    NULL,
    is_available       INTEGER NOT NULL DEFAULT 1,
    created_utc        INTEGER NOT NULL,
    last_scan_utc      INTEGER NULL,
    last_full_scan_utc INTEGER NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_roots_path_key ON roots (path_key);

CREATE TABLE IF NOT EXISTS files (
    seq                  INTEGER NOT NULL PRIMARY KEY,
    id                   BLOB    NOT NULL UNIQUE,
    root_id              BLOB    NOT NULL REFERENCES roots (id) ON DELETE CASCADE,
    relative_path        TEXT    NOT NULL,
    relative_path_folded TEXT    NOT NULL,
    relative_path_key    TEXT    NOT NULL,
    name                 TEXT    NOT NULL,
    name_folded          TEXT    NOT NULL,
    extension            TEXT    NOT NULL,
    size_bytes           INTEGER NOT NULL,
    created_utc          INTEGER NOT NULL,
    modified_utc         INTEGER NOT NULL,
    observed_utc         INTEGER NOT NULL,
    content_version      INTEGER NOT NULL DEFAULT 0,
    identity             TEXT    NULL,
    state                TEXT    NOT NULL DEFAULT 'present'
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_files_root_path_key ON files (root_id, relative_path_key);
CREATE INDEX IF NOT EXISTS ix_files_name_id ON files (name_folded, id);
CREATE INDEX IF NOT EXISTS ix_files_extension ON files (extension);
CREATE INDEX IF NOT EXISTS ix_files_modified ON files (modified_utc);
CREATE INDEX IF NOT EXISTS ix_files_root_state ON files (root_id, state);
CREATE INDEX IF NOT EXISTS ix_files_identity ON files (root_id, identity);

CREATE TABLE IF NOT EXISTS root_exclusions (
    root_id            BLOB NOT NULL REFERENCES roots (id) ON DELETE CASCADE,
    relative_path      TEXT NOT NULL,
    relative_path_key  TEXT NOT NULL,
    PRIMARY KEY (root_id, relative_path_key)
);

-- FTS con contenido externo: el índice no duplica nombre ni ruta.
CREATE VIRTUAL TABLE files_fts USING fts5 (
    name_folded,
    relative_path_folded,
    content = 'files',
    content_rowid = 'seq',
    tokenize = 'trigram'
);

CREATE TRIGGER files_fts_ai AFTER INSERT ON files
BEGIN
    INSERT INTO files_fts (rowid, name_folded, relative_path_folded)
    VALUES (new.seq, new.name_folded, new.relative_path_folded);
END;

CREATE TRIGGER files_fts_ad AFTER DELETE ON files
BEGIN
    INSERT INTO files_fts (files_fts, rowid, name_folded, relative_path_folded)
    VALUES ('delete', old.seq, old.name_folded, old.relative_path_folded);
END;

CREATE TRIGGER files_fts_au AFTER UPDATE OF name_folded, relative_path_folded ON files
BEGIN
    INSERT INTO files_fts (files_fts, rowid, name_folded, relative_path_folded)
    VALUES ('delete', old.seq, old.name_folded, old.relative_path_folded);

    INSERT INTO files_fts (rowid, name_folded, relative_path_folded)
    VALUES (new.seq, new.name_folded, new.relative_path_folded);
END;

INSERT INTO app_meta (key, value) VALUES ('fts5_trigram', '1');

-- Contenido extraído. Un documento lógico por archivo; el texto se guarda
-- comprimido con Brotli y FTS5 lo lee a través de una vista externa.
CREATE TABLE IF NOT EXISTS file_content (
    document_seq      INTEGER NOT NULL PRIMARY KEY,
    file_id           BLOB    NOT NULL UNIQUE REFERENCES files (id) ON DELETE CASCADE,
    content_version   INTEGER NOT NULL,
    extractor_version INTEGER NOT NULL,
    storage_version   INTEGER NOT NULL,
    codec             TEXT    NOT NULL,
    state             TEXT    NOT NULL,
    text_blob         BLOB    NULL,
    text_bytes        INTEGER NOT NULL DEFAULT 0,
    page_count        INTEGER NOT NULL DEFAULT 0,
    reason            TEXT    NULL,
    indexed_utc       INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_file_content_state ON file_content (state);
CREATE INDEX IF NOT EXISTS ix_file_content_version ON file_content (file_id, content_version);

CREATE VIEW IF NOT EXISTS content_text AS
SELECT document_seq, itarsh_inflate_brotli(text_blob) AS text
  FROM file_content
 WHERE state = 'processed' AND text_blob IS NOT NULL;

CREATE VIRTUAL TABLE IF NOT EXISTS content_fts USING fts5 (
    text,
    content = 'content_text',
    content_rowid = 'document_seq',
    tokenize = 'unicode61 remove_diacritics 2',
    detail = full,
    columnsize = 1
);

CREATE TRIGGER IF NOT EXISTS file_content_fts_ai
AFTER INSERT ON file_content
WHEN new.state = 'processed'
BEGIN
    INSERT INTO content_fts (rowid, text)
    SELECT document_seq, text FROM content_text WHERE document_seq = new.document_seq;
END;

CREATE TRIGGER IF NOT EXISTS file_content_fts_bd
BEFORE DELETE ON file_content
WHEN old.state = 'processed'
BEGIN
    INSERT INTO content_fts (content_fts, rowid, text)
    SELECT 'delete', document_seq, text FROM content_text WHERE document_seq = old.document_seq;
END;

CREATE TRIGGER IF NOT EXISTS file_content_fts_bu
BEFORE UPDATE OF text_blob, state ON file_content
WHEN old.state = 'processed'
BEGIN
    INSERT INTO content_fts (content_fts, rowid, text)
    SELECT 'delete', document_seq, text FROM content_text WHERE document_seq = old.document_seq;
END;

CREATE TRIGGER IF NOT EXISTS file_content_fts_au
AFTER UPDATE OF text_blob, state ON file_content
WHEN new.state = 'processed'
BEGIN
    INSERT INTO content_fts (rowid, text)
    SELECT document_seq, text FROM content_text WHERE document_seq = new.document_seq;
END;

CREATE TABLE IF NOT EXISTS content_queue (
    file_id           BLOB    NOT NULL REFERENCES files (id) ON DELETE CASCADE,
    content_version   INTEGER NOT NULL,
    extractor_version INTEGER NOT NULL,
    state             TEXT    NOT NULL,
    attempts          INTEGER NOT NULL DEFAULT 0,
    available_utc     INTEGER NOT NULL,
    reason            TEXT    NULL,
    created_utc       INTEGER NOT NULL,
    updated_utc       INTEGER NOT NULL,
    PRIMARY KEY (file_id, content_version, extractor_version)
);

CREATE INDEX IF NOT EXISTS ix_content_queue_state ON content_queue (state, available_utc);
CREATE INDEX IF NOT EXISTS ix_content_queue_file ON content_queue (file_id);

INSERT INTO app_meta (key, value) VALUES ('content_index_version', '1');
