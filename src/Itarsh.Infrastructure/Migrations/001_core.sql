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
