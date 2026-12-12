-- The rows of the user datastores (`Stdlib.DB`). One row per (datastore, key), the value as JSON,
-- with the hash of the type it was written as. A datastore is named by its row type's full name.
--
-- Data, not code: survives a purge, and is not part of a seed.
CREATE TABLE IF NOT EXISTS user_rows (
  db TEXT NOT NULL,
  key TEXT NOT NULL,
  data TEXT NOT NULL,
  type_hash TEXT NOT NULL,
  updated_at TEXT NOT NULL DEFAULT (datetime('now')),
  PRIMARY KEY (db, key)
) WITHOUT ROWID;
