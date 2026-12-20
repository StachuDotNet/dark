/// `syncApply`: what another store sent (`Darklang.Sync.Store.Changes`), applied as received, ids,
/// stamps, commit hashes and branch ids kept, in one transaction with the fold. Reading what to
/// send is Dark, over the store's mirror (`Darklang.Sync.Store`).
///
/// Every write is guarded so that the same changes again write nothing, and each rule only moves a
/// row forward: a branch once merged or archived stays so, a commit moves only to its branch's
/// parent, a draft discard leaves a committed op alone, and a conflict's status only goes to a
/// stronger settlement. So changes that come back, or arrive late, undo nothing.
module Builtins.Matter.Libs.PM.Sync

open Microsoft.Data.Sqlite

open Prelude
open LibExecution.RuntimeTypes
open LibExecution.Effects
open LibExecution.Builtin.Shortcuts

module Dval = LibExecution.Dval
module NR = LibExecution.RuntimeTypes.NameResolution
module PT = LibExecution.ProgramTypes
module Refs = LibExecution.PackageRefs.Type.Sync
module Sqlite = LibDB.Sqlite


let private tn (f : unit -> string) = FQTypeName.fqPackage (f ())
let private kt (f : unit -> string) : KnownType = KTCustomType(tn f, [])
let private tref (f : unit -> string) : TypeReference = TCustomType(NR.ok (tn f), [])

let private fieldsOf (d : Dval) : RecordFields =
  match d with
  | DRecord(_, _, _, f) -> f
  | other -> Exception.raiseInternal "expected a record" [ "got", other ]

let private field (r : RecordFields) (name : string) : Dval =
  match RecordFields.tryFind name r with
  | Some v -> v
  | None -> Exception.raiseInternal "missing field" [ "field", name ]

/// A field as a SQL parameter: a String, an Int64, a Bool as 0 or 1, an Option as NULL or its
/// value, a List of Strings as JSON.
let private v (r : RecordFields) (name : string) : obj =
  match field r name with
  | DString s -> box s
  | DInt64 n -> box n
  | DBool b -> box (if b then 1L else 0L)
  | DEnum(_, _, _, "Some", [ DString s ]) -> box s
  | DEnum(_, _, _, "None", []) -> box System.DBNull.Value
  | DList(_, Items items) ->
    items
    |> List.choose (fun d ->
      match d with
      | DString s -> Some s
      | _ -> None)
    |> Sqlite.jsonStrings
    |> box
  | other ->
    Exception.raiseInternal "unexpected field" [ "field", name; "got", other ]

let private str (r : RecordFields) (name : string) : string =
  match field r name with
  | DString s -> s
  | _ -> ""

let private items (r : RecordFields) (name : string) : List<RecordFields> =
  match field r name with
  | DList(_, Items items) -> List.map fieldsOf items
  | _ -> []

/// <param names>' fields of <param r> as SQL parameters, `$` and the name.
let private ps (r : RecordFields) (names : List<string>) : List<string * obj> =
  names |> List.map (fun n -> "$" + n, v r n)

let private exec
  (conn : SqliteConnection)
  (sql : string)
  (ps : List<string * obj>)
  : int64 =
  use cmd = conn.CreateCommand()
  cmd.CommandText <- sql
  for (name, value) in ps do
    cmd.Parameters.AddWithValue(name, value) |> ignore<SqliteParameter>
  int64 (cmd.ExecuteNonQuery())

