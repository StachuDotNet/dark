/// Sync's reach into the store: what changed since a point in the journal, what the store holds,
/// what it holds where something arrives, and applying what another store sent, in one transaction
/// with the fold. Everything else about sync (the session, conflicts, cursors, the server, the
/// watcher) is Dark: `Darklang.Sync`.
///
/// Op ids are content hashes, so "already holds" is an exact question and applying the same
/// changes twice changes nothing the second time. An op is keyed by (id, branch, commit): an op the
/// receiver holds in its draft that the sender has since committed travels again, and applying it
/// moves the receiver's copy out of its draft into that commit.
///
/// Removals and resolutions travel as entries of the sync journal (`sync_journal`, filled by
/// triggers): a discarded draft, a merge moving a branch's ops, an archive, a branch renamed, a
/// conflict settled. Each entry says what one row is now, and for each row the latest entry wins,
/// by the entry's stamp and then its id, the same way in every store.
module LibDB.SyncStore

open Microsoft.Data.Sqlite

open Prelude

module PT = LibExecution.ProgramTypes
module Detect = LibDB.ScmDetect


/// How far into a store another store has everything: its journal's `seq`, which only grows. Blobs
/// are in the journal too, so one added after a sweep reused a rowid still travels.
type Cursor = { journal : int64 }

/// One journal entry (see the schema's `sync_journal`).
type Entry =
  { id : string
    at : int64
    kind : string
    key : string
    branch : string
    op : string
    commitHash : Option<string>
    name : Option<string>
    mergedAt : Option<string>
    archivedAt : Option<string> }

/// What an op says about one name, for conflict detection: `hash` is "" where the name ends, `kind`
/// is "" when the op does not say (an `Unbind`), and `renamedTo` is where a rename took it, dotted.
type Naming =
  { owner : string
    modules : string
    name : string
    kind : string
    hash : string
    previous : Option<string>
    renamedTo : string }

/// One `package_ops` row. `blob` is the stored op, base64, exactly as stored.
type Op =
  { id : string
    branch : string
    authoredOn : string
    blob : string
    kind : string
    commitHash : Option<string>
    source : string
    originTs : string
    namings : List<Naming> }

type Commit =
  { hash : string
    branch : string
    message : string
    originTs : string
    createdAt : string
    parent : string
    housekeeping : bool }

type Branch = { id : string; name : string; parent : string; createdAt : string }

type NameBase =
  { branch : string
    owner : string
    modules : string
    name : string
    baseHash : string }

/// One `package_blobs` row, `bytes` base64.
type Blob = { hash : string; length : int64; bytes : string }

/// What one store sends another. `from` is the sender's `instance.id`; `upTo` is how far into the
/// sender it reaches, and `more` says the sender holds more past it.
type Changes =
  { from : string
    upTo : Cursor
    more : bool
    entries : List<Entry>
    ops : List<Op>
    commits : List<Commit>
    branches : List<Branch>
    bases : List<NameBase>
    blobs : List<Blob> }

type OpKey = { id : string; branch : string; commitHash : Option<string> }
type CommitKey = { hash : string; branch : string }

type BranchState =
  { id : string
    name : string
    mergedAt : Option<string>
    archivedAt : Option<string> }

/// What a store holds, for a store meeting it for the first time.
type Holdings =
  { ops : List<OpKey>
    commits : List<CommitKey>
    branches : List<BranchState>
    blobs : List<string>
    entries : List<string> }

/// What this store holds at a name an incoming op changes, nearest layer of that branch first.
/// `hash` is "" where the name was removed here.
type Held =
  { hash : string; originTs : string; previous : Option<string>; kind : string }

/// One incoming change to a name that is new here, on the branch it lands on here.
type Incoming =
  { branch : string; naming : Naming; originTs : string; held : Option<Held> }

/// A conflict the caller found, and the branch to record it on.
type Found = { branch : string; conflict : Detect.Conflict }

/// The first exchange between two stores, or a later one. The first joins each branch the other
/// store made to this store's live branch of the same name.
type Contact =
  | First
  | Again

type Applied =
  {
    ops : int64
    dropped : int64
    committed : int64
    commits : int64
    branches : int64
    blobs : int64
    entries : int64
    settled : int64
    /// Ops here waiting for content that hasn't arrived.
    waiting : int64
    /// The conflicts recorded here for the first time.
    conflicts : List<Detect.Conflict>
    cursor : Cursor
  }

/// Why a store call didn't go through.
type Failure =
  /// Another writer held the store too long.
  | Busy
  /// What the store said.
  | Failed of message : string

