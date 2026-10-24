DROP INDEX IF EXISTS ix_files_name_folded;
CREATE INDEX IF NOT EXISTS ix_files_name_id ON files (name_folded, id);