let private rows
  (conn : SqliteConnection)
  (sql : string)
  (ps : List<string * obj>)
  (read : SqliteDataReader -> 'a)
  : List<'a> =
  use cmd = conn.CreateCommand()
  cmd.CommandText <- sql
  for (name, value) in ps do
    cmd.Parameters.AddWithValue(name, value) |> ignore<SqliteParameter>
  use reader = cmd.ExecuteReader()
  Sqlite.readRows read reader


/// Fold every op not yet applied, on the caller's transaction: each run of consecutive ops on one
/// branch into that branch, in log order, and the mark moved past them. An op this build cannot
/// read stays unapplied, for a build that can.
let private foldPending (store : Store) (conn : SqliteConnection) : unit =
  let pending =
    rows
      conn
      (LibDB.AppliedOps.pending "p.rowid AS seq, p.branch_id, p.id, p.op_blob"
       + " ORDER BY seq")
      []
      (fun r ->
        (r.GetInt64 0,
         r.GetString 1,
         System.Guid.Parse(r.GetString 2),
         r.GetFieldValue<byte[]> 3))
  if not (List.isEmpty pending) then
    let read =
      pending
      |> List.choose (fun (rowid, branch, id, blob) ->
        LibSerialization.Binary.Serialization.PT.PackageOp.tryDeserialize id blob
        |> Option.map (fun op -> (rowid, PT.BranchId.ParseUnsafe branch, op)))
    read
    |> List.fold
      (fun (acc : List<PT.BranchId * List<PT.PackageOp>>) (_, branch, op) ->
        match acc with
        | (b, ops) :: rest when b = branch -> (b, op :: ops) :: rest
        | _ -> (branch, [ op ]) :: acc)
      []
    |> List.rev
    |> List.iter (fun (branch, ops) ->
      LibDB.PackageOpPlayback.applyOpsOnConnection store conn branch (List.rev ops))
    let folded = read |> List.map (fun (rowid, _, _) -> rowid) |> Set.ofList
    let skipped =
      pending
      |> List.map (fun (rowid, _, _, _) -> rowid)
      |> List.filter (fun rowid -> not (Set.contains rowid folded))
    exec
      conn
      LibDB.AppliedOps.foldedThrough
      [ "$last",
        box (pending |> List.map (fun (rowid, _, _, _) -> rowid) |> List.max)
        "$skipped",
        box ("[" + (skipped |> List.map string |> String.concat ",") + "]") ]
    |> ignore<int64>

/// How strongly a status settles a conflict: two stores that settled one differently end on the
/// stronger, the same everywhere.
let private strength (status : string) =
  $"CASE {status} WHEN 'overridden' THEN 3 WHEN 'acked' THEN 2 WHEN 'superseded' THEN 1 ELSE 0 END"

let private applyOn
  (store : Store)
  (conn : SqliteConnection)
  (changes : RecordFields)
  : Dval =
  // The mirror's record of this names where it came from, so that nothing goes back there.
  let mirrored =
    rows
      conn
      "SELECT 1 FROM temp.sqlite_master WHERE name = 'mirror_changes'"
      []
      ignore<SqliteDataReader>
  let mirrored = str changes "from" <> "" && not (List.isEmpty mirrored)
  if mirrored then
    exec
      conn
      "INSERT INTO temp.mirror_changes (what, a) VALUES ('from', $from)"
      (ps changes [ "from" ])
    |> ignore<int64>

  // Before the ops land, while this store's bindings are still its own. One already here keeps
  // what it says, and gains the details when it was only known settled.
  let incoming, current = strength "$status", strength "status"
  let conflicts =
    items changes "conflicts"
    |> List.map (fun c ->
      let ps =
        ps
          c
          [ "id"
            "owner"
            "modules"
            "name"
            "itemType"
            "part"
            "kind"
            "candidates"
            "autoResolvedTo"
            "reason"
            "status"
            "resolvedBy"
            "originTs"
            "branch" ]
      let added =
        exec
          conn
          "INSERT OR IGNORE INTO conflicts
             (id, owner, modules, name, item_type, part, kind, candidates, auto_resolved_to,
              reason, status, resolved_by, origin_ts, branch_id)
           VALUES ($id, $owner, $modules, $name, $itemType, $part, $kind, $candidates,
                   $autoResolvedTo, $reason, $status, NULLIF($resolvedBy, ''),
                   COALESCE(NULLIF($originTs, ''), strftime('%Y-%m-%dT%H:%M:%fZ','now')), $branch)"
          ps
      if added = 0L then
        exec
          conn
          "UPDATE conflicts
           SET owner = $owner, modules = $modules, name = $name, item_type = $itemType,
               part = $part, kind = $kind, candidates = $candidates,
               auto_resolved_to = $autoResolvedTo, reason = $reason
           WHERE id = $id AND candidates = '[]' AND $candidates <> '[]'"
          ps
        |> ignore<int64>
      let settled =
        exec
          conn
          $"UPDATE conflicts SET status = $status, resolved_by = NULLIF($resolvedBy, '')
            WHERE id = $id
              AND ({incoming}, $resolvedBy) > ({current}, COALESCE(resolved_by, ''))"
          ps
      (str c "id", str c "status", added, settled))
  let recorded =
    conflicts
    |> List.choose (fun (id, status, added, _) ->
      if added > 0L && status = "pending" then Some id else None)
  let settled =
    conflicts
    |> List.sumBy (fun (_, status, added, settled) ->
      if status <> "pending" && added + settled > 0L then 1L else 0L)

  let branches =
    items changes "branches"
    |> List.sumBy (fun b ->
      let ps =
        ps
          b
          [ "id"; "name"; "parent"; "createdAt"; "owner"; "mergedAt"; "archivedAt" ]
      let added =
        exec
          conn
          "INSERT OR IGNORE INTO branches (id, name, parent_id, created_at, owner)
           VALUES ($id, $name, $parent, $createdAt, $owner)"
          ps
      exec
        conn
        "UPDATE branches
         SET name = $name, merged_at = COALESCE(merged_at, $mergedAt),
             archived_at = COALESCE(archived_at, $archivedAt)
         WHERE id = $id
           AND (name IS NOT $name OR (merged_at IS NULL AND $mergedAt IS NOT NULL)
                OR (archived_at IS NULL AND $archivedAt IS NOT NULL))"
        ps
      |> ignore<int64>
      added)

  let commits =
    items changes "commits"
    |> List.sumBy (fun c ->
      let ps =
        ps
          c
          [ "hash"
            "branch"
            "message"
            "originTs"
            "createdAt"
            "parent"
            "housekeeping"
            "author" ]
      let added =
        exec
          conn
          "INSERT OR IGNORE INTO commits
             (hash, branch_id, message, origin_ts, created_at, parent, housekeeping, author)
           VALUES ($hash, $branch, $message, $originTs, $createdAt, $parent, $housekeeping, $author)"
          ps
      // a merge moves a commit to the parent, never back
      exec
        conn
        "UPDATE commits SET branch_id = $branch
         WHERE hash = $hash AND branch_id IN (SELECT id FROM branches WHERE parent_id = $branch)"
        ps
      |> ignore<int64>
      added)

  for b in items changes "bases" do
    exec
      conn
      "INSERT INTO branch_name_bases (branch_id, owner, modules, name, base_hash)
       VALUES ($branch, $owner, $modules, $name, $baseHash)
       ON CONFLICT DO UPDATE SET base_hash = excluded.base_hash
       WHERE NOT EXISTS (SELECT 1 FROM locations l
                         WHERE l.owner = $owner AND l.modules = $modules AND l.name = $name
                           AND l.branch_id = $branch)"
      (ps b [ "branch"; "owner"; "modules"; "name"; "baseHash" ])
    |> ignore<int64>

  let blobs =
    items changes "blobs"
    |> List.sumBy (fun b ->
      exec
        conn
        "INSERT OR IGNORE INTO package_blobs (hash, length, bytes) VALUES ($hash, $length, $bytes)"
        (("$bytes", box (System.Convert.FromBase64String(str b "bytes")))
         :: ps b [ "hash"; "length" ]))

  let ops = items changes "ops"
  // A commit made over there of ops held here in a draft: the same commit here, the rows moved
  // out of the draft layer as a local commit moves them. One op committed in two commits ends in
  // the greater hash on both.
  let adopting =
    ops
    |> List.choose (fun o ->
      let ps = ps o [ "id"; "branch"; "commitHash" ]
      exec
        conn
        "UPDATE package_ops SET commit_hash = $commitHash
         WHERE id = $id AND branch_id = $branch AND commit_hash < $commitHash"
        ps
      |> ignore<int64>
      let n =
        exec
          conn
          "UPDATE package_ops SET commit_hash = $commitHash
           WHERE id = $id AND branch_id = $branch AND commit_hash IS NULL
             AND $commitHash IS NOT NULL"
          ps
      if n > 0L then Some(str o "branch", v o "commitHash") else None)
    |> List.distinct
  let ctx = LibDB.PreparedBatch.newCtx conn
  try
    for (branch, hash) in adopting do
      LibDB.Layers.commitRowsOf
        ctx
        (PT.BranchId.Id(System.Guid.Parse branch))
        "op_id IN (SELECT id FROM package_ops WHERE branch_id = $branch AND commit_hash = $hash)"
        (fun cmd -> LibDB.PreparedBatch.p cmd "$hash" hash)
  finally
    LibDB.PreparedBatch.disposeCtx ctx

  // Not onto a branch merged here when the op is held elsewhere, nor onto a root when its parent
  // holds it: a copy from before the merge.
  let added =
    ops
    |> List.sumBy (fun o ->
      exec
        conn
        "INSERT INTO package_ops
           (id, branch_id, authored_on, op_blob, op_kind, commit_hash, source, origin_ts, author)
         SELECT $id, $branch, $authoredOn, $blob, $kind, $commitHash, $source, $originTs, $author
         WHERE NOT EXISTS (SELECT 1 FROM package_ops WHERE id = $id AND branch_id = $branch)
           AND NOT EXISTS (
             SELECT 1 FROM branches b JOIN package_ops p ON p.id = $id
             WHERE b.id = $branch
               AND (b.merged_at IS NOT NULL
                    OR (b.name LIKE '%.root' AND p.branch_id = b.parent_id)))"
        (("$blob", box (System.Convert.FromBase64String(str o "blob")))
         :: ps
           o
           [ "id"
             "branch"
             "authoredOn"
             "kind"
             "commitHash"
             "source"
             "originTs"
             "author" ]))
  match ops |> List.map (fun o -> str o "originTs") |> List.sort |> List.tryLast with
  | Some newest when newest <> "" -> LibDB.OriginTs.observe newest
  | _ -> ()

  // Gone over there, so gone here, as a local discard drops them: what each op wrote on its
  // branch, then the op. A discard takes only a draft, or anything on a branch archived or merged
  // here; a merge's move only what the parent now holds, or anything on a root: what of it the
  // parent doesn't hold was superseded there, and dropped by the store that merged.
  let ctx = LibDB.PreparedBatch.newCtx conn
  let dropped =
    try
      items changes "gone"
      |> List.sumBy (fun g ->
        let still =
          match field g "into" with
          | DEnum(_, _, _, "Some", _) ->
            "(id IN (SELECT id FROM package_ops WHERE branch_id = $into)
              OR EXISTS (SELECT 1 FROM branches WHERE id = $branch AND name LIKE '%.root'))"
          | _ ->
            "(commit_hash IS NULL
              OR EXISTS (SELECT 1 FROM branches WHERE id = $branch
                         AND (archived_at IS NOT NULL OR merged_at IS NOT NULL)))"
        let ids =
          rows
            conn
            $"SELECT id FROM package_ops
              WHERE branch_id = $branch AND id IN (SELECT value FROM json_each($ids)) AND {still}"
            (ps g [ "branch"; "ids"; "into" ])
            (fun r -> r.GetString 0)
          |> Sqlite.jsonStrings
        let branch = str g "branch"
        LibDB.Layers.dropRowsOf
          ctx
          (PT.BranchId.Id(System.Guid.Parse branch))
          "op_id IN (SELECT value FROM json_each($ids))"
          (fun cmd -> LibDB.PreparedBatch.p cmd "$ids" ids)
        let n =
          exec
            conn
            "DELETE FROM package_ops
             WHERE branch_id = $branch AND id IN (SELECT value FROM json_each($ids))"
            [ "$branch", box branch; "$ids", box ids ]
        if n > 0L && mirrored then
          exec
            conn
            "INSERT INTO temp.mirror_changes (what, a, b, c)
             SELECT 'moved', $branch, $into, group_concat(value) FROM json_each($ids)
             WHERE $into IS NOT NULL"
            (("$ids", box ids) :: ps g [ "branch"; "into" ])
          |> ignore<int64>
        n)
    finally
      LibDB.PreparedBatch.disposeCtx ctx

  // Latest wins, per reviewer and item version.
  for r in items changes "verdicts" do
    exec
      conn
      "INSERT INTO review_verdicts
         (branch_id, item_name, item_hash, reviewer, verdict, note, created_at)
       VALUES ($branch, $itemName, $itemHash, $reviewer, $verdict, $note, $createdAt)
       ON CONFLICT (branch_id, item_name, item_hash, reviewer) DO UPDATE
       SET verdict = excluded.verdict, note = excluded.note, created_at = excluded.created_at
       WHERE excluded.created_at > review_verdicts.created_at"
      (ps
        r
        [ "branch"
          "itemName"
          "itemHash"
          "reviewer"
          "verdict"
          "note"
          "createdAt" ])
    |> ignore<int64>

  // A commit the archive didn't see brings the branch back, and the two are recorded for review,
  // under one id on every store.
  let returning =
    "archived_at IS NOT NULL
    AND EXISTS (SELECT 1 FROM package_ops p WHERE p.branch_id = branches.id AND p.commit_hash IS NOT NULL)"
  exec
    conn
    $"INSERT OR IGNORE INTO conflicts
        (id, owner, modules, name, item_type, part, kind, candidates, auto_resolved_to, reason,
         status, origin_ts, branch_id)
      SELECT 'archived-' || id, '', '', name, 'branch', '', 'archived-vs-committed', '[]', '',
             'commit-over-archive', 'pending', strftime('%%Y-%%m-%%dT%%H:%%M:%%fZ','now'), id
      FROM branches WHERE {returning}"
    []
  |> ignore<int64>
  exec conn $"UPDATE branches SET archived_at = NULL WHERE {returning}" []
  |> ignore<int64>

  foldPending store conn

  // A draft left on a root here goes on from what was just merged out from under it.
  for g in items changes "gone" do
    exec
      conn
      "UPDATE branch_name_bases AS nb SET base_hash = m.item_hash
       FROM locations m
       WHERE nb.branch_id = $branch AND m.branch_id = $into AND m.draft = 0 AND m.live = 1
         AND m.owner = nb.owner AND m.modules = nb.modules AND m.name = nb.name
         AND m.op_id IN (SELECT value FROM json_each($ids))"
      (ps g [ "branch"; "ids"; "into" ])
    |> ignore<int64>

  let waiting =
    rows conn "SELECT COUNT(*) FROM package_ops_unapplied" [] (fun r -> r.GetInt64 0)
  let name = tn Refs.applied
  DRecord(
    name,
    name,
    [],
    RecordFields.ofList
      [ "ops", DInt64 added
        "dropped", DInt64 dropped
        "committed", DInt64(int64 (List.length adopting))
        "commits", DInt64 commits
        "branches", DInt64 branches
        "blobs", DInt64 blobs
        "settled", DInt64 settled
        "waiting", DInt64(List.sum waiting)
        "recorded", recorded |> List.map DString |> Dval.list KTString ]
  )