/// <param f>'s answer, or why the store didn't give one.
let guard (f : unit -> 'a) : Result<'a, Failure> =
  try
    Ok(f ())
  with
  | :? SqliteException as e when e.SqliteErrorCode = 5 || e.SqliteErrorCode = 6 ->
    Error Busy
  | e -> Error(Failed e.Message)


// ------------------
// plumbing
// ------------------

let private command
  (conn : SqliteConnection)
  (sql : string)
  (ps : List<string * obj>)
  : SqliteCommand =
  let cmd = conn.CreateCommand()
  cmd.CommandText <- sql
  for (name, value) in ps do
    cmd.Parameters.AddWithValue(name, value) |> ignore<SqliteParameter>
  cmd

let private exec (conn : SqliteConnection) (sql : string) (ps : List<string * obj>) =
  use cmd = command conn sql ps
  int64 (cmd.ExecuteNonQuery())

let private rows
  (conn : SqliteConnection)
  (sql : string)
  (ps : List<string * obj>)
  (read : SqliteDataReader -> 'a)
  : List<'a> =
  use cmd = command conn sql ps
  use reader = cmd.ExecuteReader()
  Sqlite.readRows read reader

let private scalar
  (conn : SqliteConnection)
  (sql : string)
  (ps : List<string * obj>)
  =
  use cmd = command conn sql ps
  match cmd.ExecuteScalar() with
  | null -> 0L
  | :? System.DBNull -> 0L
  | v -> System.Convert.ToInt64 v

let private text (r : SqliteDataReader) (i : int) : string =
  if r.IsDBNull i then "" else r.GetString i

let private textOpt (r : SqliteDataReader) (i : int) : Option<string> =
  if r.IsDBNull i then None else Some(r.GetString i)

let private orNull (v : Option<string>) : obj =
  match v with
  | Some s -> box s
  | None -> box System.DBNull.Value

let private openStore (store : string) : SqliteConnection =
  Sqlite.openConnection (Sqlite.connStringFor store)

let private cursorOn (conn : SqliteConnection) : Cursor =
  { Cursor.journal = scalar conn "SELECT COALESCE(MAX(seq), 0) FROM sync_journal" [] }

let private identity (conn : SqliteConnection) : string =
  rows conn "SELECT value FROM config_v0 WHERE key = 'instance.id'" [] (fun r ->
    r.GetString 0)
  |> List.tryHead
  |> Option.defaultValue ""


/// What <param op> says about names: one naming for a `SetName` or an `Unbind`, two for a `Rename`
/// (the old name ends, the new one is bound), none for anything else.
let private namingsOf (op : PT.PackageOp) : List<Naming> =
  let at (loc : PT.PackageLocation) kind hash previous renamedTo =
    { Naming.owner = loc.owner
      modules = String.concat "." loc.modules
      name = loc.name
      kind = kind
      hash = hash
      previous = previous |> Option.map (fun (PT.Hash h) -> h)
      renamedTo = renamedTo }
  let dotted (loc : PT.PackageLocation) =
    Detect.fqn loc.owner (String.concat "." loc.modules) loc.name
  match op with
  | PT.PackageOp.SetName(loc, target, previous) ->
    let (PT.Hash h) = target.hash
    [ at loc (target.kind.toString ()) h previous "" ]
  | PT.PackageOp.Unbind(loc, previous) -> [ at loc "" "" previous "" ]
  | PT.PackageOp.Rename(oldLoc, newLoc, target, _, _) ->
    let (PT.Hash h) = target.hash
    let kind = target.kind.toString ()
    [ at oldLoc kind "" (Some target.hash) (dotted newLoc)
      at newLoc kind h None "" ]
  | _ -> []

let private namingKinds = [ "set-name"; "unbind"; "rename" ]

let private opColumns =
  "p.id, p.branch_id, p.authored_on, p.op_blob, p.op_kind, p.commit_hash, p.source, p.origin_ts"

let private readOp (r : SqliteDataReader) : Op =
  let id = r.GetString 0
  let blob = r.GetFieldValue<byte[]>(3)
  let kind = r.GetString 4
  let namings =
    if List.contains kind namingKinds then
      match
        LibSerialization.Binary.Serialization.PT.PackageOp.tryDeserialize
          (System.Guid.Parse id)
          blob
      with
      | Some op -> namingsOf op
      | None -> []
    else
      []
  { Op.id = id
    branch = r.GetString 1
    authoredOn = r.GetString 2
    blob = System.Convert.ToBase64String blob
    kind = kind
    commitHash = textOpt r 5
    source = r.GetString 6
    originTs = r.GetString 7
    namings = namings }

let private entryColumns =
  "j.id, j.at, j.kind, j.key, j.branch, j.op, j.commit_hash, j.name, j.merged_at, j.archived_at"

let private readEntry (r : SqliteDataReader) : Entry =
  { Entry.id = r.GetString 0
    at = r.GetInt64 1
    kind = r.GetString 2
    key = r.GetString 3
    branch = r.GetString 4
    op = r.GetString 5
    commitHash = textOpt r 6
    name = textOpt r 7
    mergedAt = textOpt r 8
    archivedAt = textOpt r 9 }

let private commitColumns =
  "c.hash, c.branch_id, c.message, c.origin_ts, c.created_at, c.parent, c.housekeeping"

let private readCommit (r : SqliteDataReader) : Commit =
  { Commit.hash = r.GetString 0
    branch = r.GetString 1
    message = r.GetString 2
    originTs = r.GetString 3
    createdAt = text r 4
    parent = r.GetString 5
    housekeeping = r.GetInt64 6 <> 0L }

let private readBranches (conn : SqliteConnection) : List<Branch> =
  rows
    conn
    "SELECT id, name, parent_id, created_at FROM branches ORDER BY created_at, id"
    []
    (fun r ->
      { Branch.id = r.GetString 0
        name = r.GetString 1
        parent = r.GetString 2
        createdAt = text r 3 })

let private readBlob (r : SqliteDataReader) : Blob =
  { Blob.hash = r.GetString 0
    length = r.GetInt64 1
    bytes = System.Convert.ToBase64String(r.GetFieldValue<byte[]>(2)) }

let private basesFor (conn : SqliteConnection) (ops : List<Op>) : List<NameBase> =
  let branches = ops |> List.map (fun o -> o.branch) |> List.distinct
  rows
    conn
    "SELECT branch_id, owner, modules, name, base_hash FROM branch_name_bases
     WHERE branch_id IN (SELECT value FROM json_each($branches))"
    [ "$branches", box (Sqlite.jsonStrings branches) ]
    (fun r ->
      { NameBase.branch = r.GetString 0
        owner = r.GetString 1
        modules = r.GetString 2
        name = r.GetString 3
        baseHash = r.GetString 4 })

/// A draft goes only to its owner's stores; anything committed goes to everyone. A draft op is
/// someone else's when any entry for it arrived from a store in `$skip`.
let private opVisible =
  "($skip = '[]' OR p.commit_hash IS NOT NULL OR NOT EXISTS (
     SELECT 1 FROM sync_journal o
     WHERE o.key = 'op ' || p.branch_id || ' ' || p.id
       AND o.came_from IN (SELECT value FROM json_each($skip))))"

let private entryVisible =
  "($skip = '[]' OR j.kind NOT IN ('op', 'op-gone') OR j.commit_hash IS NOT NULL
    OR j.came_from NOT IN (SELECT value FROM json_each($skip)))"


// ------------------
// reading
// ------------------

/// Where this store stands now.
let cursor (store : string) : Cursor =
  use conn = openStore store
  cursorOn conn

