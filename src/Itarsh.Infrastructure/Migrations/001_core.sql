CREATE TABLE IF NOT EXISTS app_meta (
    key   TEXT NOT NULL PRIMARY KEY,
    value TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS roots (
    id                 TEXT    NOT NULL PRIMARY KEY,
    path               TEXT    NOT NULL,
    path_folded        TEXT    NOT NULL,
    volume_id          TEXT    NULL,
    is_available       INTEGER NOT NULL DEFAULT 1,
    created_utc        TEXT    NOT NULL,
    last_scan_utc      TEXT    NULL,
    last_full_scan_utc TEXT    NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_roots_path_folded ON roots (path_folded);

CREATE TABLE IF NOT EXISTS files (
    id                    TEXT    NOT NULL PRIMARY KEY,
    root_id               TEXT    NOT NULL REFERENCES roots (id) ON DELETE CASCADE,
    relative_path         TEXT    NOT NULL,
    relative_path_folded  TEXT    NOT NULL,
    name                  TEXT    NOT NULL,
    name_folded           TEXT    NOT NULL,
    extension             TEXT    NOT NULL,
    size_bytes            INTEGER NOT NULL,
    created_utc           TEXT    NOT NULL,
    modified_utc          TEXT    NOT NULL,
    observed_utc          TEXT    NOT NULL,
    content_version       INTEGER NOT NULL DEFAULT 0,
    identity              TEXT    NULL,
    state                 TEXT    NOT NULL DEFAULT 'present'
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_files_root_path ON files (root_id, relative_path_folded);
CREATE INDEX IF NOT EXISTS ix_files_name_folded ON files (name_folded);
CREATE INDEX IF NOT EXISTS ix_files_extension ON files (extension);
CREATE INDEX IF NOT EXISTS ix_files_modified ON files (modified_utc);
CREATE INDEX IF NOT EXISTS ix_files_root_state ON files (root_id, state);
CREATE INDEX IF NOT EXISTS ix_files_identity ON files (root_id, identity);
