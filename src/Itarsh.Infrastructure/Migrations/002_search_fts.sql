-- Índice trigram para búsquedas por fragmento de nombre o ruta.
-- Es opcional: si el SQLite en uso no incluye FTS5 con trigram, la migración
-- se omite y la búsqueda cae a LIKE sobre las columnas plegadas.

CREATE VIRTUAL TABLE files_fts USING fts5 (
    name_folded,
    path_folded,
    tokenize = 'trigram'
);

CREATE TRIGGER files_fts_ai AFTER INSERT ON files
BEGIN
    INSERT INTO files_fts (rowid, name_folded, path_folded)
    VALUES (new.rowid, new.name_folded, new.relative_path_folded);
END;

CREATE TRIGGER files_fts_ad AFTER DELETE ON files
BEGIN
    DELETE FROM files_fts WHERE rowid = old.rowid;
END;

CREATE TRIGGER files_fts_au AFTER UPDATE OF name_folded, relative_path_folded ON files
BEGIN
    UPDATE files_fts
       SET name_folded = new.name_folded,
           path_folded  = new.relative_path_folded
     WHERE rowid = old.rowid;
END;

INSERT OR REPLACE INTO app_meta (key, value) VALUES ('fts5_trigram', '1');

-- Migración de una base existente: indexar lo ya catalogado.
INSERT INTO files_fts (rowid, name_folded, path_folded)
SELECT rowid, name_folded, relative_path_folded
  FROM files;