/// What changed in this store after <param since>, for the store <param peer> (an `instance.id`):
/// the journal entries past it, at most <param limit> of them, the ops and commits they name, and
/// the blobs added since, except what arrived from that store. Drafts that arrived from a store in
/// <param skipDraftsFrom> stay here. One read transaction, so it is one moment of the store.
let changesSince
  (store : string)
  (since : Cursor)
  (peer : string)
  (skipDraftsFrom : List<string>)
  (limit : int64)
  : Changes =
  use conn = openStore store
  use tx = conn.BeginTransaction(deferred = true)
  let from = identity conn
  let now = cursorOn conn
  let window (sql : string) (after : int64) (latest : int64) =
    let last = scalar conn sql [ "$after", box after; "$limit", box limit ]
    if last = 0L then latest else min latest last
  let upTo =
    { Cursor.journal =
        window
          "SELECT MAX(seq) FROM (SELECT seq FROM sync_journal WHERE seq > $after
                                 ORDER BY seq LIMIT $limit)"
          since.journal
          now.journal
        |> max since.journal }
  let ps =
    [ "$from", box since.journal
      "$upTo", box upTo.journal
      "$peer", box peer
      "$skip", box (Sqlite.jsonStrings skipDraftsFrom) ]
  let named = "seq > $from AND seq <= $upTo AND came_from <> $peer"
  let entries =
    rows
      conn
      $"SELECT {entryColumns} FROM sync_journal j
        WHERE j.seq > $from AND j.seq <= $upTo AND j.came_from <> $peer AND {entryVisible}
        ORDER BY j.seq"
      ps
      readEntry
  let ops =
    rows
      conn
      $"SELECT {opColumns}
        FROM (SELECT DISTINCT branch, op FROM sync_journal WHERE {named} AND kind = 'op') n
        JOIN package_ops p ON p.id = n.op AND p.branch_id = n.branch
        WHERE {opVisible}
        ORDER BY p.seq"
      ps
      readOp
  let commits =
    rows
      conn
      $"SELECT {commitColumns} FROM commits c
        WHERE c.hash IN (SELECT commit_hash FROM sync_journal
                         WHERE {named} AND commit_hash IS NOT NULL)"
      ps
      readCommit
  let blobs =
    rows
      conn
      $"SELECT hash, length, bytes FROM package_blobs
        WHERE hash IN (SELECT op FROM sync_journal WHERE {named} AND kind = 'blob')"
      ps
      readBlob
  let bases = basesFor conn ops
  let branches =
    if List.isEmpty entries && List.isEmpty ops then [] else readBranches conn
  tx.Commit()
  { Changes.from = from
    upTo = upTo
    more = upTo.journal < now.journal
    entries = entries
    ops = ops
    commits = commits
    branches = branches
    bases = bases
    blobs = blobs }

/// What this store holds: each op's (id, branch, commit), each commit's hash and branch, each
/// branch's name and marks, the blob hashes, and the ids of the journal entries.
let holdings (store : string) : Holdings =
  use conn = openStore store
  use tx = conn.BeginTransaction(deferred = true)
  let held =
    { Holdings.ops =
        rows conn "SELECT id, branch_id, commit_hash FROM package_ops" [] (fun r ->
          { OpKey.id = r.GetString 0
            branch = r.GetString 1
            commitHash = textOpt r 2 })
      commits =
        rows conn "SELECT hash, branch_id FROM commits" [] (fun r ->
          { CommitKey.hash = r.GetString 0; branch = r.GetString 1 })
      branches =
        rows
          conn
          "SELECT id, name, merged_at, archived_at FROM branches"
          []
          (fun r ->
            { BranchState.id = r.GetString 0
              name = r.GetString 1
              mergedAt = textOpt r 2
              archivedAt = textOpt r 3 })
      blobs = rows conn "SELECT hash FROM package_blobs" [] (fun r -> r.GetString 0)
      entries = rows conn "SELECT id FROM sync_journal" [] (fun r -> r.GetString 0) }
  tx.Commit()
  held

/// Fill temp tables on <param conn> with <param have>, for the anti-joins of `changesFor`.
let private loadHoldings (conn : SqliteConnection) (have : Holdings) : unit =
  let tables =
    [ "CREATE TEMP TABLE have_ops (id TEXT, branch_id TEXT, commit_hash TEXT,
         PRIMARY KEY (id, branch_id)) WITHOUT ROWID"
      "CREATE TEMP TABLE have_commits (hash TEXT PRIMARY KEY, branch_id TEXT) WITHOUT ROWID"
      "CREATE TEMP TABLE have_branches (id TEXT PRIMARY KEY, name TEXT, merged_at TEXT,
         archived_at TEXT) WITHOUT ROWID"
      "CREATE TEMP TABLE have_blobs (hash TEXT PRIMARY KEY) WITHOUT ROWID"
      "CREATE TEMP TABLE have_journal (id TEXT PRIMARY KEY) WITHOUT ROWID" ]
  for sql in tables do
    exec conn sql [] |> ignore<int64>
  let fill (sql : string) (names : List<string>) (items : List<List<obj>>) =
    use cmd = conn.CreateCommand()
    cmd.CommandText <- sql
    let ps =
      names |> List.map (fun n -> cmd.Parameters.Add(SqliteParameter(n, null)))
    for values in items do
      List.iter2 (fun (p : SqliteParameter) v -> p.Value <- v) ps values
      cmd.ExecuteNonQuery() |> ignore<int>
  fill
    "INSERT OR IGNORE INTO have_ops VALUES ($a, $b, $c)"
    [ "$a"; "$b"; "$c" ]
    (have.ops |> List.map (fun o -> [ box o.id; box o.branch; orNull o.commitHash ]))
  fill
    "INSERT OR IGNORE INTO have_commits VALUES ($a, $b)"
    [ "$a"; "$b" ]
    (have.commits |> List.map (fun c -> [ box c.hash; box c.branch ]))
  fill
    "INSERT OR IGNORE INTO have_branches VALUES ($a, $b, $c, $d)"
    [ "$a"; "$b"; "$c"; "$d" ]
    (have.branches
     |> List.map (fun b ->
       [ box b.id; box b.name; orNull b.mergedAt; orNull b.archivedAt ]))
  fill
    "INSERT OR IGNORE INTO have_blobs VALUES ($a)"
    [ "$a" ]
    (have.blobs |> List.map (fun h -> [ box h ]))
  fill
    "INSERT OR IGNORE INTO have_journal VALUES ($a)"
    [ "$a" ]
    (have.entries |> List.map (fun h -> [ box h ]))

