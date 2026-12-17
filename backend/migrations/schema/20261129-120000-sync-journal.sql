-- The sync journal (`LibDB.SyncStore`): a record of every change to the op log, the commits, the
-- branch registry and the conflict records' status, so a removal or a resolution travels to
-- another store instead of being undone by it.
--
-- Filled by the triggers below, never by the code that makes the change, so a discard, a merge's
-- move, an archive and the draft refresh's delete-and-reinsert are all caught without touching
-- them. Each entry says what one row is NOW: `op` (the op is on this branch, in this commit),
-- `op-gone` (it is no longer on this branch), `commit` (this commit is in this branch's history),
-- `branch` (this branch has this name and these marks), `conflict` (the conflict record `op`
-- names has status `name`, settled by `commit_hash`) or `blob` (the blob `op` names is here). `key`
-- names the row, and the latest entry for a key wins.
--
-- `id` is random, so an entry keeps its identity as it travels and a store holds each one once.
-- `at` is milliseconds, and never less than one past the newest entry the store holds, its own or
-- one that arrived: an entry made here after an import sorts after everything imported. Ties are
-- broken by `id`, so every store orders the same entries the same way. `seq` is this store's own
-- order, and never reused, through a purge or a trim too: another store's cursor into this journal
-- stays a point in it.
--
-- `came_from` is '' for an entry this store made, and otherwise the `instance.id` of the store it
-- arrived from: what is never sent back to where it came from, and whose drafts a hub keeps from
-- other people.
--
-- Canonical, like the log it describes: not a projection, and a schema change keeps it. A purge and
-- a seed export empty it. A new table, so an existing store gets it from this file at startup; the
-- triggers run in the pass after the release steps.
CREATE TABLE IF NOT EXISTS sync_journal (
  seq INTEGER PRIMARY KEY AUTOINCREMENT,
  id TEXT NOT NULL UNIQUE,
  at INTEGER NOT NULL,
  kind TEXT NOT NULL,
  key TEXT NOT NULL,
  branch TEXT NOT NULL,
  op TEXT NOT NULL DEFAULT '',
  commit_hash TEXT NULL,
  name TEXT NULL,
  merged_at TEXT NULL,
  archived_at TEXT NULL,
  came_from TEXT NOT NULL DEFAULT ''
);

-- Holds a row only inside an import's transaction, while it applies entries that arrived with
-- their own ids. The triggers stay quiet then, so an imported change is not journalled again.
CREATE TABLE IF NOT EXISTS sync_replaying (
  held INTEGER PRIMARY KEY
);

-- Whose branch it is, as the hub names the person; '' for this store's own. Two people's
-- branches of one name stay two branches: `alice/feature` names the other one.
ALTER TABLE branches ADD COLUMN owner TEXT NOT NULL DEFAULT '';

-- Whose an op or a commit is (`key` is the op's id, or `commit <hash>`): the person whose store
-- first pushed it to a hub, as the hub names them. Nothing for this store's own work.
CREATE TABLE IF NOT EXISTS sync_authors (
  key TEXT PRIMARY KEY,
  person TEXT NOT NULL
);

-- Ops that arrived before the content they need: a name bound to a definition that hasn't come
-- yet, or a definition calling one. Held in the log, unfolded, until it comes; the fold of the
-- next arrival takes them. `seq` is the op's row in `package_ops`.
CREATE TABLE IF NOT EXISTS sync_waiting (
  seq INTEGER PRIMARY KEY
);

CREATE INDEX IF NOT EXISTS idx_sync_journal_at ON sync_journal(at);
CREATE INDEX IF NOT EXISTS idx_sync_journal_key ON sync_journal(key, at);

CREATE TRIGGER IF NOT EXISTS sync_journal_op_added AFTER INSERT ON package_ops
WHEN NOT EXISTS (SELECT 1 FROM sync_replaying)
BEGIN
  INSERT INTO sync_journal (id, at, kind, key, branch, op, commit_hash)
  VALUES (
    lower(hex(randomblob(16))),
    MAX(CAST((julianday('now') - 2440587.5) * 86400000 AS INTEGER),
        COALESCE((SELECT MAX(at) FROM sync_journal), 0) + 1),
    'op', 'op ' || NEW.branch_id || ' ' || NEW.id, NEW.branch_id, NEW.id, NEW.commit_hash);
END;

-- A merge moves a row to the parent: gone from one branch, on the other. A commit moves it out of
-- the draft.
CREATE TRIGGER IF NOT EXISTS sync_journal_op_changed
AFTER UPDATE OF branch_id, commit_hash ON package_ops
WHEN (OLD.branch_id IS NOT NEW.branch_id OR OLD.commit_hash IS NOT NEW.commit_hash)
  AND NOT EXISTS (SELECT 1 FROM sync_replaying)
BEGIN
  INSERT INTO sync_journal (id, at, kind, key, branch, op, commit_hash)
  SELECT
    lower(hex(randomblob(16))),
    MAX(CAST((julianday('now') - 2440587.5) * 86400000 AS INTEGER),
        COALESCE((SELECT MAX(at) FROM sync_journal), 0) + 1),
    'op-gone', 'op ' || OLD.branch_id || ' ' || OLD.id, OLD.branch_id, OLD.id, OLD.commit_hash
  WHERE OLD.branch_id IS NOT NEW.branch_id;
  INSERT INTO sync_journal (id, at, kind, key, branch, op, commit_hash)
  VALUES (
    lower(hex(randomblob(16))),
    MAX(CAST((julianday('now') - 2440587.5) * 86400000 AS INTEGER),
        COALESCE((SELECT MAX(at) FROM sync_journal), 0) + 1),
    'op', 'op ' || NEW.branch_id || ' ' || NEW.id, NEW.branch_id, NEW.id, NEW.commit_hash);
END;

CREATE TRIGGER IF NOT EXISTS sync_journal_op_gone AFTER DELETE ON package_ops
WHEN NOT EXISTS (SELECT 1 FROM sync_replaying)
BEGIN
  INSERT INTO sync_journal (id, at, kind, key, branch, op, commit_hash)
  VALUES (
    lower(hex(randomblob(16))),
    MAX(CAST((julianday('now') - 2440587.5) * 86400000 AS INTEGER),
        COALESCE((SELECT MAX(at) FROM sync_journal), 0) + 1),
    'op-gone', 'op ' || OLD.branch_id || ' ' || OLD.id, OLD.branch_id, OLD.id, OLD.commit_hash);
END;

CREATE TRIGGER IF NOT EXISTS sync_journal_commit_added AFTER INSERT ON commits
WHEN NOT EXISTS (SELECT 1 FROM sync_replaying)
BEGIN
  INSERT INTO sync_journal (id, at, kind, key, branch, commit_hash)
  VALUES (
    lower(hex(randomblob(16))),
    MAX(CAST((julianday('now') - 2440587.5) * 86400000 AS INTEGER),
        COALESCE((SELECT MAX(at) FROM sync_journal), 0) + 1),
    'commit', 'commit ' || NEW.hash, NEW.branch_id, NEW.hash);
END;

-- A merge moves the branch's commits to the parent.
CREATE TRIGGER IF NOT EXISTS sync_journal_commit_moved AFTER UPDATE OF branch_id ON commits
WHEN OLD.branch_id IS NOT NEW.branch_id AND NOT EXISTS (SELECT 1 FROM sync_replaying)
BEGIN
  INSERT INTO sync_journal (id, at, kind, key, branch, commit_hash)
  VALUES (
    lower(hex(randomblob(16))),
    MAX(CAST((julianday('now') - 2440587.5) * 86400000 AS INTEGER),
        COALESCE((SELECT MAX(at) FROM sync_journal), 0) + 1),
    'commit', 'commit ' || NEW.hash, NEW.branch_id, NEW.hash);
END;

CREATE TRIGGER IF NOT EXISTS sync_journal_branch_added AFTER INSERT ON branches
WHEN NOT EXISTS (SELECT 1 FROM sync_replaying)
BEGIN
  INSERT INTO sync_journal (id, at, kind, key, branch, name, merged_at, archived_at)
  VALUES (
    lower(hex(randomblob(16))),
    MAX(CAST((julianday('now') - 2440587.5) * 86400000 AS INTEGER),
        COALESCE((SELECT MAX(at) FROM sync_journal), 0) + 1),
    'branch', 'branch ' || NEW.id, NEW.id, NEW.name, NEW.merged_at, NEW.archived_at);
END;

-- A rename, a merge or an archive.
CREATE TRIGGER IF NOT EXISTS sync_journal_branch_changed
AFTER UPDATE OF name, merged_at, archived_at ON branches
WHEN (OLD.name IS NOT NEW.name OR OLD.merged_at IS NOT NEW.merged_at
      OR OLD.archived_at IS NOT NEW.archived_at)
  AND NOT EXISTS (SELECT 1 FROM sync_replaying)
BEGIN
  INSERT INTO sync_journal (id, at, kind, key, branch, name, merged_at, archived_at)
  VALUES (
    lower(hex(randomblob(16))),
    MAX(CAST((julianday('now') - 2440587.5) * 86400000 AS INTEGER),
        COALESCE((SELECT MAX(at) FROM sync_journal), 0) + 1),
    'branch', 'branch ' || NEW.id, NEW.id, NEW.name, NEW.merged_at, NEW.archived_at);
END;

-- A conflict settled here (acked, overridden, superseded), so the same record settles everywhere.
-- Recording one travels as nothing: every store finds the divergence for itself, under one id.
CREATE TRIGGER IF NOT EXISTS sync_journal_conflict_settled AFTER UPDATE OF status ON conflicts
WHEN OLD.status IS NOT NEW.status AND NOT EXISTS (SELECT 1 FROM sync_replaying)
BEGIN
  INSERT INTO sync_journal (id, at, kind, key, branch, op, commit_hash, name)
  VALUES (
    lower(hex(randomblob(16))),
    MAX(CAST((julianday('now') - 2440587.5) * 86400000 AS INTEGER),
        COALESCE((SELECT MAX(at) FROM sync_journal), 0) + 1),
    'conflict', 'conflict ' || NEW.id, NEW.branch_id, NEW.id, NEW.resolved_by, NEW.status);
END;

-- A blob added here. A sweep that drops it is local and travels as nothing; adding it again is a
-- new entry.
CREATE TRIGGER IF NOT EXISTS sync_journal_blob_added AFTER INSERT ON package_blobs
WHEN NOT EXISTS (SELECT 1 FROM sync_replaying)
BEGIN
  INSERT INTO sync_journal (id, at, kind, key, branch, op)
  VALUES (
    lower(hex(randomblob(16))),
    MAX(CAST((julianday('now') - 2440587.5) * 86400000 AS INTEGER),
        COALESCE((SELECT MAX(at) FROM sync_journal), 0) + 1),
    'blob', 'blob ' || NEW.hash, '', NEW.hash);
END;