let fns () : List<BuiltInFn> =
  [ { name = fn "syncApply" 0
      typeParams = []
      parameters = [ Param.make "changes" (tref Refs.changes) "" ]
      returnType = TypeReference.result (tref Refs.applied) (tref Refs.failure)
      description =
        "Apply changes another store sent, as received, in one transaction with the fold. "
        + "Only the CLI itself may call it."
      fn =
        (function
        | state, _, _, [| changes |] ->
          let failure (case : string) (fields : List<Dval>) =
            let name = tn Refs.failure
            Dval.resultError
              (kt Refs.applied)
              (kt Refs.failure)
              (DEnum(name, name, [], case, fields))
          if not state.canManagePolicies then
            failure "NotTrusted" []
          else
            let store = state.store
            try
              LibDB.Config.ensureInstance store
              let applied =
                Sqlite.WriteGate.hold store (fun () ->
                  use conn = Sqlite.connect store
                  // on disk before we answer: the other side moves its cursor past these on our word
                  exec conn "PRAGMA synchronous=FULL" [] |> ignore<int64>
                  use tx = new Sqlite.Transaction(conn)
                  let applied = applyOn store conn (fieldsOf changes)
                  tx.Commit()
                  applied)
              LibDB.Caching.invalidateAll store
              Dval.resultOk (kt Refs.applied) (kt Refs.failure) applied
            with
            | :? SqliteException as e when
              e.SqliteErrorCode = 5 || e.SqliteErrorCode = 6
              ->
              failure "Busy" []
            | e -> failure "Failed" [ DString e.Message ]
        | _ -> incorrectArgs ())
      previewable = Impure
      callEffects = set [ Effect.PackageRead; Effect.PackageWrite ]
      deprecated = NotDeprecated } ]


let builtins () = LibExecution.Builtin.make [] (fns ())