/// Every row of this store the store that holds <param have> lacks, for a first exchange: ops,
/// commits, blobs and the journal entries that say something it does not already hold. Drafts that
/// arrived from a store in <param skipDraftsFrom> stay here.
let changesFor
  (store : string)
  (have : Holdings)
  (skipDraftsFrom : List<string>)
  : Changes =
  use conn = openStore store
  use tx = conn.BeginTransaction(deferred = true)
  let from = identity conn
  loadHoldings conn have
  let ps = [ "$skip", box (Sqlite.jsonStrings skipDraftsFrom) ]
  let ops =
    rows
      conn
      $"SELECT {opColumns} FROM package_ops p
        WHERE NOT EXISTS (
          SELECT 1 FROM have_ops h
          WHERE h.id = p.id AND h.branch_id = p.branch_id AND h.commit_hash IS p.commit_hash)
          AND {opVisible}
        ORDER BY p.seq"
      ps
      readOp
  let commits =
    rows
      conn
      $"SELECT {commitColumns} FROM commits c
        WHERE NOT EXISTS (SELECT 1 FROM have_commits h WHERE h.hash = c.hash)"
      []
      readCommit
  let blobs =
    rows
      conn
      "SELECT hash, length, bytes FROM package_blobs b
       WHERE NOT EXISTS (SELECT 1 FROM have_blobs h WHERE h.hash = b.hash) ORDER BY rowid"
      []
      readBlob
  // A store from the same seed holds the same rows under journal entries of its own, so an entry
  // goes only when it says something the other store doesn't already hold, and only the latest
  // one for its row: on first contact, what a row is now is all that matters.
  let entries =
    rows
      conn
      $"SELECT {entryColumns} FROM sync_journal j
        WHERE NOT EXISTS (SELECT 1 FROM have_journal h WHERE h.id = j.id)
          AND NOT EXISTS (
            SELECT 1 FROM sync_journal k
            WHERE k.key = j.key AND (k.at > j.at OR (k.at = j.at AND k.id > j.id)))
          AND NOT CASE j.kind
            WHEN 'op' THEN EXISTS (
              SELECT 1 FROM have_ops h
              WHERE h.id = j.op AND h.branch_id = j.branch AND h.commit_hash IS j.commit_hash)
            WHEN 'commit' THEN EXISTS (
              SELECT 1 FROM have_commits h
              WHERE h.hash = j.commit_hash AND h.branch_id = j.branch)
            WHEN 'branch' THEN EXISTS (
              SELECT 1 FROM have_branches h
              WHERE h.id = j.branch AND h.name IS j.name AND h.merged_at IS j.merged_at
                AND h.archived_at IS j.archived_at)
            WHEN 'blob' THEN EXISTS (SELECT 1 FROM have_blobs h WHERE h.hash = j.op)
            ELSE 0 END
          AND {entryVisible}
        ORDER BY j.seq"
      ps
      readEntry
  let bases = basesFor conn ops
  let branches = readBranches conn
  let now = cursorOn conn
  tx.Rollback()
  { Changes.from = from
    upTo = now
    more = false
    entries = entries
    ops = ops
    commits = commits
    branches = branches
    bases = bases
    blobs = blobs }


// ------------------
// branches another store made
// ------------------

/// This store's id for each branch id <param changes> names. On first contact a branch this store
/// doesn't know joins this store's one live branch of the same name, if it has exactly one.
let private aliasesFor
  (conn : SqliteConnection)
  (changes : Changes)
  (contact : Contact)
  : Map<string, string> =
  let known =
    rows conn "SELECT foreign_id, local_id FROM sync_branch_aliases" [] (fun r ->
      (r.GetString 0, r.GetString 1))
    |> Map.ofList
  match contact with
  | Again -> known
  | First ->
    let live =
      rows
        conn
        "SELECT id, name FROM branches WHERE merged_at IS NULL AND archived_at IS NULL"
        []
        (fun r -> (r.GetString 0, r.GetString 1))
    let ids = live |> List.map fst |> Set.ofList
    changes.branches
    |> List.fold
      (fun (m : Map<string, string>) b ->
        if Set.contains b.id ids || Map.containsKey b.id m then
          m
        else
          let named = changes.branches |> List.filter (fun o -> o.name = b.name)
          match live |> List.filter (fun (_, n) -> n = b.name), named with
          | [ (localId, _) ], [ _ ] -> Map.add b.id localId m
          | _ -> m)
      known

let private mapped (aliases : Map<string, string>) (branch : string) : string =
  Map.tryFind branch aliases |> Option.defaultValue branch

let private opKey (branch : string) (op : string) = $"op {branch} {op}"

/// <param e>, on this store's branch ids.
let private entryHere (aliases : Map<string, string>) (e : Entry) : Entry =
  let branch = mapped aliases e.branch
  let key =
    match e.kind with
    | "op"
    | "op-gone" -> opKey branch e.op
    | "branch" -> $"branch {branch}"
    | _ -> e.key
  { e with branch = branch; key = key }

let private later (a : int64 * string) (b : int64 * string) : bool =
  let (aAt, aId), (bAt, bId) = a, b
  aAt > bAt || (aAt = bAt && System.String.CompareOrdinal(aId, bId) > 0)

/// The ops of <param changes> this store lacks and takes: not already held on that branch, and not
/// gone from it here by a later entry than any that arrived for it. Which commit one already held
/// is in is the journal's to say.
let private newOps
  (conn : SqliteConnection)
  (aliases : Map<string, string>)
  (changes : Changes)
  : List<Op> =
  let arrived =
    changes.entries
    |> List.map (entryHere aliases)
    |> List.fold
      (fun (m : Map<string, int64 * string>) e ->
        match Map.tryFind e.key m with
        | Some newest when later newest (e.at, e.id) -> m
        | _ -> Map.add e.key (e.at, e.id) m)
      Map.empty
  use held =
    command
      conn
      "SELECT COUNT(*) FROM package_ops WHERE id = $id AND branch_id = $branch"
      [ "$id", box ""; "$branch", box "" ]
  use latest =
    command
      conn
      "SELECT kind, at, id, commit_hash FROM sync_journal WHERE key = $key
       ORDER BY at DESC, id DESC LIMIT 1"
      [ "$key", box "" ]
  changes.ops
  |> List.map (fun o -> { o with branch = mapped aliases o.branch })
  |> List.filter (fun o ->
    held.Parameters["$id"].Value <- o.id
    held.Parameters["$branch"].Value <- o.branch
    let isHeld = System.Convert.ToInt64(held.ExecuteScalar()) > 0L
    let key = opKey o.branch o.id
    latest.Parameters["$key"].Value <- key
    let goneHere =
      use reader = latest.ExecuteReader()
      // A draft discarded here does not keep out the same op committed somewhere else.
      if
        reader.Read()
        && reader.GetString 0 = "op-gone"
        && (o.commitHash = None || textOpt reader 3 = o.commitHash)
      then
        let here = (reader.GetInt64 1, reader.GetString 2)
        match Map.tryFind key arrived with
        | Some there -> later here there
        | None -> true
      else
        false
    not isHeld && not goneHere)


/// Each change to a name the ops of <param changes> make that this store lacks, with what this
/// store holds at that name on that branch, for the caller to find the conflicts in before
/// `apply`. Reads the store only.
let incoming
  (store : string)
  (changes : Changes)
  (contact : Contact)
  : List<Incoming> =
  use conn = openStore store
  use tx = conn.BeginTransaction(deferred = true)
  let aliases = aliasesFor conn changes contact
  use held =
    command
      conn
      "SELECT item_hash, COALESCE(origin_ts, ''), previous, item_type FROM locations
       WHERE owner = $owner AND modules = $modules AND name = $name
         AND ($kind = '' OR item_type = $kind) AND branch_id = $branch AND live = 1
       ORDER BY draft DESC LIMIT 1"
      [ "$owner", box ""
        "$modules", box ""
        "$name", box ""
        "$kind", box ""
        "$branch", box "" ]
  let heldAt (branch : string) (n : Naming) : Option<Held> =
    for (k, v) in
      [ "$owner", n.owner
        "$modules", n.modules
        "$name", n.name
        "$kind", n.kind
        "$branch", branch ] do
      held.Parameters[k].Value <- v
    use reader = held.ExecuteReader()
    if reader.Read() then
      Some
        { Held.hash = reader.GetString 0
          originTs = reader.GetString 1
          previous = textOpt reader 2
          kind = reader.GetString 3 }
    else
      None
  let found =
    newOps conn aliases changes
    |> List.collect (fun o ->
      o.namings
      |> List.map (fun n ->
        { Incoming.branch = o.branch
          naming = n
          originTs = o.originTs
          held = heldAt o.branch n }))
  tx.Commit()
  found


// ------------------
// applying
// ------------------

/// The content <param op> defines, if it defines any.
let private defines (op : PT.PackageOp) : Option<PT.Reference> =
  match op with
  | PT.PackageOp.AddFn fn -> Some(PT.Reference.PackageFn fn.hash)
  | PT.PackageOp.AddType t -> Some(PT.Reference.PackageType t.hash)
  | PT.PackageOp.AddValue v -> Some(PT.Reference.PackageValue v.hash)
  | PT.PackageOp.AddTrait t -> Some(PT.Reference.PackageTrait t.hash)
  | PT.PackageOp.AddTraitImpl i -> Some(PT.Reference.PackageTraitImpl i.hash)
  | PT.PackageOp.AddTest t -> Some(PT.Reference.PackageTest t.hash)
  | _ -> None

/// The content <param op> can't apply without: what a name it binds points at, or what a
/// definition refers to.
let private needs (op : PT.PackageOp) : List<PT.Reference> =
  let refs (deps : List<DependencyExtractor.Dependency>) =
    deps |> List.map (fun d -> PT.Reference.fromHashAndKind (d.hash, d.itemKind))
  let found =
    match op with
    | PT.PackageOp.AddFn fn -> refs (DependencyExtractor.extractFromFn fn)
    | PT.PackageOp.AddType t -> refs (DependencyExtractor.extractFromType t)
    | PT.PackageOp.AddValue v -> refs (DependencyExtractor.extractFromValue v)
    | PT.PackageOp.AddTrait t -> refs (DependencyExtractor.extractFromTrait t)
    | PT.PackageOp.AddTraitImpl i -> refs (DependencyExtractor.extractFromImpl i)
    | PT.PackageOp.AddTest t -> refs (DependencyExtractor.extractFromTest t)
    | PT.PackageOp.SetName(_, target, _)
    | PT.PackageOp.Rename(_, _, target, _, _)
    | PT.PackageOp.Decision(_, _, _, PT.DecisionKind.Override target)
    | PT.PackageOp.Decision(_, _, _, PT.DecisionKind.Restore(_, target, _)) ->
      [ target ]
    | _ -> []
  found
  |> List.filter (fun (r : PT.Reference) ->
    Some r <> defines op && r.hash <> PT.Hash "")

let private contentTable (kind : PT.ItemKind) : string =
  match kind with
  | PT.ItemKind.Fn -> "package_functions"
  | PT.ItemKind.Type -> "package_types"
  | PT.ItemKind.Value -> "package_values"
  | PT.ItemKind.Trait -> "package_traits"
  | PT.ItemKind.TraitImpl -> "package_trait_impls"
  | PT.ItemKind.Test -> "package_tests"

/// Which of <param ops> wait for content: each needs something neither this store holds nor another
/// of them that doesn't wait defines. Ops that need each other apply together.
let private waitingOf
  (conn : SqliteConnection)
  (ops : List<int64 * PT.PackageOp>)
  : Set<int64> =
  let needed = ops |> List.map (fun (seq, op) -> (seq, needs op))
  let wanted = needed |> List.collect snd |> List.distinct
  let held =
    wanted
    |> List.groupBy (fun (r : PT.Reference) -> r.kind)
    |> Map.toList
    |> List.collect (fun (kind, refs) ->
      let hashes =
        refs |> List.map (fun (r : PT.Reference) -> let (PT.Hash h) = r.hash in h)
      rows
        conn
        $"SELECT hash FROM {contentTable kind}
          WHERE hash IN (SELECT value FROM json_each($hashes))"
        [ "$hashes", box (Sqlite.jsonStrings hashes) ]
        (fun r -> PT.Reference.fromHashAndKind (PT.Hash(r.GetString 0), kind)))
    |> Set.ofList
  let missing = needed |> List.filter (fun (_, refs) -> not (List.isEmpty refs))
  let definedBy =
    ops
    |> List.choose (fun (seq, op) -> defines op |> Option.map (fun r -> (r, seq)))
  let rec settle (waiting : Set<int64>) =
    let available =
      definedBy
      |> List.filter (fun (_, seq) -> not (Set.contains seq waiting))
      |> List.map fst
      |> Set.ofList
      |> Set.union held
    let next =
      missing
      |> List.filter (fun (_, refs) ->
        refs |> List.exists (fun r -> not (Set.contains r available)))
      |> List.map fst
      |> Set.ofList
    if next = waiting then waiting else settle next
  settle Set.empty

/// The ops waiting for content, each with its row.
let private waitingRows (conn : SqliteConnection) : List<int64 * PT.PackageOp> =
  rows conn "SELECT p.rowid, p.id, p.op_blob FROM sync_waiting w
     CROSS JOIN package_ops p ON p.rowid = w.seq" [] (fun r ->
    (r.GetInt64 0, System.Guid.Parse(r.GetString 1), r.GetFieldValue<byte[]>(2)))
  |> List.choose (fun (rowid, id, blob) ->
    LibSerialization.Binary.Serialization.PT.PackageOp.tryDeserialize id blob
    |> Option.map (fun op -> (rowid, op)))

/// Fold every op not yet applied, and every op still waiting for content, on the caller's
/// transaction, the way `Seed.foldRead` does: each run of consecutive ops on one branch into that
/// branch, in log order, and the mark moved past them. An op this build cannot read stays
/// unapplied, for a build that can; one whose content hasn't arrived waits for it. How many wait.
let private foldPending (conn : SqliteConnection) : int64 =
  let columns = "p.rowid AS seq, p.branch_id, p.id, p.op_blob"
  let pending =
    rows
      conn
      (AppliedOps.pending columns
       + $" UNION SELECT {columns} FROM sync_waiting w CROSS JOIN package_ops p ON p.rowid = w.seq"
       + " ORDER BY seq")
      []
      (fun r ->
        (r.GetInt64 0,
         r.GetString 1,
         System.Guid.Parse(r.GetString 2),
         r.GetFieldValue<byte[]>(3)))
  let read =
    pending
    |> List.choose (fun (rowid, branch, id, blob) ->
      LibSerialization.Binary.Serialization.PT.PackageOp.tryDeserialize id blob
      |> Option.map (fun op -> (rowid, PT.BranchId.ParseUnsafe branch, op)))
  let waiting = waitingOf conn (read |> List.map (fun (rowid, _, op) -> (rowid, op)))
  let readable =
    read |> List.filter (fun (rowid, _, _) -> not (Set.contains rowid waiting))
  let runs =
    readable
    |> List.fold
      (fun (acc : List<PT.BranchId * List<PT.PackageOp>>) (_, branch, op) ->
        match acc with
        | (b, ops) :: rest when b = branch -> (b, op :: ops) :: rest
        | _ -> (branch, [ op ]) :: acc)
      []
    |> List.rev
    |> List.map (fun (b, ops) -> (b, List.rev ops))
  for (branch, ops) in runs do
    PackageOpPlayback.applyOpsOnConnection conn branch ops
  if not (List.isEmpty pending) then
    let readRows = read |> List.map (fun (rowid, _, _) -> rowid) |> Set.ofList
    let skipped =
      pending
      |> List.map (fun (rowid, _, _, _) -> rowid)
      |> List.filter (fun rowid -> not (Set.contains rowid readRows))
    exec
      conn
      AppliedOps.foldedThrough
      [ "$last",
        box (pending |> List.map (fun (rowid, _, _, _) -> rowid) |> List.max)
        "$skipped",
        box ("[" + (skipped |> List.map string |> String.concat ",") + "]") ]
    |> ignore<int64>
  exec conn "DELETE FROM sync_waiting" [] |> ignore<int64>
  for rowid in waiting do
    exec conn "INSERT INTO sync_waiting (seq) VALUES ($seq)" [ "$seq", box rowid ]
    |> ignore<int64>
  int64 (Set.count waiting)

let private isEmpty (c : Changes) : bool =
  List.isEmpty c.entries
  && List.isEmpty c.ops
  && List.isEmpty c.commits
  && List.isEmpty c.blobs
  && List.isEmpty c.bases

/// Record <param found> on <param conn>, answering the ones that are new here. One already here
/// stays as it is, settled or not, and only gains the details when it was settled before this store
/// saw the divergence (a placeholder with no candidates).
let private record
  (conn : SqliteConnection)
  (found : List<Found>)
  : List<Detect.Conflict> =
  found
  |> List.filter (fun f ->
    let c = f.conflict
    let ps =
      [ "$id", box c.id
        "$owner", box c.owner
        "$modules", box c.modules
        "$name", box c.name
        "$itemType", box c.itemType
        "$kind", box c.kind
        "$candidates", box (Detect.candidatesJson c.candidates)
        "$resolvedTo", box c.autoResolvedTo
        "$reason", box c.reason
        "$branch", box f.branch ]
    let n =
      exec
        conn
        "INSERT OR IGNORE INTO conflicts
           (id, owner, modules, name, item_type, part, kind, candidates, auto_resolved_to,
            reason, status, origin_ts, branch_id)
         VALUES ($id, $owner, $modules, $name, $itemType, '', $kind, $candidates, $resolvedTo,
                 $reason, 'pending', strftime('%Y-%m-%dT%H:%M:%fZ','now'), $branch)"
        ps
    if n = 0L then
      exec
        conn
        "UPDATE conflicts
         SET owner = $owner, modules = $modules, name = $name, item_type = $itemType,
             kind = $kind, candidates = $candidates, auto_resolved_to = $resolvedTo,
             reason = $reason
         WHERE id = $id AND candidates = '[]' AND status <> 'pending'"
        ps
      |> ignore<int64>
    n > 0L)
  |> List.map (fun f -> f.conflict)

let private applyOn
  (conn : SqliteConnection)
  (changes : Changes)
  (found : List<Found>)
  (contact : Contact)
  : Applied =
  let aliases = aliasesFor conn changes contact
  for KeyValue(foreignId, localId) in aliases do
    if foreignId <> localId then
      exec
        conn
        "INSERT OR IGNORE INTO sync_branch_aliases (foreign_id, local_id) VALUES ($f, $l)"
        [ "$f", box foreignId; "$l", box localId ]
      |> ignore<int64>
  let here = mapped aliases
  let ops = newOps conn aliases changes
  exec conn "INSERT INTO sync_replaying (held) VALUES (1)" [] |> ignore<int64>

  let entries = changes.entries |> List.map (entryHere aliases)
  let addedEntries =
    entries
    |> List.sumBy (fun e ->
      exec
        conn
        "INSERT OR IGNORE INTO sync_journal
           (id, at, kind, key, branch, op, commit_hash, name, merged_at, archived_at, came_from)
         VALUES ($id, $at, $kind, $key, $branch, $op, $commit, $name, $merged, $archived, $from)"
        [ "$id", box e.id
          "$at", box e.at
          "$kind", box e.kind
          "$key", box e.key
          "$branch", box e.branch
          "$op", box e.op
          "$commit", orNull e.commitHash
          "$name", orNull e.name
          "$merged", orNull e.mergedAt
          "$archived", orNull e.archivedAt
          "$from", box changes.from ])

  // The latest entry for every row an arrived entry names, and whether it is one that arrived.
  exec conn "CREATE TEMP TABLE sync_sent (id TEXT PRIMARY KEY) WITHOUT ROWID" []
  |> ignore<int64>
  for e in entries do
    exec conn "INSERT OR IGNORE INTO sync_sent VALUES ($id)" [ "$id", box e.id ]
    |> ignore<int64>
  let latest =
    rows
      conn
      $"SELECT {entryColumns} FROM sync_journal j
        WHERE j.id IN (SELECT id FROM sync_sent)
          AND NOT EXISTS (
            SELECT 1 FROM sync_journal k
            WHERE k.key = j.key AND (k.at > j.at OR (k.at = j.at AND k.id > j.id)))"
      []
      readEntry
  exec conn "DROP TABLE temp.sync_sent" [] |> ignore<int64>
  let latestOf kind = latest |> List.filter (fun e -> e.kind = kind)

  let branches =
    changes.branches
    |> List.filter (fun b -> not (Map.containsKey b.id aliases) || here b.id = b.id)
    |> List.sumBy (fun b ->
      exec
        conn
        "INSERT OR IGNORE INTO branches (id, name, parent_id, created_at)
         VALUES ($id, $name, $parent, $created)"
        [ "$id", box b.id
          "$name", box b.name
          "$parent", box (here b.parent)
          "$created", box b.createdAt ])
  for e in latestOf "branch" do
    exec
      conn
      "UPDATE branches SET name = $name, merged_at = $merged, archived_at = $archived
       WHERE id = $id"
      [ "$id", box e.branch
        "$name", box (Option.defaultValue "" e.name)
        "$merged", orNull e.mergedAt
        "$archived", orNull e.archivedAt ]
    |> ignore<int64>

  let commits =
    changes.commits
    |> List.sumBy (fun c ->
      exec
        conn
        "INSERT OR IGNORE INTO commits
           (hash, branch_id, message, origin_ts, created_at, parent, housekeeping)
         VALUES ($hash, $branch, $message, $ts, $created, $parent, $housekeeping)"
        [ "$hash", box c.hash
          "$branch", box (here c.branch)
          "$message", box c.message
          "$ts", box c.originTs
          "$created", box c.createdAt
          "$parent", box c.parent
          "$housekeeping", box (if c.housekeeping then 1L else 0L) ])
  for e in latestOf "commit" do
    exec
      conn
      "UPDATE commits SET branch_id = $branch WHERE hash = $hash AND branch_id <> $branch"
      [ "$branch", box e.branch; "$hash", orNull e.commitHash ]
    |> ignore<int64>

  for b in changes.bases do
    exec
      conn
      "INSERT OR IGNORE INTO branch_name_bases (branch_id, owner, modules, name, base_hash)
       VALUES ($branch, $owner, $modules, $name, $base)"
      [ "$branch", box (here b.branch)
        "$owner", box b.owner
        "$modules", box b.modules
        "$name", box b.name
        "$base", box b.baseHash ]
    |> ignore<int64>

  // A blob that came without an entry (first contact) gets one here, so it travels on from here.
  let blobs =
    changes.blobs
    |> List.sumBy (fun b ->
      let added =
        exec
          conn
          "INSERT OR IGNORE INTO package_blobs (hash, length, bytes)
           VALUES ($hash, $length, $bytes)"
          [ "$hash", box b.hash
            "$length", box b.length
            "$bytes", box (System.Convert.FromBase64String b.bytes) ]
      if added > 0L then
        exec
          conn
          "INSERT INTO sync_journal (id, at, kind, key, branch, op, came_from)
           SELECT lower(hex(randomblob(16))),
                  MAX(CAST((julianday('now') - 2440587.5) * 86400000 AS INTEGER),
                      COALESCE((SELECT MAX(at) FROM sync_journal), 0) + 1),
                  'blob', $key, '', $hash, $from
           WHERE NOT EXISTS (SELECT 1 FROM sync_journal WHERE key = $key)"
          [ "$key", box $"blob {b.hash}"
            "$hash", box b.hash
            "$from", box changes.from ]
        |> ignore<int64>
      added)

  // Gone over there, so gone here: what each op wrote on its branch, then the op, as a local
  // discard drops them.
  let gone =
    latestOf "op-gone"
    |> List.filter (fun e ->
      let held =
        scalar
          conn
          "SELECT COUNT(*) FROM package_ops
           WHERE id = $id AND branch_id = $branch
             AND (commit_hash IS NULL OR commit_hash IS $commit)"
          [ "$id", box e.op
            "$branch", box e.branch
            "$commit", orNull e.commitHash ]
      held > 0L)
    |> List.groupBy (fun e -> e.branch)
    |> Map.toList
  let ctx = PreparedBatch.newCtx conn
  try
    for (branch, es) in gone do
      let ids = es |> List.map (fun e -> e.op) |> Sqlite.jsonStrings
      Layers.dropRowsOf
        ctx
        (PT.BranchId.Id(System.Guid.Parse branch))
        "op_id IN (SELECT value FROM json_each($ids))"
        (fun cmd -> PreparedBatch.p cmd "$ids" ids)
      exec
        conn
        "DELETE FROM package_ops
         WHERE branch_id = $branch AND id IN (SELECT value FROM json_each($ids))"
        [ "$branch", box branch; "$ids", box ids ]
      |> ignore<int64>
  finally
    PreparedBatch.disposeCtx ctx
  let dropped = gone |> List.sumBy (fun (_, es) -> int64 (List.length es))

  // A commit made over there of ops this store holds in its draft: the same commit here. The fold
  // already put those ops in the draft layer, so their rows move to the committed one, as a local
  // commit moves them.
  let adopting =
    changes.ops
    |> List.choose (fun o ->
      match o.commitHash with
      | Some hash ->
        let branch = here o.branch
        let n =
          exec
            conn
            "UPDATE package_ops SET commit_hash = $hash
             WHERE id = $id AND branch_id = $branch AND commit_hash IS NULL"
            [ "$hash", box hash; "$id", box o.id; "$branch", box branch ]
        if n > 0L then Some(branch, hash) else None
      | None -> None)
  let ctx = PreparedBatch.newCtx conn
  try
    for (branch, hash) in List.distinct adopting do
      Layers.commitRowsOf
        ctx
        (PT.BranchId.Id(System.Guid.Parse branch))
        "op_id IN (SELECT id FROM package_ops WHERE branch_id = $branch AND commit_hash = $hash)"
        (fun cmd -> PreparedBatch.p cmd "$hash" hash)
  finally
    PreparedBatch.disposeCtx ctx

  // One op committed on two stores in two commits: the greater hash, on both. Not the later
  // entry: each op has its own, so a tie could split one commit's ops between the two. The switch
  // is journalled as this store's own, so a store that never saw the greater one hears of it.
  exec conn "DELETE FROM sync_replaying" [] |> ignore<int64>
  for e in entries |> List.filter (fun e -> e.kind = "op") do
    match e.commitHash with
    | Some hash ->
      exec
        conn
        "UPDATE package_ops SET commit_hash = $hash
         WHERE id = $id AND branch_id = $branch AND commit_hash < $hash"
        [ "$hash", box hash; "$id", box e.op; "$branch", box e.branch ]
      |> ignore<int64>
      // and when the smaller one arrived, the greater one held here is said again after it
      exec
        conn
        "INSERT INTO sync_journal (id, at, kind, key, branch, op, commit_hash)
         SELECT lower(hex(randomblob(16))),
                MAX(CAST((julianday('now') - 2440587.5) * 86400000 AS INTEGER),
                    COALESCE((SELECT MAX(at) FROM sync_journal), 0) + 1),
                'op', $key, branch_id, id, commit_hash
         FROM package_ops WHERE id = $id AND branch_id = $branch AND commit_hash > $hash"
        [ "$hash", box hash
          "$id", box e.op
          "$branch", box e.branch
          "$key", box e.key ]
      |> ignore<int64>
    | None -> ()
  exec conn "INSERT INTO sync_replaying (held) VALUES (1)" [] |> ignore<int64>

  // Before the ops land, while this store's bindings are still its own.
  let recorded = record conn found

  let added =
    ops
    |> List.sumBy (fun o ->
      exec
        conn
        "INSERT OR IGNORE INTO package_ops
           (id, branch_id, authored_on, op_blob, op_kind, commit_hash, source, origin_ts)
         VALUES ($id, $branch, $authored, $blob, $kind, $commit, $source, $ts)"
        [ "$id", box o.id
          "$branch", box o.branch
          "$authored", box (here o.authoredOn)
          "$blob", box (System.Convert.FromBase64String o.blob)
          "$kind", box o.kind
          "$commit", orNull o.commitHash
          "$source", box o.source
          "$ts", box o.originTs ])
  match ops |> List.map (fun o -> o.originTs) |> List.sort |> List.tryLast with
  | Some newest when newest <> "" -> OriginTs.observe newest
  | _ -> ()
  let waiting = foldPending conn

  // Settled over there, so settled here. A divergence this store hasn't seen yet is recorded
  // settled, without its details, so that finding it later finds it decided.
  let settled =
    latestOf "conflict"
    |> List.sumBy (fun e ->
      let ps =
        [ "$id", box e.op
          "$status", box (Option.defaultValue "acked" e.name)
          "$by", orNull e.commitHash
          "$branch", box e.branch ]
      let n =
        exec
          conn
          "UPDATE conflicts SET status = $status, resolved_by = $by
           WHERE id = $id AND status IS NOT $status"
          ps
      if n > 0L then
        n
      else
        exec
          conn
          "INSERT OR IGNORE INTO conflicts
             (id, owner, modules, name, item_type, part, kind, candidates, auto_resolved_to,
              reason, status, resolved_by, origin_ts, branch_id)
           VALUES ($id, '', '', '', '', '', '', '[]', '', '', $status, $by,
                   strftime('%Y-%m-%dT%H:%M:%fZ','now'), $branch)"
          ps)

  exec conn "DELETE FROM sync_replaying" [] |> ignore<int64>
  { Applied.ops = added
    dropped = dropped
    committed = int64 (List.length adopting)
    commits = commits
    branches = branches
    blobs = blobs
    entries = addedEntries
    settled = settled
    waiting = waiting
    conflicts = recorded
    cursor = cursorOn conn }

/// Apply <param changes> to this store in one transaction, recording <param found> (the conflicts
/// the caller found in them, see `incoming`) before the ops fold, and say what changed. Rows the
/// store already holds are left as they are, so applying the same changes again changes nothing.
/// Changes that hold nothing write nothing.
let apply
  (store : string)
  (changes : Changes)
  (found : List<Found>)
  (contact : Contact)
  : Result<Applied, Failure> =
  guard (fun () ->
    let nothing =
      if isEmpty changes && List.isEmpty found then
        use conn = openStore store
        let waiting = waitingRows conn
        // what a waiting op needs can also come another way (a newer build's seed)
        if Set.count (waitingOf conn waiting) = List.length waiting then
          Some
            { Applied.ops = 0L
              dropped = 0L
              committed = 0L
              commits = 0L
              branches = 0L
              blobs = 0L
              entries = 0L
              settled = 0L
              waiting = int64 (List.length waiting)
              conflicts = []
              cursor = cursorOn conn }
        else
          None
      else
        None
    match nothing with
    | Some applied -> applied
    | None ->
      let applied =
        Sqlite.WriteGate.hold (fun () ->
          use conn = openStore store
          // on disk before we answer: the other side moves its cursor past these on our word,
          // and a hub keeps that cursor in a file
          exec conn "PRAGMA synchronous=FULL" [] |> ignore<int64>
          use tx = conn.BeginTransaction()
          let applied = applyOn conn changes found contact
          tx.Commit()
          applied)
      Caching.invalidateAll ()
      applied)


// ------------------
// trimming
// ------------------

/// How many entries one transaction of a trim looks at, so a trim never holds the store for long.
let private trimWindow = 5000L

/// Drop each journal entry up to <param heldByAll> that a later entry for the same row replaced:
/// every store this one syncs with holds it. The latest entry for every row stays: it is what says
/// a removed op is removed when a copy of it comes back from a store that has not heard. Answers
/// how many went.
let trim (store : string) (heldByAll : int64) : int64 =
  let rec step (after : int64) (total : int64) =
    if after >= heldByAll then
      total
    else
      let upTo = min heldByAll (after + trimWindow)
      let dropped =
        Sqlite.WriteGate.hold (fun () ->
          use conn = openStore store
          // `k.at >= j.at` first, so the (key, at) index finds the later entries by range.
          exec
            conn
            "DELETE FROM sync_journal
             WHERE seq > $after AND seq <= $upTo
               AND EXISTS (
                 SELECT 1 FROM sync_journal k
                 WHERE k.key = sync_journal.key AND k.at >= sync_journal.at
                   AND (k.at > sync_journal.at OR k.id > sync_journal.id))"
            [ "$after", box after; "$upTo", box upTo ])
      step upTo (total + dropped)
  step 0L 0L
